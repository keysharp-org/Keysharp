using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Keysharp.Components.Scripting;

namespace Keysharp.Compilation;

/// <summary>A canonical image and the exact images selected by its ordered local dependency slots.</summary>
internal sealed record UnitReferenceImage(byte[] Image, IReadOnlyList<UnitReferenceImage> Dependencies);

/// <summary>Compiler-only views of canonical unit images in the consumer's dependency-slot vocabulary.</summary>
internal static partial class UnitReferenceView
{
	internal static Version CanonicalVersion => CompiledUnitIdentity.CanonicalVersion;

	internal static Version SlotVersion(int slot) => CompiledUnitIdentity.SlotVersion(slot);

	internal static PortableExecutableReference Create(byte[] canonical, int selfSlot,
		IReadOnlyDictionary<int, int> dependencySlots, string alias,
		UnitReferenceImage context = null, IReadOnlyList<MetadataReference> externalReferences = null)
		=> MetadataReference.CreateFromImage(ImmutableArray.Create(Image(canonical, selfSlot, dependencySlots, context, externalReferences)),
			MetadataReferenceProperties.Assembly.WithAliases([alias]));

	internal static byte[] Image(byte[] canonical, int selfSlot, IReadOnlyDictionary<int, int> dependencySlots,
		UnitReferenceImage context = null, IReadOnlyList<MetadataReference> externalReferences = null)
	{
		if (context != null && !ReferenceEquals(context.Image, canonical))
			throw new InvalidDataException("The reference context does not describe the canonical input image.");
		using var pe = new PEReader(new MemoryStream(canonical, writable: false));
		var reader = pe.GetMetadataReader();
		var definition = reader.GetAssemblyDefinition();
		if (definition.Version != CanonicalVersion)
			throw new InvalidDataException("A unit reference does not have the canonical definition version.");
		var versions = new Dictionary<(string Name, Version Version), Version>
		{
			[(reader.GetString(definition.Name), CanonicalVersion)] = SlotVersion(selfSlot)
		};
		var rows = new Dictionary<(TableIndex Table, int Row), Version>
		{
			{ (TableIndex.Assembly, 1), SlotVersion(selfSlot) }
		};
		foreach (var handle in reader.AssemblyReferences)
		{
			var reference = reader.GetAssemblyReference(handle);
			var name = reader.GetString(reference.Name);
			if (!CompiledUnitIdentity.IsUnitName(name)
				&& !CompiledUnitIdentity.HasUnitKey(reader.GetBlobBytes(reference.PublicKeyOrToken)))
				continue;
			if (!CompiledUnitIdentity.TryGetSlotVersion(reference.Version, out var local) || !dependencySlots.TryGetValue(local, out var consumer))
				throw new InvalidDataException($"The reference view has no binding for dependency slot {local}.");
			var version = SlotVersion(consumer);
			versions.Add((name, reference.Version), version);
			rows.Add((TableIndex.AssemblyRef, MetadataTokens.GetRowNumber(handle)), version);
		}

		using var enums = new EnumCatalog(context ?? new(canonical, []), externalReferences);
		var blobs = new Dictionary<(TableIndex Table, int Row), byte[]>();
		var scanner = new AttributeScanner(reader, canonical,
			pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.Blob),
			DefinitionIdentity(reader), versions, enums.Resolve);
		foreach (var handle in reader.CustomAttributes)
		{
			var changes = scanner.Scan(handle);
			if (changes.Count != 0)
				blobs.Add((TableIndex.CustomAttribute, MetadataTokens.GetRowNumber(handle)),
					Replace(reader.GetBlobBytes(reader.GetCustomAttribute(handle).Value), changes));
		}

		// FieldMarshal rows are consumed through their Field/Param owners, so visit their coded parent index directly.
		var marshalOffset = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.FieldMarshal);
		var marshalRow = reader.GetTableRowSize(TableIndex.FieldMarshal);
		var parentWidth = Math.Max(reader.GetTableRowCount(TableIndex.Field), reader.GetTableRowCount(TableIndex.Param)) < 32768
			? 2 : 4;
		var blobWidth = marshalRow - parentWidth;
		for (var row = 1; row <= reader.GetTableRowCount(TableIndex.FieldMarshal); row++)
		{
			var indexOffset = marshalOffset + (row - 1) * marshalRow + marshalRow - blobWidth;
			var index = blobWidth == 2
				? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(canonical.AsSpan(indexOffset, 2))
				: System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(canonical.AsSpan(indexOffset, 4));
			var handle = MetadataTokens.BlobHandle(index);
			var value = reader.GetBlobBytes(handle);
			if (NativeMarshallingTypeName.Read(reader.GetBlobReader(handle)) is not { } type)
				continue;
			var remapped = RemapTypeName(value.AsSpan(type.Start, type.Length), versions);
			if (remapped == null)
				continue;
			// The native descriptor's string prefix has one, two or four bytes according to the decoded byte length.
			var width = type.Length < 0x80 ? 1 : type.Length < 0x4000 ? 2 : 4;
			var replacement = new BlobBuilder();
			replacement.WriteSerializedString(remapped);
			blobs.Add((TableIndex.FieldMarshal, row), Replace(value, [(type.Start - width, type.Length + width, replacement.ToArray())]));
		}

		return UnitMetadataView.Rebuild(canonical, blobs, rows);
	}

	private static byte[] Replace(byte[] original, IReadOnlyList<(int Offset, int Length, byte[] Replacement)> changes)
	{
		using var result = new MemoryStream();
		var start = 0;
		foreach (var change in changes.OrderBy(change => change.Offset))
		{
			if (change.Offset < start)
				throw new InvalidDataException("Overlapping serialized type names.");
			result.Write(original.AsSpan(start, change.Offset - start));
			result.Write(change.Replacement);
			start = change.Offset + change.Length;
		}

		result.Write(original.AsSpan(start));
		return result.ToArray();
	}

	private static AssemblyName DefinitionIdentity(MetadataReader reader)
	{
		var definition = reader.GetAssemblyDefinition();
		var identity = new AssemblyName
		{
			Name = reader.GetString(definition.Name), Version = definition.Version,
			CultureName = reader.GetString(definition.Culture)
		};
		identity.SetPublicKey(reader.GetBlobBytes(definition.PublicKey));
		return identity;
	}

	private static AssemblyName ReferenceIdentity(MetadataReader reader, AssemblyReferenceHandle handle)
	{
		var reference = reader.GetAssemblyReference(handle);
		var identity = new AssemblyName
		{
			Name = reader.GetString(reference.Name), Version = reference.Version,
			CultureName = reader.GetString(reference.Culture)
		};
		if ((reference.Flags & AssemblyFlags.PublicKey) != 0)
			identity.SetPublicKey(reader.GetBlobBytes(reference.PublicKeyOrToken));
		else
			identity.SetPublicKeyToken(reader.GetBlobBytes(reference.PublicKeyOrToken));
		return identity;
	}

	private static bool IdentityMatches(AssemblyName requested, AssemblyName actual, bool version = true)
		=> string.Equals(requested.Name, actual.Name, StringComparison.OrdinalIgnoreCase)
			&& (!version || requested.Version == null || requested.Version == actual.Version)
			&& (requested.CultureName == null || string.Equals(requested.CultureName, actual.CultureName, StringComparison.OrdinalIgnoreCase))
			&& (requested.GetPublicKeyToken() is not { } token || token.AsSpan().SequenceEqual(actual.GetPublicKeyToken()));

	private sealed class EnumCatalog(UnitReferenceImage root, IReadOnlyList<MetadataReference> references) : IDisposable
	{
		private readonly record struct Scope(MetadataReader Reader, UnitReferenceImage Context);
		private readonly Dictionary<UnitReferenceImage, Scope> units = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<string, Scope> external = new(StringComparer.OrdinalIgnoreCase);
		private readonly List<PEReader> owned = [];
		private readonly HashSet<(MetadataReader, string)> resolving = [];
		internal PrimitiveTypeCode? Resolve(AssemblyName assembly, string name)
			=> Resolve(Select(root, assembly ?? new AssemblyName("System.Private.CoreLib")), name);

		private PrimitiveTypeCode? Resolve(Scope? selected, string name)
		{
			if (selected is not { } scope || !resolving.Add((scope.Reader, name)))
				return null;
			try
			{
				var reader = scope.Reader;
				foreach (var handle in reader.TypeDefinitions)
				{
					if (FullName(reader, handle) != name)
						continue;
					foreach (var field in reader.GetTypeDefinition(handle).GetFields())
					{
						var value = reader.GetFieldDefinition(field);
						if (!reader.StringComparer.Equals(value.Name, "value__"))
							continue;
						var signature = reader.GetBlobReader(value.Signature);
						if (signature.ReadSignatureHeader().Kind != SignatureKind.Field)
							return null;
						return (PrimitiveTypeCode)signature.ReadByte();
					}
				}

				foreach (var handle in reader.ExportedTypes)
				{
					var forwarded = Forwarded(reader, handle);
					if (forwarded.Name != name || forwarded.Assembly.IsNil)
						continue;
					return Resolve(Select(scope.Context, ReferenceIdentity(reader, forwarded.Assembly)), name);
				}

				return null;
			}
			finally
			{
				resolving.Remove((scope.Reader, name));
			}
		}

		private Scope? Select(UnitReferenceImage context, AssemblyName identity)
		{
			if (CompiledUnitIdentity.IsUnitName(identity.Name) || CompiledUnitIdentity.HasUnitKey(identity))
			{
				if (context == null)
					throw new InvalidDataException($"The enum identity '{identity}' has no unit reference context.");
				var own = Unit(context);
				if (identity.Version == CanonicalVersion && IdentityMatches(identity, DefinitionIdentity(own.Reader)))
					return own;
				if (!CompiledUnitIdentity.TryGetSlotVersion(identity.Version, out var slot)
					|| (uint)slot >= (uint)context.Dependencies.Count)
					throw new InvalidDataException($"The enum identity '{identity}' has no local dependency slot.");
				var selected = Unit(context.Dependencies[slot]);
				if (!IdentityMatches(identity, DefinitionIdentity(selected.Reader), version: false))
					throw new InvalidDataException($"The enum identity '{identity}' does not match its selected dependency.");
				return selected;
			}

			var key = identity.FullName;
			if (external.TryGetValue(key, out var cached))
				return cached;
			var candidates = new Dictionary<string, Scope>(StringComparer.OrdinalIgnoreCase);
			foreach (var reference in references?.OfType<PortableExecutableReference>() ?? [])
				if (reference.GetMetadata() is AssemblyMetadata metadata)
					foreach (var module in metadata.GetModules())
					{
						var candidate = module.GetMetadataReader();
						if (!candidate.IsAssembly)
							continue;
						var actual = DefinitionIdentity(candidate);
						if (!string.Equals(actual.Name, identity.Name, StringComparison.OrdinalIgnoreCase))
							continue;
						var scope = new Scope(candidate, null);
						if (IdentityMatches(identity, actual))
							return external[key] = scope;
						candidates.TryAdd(actual.FullName, scope);
					}

			foreach (var file in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator))
				if (string.Equals(Path.GetFileNameWithoutExtension(file), identity.Name, StringComparison.OrdinalIgnoreCase))
				{
					var scope = Open(File.OpenRead(file), null);
					var actual = DefinitionIdentity(scope.Reader);
					if (IdentityMatches(identity, actual))
						return external[key] = scope;
					candidates.TryAdd(actual.FullName, scope);
				}
			if (candidates.Count == 1)
				return external[key] = candidates.Values.Single();
			return null;
		}

		private Scope Unit(UnitReferenceImage context)
		{
			if (units.TryGetValue(context, out var cached))
				return cached;
			var scope = Open(new MemoryStream(context.Image, writable: false), context);
			if (scope.Reader.GetAssemblyDefinition().Version != CanonicalVersion)
				throw new InvalidDataException("An enum reference context does not contain a canonical unit image.");
			return units[context] = scope;
		}

		private Scope Open(Stream stream, UnitReferenceImage context)
		{
			var pe = new PEReader(stream);
			owned.Add(pe);
			return new(pe.GetMetadataReader(), context);
		}

		private static (string Name, AssemblyReferenceHandle Assembly) Forwarded(MetadataReader reader, ExportedTypeHandle handle)
		{
			var name = "";
			for (var remaining = reader.ExportedTypes.Count; remaining > 0; remaining--)
			{
				var type = reader.GetExportedType(handle);
				name = reader.GetString(type.Name) + (name.Length == 0 ? "" : "+" + name);
				if (type.Implementation.Kind == HandleKind.ExportedType)
				{
					handle = (ExportedTypeHandle)type.Implementation;
					continue;
				}
				var ns = reader.GetString(type.Namespace);
				return (ns.Length == 0 ? name : ns + "." + name,
					type.Implementation.Kind == HandleKind.AssemblyReference ? (AssemblyReferenceHandle)type.Implementation : default);
			}
			throw new BadImageFormatException("A forwarded type has cyclic declaring types.");
		}

		private static string FullName(MetadataReader reader, TypeDefinitionHandle handle)
		{
			var type = reader.GetTypeDefinition(handle);
			var name = reader.GetString(type.Name);
			var declaring = type.GetDeclaringType();
			if (!declaring.IsNil)
				return FullName(reader, declaring) + "+" + name;
			var ns = reader.GetString(type.Namespace);
			return ns.Length == 0 ? name : ns + "." + name;
		}

		public void Dispose()
		{
			foreach (var reader in owned)
				reader.Dispose();
		}
	}
}
