using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Keysharp.Internals.Scripting
{
	/// <summary>The compiled-unit resource of one artifact snapshot.</summary>
	internal sealed record CompiledArtifactPayload(byte[] Payload, IReadOnlyDictionary<string, byte[]> Resources)
	{
		internal CompiledUnit Unit { get; init; }
	}

	/// <summary>
	/// Reads the <see cref="CompiledUnitFormat.ResourceName"/> resource of a compiled artifact from its PE and
	/// metadata tables alone, so a candidate can be inspected without loading it or running any of its code.
	/// The payload is returned undecoded.
	/// </summary>
	internal static class CompiledArtifactReader
	{
		/// <summary>
		/// Returns the payload and requested resources, or null for a managed assembly without the payload.
		/// A malformed assembly or invalid matching resource is an <see cref="InvalidDataException"/>.
		/// </summary>
		internal static CompiledArtifactPayload Read(byte[] bytes, string source, Func<string, bool> resources = null)
		{
			ArgumentNullException.ThrowIfNull(bytes);
			var extracted = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			var payload = ExtractPayload(bytes, source, resources, extracted, out var offset, out var length);
			if (payload == null) return null;
			var image = new byte[bytes.Length - length];
			bytes.AsSpan(0, offset).CopyTo(image);
			bytes.AsSpan(offset + length).CopyTo(image.AsSpan(offset));
			return new CompiledArtifactPayload(payload, extracted)
			{
				Unit = new CompiledUnit { CodeImage = image, GapOffset = offset, GapLength = length },
			};
		}

		private static byte[] ExtractPayload(byte[] bytes, string source, Func<string, bool> wanted, Dictionary<string, byte[]> extracted, out int offset, out int length)
		{
			const string name = CompiledUnitFormat.ResourceName;
			(offset, length) = (0, 0);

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

				foreach (var handle in metadata.ManifestResources)
				{
					var resource = metadata.GetManifestResource(handle);
					var isProgram = metadata.StringComparer.Equals(resource.Name, name);
					if (!isProgram && wanted == null) continue;
					var resourceName = isProgram ? name : metadata.GetString(resource.Name);
					if (!isProgram && !wanted(resourceName)) continue;
					// Following a linked resource would read outside this snapshot.
					if (!resource.Implementation.IsNil)
						throw Invalid(source, $"links its '{resourceName}' resource to another file or assembly instead of embedding it");
					if (!extracted.TryAdd(resourceName, Slice(bytes, headers, cor.ResourcesDirectory, resource.Offset, source, resourceName)))
						throw Invalid(source, $"has more than one '{resourceName}' resource");
				}
				if (!extracted.Remove(name, out var payload)) return null;
				var resourceSection = headers.SectionHeaders[headers.GetContainingSectionIndex(cor.ResourcesDirectory.RelativeVirtualAddress)];
				offset = checked((int)((uint)resourceSection.PointerToRawData + cor.ResourcesDirectory.RelativeVirtualAddress - (uint)resourceSection.VirtualAddress));
				length = cor.ResourcesDirectory.Size;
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
		private static byte[] Slice(byte[] bytes, PEHeaders headers, DirectoryEntry directory, long offset, string source, string name)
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

			return bytes.AsSpan(checked((int)(start + 4)), (int)length).ToArray();
		}

		private static InvalidDataException Invalid(string source, string problem) =>
			new($"Compiled artifact '{source}' {problem}.");
	}
}
