using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The names compiled units are written with and loaded under. A canonical image names itself and each of its dependency
/// slots by placeholders of its own vocabulary, a hash of what it was emitted from: an assembly name and a namespace each.
/// Loading writes the names of the instances over them, preserving other metadata strings that share their storage.
/// </summary>
public static class UnitNames
{
	/// <summary>The width of a placeholder and of an instance's name: a letter, 20 digits of vocabulary and 5 of slot.</summary>
	public const int Width = 26;
	internal const char AssemblyKind = 'A', NamespaceKind = 'N', InstanceKind = 'K';
	private static readonly HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Lock usedLock = new();

	/// <summary>A unit's vocabulary, from its CodeId.</summary>
	public static ulong Vocabulary(string codeId) =>
		BinaryPrimitives.ReadUInt64BigEndian(Convert.FromHexString(codeId.AsSpan(0, 16)));

	/// <summary>The assembly name a unit is compiled under (slot 0) or references dependency slot <c>slot - 1</c> by. A slot
	/// wider than <see cref="Width"/> can take a longer name, as a program's own does.</summary>
	public static string AssemblyPlaceholder(ulong vocabulary, int slot, int width = Width) =>
		Placeholder(AssemblyKind, vocabulary, slot) + new string('0', Math.Max(0, width - Width));

	/// <summary>The namespace of a unit's types (slot 0) or of those of dependency slot <c>slot - 1</c>.</summary>
	public static string NamespacePlaceholder(ulong vocabulary, int slot) => Placeholder(NamespaceKind, vocabulary, slot);

	private static string Placeholder(char kind, ulong vocabulary, int slot) => string.Create(CultureInfo.InvariantCulture,
		$"{kind}{vocabulary:D20}{slot:D5}");

	/// <summary>The slot a placeholder of <paramref name="vocabulary"/> names, 0 being the unit itself, or -1.</summary>
	internal static int SlotOf(ReadOnlySpan<byte> name, char kind, ulong vocabulary)
	{
		if (name.Length < Width || name[0] != kind) return -1;
		Span<byte> head = stackalloc byte[21];
		head[0] = (byte)kind;
		_ = vocabulary.TryFormat(head[1..], out _, "D20", CultureInfo.InvariantCulture);
		if (!name.StartsWith(head)) return -1;
		var slot = 0;
		foreach (var digit in name.Slice(21, 5))
		{
			if (digit is < (byte)'0' or > (byte)'9') return -1;
			slot = slot * 10 + digit - '0';
		}
		foreach (var padding in name[Width..])
			if (padding != '0') return -1;
		return slot;
	}

	/// <summary>
	/// A name for an instance of <paramref name="logical"/>, which no assembly of this process has had, also after a failed
	/// load: the CLR keeps what it bound a name to.
	/// </summary>
	public static string NewInstanceName(string logical)
	{
		var hash = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(logical ?? "")));
		lock (usedLock)
			for (var serial = 0; serial < 100_000; serial++)
			{
				var name = string.Create(CultureInfo.InvariantCulture, $"{InstanceKind}{hash:D20}{serial:D5}");
				if (used.Add(name)) return name;
			}
		throw new InvalidOperationException("Too many instances of one compiled file in this process.");
	}

	/// <summary>Records names a loaded file carries, so no instance is given one of them later.</summary>
	internal static void Reserve(IEnumerable<string> names)
	{
		lock (usedLock)
			foreach (var name in names)
				_ = used.Add(name);
	}

	/// <summary>Whether an assembly has a name this process gave or reserved for compiled code.</summary>
	public static bool IsUnitName(string name)
	{
		if (string.IsNullOrEmpty(name)) return false;
		lock (usedLock)
			return used.Contains(name);
	}
}

/// <summary>
/// Writes names over a compiled unit's placeholders, in one pass over its metadata and nothing else: its own assembly
/// name, its assembly references, the namespaces of its type definitions and references, and type names serialized in
/// attribute, marshalling and security blobs. A linked image also gets version 0.0.0.0, which every reference asks for,
/// and an MVID of its name and content, as the CLR returns the assembly it has for an equal name and MVID.
/// </summary>
public static class UnitLinker
{
	/// <summary>What an instance is known by: its assembly's name and its types' namespace.</summary>
	public readonly record struct Identity(string AssemblyName, string Namespace);

	/// <summary>
	/// The image to load for an instance of <paramref name="image"/>, a unit of <paramref name="vocabulary"/>: the instance
	/// is <paramref name="self"/>, and dependency slot n binds <paramref name="slots"/>[n].
	/// </summary>
	public static byte[] Link(byte[] image, ulong vocabulary, Identity self, IReadOnlyList<Identity> slots)
	{
		var bytes = (byte[])image.Clone();
		using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
		var reader = pe.GetMetadataReader();
		var metadata = pe.PEHeaders.MetadataStartOffset;
		var strings = metadata + reader.GetHeapMetadataOffset(HeapIndex.String);
		var stringsEnd = strings + reader.GetHeapSize(HeapIndex.String);
		var names = new Dictionary<(TableIndex Table, int Row, int Column), string>();

		Identity Bound(int slot) => slot == 0 ? self : slot - 1 < slots.Count ? slots[slot - 1]
			: throw new InvalidDataException($"The compiled unit names dependency slot {slot - 1}, which nothing binds.");

		void Name(StringHandle handle, char kind, bool always, TableIndex table, int row, int column)
		{
			if (handle.IsNil) return;
			var at = strings + MetadataTokens.GetHeapOffset(handle);
			var end = Array.IndexOf(image, (byte)0, at, stringsEnd - at);
			var slot = UnitNames.SlotOf(image.AsSpan(at, (end < 0 ? stringsEnd : end) - at), kind, vocabulary);
			if (always && slot < 0) slot = 0;
			if (slot < 0) return;
			var identity = Bound(slot);
			names[(table, row, column)] = kind == UnitNames.NamespaceKind ? identity.Namespace : identity.AssemblyName;
		}

		Name(reader.GetAssemblyDefinition().Name, UnitNames.AssemblyKind, true, TableIndex.Assembly, 1, 0);
		foreach (var handle in reader.AssemblyReferences)
			Name(reader.GetAssemblyReference(handle).Name, UnitNames.AssemblyKind, false, TableIndex.AssemblyRef, MetadataTokens.GetRowNumber(handle), 0);
		foreach (var handle in reader.TypeDefinitions)
			Name(reader.GetTypeDefinition(handle).Namespace, UnitNames.NamespaceKind, false, TableIndex.TypeDef, MetadataTokens.GetRowNumber(handle), 1);
		foreach (var handle in reader.TypeReferences)
			Name(reader.GetTypeReference(handle).Namespace, UnitNames.NamespaceKind, false, TableIndex.TypeRef, MetadataTokens.GetRowNumber(handle), 1);

		var blobs = metadata + reader.GetHeapMetadataOffset(HeapIndex.Blob);
		var seen = new HashSet<BlobHandle>();
		void Blob(BlobHandle handle)
		{
			if (handle.IsNil || !seen.Add(handle)) return;
			var content = reader.GetBlobReader(handle);
			var length = content.Length;
			var body = blobs + MetadataTokens.GetHeapOffset(handle) + (length < 0x80 ? 1 : length < 0x4000 ? 2 : 4);
			LinkSerializedNames(image, bytes, body, length, vocabulary, Bound);
		}
		foreach (var handle in reader.CustomAttributes)
			Blob(reader.GetCustomAttribute(handle).Value);
		foreach (var handle in reader.FieldDefinitions)
			Blob(reader.GetFieldDefinition(handle).GetMarshallingDescriptor());
		for (var row = 1; row <= reader.GetTableRowCount(TableIndex.Param); row++)
			Blob(reader.GetParameter(MetadataTokens.ParameterHandle(row)).GetMarshallingDescriptor());
		foreach (var handle in reader.DeclarativeSecurityAttributes)
			Blob(reader.GetDeclarativeSecurityAttribute(handle).PermissionSet);

		// The version: four 16-bit fields after the hash algorithm.
		bytes.AsSpan(metadata + reader.GetTableMetadataOffset(TableIndex.Assembly) + 4, 8).Clear();

		var mvidHandle = reader.GetModuleDefinition().Mvid;
		var mvid = metadata + reader.GetHeapMetadataOffset(HeapIndex.Guid) + (MetadataTokens.GetHeapOffset(mvidHandle) - 1) * 16;
		var identity = SHA256.HashData([.. Encoding.UTF8.GetBytes(self.AssemblyName), .. image.AsSpan(mvid, 16)]);
		identity.AsSpan(0, 16).CopyTo(bytes.AsSpan(mvid));
		return WriteHeapStrings(image, bytes, pe.PEHeaders, reader, names);
	}

	/// <summary>
	/// A program's own image under its name: <paramref name="name"/> written over the placeholder its assembly was emitted
	/// under, which its units reference it by and which is as wide as the widest of its names.
	/// </summary>
	public static byte[] WriteName(byte[] image, string name)
	{
		var bytes = (byte[])image.Clone();
		using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
		var reader = pe.GetMetadataReader();
		return WriteHeapStrings(image, bytes, pe.PEHeaders, reader, new Dictionary<(TableIndex, int, int), string>
		{
			[(TableIndex.Assembly, 1, 0)] = name,
		});
	}

	private static readonly TableIndex[] tables = Enum.GetValues<TableIndex>();

	// Each offset is a #Strings column in its ECMA-335 table row. Other index widths remain unchanged when this heap grows.
	private static int StringColumns(MetadataReader reader, TableIndex table, int text, int blob, Span<int> columns)
	{
		columns[0] = table switch
		{
			TableIndex.Module or TableIndex.Field or TableIndex.Event or TableIndex.Property => 2,
			TableIndex.TypeDef or TableIndex.Param or TableIndex.File or TableIndex.LocalVariable => 4,
			TableIndex.MethodDef or TableIndex.ExportedType or TableIndex.ManifestResource => 8,
			TableIndex.TypeRef => reader.GetTableRowSize(table) - 2 * text,
			TableIndex.MemberRef => reader.GetTableRowSize(table) - text - blob,
			TableIndex.ImplMap => reader.GetTableRowSize(table) - text - (reader.GetTableRowCount(TableIndex.ModuleRef) < 65536 ? 2 : 4),
			TableIndex.Assembly => 16 + blob,
			TableIndex.AssemblyRef => 12 + blob,
			TableIndex.GenericParam => reader.GetTableRowSize(table) - text,
			TableIndex.ModuleRef or TableIndex.LocalConstant => 0,
			_ => -1,
		};
		if (columns[0] < 0) return 0;
		if (table is TableIndex.TypeRef or TableIndex.TypeDef or TableIndex.Assembly or TableIndex.AssemblyRef or TableIndex.ExportedType)
		{
			columns[1] = columns[0] + text;
			return 2;
		}
		return 1;
	}

	private static int Index(byte[] bytes, int at, int width) => width == 2
		? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at, 2)) : BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4));

	private static ReadOnlySpan<byte> HeapText(byte[] bytes, int start, int end)
	{
		var length = bytes.AsSpan(start, end - start).IndexOf((byte)0);
		if (length < 0) throw new InvalidDataException("An unterminated metadata string cannot be linked.");
		return bytes.AsSpan(start, length);
	}

	private static byte[] WriteHeapStrings(byte[] image, byte[] bytes, PEHeaders headers, MetadataReader reader,
		IReadOnlyDictionary<(TableIndex Table, int Row, int Column), string> names)
	{
		var metadata = headers.MetadataStartOffset;
		var position = Align(16 + BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(metadata + 12, 4)), 4);
		var count = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(metadata + position + 2, 2));
		position += 4;
		var streams = new List<(int Header, int Offset, int Size, string Name)>();
		for (var index = 0; index < count; index++)
		{
			var name = HeapText(image, metadata + position + 8, metadata + headers.MetadataSize);
			streams.Add((position, Index(image, metadata + position, 4), Index(image, metadata + position + 4, 4), Encoding.ASCII.GetString(name)));
			position = Align(position + 8 + name.Length + 1, 4);
		}
		var tableStream = streams.Single(stream => stream.Name is "#~" or "#-");
		var strings = metadata + reader.GetHeapMetadataOffset(HeapIndex.String);
		var stringsEnd = strings + reader.GetHeapSize(HeapIndex.String);
		var flags = image[metadata + tableStream.Offset + 6];
		var textWidth = (flags & 1) != 0 ? 4 : 2;
		var blobWidth = (flags & 4) != 0 ? 4 : 2;
		Span<int> columns = stackalloc int[2];
		Span<byte> indexBytes = stackalloc byte[4];
		var encoded = new Dictionary<string, byte[]>(StringComparer.Ordinal);
		byte[] Encoded(string value) => encoded.TryGetValue(value, out var found) ? found : encoded[value] = Encoding.UTF8.GetBytes(value);
		var written = new HashSet<int>();
		foreach (var (target, value) in names)
		{
			_ = StringColumns(reader, target.Table, textWidth, blobWidth, columns);
			var field = metadata + reader.GetTableMetadataOffset(target.Table) + (target.Row - 1) * reader.GetTableRowSize(target.Table) + columns[target.Column];
			var at = strings + Index(image, field, textWidth);
			if (written.Add(at)) WriteHeapString(image, bytes, stringsEnd, at, Encoded(value));
		}

		// A heap handle can point to any suffix, or several unrelated columns can share exactly the same handle.
		MemoryStream heap = null;
		var copies = new Dictionary<(int Offset, string Replacement), int>();
		var moved = new Dictionary<int, int>();
		foreach (var table in tables)
		{
			var rows = reader.GetTableRowCount(table);
			if (rows == 0) continue;
			var fields = StringColumns(reader, table, textWidth, blobWidth, columns);
			if (fields == 0) continue;
			var start = metadata + reader.GetTableMetadataOffset(table);
			var rowSize = reader.GetTableRowSize(table);
			for (var row = 1; row <= rows; row++)
				for (var column = 0; column < fields; column++)
				{
					var field = start + (row - 1) * rowSize + columns[column];
					var offset = Index(image, field, textWidth);
					ReadOnlySpan<byte> desired = names.TryGetValue((table, row, column), out var value) ? Encoded(value).AsSpan()
						: HeapText(image, strings + offset, stringsEnd);
					if (desired.SequenceEqual(HeapText(bytes, strings + offset, stringsEnd))) continue;
					if (heap == null)
					{
						heap = new MemoryStream();
						heap.Write(bytes.AsSpan(strings, stringsEnd - strings));
					}
					if (!copies.TryGetValue((offset, value), out var copied))
					{
						copies[(offset, value)] = copied = checked((int)heap.Position);
						heap.Write(desired);
						heap.WriteByte(0);
					}
					moved[field] = copied;
				}
		}
		if (heap == null) return bytes;
		using (heap)
		using (var rebuilt = new MemoryStream())
		{
			var newTextWidth = textWidth == 4 || heap.Length >= 65536 ? 4 : 2;
			using var tableBytes = new MemoryStream();
			var end = reader.GetTableMetadataOffset(TableIndex.Module);
			tableBytes.Write(bytes.AsSpan(metadata + tableStream.Offset, end - tableStream.Offset));
			foreach (var table in tables)
			{
				var rows = reader.GetTableRowCount(table);
				if (rows == 0) continue;
				var fields = StringColumns(reader, table, textWidth, blobWidth, columns);
				var start = metadata + reader.GetTableMetadataOffset(table);
				var rowSize = reader.GetTableRowSize(table);
				for (var row = 0; row < rows; row++)
				{
					var at = start + row * rowSize;
					var previous = at;
					for (var column = 0; column < fields; column++)
					{
						var field = at + columns[column];
						tableBytes.Write(bytes.AsSpan(previous, field - previous));
						var value = moved.GetValueOrDefault(field, Index(image, field, textWidth));
						BinaryPrimitives.WriteInt32LittleEndian(indexBytes, value);
						tableBytes.Write(indexBytes[..newTextWidth]);
						previous = field + textWidth;
					}
					tableBytes.Write(bytes.AsSpan(previous, at + rowSize - previous));
				}
				end = start - metadata + rows * rowSize;
			}
			tableBytes.Write(bytes.AsSpan(metadata + end, tableStream.Offset + tableStream.Size - end));
			var tableContent = tableBytes.ToArray();
			if (newTextWidth == 4) tableContent[6] |= 1;
			rebuilt.Write(bytes.AsSpan(metadata, position));
			foreach (var stream in streams)
			{
				rebuilt.SetLength(Align(checked((int)rebuilt.Length), 4));
				rebuilt.Position = rebuilt.Length;
				var offset = checked((int)rebuilt.Position);
				if (stream.Name == "#Strings") heap.WriteTo(rebuilt);
				else if (stream.Name is "#~" or "#-") rebuilt.Write(tableContent);
				else rebuilt.Write(bytes.AsSpan(metadata + stream.Offset, stream.Size));
				var size = checked((int)rebuilt.Position) - offset;
				BinaryPrimitives.WriteInt32LittleEndian(rebuilt.GetBuffer().AsSpan(stream.Header, 4), offset);
				BinaryPrimitives.WriteInt32LittleEndian(rebuilt.GetBuffer().AsSpan(stream.Header + 4, 4), size);
			}
			return RelocateMetadata(bytes, headers, rebuilt.ToArray());
		}
	}

	private static int Align(int value, int alignment) => checked((value + alignment - 1) / alignment * alignment);

	private static byte[] RelocateMetadata(byte[] bytes, PEHeaders headers, byte[] metadata)
	{
		var sections = headers.SectionHeaders;
		var last = 0;
		for (var index = 1; index < sections.Length; index++)
			if (sections[index].VirtualAddress > sections[last].VirtualAddress) last = index;
		var section = sections[last];
		if (section.PointerToRawData <= 0 || section.SizeOfRawData <= 0
			|| sections.Any(other => (long)other.PointerToRawData + other.SizeOfRawData > (long)section.PointerToRawData + section.SizeOfRawData))
			throw new InvalidDataException("The compiled image has no final file-backed section for its linked metadata.");
		var at = Align(Math.Max(bytes.Length, checked(section.PointerToRawData + Math.Max(section.SizeOfRawData, section.VirtualSize))), 4);
		var virtualSize = checked(at + metadata.Length - section.PointerToRawData);
		var rawSize = Align(virtualSize, headers.PEHeader.FileAlignment);
		var result = new byte[checked(section.PointerToRawData + rawSize)];
		bytes.CopyTo(result, 0);
		metadata.CopyTo(result, at);
		var header = headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + last * 40;
		BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(header + 8, 4), virtualSize);
		BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(header + 16, 4), rawSize);
		var characteristics = (section.SectionCharacteristics | SectionCharacteristics.MemRead) & ~SectionCharacteristics.MemDiscardable;
		BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(header + 36, 4), (uint)characteristics);
		if ((section.SectionCharacteristics & SectionCharacteristics.ContainsInitializedData) != 0)
			BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(headers.PEHeaderStartOffset + 8, 4),
				checked(headers.PEHeader.SizeOfInitializedData + rawSize - section.SizeOfRawData));
		else if ((section.SectionCharacteristics & SectionCharacteristics.ContainsCode) != 0)
			BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(headers.PEHeaderStartOffset + 4, 4),
				checked(headers.PEHeader.SizeOfCode + rawSize - section.SizeOfRawData));
		BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(headers.PEHeaderStartOffset + 56, 4),
			Align(checked(section.VirtualAddress + virtualSize), headers.PEHeader.SectionAlignment));
		BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(headers.CorHeaderStartOffset + 8, 4), checked(section.VirtualAddress + at - section.PointerToRawData));
		BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(headers.CorHeaderStartOffset + 12, 4), metadata.Length);
		return result;
	}

	// A name written over a heap entry, padded with NULs: the entry ends at its first NUL, and the run of NULs after it, but
	// the last, is what a wider slot reserved. The layout is read from the image as it was emitted.
	private static void WriteHeapString(byte[] image, byte[] bytes, int stringsEnd, int at, byte[] encoded)
	{
		var end = at;
		while (end < stringsEnd && image[end] != 0) end++;
		while (end + 1 < stringsEnd && image[end + 1] == 0) end++;
		if (encoded.Length > end - at)
			throw new InvalidDataException("The linked name is wider than the slot it is written into.");
		bytes.AsSpan(at, end - at).Clear();
		encoded.CopyTo(bytes, at);
	}

	/// <summary>
	/// Type names serialized in a blob, which name a namespace at the start of a type name and an assembly after ", " and
	/// before ", Version=". A namespace takes the instance's at its width; an assembly name, escaped as a type name's
	/// assembly part is, is padded with spaces, which the parser of such names drops.
	/// </summary>
	private static void LinkSerializedNames(byte[] image, byte[] bytes, int body, int length, ulong vocabulary, Func<int, Identity> bound)
	{
		var content = image.AsSpan(body, length);
		for (var at = 0; at <= length - UnitNames.Width; at++)
		{
			var kind = content[at];
			if (kind is not ((byte)UnitNames.AssemblyKind or (byte)UnitNames.NamespaceKind)) continue;
			var end = at + UnitNames.Width;
			if (kind == UnitNames.AssemblyKind)
				while (end < length && content[end] == '0') end++;
			var slot = UnitNames.SlotOf(content[at..end], (char)kind, vocabulary);
			if (slot < 0) continue;
			if (kind == UnitNames.NamespaceKind)
			{
				if (end >= length || content[end] != '.') continue;
				Encoding.ASCII.GetBytes(bound(slot).Namespace).CopyTo(bytes, body + at);
			}
			else
			{
				if (at < 2 || content[at - 2] != ',' || content[at - 1] != ' ' || !content[end..].StartsWith(", Version="u8)) continue;
				var name = Encoding.UTF8.GetBytes(EscapeAssemblyName(bound(slot).AssemblyName));
				if (name.Length > end - at)
					throw new InvalidDataException($"The name '{bound(slot).AssemblyName}' is wider than the slot it is written into.");
				bytes.AsSpan(body + at, end - at).Fill((byte)' ');
				name.CopyTo(bytes, body + at);
			}
			at = end - 1;
		}
	}

	/// <summary>An assembly name as the assembly part of a serialized type name spells it.</summary>
	public static string EscapeAssemblyName(string name)
	{
		var escaped = new StringBuilder(name.Length);
		foreach (var c in name)
		{
			if (c is ',' or '=' or '"' or '\'' or '\\') escaped.Append('\\');
			escaped.Append(c);
		}
		return escaped.ToString();
	}
}
