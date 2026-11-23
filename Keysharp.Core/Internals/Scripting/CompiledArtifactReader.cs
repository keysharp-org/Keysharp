using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Keysharp.Internals.Scripting
{
	/// <summary>
	/// The compiled-unit resource of one artifact snapshot. <see cref="FileHash"/> is the uppercase SHA-256 of the
	/// complete file bytes the payload was taken from; it identifies that snapshot, not the code it carries.
	/// </summary>
	internal sealed record CompiledArtifactPayload(byte[] Payload, string FileHash)
	{
		/// <summary>The other embedded resources the reader was asked for, by name.</summary>
		public IReadOnlyDictionary<string, byte[]> Resources { get; init; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);
		/// <summary>The file without the data of its managed resources, as an importer carries the program's own unit (D24):
		/// <see cref="Unit"/> loads it with the cut bytes read back as zeros.</summary>
		public CompiledUnit Unit { get; init; }
	}

	/// <summary>
	/// Reads the <see cref="CompiledUnitFormat.ResourceName"/> resource of a compiled artifact from its PE and
	/// metadata tables alone, so a candidate can be inspected without loading it or running any of its code.
	/// The payload is returned undecoded.
	/// </summary>
	internal static class CompiledArtifactReader
	{
		/// <summary>
		/// Returns the payload, or null when <paramref name="path"/> is a readable managed assembly without the
		/// resource. A malformed assembly, an invalid matching resource or an exceeded limit is an
		/// <see cref="InvalidDataException"/>; I/O failures, including detected length changes while reading,
		/// propagate as they are.
		/// </summary>
		internal static CompiledArtifactPayload Read(string path, int maximumArtifactBytes, int maximumPayloadBytes, Func<string, bool> resources = null)
		{
			ArgumentException.ThrowIfNullOrEmpty(path);
			using var stream = Open(path);
			return Read(stream, path, maximumArtifactBytes, maximumPayloadBytes, resources);
		}

		/// <summary>
		/// Delete sharing lets a writer replace the path atomically, as File.Replace does, while this handle keeps
		/// reading the file it opened. Withholding write sharing keeps cooperating in-place writers out where the
		/// platform enforces sharing modes. Otherwise capture is not guaranteed atomic: length or PE errors may
		/// reveal concurrent changes, but a same-length rewrite can go undetected.
		/// </summary>
		internal static FileStream Open(string path) => new(path, new FileStreamOptions
		{
			Mode = FileMode.Open,
			Access = FileAccess.Read,
			Share = FileShare.Read | FileShare.Delete,
			Options = FileOptions.SequentialScan,
			BufferSize = 0,
		});

		/// <summary>Reads the artifact from the stream's current position to its end, with the other embedded resources
		/// whose names <paramref name="resources"/> accepts.</summary>
		internal static CompiledArtifactPayload Read(Stream stream, string source, int maximumArtifactBytes, int maximumPayloadBytes, Func<string, bool> resources = null)
		{
			ArgumentNullException.ThrowIfNull(stream);
			ArgumentOutOfRangeException.ThrowIfNegative(maximumArtifactBytes);
			ArgumentOutOfRangeException.ThrowIfNegative(maximumPayloadBytes);
			var bytes = Capture(stream, source, maximumArtifactBytes);
			var extracted = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			var payload = ExtractPayload(bytes, source, maximumPayloadBytes, resources, extracted, out var gapOffset, out var gapLength);
			if (payload == null) return null;
			var image = new byte[bytes.Length - gapLength];
			bytes.AsSpan(0, gapOffset).CopyTo(image);
			bytes.AsSpan(gapOffset + gapLength).CopyTo(image.AsSpan(gapOffset));
			return new CompiledArtifactPayload(payload, Convert.ToHexString(SHA256.HashData(bytes)))
			{
				Resources = extracted,
				Unit = new CompiledUnit { CodeImage = image, GapOffset = gapOffset, GapLength = gapLength },
			};
		}

		private static byte[] Capture(Stream stream, string source, int limit)
		{
			limit = Math.Min(limit, Array.MaxLength - 1);

			if (!stream.CanSeek)
			{
				using var copy = new MemoryStream();
				var chunk = new byte[81920];
				int read;

				while ((read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, limit + 1L - copy.Length))) != 0)
				{
					copy.Write(chunk, 0, read);

					if (copy.Length > limit)
						throw TooLarge(source, limit);
				}

				return copy.ToArray();
			}

			var expected = stream.Length - stream.Position;
			if (expected < 0)
				throw new IOException($"Compiled artifact '{source}' has a stream position beyond its length.");

			if (expected > limit)
				throw TooLarge(source, limit);

			// One allocation of the reported size; a short read or any byte past it means the file changed underneath.
			var bytes = new byte[expected];

			if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length || stream.ReadByte() != -1)
				throw new IOException($"Compiled artifact '{source}' changed while it was being read.");

			return bytes;
		}

		private static byte[] ExtractPayload(byte[] bytes, string source, int limit, Func<string, bool> wanted, Dictionary<string, byte[]> extracted,
			out int gapOffset, out int gapLength)
		{
			const string name = CompiledUnitFormat.ResourceName;
			(gapOffset, gapLength) = (0, 0);

			try
			{
				using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(bytes));
				var headers = pe.PEHeaders;

				foreach (var section in headers.SectionHeaders)
					if ((uint)section.PointerToRawData + (long)(uint)section.SizeOfRawData > bytes.Length)
						throw Invalid(source, $"has section '{section.Name}' extending beyond the end of the file");

				if (!pe.HasMetadata || headers.CorHeader is not { } cor)
					throw Invalid(source, "is not a managed assembly");

				var metadata = pe.GetMetadataReader();

				if (!metadata.IsAssembly)
					throw Invalid(source, "is a module without an assembly manifest");

				ManifestResource? match = null;

				foreach (var handle in metadata.ManifestResources)
				{
					var resource = metadata.GetManifestResource(handle);

					if (!metadata.StringComparer.Equals(resource.Name, name))
					{
						if (wanted != null && metadata.GetString(resource.Name) is var other && wanted(other))
						{
							if (!resource.Implementation.IsNil)
								throw Invalid(source, $"links its '{other}' resource to another file or assembly instead of embedding it");
							if (!extracted.TryAdd(other, Slice(bytes, headers, cor.ResourcesDirectory, resource.Offset, source, limit, other)))
								throw Invalid(source, $"has more than one '{other}' resource");
						}
						continue;
					}

					if (match != null)
						throw Invalid(source, $"has more than one '{name}' resource");

					match = resource;
				}

				if (match is not { } found)
					return null;

				// A linked resource names another file or assembly; following it would read outside this snapshot.
				if (!found.Implementation.IsNil)
					throw Invalid(source, $"links its '{name}' resource to another file or assembly instead of embedding it");

				var payload = Slice(bytes, headers, cor.ResourcesDirectory, found.Offset, source, limit, name);
				(gapOffset, gapLength) = ResourceData(headers, cor.ResourcesDirectory);
				return payload;
			}
			catch (BadImageFormatException e)
			{
				throw new InvalidDataException($"Compiled artifact '{source}' is not a valid managed assembly: {e.Message}", e);
			}
		}

		/// <summary>
		/// A manifest resource's offset is relative to the CLR resources directory, and its data is a four-byte
		/// little-endian length followed by that many bytes, all inside the directory.
		/// </summary>
		private static byte[] Slice(byte[] bytes, PEHeaders headers, DirectoryEntry directory, long offset, string source, int limit, string name)
		{
			var rva = directory.RelativeVirtualAddress;
			var size = directory.Size;

			if (rva <= 0 || size <= 0)
				throw Invalid(source, $"has a '{name}' resource but no CLR resources directory");

			var index = headers.GetContainingSectionIndex(rva);

			if (index < 0)
				throw Invalid(source, "has a CLR resources directory outside every section");

			var section = headers.SectionHeaders[index];
			long relative = (long)rva - (uint)section.VirtualAddress;
			// Only the part of a section that is both mapped and present in the file holds resource data.
			long backed = section.VirtualSize == 0 ? (uint)section.SizeOfRawData : Math.Min((uint)section.VirtualSize, (uint)section.SizeOfRawData);

			if (relative < 0 || relative + size > backed)
				throw Invalid(source, $"has a CLR resources directory extending beyond the file data of section '{section.Name}'");

			if (offset < 0 || offset > size - 4L)
				throw Invalid(source, $"has a '{name}' resource offset {offset} outside the {size}-byte CLR resources directory");

			var start = checked((uint)section.PointerToRawData + relative + offset);
			var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(checked((int)start), 4));

			if (length > size - 4L - offset)
				throw Invalid(source, $"has a '{name}' resource of {length} bytes extending beyond the CLR resources directory");

			if (length > limit)
				throw Invalid(source, $"has a '{name}' resource of {length} bytes, more than the {limit}-byte limit");

			return bytes.AsSpan(checked((int)(start + 4)), (int)length).ToArray();
		}

		// Where the data of the CLR resources directory is in the file. Slice has checked that it is inside its section.
		private static (int Offset, int Length) ResourceData(PEHeaders headers, DirectoryEntry directory)
		{
			var section = headers.SectionHeaders[headers.GetContainingSectionIndex(directory.RelativeVirtualAddress)];
			return (checked((int)((uint)section.PointerToRawData + directory.RelativeVirtualAddress - (uint)section.VirtualAddress)), directory.Size);
		}

		private static InvalidDataException TooLarge(string source, int limit) =>
			new($"Compiled artifact '{source}' is larger than the {limit}-byte limit.");

		private static InvalidDataException Invalid(string source, string problem) =>
			new($"Compiled artifact '{source}' {problem}.");
	}
}
