using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Keysharp.Compilation;

/// <summary>Rebuilds compiler reference metadata without changing its canonical input or method bodies.</summary>
internal static class UnitMetadataView
{
	internal static byte[] Rebuild(byte[] image,
		IReadOnlyDictionary<(TableIndex Table, int Row), byte[]> replacementBlobs,
		IReadOnlyDictionary<(TableIndex Table, int Row), Version> versions)
	{
		using var pe = new PEReader(new MemoryStream(image, writable: false));
		var headers = pe.PEHeaders;
		var reader = pe.GetMetadataReader();
		var metadata = image.AsSpan(headers.MetadataStartOffset, headers.MetadataSize);
		var streams = ReadStreams(metadata, out var prefixLength);
		var blob = streams.SingleOrDefault(stream => stream.Name == "#Blob")
			?? throw new InvalidDataException("A unit reference has no blob heap.");
		var tables = streams.SingleOrDefault(stream => stream.Name is "#~" or "#-")
			?? throw new InvalidDataException("A unit reference has no metadata tables.");
		var replacements = new Dictionary<(TableIndex Table, int Row), int>();
		using (var heap = new MemoryStream())
		{
			heap.Write(blob.Bytes);
			foreach (var (consumer, bytes) in replacementBlobs.OrderBy(pair => pair.Key.Table).ThenBy(pair => pair.Key.Row))
			{
				if (consumer.Table is not (TableIndex.CustomAttribute or TableIndex.FieldMarshal)
					|| consumer.Row <= 0 || consumer.Row > reader.GetTableRowCount(consumer.Table) || bytes == null)
					throw new InvalidDataException("Invalid reference-view blob consumer.");
				replacements.Add(consumer, checked((int)heap.Position));
				WriteCompressedInteger(heap, bytes.Length);
				heap.Write(bytes);
			}
			blob.Bytes = heap.ToArray();
		}
		foreach (var (consumer, version) in versions)
			if (consumer.Table is not (TableIndex.Assembly or TableIndex.AssemblyRef)
				|| consumer.Row <= 0 || consumer.Row > reader.GetTableRowCount(consumer.Table) || version == null)
				throw new InvalidDataException("Invalid reference-view version consumer.");
		tables.Bytes = RebuildTables(tables.Bytes, reader, replacements, versions, blob.Bytes.Length);

		var headerLength = checked(prefixLength + streams.Sum(stream => 8 + Align(Encoding.ASCII.GetByteCount(stream.Name) + 1, 4)));
		var metadataLength = Align(headerLength, 4);
		foreach (var stream in streams)
		{
			stream.Offset = metadataLength;
			metadataLength = checked(metadataLength + Align(stream.Bytes.Length, 4));
		}
		var rebuilt = new byte[metadataLength];
		metadata[..prefixLength].CopyTo(rebuilt);
		var cursor = prefixLength;
		foreach (var stream in streams)
		{
			WriteInt(rebuilt, cursor, stream.Offset);
			WriteInt(rebuilt, cursor + 4, stream.Bytes.Length);
			cursor += 8;
			cursor += Encoding.ASCII.GetBytes(stream.Name, rebuilt.AsSpan(cursor));
			cursor = Align(cursor + 1, 4);
			stream.Bytes.CopyTo(rebuilt, stream.Offset);
		}
		return AppendMetadata(image, headers, rebuilt);
	}

	private static byte[] RebuildTables(byte[] original, MetadataReader reader,
		IReadOnlyDictionary<(TableIndex Table, int Row), int> replacements,
		IReadOnlyDictionary<(TableIndex Table, int Row), Version> versions, int blobLength)
	{
		Require(original, 0, 24);
		var heapSizes = original[6];
		var oldBlobWidth = (heapSizes & 4) == 0 ? 2 : 4;
		var newBlobWidth = blobLength > ushort.MaxValue ? 4 : oldBlobWidth;
		var stringWidth = (heapSizes & 1) == 0 ? 2 : 4;
		var valid = BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(8));
		var headerLength = 24 + 4 * System.Numerics.BitOperations.PopCount(valid) + ((heapSizes & 0x40) == 0 ? 0 : 4);
		Require(original, 0, headerLength);
		using var output = new MemoryStream();
		output.Write(original.AsSpan(0, headerLength));
		var cursor = headerLength;
		for (var number = 0; number < 64; number++)
		{
			if ((valid & (1UL << number)) == 0) continue;
			// Compiled PEs contain ECMA assembly tables; portable-PDB tables use a separate metadata image.
			if (number > (int)TableIndex.GenericParamConstraint)
				throw new InvalidDataException($"Unsupported reference-view metadata table {number}.");
			var table = (TableIndex)number;
			var count = reader.GetTableRowCount(table);
			var rowSize = reader.GetTableRowSize(table);
			var offsets = BlobOffsets(table, rowSize, oldBlobWidth, stringWidth);
			for (var row = 1; row <= count; row++)
			{
				Require(original, cursor, rowSize);
				var data = original.AsSpan(cursor, rowSize);
				byte[] changed = null;
				if (versions.TryGetValue((table, row), out var version))
				{
					changed = data.ToArray();
					WriteVersion(changed.AsSpan(table == TableIndex.Assembly ? 4 : 0), version);
					data = changed;
				}
				var position = 0;
				foreach (var offset in offsets)
				{
					output.Write(data[position..offset]);
					var index = oldBlobWidth == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..])
						: checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]));
					if (replacements.TryGetValue((table, row), out var replacement)) index = replacement;
					WriteIndex(output, index, newBlobWidth);
					position = offset + oldBlobWidth;
				}
				output.Write(data[position..]);
				cursor += rowSize;
			}
		}
		output.Write(original.AsSpan(cursor));
		var result = output.ToArray();
		if (newBlobWidth == 4) result[6] |= 4;
		return result;
	}

	private static int[] BlobOffsets(TableIndex table, int rowSize, int blobWidth, int stringWidth) => table switch
	{
		TableIndex.MethodDef => [8 + stringWidth],
		TableIndex.Assembly => [16],
		TableIndex.AssemblyRef => [12, rowSize - blobWidth],
		TableIndex.Field or TableIndex.MemberRef or TableIndex.Constant or TableIndex.CustomAttribute
			or TableIndex.FieldMarshal or TableIndex.DeclSecurity or TableIndex.StandAloneSig or TableIndex.Property
			or TableIndex.TypeSpec or TableIndex.File or TableIndex.MethodSpec => [rowSize - blobWidth],
		_ => [],
	};

	private sealed class MetadataStream(string name, byte[] bytes)
	{
		internal string Name { get; } = name;
		internal byte[] Bytes { get; set; } = bytes;
		internal int Offset { get; set; }
	}

	private static List<MetadataStream> ReadStreams(ReadOnlySpan<byte> metadata, out int prefixLength)
	{
		if (metadata.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(metadata) != 0x424A5342)
			throw new InvalidDataException("Invalid reference-view metadata root.");
		var versionLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(metadata[12..]));
		var flags = checked(16 + versionLength);
		if (flags > metadata.Length - 4) throw new InvalidDataException("Invalid metadata version string.");
		var count = BinaryPrimitives.ReadUInt16LittleEndian(metadata[(flags + 2)..]);
		prefixLength = flags + 4;
		var cursor = prefixLength;
		var streams = new List<MetadataStream>(count);
		for (var index = 0; index < count; index++)
		{
			if (cursor > metadata.Length - 8) throw new InvalidDataException("Incomplete metadata stream header.");
			var offset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(metadata[cursor..]));
			var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(metadata[(cursor + 4)..]));
			cursor += 8;
			var terminator = metadata[cursor..].IndexOf((byte)0);
			if (terminator is < 0 or > 31 || offset < 0 || length < 0 || offset > metadata.Length - length)
				throw new InvalidDataException("Invalid metadata stream.");
			var name = Encoding.ASCII.GetString(metadata.Slice(cursor, terminator));
			if (streams.Any(stream => stream.Name == name)) throw new InvalidDataException("Duplicate metadata stream.");
			streams.Add(new(name, metadata.Slice(offset, length).ToArray()));
			cursor = Align(cursor + terminator + 1, 4);
		}
		return streams;
	}

	private static byte[] AppendMetadata(byte[] original, PEHeaders headers, byte[] metadata)
	{
		var optional = headers.PEHeader ?? throw new InvalidDataException("The reference view has no PE header.");
		if (headers.SectionHeaders.Length == 0 || headers.CorHeader == null || optional.CertificateTableDirectory.Size != 0)
			throw new InvalidDataException("Unsupported reference-view PE layout.");
		var last = headers.SectionHeaders[^1];
		if (headers.SectionHeaders.Any(section => section.PointerToRawData > last.PointerToRawData || section.VirtualAddress > last.VirtualAddress))
			throw new InvalidDataException("The reference-view PE has no final section to extend.");
		var start = Align(original.Length, optional.FileAlignment);
		var relative = checked(start - last.PointerToRawData);
		var virtualSize = Math.Max(last.VirtualSize, checked(relative + metadata.Length));
		var rawSize = Align(checked(relative + metadata.Length), optional.FileAlignment);
		var result = new byte[checked(last.PointerToRawData + rawSize)];
		original.CopyTo(result, 0);
		metadata.CopyTo(result, start);
		var sectionHeader = checked(headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + 40 * (headers.SectionHeaders.Length - 1));
		WriteInt(result, sectionHeader + 8, virtualSize);
		WriteInt(result, sectionHeader + 16, rawSize);
		WriteInt(result, headers.PEHeaderStartOffset + 56, Align(checked(last.VirtualAddress + virtualSize), optional.SectionAlignment));
		WriteInt(result, headers.PEHeaderStartOffset + 64, 0);
		WriteInt(result, headers.CorHeaderStartOffset + 8, checked(last.VirtualAddress + relative));
		WriteInt(result, headers.CorHeaderStartOffset + 12, metadata.Length);
		return result;
	}

	private static int Align(int value, int alignment)
	{
		if (alignment <= 0 || (alignment & (alignment - 1)) != 0) throw new InvalidDataException("Invalid PE alignment.");
		return checked((value + alignment - 1) & -alignment);
	}

	private static void Require(byte[] bytes, int offset, int count)
	{
		if (offset < 0 || count < 0 || offset > bytes.Length - count) throw new InvalidDataException("Incomplete metadata table.");
	}

	private static void WriteInt(byte[] bytes, int offset, int value) =>
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

	private static void WriteVersion(Span<byte> target, Version version)
	{
		BinaryPrimitives.WriteUInt16LittleEndian(target, checked((ushort)version.Major));
		BinaryPrimitives.WriteUInt16LittleEndian(target[2..], checked((ushort)version.Minor));
		BinaryPrimitives.WriteUInt16LittleEndian(target[4..], checked((ushort)version.Build));
		BinaryPrimitives.WriteUInt16LittleEndian(target[6..], checked((ushort)version.Revision));
	}

	private static void WriteIndex(Stream stream, int value, int width)
	{
		Span<byte> bytes = stackalloc byte[4];
		if (width == 2) BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)value));
		else BinaryPrimitives.WriteUInt32LittleEndian(bytes, checked((uint)value));
		stream.Write(bytes[..width]);
	}

	private static void WriteCompressedInteger(Stream stream, int value)
	{
		if (value < 0 || value > 0x1FFFFFFF) throw new InvalidDataException("A reference-view blob is too large.");
		if (value <= 0x7F) stream.WriteByte((byte)value);
		else if (value <= 0x3FFF)
		{
			stream.WriteByte((byte)((value >> 8) | 0x80));
			stream.WriteByte((byte)value);
		}
		else
		{
			stream.WriteByte((byte)((value >> 24) | 0xC0));
			stream.WriteByte((byte)(value >> 16));
			stream.WriteByte((byte)(value >> 8));
			stream.WriteByte((byte)value);
		}
	}
}
