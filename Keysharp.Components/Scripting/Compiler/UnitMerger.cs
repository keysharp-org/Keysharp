using System.Buffers.Binary;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Keysharp.Compilation;

/// <summary>A unit or its bindings cannot be merged.</summary>
internal class UnitMergeException(string message) : Exception(message);

/// <summary>The original units can be loaded separately, preserving metadata a merged image cannot represent.</summary>
internal sealed class UnsupportedUnitMergeException(string message) : UnitMergeException(message);

/// <summary>
/// Merges canonical unit images into one canonical image, which loads as one assembly. Nothing is lowered or
/// emitted: tables are concatenated, references are mapped, and IL is copied with only its tokens patched. The merged
/// image is a unit of its own vocabulary, which <see cref="UnitLinker"/> links as it links any unit: slot 0 is the image,
/// and each other slot is an instance outside it or one of the parts, whose types keep a namespace of their own. Every
/// table, token, signature and attribute form it does not handle is refused, as are parts whose assembly or module
/// attributes differ.
/// </summary>
internal sealed class UnitMerger
{
	/// <summary>A part: a canonical unit image of <paramref name="Vocabulary"/>. <paramref name="Self"/> is the merged slot its
	/// types' namespace takes, and <paramref name="Slots"/> gives the merged slot of each of its dependency slots, which is
	/// another part's <paramref name="Self"/> where the dependency is merged with it.</summary>
	internal readonly record struct Part(byte[] Image, ulong Vocabulary, int Self, int[] Slots);

	private const int MaximumSlot = 99_999;
	private const int MaximumNestingDepth = 256;
	// Roslyn writes a version resource into every library it emits; a merged image is loaded from memory, where none is read.
	private const int VersionResourceType = 16;

	private static readonly TableIndex[] handledTables =
	[
		TableIndex.Module, TableIndex.TypeRef, TableIndex.TypeDef, TableIndex.Field, TableIndex.MethodDef, TableIndex.Param,
		TableIndex.InterfaceImpl, TableIndex.MemberRef, TableIndex.Constant, TableIndex.CustomAttribute, TableIndex.StandAloneSig,
		TableIndex.EventMap, TableIndex.Event, TableIndex.PropertyMap, TableIndex.Property, TableIndex.MethodSemantics,
		TableIndex.MethodImpl, TableIndex.TypeSpec, TableIndex.Assembly, TableIndex.AssemblyRef, TableIndex.NestedClass,
		TableIndex.GenericParam, TableIndex.MethodSpec, TableIndex.GenericParamConstraint, TableIndex.ClassLayout,
		TableIndex.FieldLayout, TableIndex.FieldRva,
	];

	// Standard CLI tables whose original image must be kept. EnC and portable-PDB tables are not standalone units.
	private static readonly TableIndex[] unmergedTables =
	[
		TableIndex.FieldPtr, TableIndex.MethodPtr, TableIndex.ParamPtr, TableIndex.FieldMarshal, TableIndex.DeclSecurity,
		TableIndex.EventPtr, TableIndex.PropertyPtr, TableIndex.ModuleRef, TableIndex.ImplMap, TableIndex.AssemblyProcessor,
		TableIndex.AssemblyOS, TableIndex.AssemblyRefProcessor, TableIndex.AssemblyRefOS, TableIndex.File,
		TableIndex.ExportedType, TableIndex.ManifestResource,
	];

	private sealed class Unit
	{
		internal int Index;
		internal byte[] Image;
		internal PEReader Pe;
		internal MetadataReader Md;
		internal ulong Vocabulary;
		internal int Self;
		internal int[] Slots;
		// Row offsets: the merged row of a definition is its own row plus the offset.
		internal int Type, Field, Method, Param, Property, Event, Interface;
		internal int[] AssemblyRefParts;
		internal AssemblyReferenceHandle[] AssemblyRefs;
		internal EntityHandle[] TypeRefs;
		internal bool[] TypeRefsVisiting;
		internal TypeSpecificationHandle[] TypeSpecs;
		internal MemberReferenceHandle[] MemberRefs;
		internal MethodSpecificationHandle[] MethodSpecs;
		internal StandaloneSignatureHandle[] StandAloneSigs;
		internal GenericParameterHandle[] GenericParams;
		internal GenericParameterConstraintHandle[] Constraints;
		internal StringHandle[] Strings;
		internal BlobHandle[] Signatures;
		internal UserStringHandle[] UserStrings;
		internal Dictionary<int, int> Bodies = [];
		internal Dictionary<(int Enclosing, string Namespace, string Name), int> ByName;
		internal bool[] Moved;
		// The UTF-8 full names the moved types had.
		internal List<byte[]> MovedNames;
	}

	private readonly MetadataBuilder builder = new();
	private readonly Unit[] units;
	private readonly ulong vocabulary;
	private readonly Dictionary<int, Unit> parts = [];
	private readonly BlobBuilder scratch = new(256);
	private readonly BlobBuilder il = new(4096);
	private readonly MethodBodyStreamEncoder methodBodies;
	private readonly BlobBuilder mapped = new();

	private UnitMerger(int count, ulong vocabulary)
	{
		methodBodies = new(il);
		this.vocabulary = vocabulary;
		units = new Unit[count];
	}

	private void ReadParts(IReadOnlyList<Part> inputs)
	{
		for (var index = 0; index < inputs.Count; index++)
		{
			var input = inputs[index];
			var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(input.Image));
			var unit = units[index] = new Unit
			{
				Index = index, Image = input.Image, Pe = pe, Vocabulary = input.Vocabulary,
				Self = input.Self, Slots = input.Slots,
			};
			unit.Md = pe.GetMetadataReader();
			if (input.Self is <= 0 or > MaximumSlot || !parts.TryAdd(input.Self, units[index]))
				throw new UnitMergeException($"Part {index} has an invalid or repeated slot {input.Self}.");
			foreach (var slot in input.Slots)
				if (slot is <= 0 or > MaximumSlot)
					throw new UnitMergeException($"Part {index} binds invalid slot {slot}.");
		}
	}

	/// <summary>Merges <paramref name="inputs"/> into one canonical image of <paramref name="vocabulary"/>.</summary>
	internal static byte[] Merge(IReadOnlyList<Part> inputs, ulong vocabulary)
	{
		if (inputs.Count == 0) throw new UnitMergeException("Nothing to merge.");
		UnitMerger merger = null;
		try
		{
			merger = new UnitMerger(inputs.Count, vocabulary);
			merger.ReadParts(inputs);
			return merger.Run();
		}
		// The readers and the merger's lookups by row, offset and operand report a malformed image in these forms.
		catch (Exception e) when (e is BadImageFormatException or ArgumentException or IndexOutOfRangeException or InvalidOperationException)
		{
			throw new UnitMergeException("A unit's image is malformed: " + e.Message);
		}
		// The parts fit the format apart, so they still load separately.
		catch (ImageFormatLimitationException e)
		{
			throw new UnsupportedUnitMergeException("The merged image would exceed a metadata limit: " + e.Message);
		}
		finally
		{
			foreach (var unit in merger?.units ?? [])
				unit?.Pe.Dispose();
		}
	}

	private byte[] Run()
	{
		foreach (var unit in units) CheckCanonical(unit);
		string unsupported = null;
		foreach (var unit in units)
		{
			var reason = Check(unit);
			unsupported ??= reason;
		}
		if (unsupported != null) throw new UnsupportedUnitMergeException(unsupported);
		Number();
		var mvid = builder.ReserveGuid();
		var self = UnitNames.AssemblyPlaceholder(vocabulary, 0);
		var first = units[0].Md;
		builder.AddModule(0, builder.GetOrAddString(self + ".dll"), mvid.Handle, default, default);
		var assembly = first.GetAssemblyDefinition();
		builder.AddAssembly(builder.GetOrAddString(self), assembly.Version, default, default, assembly.Flags, assembly.HashAlgorithm);
		builder.AddTypeDefinition(default, default, builder.GetOrAddString("<Module>"), default,
			MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

		foreach (var unit in units) MapAssemblyReferences(unit);
		foreach (var unit in units)
		{
			unit.TypeRefs = new EntityHandle[unit.Md.GetTableRowCount(TableIndex.TypeRef) + 1];
			unit.TypeRefsVisiting = new bool[unit.TypeRefs.Length];
			for (var row = 1; row < unit.TypeRefs.Length; row++) MapTypeReference(unit, row);
		}
		foreach (var unit in units) TypeSpecifications(unit);
		foreach (var unit in units) MemberReferences(unit);
		foreach (var unit in units) MethodSpecifications(unit);
		foreach (var unit in units) StandAloneSignatures(unit);
		CheckSharedAttributes();
		foreach (var unit in units) Types(unit);
		foreach (var unit in units) Fields(unit);
		foreach (var unit in units) Methods(unit);
		foreach (var unit in units) PropertiesAndEvents(unit);
		GenericParameters();
		foreach (var unit in units) Attributes(unit);

		var debug = new DebugDirectoryBuilder();
		debug.AddReproducibleEntry();
		var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(builder), il,
			mappedFieldData: mapped.Count == 0 ? null : mapped, strongNameSignatureSize: 0, debugDirectoryBuilder: debug, flags: CorFlags.ILOnly,
			deterministicIdProvider: Identify);
		var output = new BlobBuilder();
		var id = pe.Serialize(output);
		new BlobWriter(mvid.Content).WriteGuid(id.Guid);
		return output.ToArray();
	}

	private static BlobContentId Identify(IEnumerable<Blob> content)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		foreach (var blob in content) hash.AppendData(blob.GetBytes().AsSpan());
		return BlobContentId.FromHash(hash.GetHashAndReset());
	}

	// Check every part's identity before considering a fallback for the group.
	private void CheckCanonical(Unit unit)
	{
		var where = $"part {unit.Index}";
		var cor = unit.Pe.PEHeaders.CorHeader ?? throw new UnitMergeException($"{where} has no CLI header.");
		if (cor.Flags != CorFlags.ILOnly || cor.EntryPointTokenOrRelativeVirtualAddress != 0
			|| cor.StrongNameSignatureDirectory.Size != 0 || cor.CodeManagerTableDirectory.Size != 0 || cor.VtableFixupsDirectory.Size != 0
			|| cor.ExportAddressTableJumpsDirectory.Size != 0 || cor.ManagedNativeHeaderDirectory.Size != 0)
			throw new UnitMergeException($"{where} is not a library of IL only, without an entry point or a signature.");
		var pe = unit.Pe.PEHeaders.PEHeader;
		if (pe.ExportTableDirectory.Size != 0 || pe.ThreadLocalStorageTableDirectory.Size != 0 || pe.DelayImportTableDirectory.Size != 0
			|| pe.CertificateTableDirectory.Size != 0)
			throw new UnitMergeException($"{where} has a PE directory the merger does not handle.");
		var md = unit.Md;
		var module = md.GetModuleDefinition();
		if (module.Generation != 0 || !module.GenerationId.IsNil || !module.BaseGenerationId.IsNil)
			throw new UnitMergeException($"{where} is an edit-and-continue generation.");
		if (!md.IsAssembly) throw new UnitMergeException($"{where} is not an assembly.");
		var assembly = md.GetAssemblyDefinition();
		var reference = units[0].Md.GetAssemblyDefinition();
		if (!assembly.Culture.IsNil || !assembly.PublicKey.IsNil || assembly.Flags != reference.Flags || assembly.HashAlgorithm != reference.HashAlgorithm
			|| assembly.Version != reference.Version)
			throw new UnitMergeException($"{where} differs from the first part in its assembly's version, culture, key or flags.");
		if (UnitNames.SlotOf(Utf8(md, assembly.Name), UnitNames.AssemblyKind, unit.Vocabulary) != 0 || md.GetString(assembly.Name).Length != UnitNames.Width)
			throw new UnitMergeException($"{where} is not named by its vocabulary.");
	}

	private static string Check(Unit unit)
	{
		var where = $"part {unit.Index}";
		var md = unit.Md;
		string unsupported = null;
		foreach (var table in Enum.GetValues<TableIndex>())
			if (md.GetTableRowCount(table) != 0 && Array.IndexOf(handledTables, table) < 0)
			{
				var message = $"{where} has a {table} table, which the merger does not handle.";
				if (Array.IndexOf(unmergedTables, table) >= 0)
					unsupported ??= message;
				else
					throw new UnitMergeException(message);
			}
		if (unit.Pe.PEHeaders.CorHeader.ResourcesDirectory.Size != 0)
			unsupported ??= $"{where} has managed resources.";
		if (unit.Pe.PEHeaders.PEHeader.ResourceTableDirectory.Size != 0 && !IsVersionResourceOnly(unit))
			unsupported ??= $"{where} has Win32 resources other than its version.";
		foreach (var entry in unit.Pe.ReadDebugDirectory())
			if (entry.Type != DebugDirectoryEntryType.Reproducible)
				unsupported ??= $"{where} has a debug directory entry of type {entry.Type}.";
		var globals = md.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1));
		if (globals.GetFields().Count != 0 || globals.GetMethods().Count != 0)
			unsupported ??= $"{where} has global fields or methods.";
		var typeReason = CheckTypes(unit);
		return unsupported ?? typeReason;
	}

	// Top-level compiler types outside the unit's namespace take its namespace in the merged image.
	private static string CheckTypes(Unit unit)
	{
		var md = unit.Md;
		unit.Moved = new bool[md.TypeDefinitions.Count + 1];
		var own = UnitNames.NamespacePlaceholder(unit.Vocabulary, 0);
		var topNames = new HashSet<string>(StringComparer.Ordinal);
		var fullNames = new HashSet<(string Namespace, string Name)>();
		string unsupported = null;
		foreach (var handle in md.TypeDefinitions)
		{
			var row = MetadataTokens.GetRowNumber(handle);
			if (row == 1) continue;
			var definition = md.GetTypeDefinition(handle);
			var ns = md.GetString(definition.Namespace);
			var name = md.GetString(definition.Name);
			if (!definition.GetDeclaringType().IsNil)
			{
				if (ns.Length != 0) throw new UnitMergeException($"Nested type {name} of part {unit.Index} has a namespace.");
				continue;
			}
			if (ns != own)
			{
				if ((definition.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.NotPublic)
					throw new UnitMergeException($"Public type {ns}.{name} of part {unit.Index} is outside its unit's namespace.");
				unit.Moved[row] = true;
				(unit.MovedNames ??= []).Add(Encoding.UTF8.GetBytes(ns.Length == 0 ? name : ns + "." + name));
			}
			if (!fullNames.Add((ns, name))) throw new UnitMergeException($"Part {unit.Index} has duplicate type {ns}.{name}.");
			if (!topNames.Add(name)) unsupported ??= $"Part {unit.Index} has two top-level types named {name}.";
		}
		return unsupported;
	}

	private static bool IsVersionResourceOnly(Unit unit)
	{
		var directory = unit.Pe.PEHeaders.PEHeader.ResourceTableDirectory;
		if (!unit.Pe.PEHeaders.TryGetDirectoryOffset(directory, out var offset)
			|| directory.Size < 24 || offset < 0 || offset > unit.Image.Length - directory.Size)
			throw new UnitMergeException($"Part {unit.Index} has a resource directory outside its image.");
		var root = unit.Image.AsSpan(offset, directory.Size);
		var named = BinaryPrimitives.ReadUInt16LittleEndian(root[12..]);
		var numbered = BinaryPrimitives.ReadUInt16LittleEndian(root[14..]);
		return named == 0 && numbered == 1 && BinaryPrimitives.ReadUInt32LittleEndian(root[16..]) == VersionResourceType;
	}

	// Definitions are concatenated part by part, so their rows are offsets.
	private void Number()
	{
		int type = 1, field = 0, method = 0, param = 0, property = 0, ev = 0, iface = 0;
		foreach (var unit in units)
		{
			var md = unit.Md;
			unit.Type = type - 1; unit.Field = field; unit.Method = method; unit.Param = param;
			unit.Property = property; unit.Event = ev; unit.Interface = iface;
			type += md.TypeDefinitions.Count - 1;
			field += md.FieldDefinitions.Count;
			method += md.MethodDefinitions.Count;
			param += md.GetTableRowCount(TableIndex.Param);
			property += md.GetTableRowCount(TableIndex.Property);
			ev += md.GetTableRowCount(TableIndex.Event);
			iface += md.GetTableRowCount(TableIndex.InterfaceImpl);
			unit.Strings = new StringHandle[md.GetHeapSize(HeapIndex.String) + 1];
			unit.Signatures = new BlobHandle[md.GetHeapSize(HeapIndex.Blob) + 1];
			unit.UserStrings = new UserStringHandle[md.GetHeapSize(HeapIndex.UserString) + 1];
		}
		if (type > 0xFFFFFF || field > 0xFFFFFF || method > 0xFFFFFF || param > 0xFFFFFF)
			throw new UnsupportedUnitMergeException("The parts hold more rows than one assembly can.");
	}

	// The slot a placeholder of the part's vocabulary names, 0 being the part itself, or -1 for any other name.
	private static int SlotOf(Unit unit, StringHandle name, char kind) => name.IsNil ? -1 : UnitNames.SlotOf(Utf8(unit.Md, name), kind, unit.Vocabulary);

	private static unsafe ReadOnlySpan<byte> Utf8(MetadataReader md, StringHandle handle)
	{
		var reader = md.GetBlobReader(handle);
		return new ReadOnlySpan<byte>(reader.StartPointer, reader.Length);
	}

	// The merged slot of a part's slot: its own namespace or a dependency's.
	private int MergedSlot(Unit unit, int slot) => slot == 0 ? unit.Self
		: slot - 1 < unit.Slots.Length ? unit.Slots[slot - 1]
		: throw new UnitMergeException($"Part {unit.Index} names dependency slot {slot - 1}, which nothing binds.");

	// A placeholder of the part's vocabulary written as one of the merged vocabulary, at the same width.
	private string Rewrite(Unit unit, string name, char kind, int slot)
	{
		var target = kind == UnitNames.AssemblyKind && parts.ContainsKey(MergedSlot(unit, slot)) ? 0 : MergedSlot(unit, slot);
		var head = kind == UnitNames.AssemblyKind ? UnitNames.AssemblyPlaceholder(vocabulary, target) : UnitNames.NamespacePlaceholder(vocabulary, target);
		return head + name[UnitNames.Width..];
	}

	private void MapAssemblyReferences(Unit unit)
	{
		var md = unit.Md;
		unit.AssemblyRefs = new AssemblyReferenceHandle[md.AssemblyReferences.Count + 1];
		unit.AssemblyRefParts = new int[unit.AssemblyRefs.Length];
		foreach (var handle in md.AssemblyReferences)
		{
			var row = MetadataTokens.GetRowNumber(handle);
			var reference = md.GetAssemblyReference(handle);
			unit.AssemblyRefParts[row] = -1;
			var slot = SlotOf(unit, reference.Name, UnitNames.AssemblyKind);
			if (slot == 0) throw new UnitMergeException($"Part {unit.Index} references itself.");
			if (slot > 0 && parts.TryGetValue(MergedSlot(unit, slot), out var part))
			{
				unit.AssemblyRefParts[row] = part.Index;
				continue;
			}
			var name = md.GetString(reference.Name);
			var key = (slot > 0 ? Rewrite(unit, name, UnitNames.AssemblyKind, slot) : name, reference.Version, md.GetString(reference.Culture),
				Convert.ToHexString(md.GetBlobBytes(reference.PublicKeyOrToken)), reference.Flags, Convert.ToHexString(md.GetBlobBytes(reference.HashValue)));
			if (!assemblyReferences.TryGetValue(key, out var added))
				assemblyReferences[key] = added = builder.AddAssemblyReference(builder.GetOrAddString(key.Item1), reference.Version,
					Str(key.Item3), Raw(unit, reference.PublicKeyOrToken), reference.Flags, Raw(unit, reference.HashValue));
			unit.AssemblyRefs[row] = added;
		}
	}
	private readonly Dictionary<(string, Version, string, string, AssemblyFlags, string), AssemblyReferenceHandle> assemblyReferences = [];
	private readonly Dictionary<(EntityHandle, string, string), TypeReferenceHandle> typeReferences = [];

	private EntityHandle MapTypeReference(Unit unit, int row, int depth = 0)
	{
		if (row <= 0 || row >= unit.TypeRefs.Length)
			throw new UnitMergeException($"Part {unit.Index} has an invalid TypeReference row {row}.");
		if (!unit.TypeRefs[row].IsNil) return unit.TypeRefs[row];
		if (unit.TypeRefsVisiting[row]) throw new UnitMergeException($"Part {unit.Index} has a cycle in its type references.");
		if (depth > MaximumNestingDepth) throw new UnsupportedUnitMergeException($"Part {unit.Index} has a type reference nested too deeply.");
		unit.TypeRefsVisiting[row] = true;
		try
		{
			var md = unit.Md;
			var reference = md.GetTypeReference(MetadataTokens.TypeReferenceHandle(row));
			var ns = md.GetString(reference.Namespace);
			var name = md.GetString(reference.Name);
			EntityHandle scope;
			switch (reference.ResolutionScope.Kind)
			{
				case HandleKind.AssemblyReference:
					var assembly = MetadataTokens.GetRowNumber(reference.ResolutionScope);
					var nsSlot = SlotOf(unit, reference.Namespace, UnitNames.NamespaceKind);
					var assemblySlot = SlotOf(unit, md.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name, UnitNames.AssemblyKind);
					if (unit.AssemblyRefParts[assembly] is var target and >= 0)
					{
						// A part is one unit, so its assembly and namespace are one slot's. An assembly outside the merge can
						// be a merged image, which holds several units' namespaces.
						if (nsSlot >= 0 && nsSlot != assemblySlot)
							throw new UnitMergeException($"Part {unit.Index} references {name} in the namespace of one slot and the assembly of another.");
						if (nsSlot < 0) throw new UnitMergeException($"Part {unit.Index} references {ns}.{name} outside the namespace of the unit it binds.");
						return unit.TypeRefs[row] = Find(units[target], 0, UnitNames.NamespacePlaceholder(units[target].Vocabulary, 0), name);
					}
					scope = unit.AssemblyRefs[assembly];
					if (nsSlot > 0) ns = Rewrite(unit, ns, UnitNames.NamespaceKind, nsSlot);
					break;
				case HandleKind.TypeReference:
					scope = MapTypeReference(unit, MetadataTokens.GetRowNumber(reference.ResolutionScope), depth + 1);
					if (scope.Kind == HandleKind.TypeDefinition)
					{
						var (owner, enclosing) = PartOf((TypeDefinitionHandle)scope);
						return unit.TypeRefs[row] = Find(owner, enclosing, ns, name);
					}
					break;
				default:
					throw new UnitMergeException($"Part {unit.Index} references {name} through a {reference.ResolutionScope.Kind} scope.");
			}
			if (!typeReferences.TryGetValue((scope, ns, name), out var added))
				typeReferences[(scope, ns, name)] = added = builder.AddTypeReference(scope, Str(ns), Str(name));
			return unit.TypeRefs[row] = added;
		}
		finally
		{
			unit.TypeRefsVisiting[row] = false;
		}
	}

	// The part a merged type definition is from and its row there.
	private (Unit Unit, int Row) PartOf(TypeDefinitionHandle handle)
	{
		var row = MetadataTokens.GetRowNumber(handle);
		for (var i = units.Length - 1; i >= 0; i--)
			if (row > units[i].Type + 1)
				return (units[i], row - units[i].Type);
		throw new UnitMergeException("A reference resolved to the merged image's module type.");
	}

	private EntityHandle Find(Unit unit, int enclosing, string ns, string name)
	{
		if (unit.ByName == null)
		{
			unit.ByName = new(unit.Md.TypeDefinitions.Count);
			foreach (var handle in unit.Md.TypeDefinitions)
			{
				var definition = unit.Md.GetTypeDefinition(handle);
				var parent = definition.GetDeclaringType();
				unit.ByName[(parent.IsNil ? 0 : MetadataTokens.GetRowNumber(parent), unit.Md.GetString(definition.Namespace), unit.Md.GetString(definition.Name))] =
					MetadataTokens.GetRowNumber(handle);
			}
		}
		return unit.ByName.TryGetValue((enclosing, ns, name), out var row) && !unit.Moved[row]
			? MetadataTokens.TypeDefinitionHandle(unit.Type + row)
			: throw new UnitMergeException($"{ns}.{name} is not a type part {unit.Index} declares.");
	}

	private EntityHandle Map(Unit unit, EntityHandle handle)
	{
		if (handle.IsNil) return default;
		var row = MetadataTokens.GetRowNumber(handle);
		if (MetadataTokens.TryGetTableIndex(handle.Kind, out var table) && row > unit.Md.GetTableRowCount(table))
			throw new UnitMergeException($"Part {unit.Index} has an invalid {handle.Kind} row {row}.");
		return handle.Kind switch
		{
			HandleKind.TypeDefinition => row == 1 ? throw new UnitMergeException($"Part {unit.Index} names its module type.")
				: MetadataTokens.TypeDefinitionHandle(unit.Type + row),
			HandleKind.TypeReference => unit.TypeRefs[row],
			HandleKind.TypeSpecification => unit.TypeSpecs[row],
			HandleKind.FieldDefinition => MetadataTokens.FieldDefinitionHandle(unit.Field + row),
			HandleKind.MethodDefinition => MetadataTokens.MethodDefinitionHandle(unit.Method + row),
			HandleKind.Parameter => MetadataTokens.ParameterHandle(unit.Param + row),
			HandleKind.InterfaceImplementation => MetadataTokens.InterfaceImplementationHandle(unit.Interface + row),
			HandleKind.MemberReference => unit.MemberRefs[row],
			HandleKind.StandaloneSignature => unit.StandAloneSigs[row],
			HandleKind.MethodSpecification => unit.MethodSpecs[row],
			HandleKind.PropertyDefinition => MetadataTokens.PropertyDefinitionHandle(unit.Property + row),
			HandleKind.EventDefinition => MetadataTokens.EventDefinitionHandle(unit.Event + row),
			HandleKind.GenericParameter => unit.GenericParams[row],
			HandleKind.GenericParameterConstraint => unit.Constraints[row],
			_ => throw new UnitMergeException($"Part {unit.Index} has a {handle.Kind} reference, which the merger does not handle."),
		};
	}

	private readonly Dictionary<BlobHandle, TypeSpecificationHandle> typeSpecifications = [];
	private readonly Dictionary<(EntityHandle, StringHandle, BlobHandle), MemberReferenceHandle> memberReferences = [];
	private readonly Dictionary<(EntityHandle, BlobHandle), MethodSpecificationHandle> methodSpecifications = [];
	private readonly Dictionary<BlobHandle, StandaloneSignatureHandle> standAloneSignatures = [];

	private void TypeSpecifications(Unit unit)
	{
		unit.TypeSpecs = new TypeSpecificationHandle[unit.Md.GetTableRowCount(TableIndex.TypeSpec) + 1];
		for (var row = 1; row < unit.TypeSpecs.Length; row++)
		{
			var signature = TypeSignature(unit, unit.Md.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(row)).Signature);
			if (!typeSpecifications.TryGetValue(signature, out var added))
				typeSpecifications[signature] = added = builder.AddTypeSpecification(signature);
			unit.TypeSpecs[row] = added;
		}
	}

	private void MemberReferences(Unit unit)
	{
		var md = unit.Md;
		unit.MemberRefs = new MemberReferenceHandle[md.GetTableRowCount(TableIndex.MemberRef) + 1];
		foreach (var handle in md.MemberReferences)
		{
			var reference = md.GetMemberReference(handle);
			if (reference.Parent.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition or HandleKind.TypeSpecification or HandleKind.MethodDefinition))
				throw new UnitMergeException($"Part {unit.Index} has a member reference on a {reference.Parent.Kind}.");
			var key = (Map(unit, reference.Parent), Text(unit, reference.Name), Signature(unit, reference.Signature));
			if (!memberReferences.TryGetValue(key, out var added))
				memberReferences[key] = added = builder.AddMemberReference(key.Item1, key.Item2, key.Item3);
			unit.MemberRefs[MetadataTokens.GetRowNumber(handle)] = added;
		}
	}

	private void MethodSpecifications(Unit unit)
	{
		var md = unit.Md;
		unit.MethodSpecs = new MethodSpecificationHandle[md.GetTableRowCount(TableIndex.MethodSpec) + 1];
		for (var row = 1; row < unit.MethodSpecs.Length; row++)
		{
			var specification = md.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
			var key = (Map(unit, specification.Method), Signature(unit, specification.Signature));
			if (!methodSpecifications.TryGetValue(key, out var added))
				methodSpecifications[key] = added = builder.AddMethodSpecification(key.Item1, key.Item2);
			unit.MethodSpecs[row] = added;
		}
	}

	private void StandAloneSignatures(Unit unit)
	{
		var md = unit.Md;
		unit.StandAloneSigs = new StandaloneSignatureHandle[md.GetTableRowCount(TableIndex.StandAloneSig) + 1];
		for (var row = 1; row < unit.StandAloneSigs.Length; row++)
		{
			var signature = Signature(unit, md.GetStandaloneSignature(MetadataTokens.StandaloneSignatureHandle(row)).Signature);
			if (!standAloneSignatures.TryGetValue(signature, out var added))
				standAloneSignatures[signature] = added = builder.AddStandaloneSignature(signature);
			unit.StandAloneSigs[row] = added;
		}
	}

	private void Types(Unit unit)
	{
		var md = unit.Md;
		int field = unit.Field + 1, method = unit.Method + 1;
		foreach (var handle in md.TypeDefinitions)
		{
			var row = MetadataTokens.GetRowNumber(handle);
			if (row == 1) continue;
			var definition = md.GetTypeDefinition(handle);
			var ns = SlotOf(unit, definition.Namespace, UnitNames.NamespaceKind) switch
			{
				0 => Str(Rewrite(unit, md.GetString(definition.Namespace), UnitNames.NamespaceKind, 0)),
				_ when unit.Moved[row] => Str(UnitNames.NamespacePlaceholder(vocabulary, unit.Self)),
				_ => Text(unit, definition.Namespace),
			};
			var added = builder.AddTypeDefinition(definition.Attributes, ns, Text(unit, definition.Name), Map(unit, definition.BaseType),
				MetadataTokens.FieldDefinitionHandle(field), MetadataTokens.MethodDefinitionHandle(method));
			field += definition.GetFields().Count;
			method += definition.GetMethods().Count;
			var layout = definition.GetLayout();
			if (!layout.IsDefault) builder.AddTypeLayout(added, (ushort)layout.PackingSize, (uint)layout.Size);
			var parent = definition.GetDeclaringType();
			if (!parent.IsNil) builder.AddNestedType(added, (TypeDefinitionHandle)Map(unit, parent));
			foreach (var implementation in definition.GetInterfaceImplementations())
				builder.AddInterfaceImplementation(added, Map(unit, md.GetInterfaceImplementation(implementation).Interface));
			foreach (var implementation in definition.GetMethodImplementations())
			{
				var entry = md.GetMethodImplementation(implementation);
				builder.AddMethodImplementation(added, Map(unit, entry.MethodBody), Map(unit, entry.MethodDeclaration));
			}
		}
	}

	private void Fields(Unit unit)
	{
		var md = unit.Md;
		foreach (var handle in md.FieldDefinitions)
		{
			var definition = md.GetFieldDefinition(handle);
			var added = builder.AddFieldDefinition(definition.Attributes, Text(unit, definition.Name), Signature(unit, definition.Signature));
			if (definition.GetOffset() is var offset and >= 0) builder.AddFieldLayout(added, offset);
			if (!definition.GetDefaultValue().IsNil) Constant(unit, added, definition.GetDefaultValue());
			if (definition.GetRelativeVirtualAddress() is var rva and not 0)
			{
				mapped.Align(8);
				builder.AddFieldRelativeVirtualAddress(added, mapped.Count);
				var size = FieldSize(unit, definition.Signature);
				mapped.WriteBytes(unit.Image, Offset(unit, rva, size), size);
			}
		}
	}

	private void Methods(Unit unit)
	{
		var md = unit.Md;
		var param = unit.Param + 1;
		foreach (var handle in md.MethodDefinitions)
		{
			var definition = md.GetMethodDefinition(handle);
			// A delegate's methods are the runtime's, without a body.
			var codeType = definition.ImplAttributes & MethodImplAttributes.CodeTypeMask;
			if ((definition.Attributes & MethodAttributes.PinvokeImpl) != 0 || (definition.ImplAttributes & MethodImplAttributes.InternalCall) != 0
				|| codeType != MethodImplAttributes.IL && !(codeType == MethodImplAttributes.Runtime && definition.RelativeVirtualAddress == 0))
				throw new UnitMergeException($"Part {unit.Index} has a method that is not plain IL: {md.GetString(definition.Name)}.");
			var body = definition.RelativeVirtualAddress == 0 ? -1 : Body(unit, definition.RelativeVirtualAddress);
			builder.AddMethodDefinition(definition.Attributes, definition.ImplAttributes, Text(unit, definition.Name),
				Signature(unit, definition.Signature), body, MetadataTokens.ParameterHandle(param));
			foreach (var parameterHandle in definition.GetParameters())
			{
				var parameter = md.GetParameter(parameterHandle);
				var addedParameter = builder.AddParameter(parameter.Attributes, Text(unit, parameter.Name), parameter.SequenceNumber);
				param++;
				if (!parameter.GetDefaultValue().IsNil) Constant(unit, addedParameter, parameter.GetDefaultValue());
			}
		}
	}

	private void PropertiesAndEvents(Unit unit)
	{
		var md = unit.Md;
		int property = unit.Property + 1, ev = unit.Event + 1;
		foreach (var handle in md.TypeDefinitions)
		{
			var definition = md.GetTypeDefinition(handle);
			var properties = definition.GetProperties();
			if (properties.Count != 0) builder.AddPropertyMap((TypeDefinitionHandle)Map(unit, handle), MetadataTokens.PropertyDefinitionHandle(property));
			foreach (var propertyHandle in properties)
			{
				if (MetadataTokens.GetRowNumber(propertyHandle) + unit.Property != property++)
					throw new UnitMergeException($"Part {unit.Index} has an invalid property map.");
				var entry = md.GetPropertyDefinition(propertyHandle);
				var added = builder.AddProperty(entry.Attributes, Text(unit, entry.Name), Signature(unit, entry.Signature));
				var accessors = entry.GetAccessors();
				if (!accessors.Getter.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Getter, (MethodDefinitionHandle)Map(unit, accessors.Getter));
				if (!accessors.Setter.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Setter, (MethodDefinitionHandle)Map(unit, accessors.Setter));
				foreach (var other in accessors.Others) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Other, (MethodDefinitionHandle)Map(unit, other));
				if (!entry.GetDefaultValue().IsNil) Constant(unit, added, entry.GetDefaultValue());
			}
			var events = definition.GetEvents();
			if (events.Count != 0) builder.AddEventMap((TypeDefinitionHandle)Map(unit, handle), MetadataTokens.EventDefinitionHandle(ev));
			foreach (var eventHandle in events)
			{
				if (MetadataTokens.GetRowNumber(eventHandle) + unit.Event != ev++)
					throw new UnitMergeException($"Part {unit.Index} has an invalid event map.");
				var entry = md.GetEventDefinition(eventHandle);
				var added = builder.AddEvent(entry.Attributes, Text(unit, entry.Name), Map(unit, entry.Type));
				var accessors = entry.GetAccessors();
				if (!accessors.Adder.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Adder, (MethodDefinitionHandle)Map(unit, accessors.Adder));
				if (!accessors.Remover.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Remover, (MethodDefinitionHandle)Map(unit, accessors.Remover));
				if (!accessors.Raiser.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Raiser, (MethodDefinitionHandle)Map(unit, accessors.Raiser));
				foreach (var other in accessors.Others) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Other, (MethodDefinitionHandle)Map(unit, other));
			}
		}
		if (property != unit.Property + md.GetTableRowCount(TableIndex.Property) + 1
			|| ev != unit.Event + md.GetTableRowCount(TableIndex.Event) + 1)
			throw new UnitMergeException($"Part {unit.Index} has unowned property or event rows.");
	}

	// The one table that concatenation leaves unsorted: its key interleaves types and methods. The builder sorts neither it nor
	// its constraints, whose owner follows its order.
	private void GenericParameters()
	{
		var all = new List<(int Key, int Number, Unit Unit, int Row)>();
		foreach (var unit in units)
		{
			unit.GenericParams = new GenericParameterHandle[unit.Md.GetTableRowCount(TableIndex.GenericParam) + 1];
			unit.Constraints = new GenericParameterConstraintHandle[unit.Md.GetTableRowCount(TableIndex.GenericParamConstraint) + 1];
			for (var row = 1; row < unit.GenericParams.Length; row++)
			{
				var parameter = unit.Md.GetGenericParameter(MetadataTokens.GenericParameterHandle(row));
				all.Add((CodedIndex.TypeOrMethodDef(Map(unit, parameter.Parent)), parameter.Index, unit, row));
			}
		}
		all.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Number.CompareTo(b.Number));
		foreach (var (_, _, unit, row) in all)
		{
			var parameter = unit.Md.GetGenericParameter(MetadataTokens.GenericParameterHandle(row));
			unit.GenericParams[row] = builder.AddGenericParameter(Map(unit, parameter.Parent), parameter.Attributes, Text(unit, parameter.Name), parameter.Index);
		}
		foreach (var (_, _, unit, row) in all)
			foreach (var constraint in unit.Md.GetGenericParameter(MetadataTokens.GenericParameterHandle(row)).GetConstraints())
				unit.Constraints[MetadataTokens.GetRowNumber(constraint)] =
					builder.AddGenericParameterConstraint(unit.GenericParams[row], Map(unit, unit.Md.GetGenericParameterConstraint(constraint).Type));
	}

	// The attributes of the assembly and module, which one image holds once: those of the first part, which every other part
	// must have alike.
	private void CheckSharedAttributes()
	{
		List<string> Describe(Unit unit, EntityHandle target) =>
			[.. unit.Md.CustomAttributes.Select(unit.Md.GetCustomAttribute).Where(attribute => attribute.Parent == target)
				.Select(attribute => AttributeConstructor(unit, attribute.Constructor) + "=" + Convert.ToHexString(unit.Md.GetBlobBytes(attribute.Value)))
				.Order(StringComparer.Ordinal)];
		foreach (var target in new EntityHandle[] { EntityHandle.AssemblyDefinition, EntityHandle.ModuleDefinition })
		{
			var expected = Describe(units[0], target);
			foreach (var unit in units.Skip(1))
				if (!Describe(unit, target).SequenceEqual(expected, StringComparer.Ordinal))
					throw new UnsupportedUnitMergeException($"Part {unit.Index} has other {(target.Kind == HandleKind.AssemblyDefinition ? "assembly" : "module")} attributes than the first part.");
		}
	}

	// An attribute constructor as its type's full name in its part, which a moved type keeps there, and its mapped signature.
	private string AttributeConstructor(Unit unit, EntityHandle constructor)
	{
		var md = unit.Md;
		string TypeName(TypeDefinitionHandle type)
		{
			var names = new Stack<string>();
			var visited = new HashSet<TypeDefinitionHandle>();
			string ns = null;
			while (!type.IsNil)
			{
				_ = Map(unit, type);
				if (!visited.Add(type)) throw new UnitMergeException($"Part {unit.Index} has a cycle in its nested attribute type.");
				var definition = md.GetTypeDefinition(type);
				names.Push(md.GetString(definition.Name));
				ns = md.GetString(definition.Namespace);
				type = definition.GetDeclaringType();
			}
			return ns + "." + string.Join('+', names);
		}
		return constructor.Kind switch
		{
			HandleKind.MethodDefinition => TypeName(md.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()) + ":"
				+ MetadataTokens.GetHeapOffset(Signature(unit, md.GetMethodDefinition((MethodDefinitionHandle)constructor).Signature)),
			HandleKind.MemberReference => MetadataTokens.GetToken(Map(unit, constructor)).ToString("X8", CultureInfo.InvariantCulture),
			_ => throw new UnitMergeException($"Part {unit.Index} has an attribute constructor of kind {constructor.Kind}."),
		};
	}

	private void Attributes(Unit unit)
	{
		foreach (var handle in unit.Md.CustomAttributes)
		{
			var attribute = unit.Md.GetCustomAttribute(handle);
			var parent = attribute.Parent.Kind switch
			{
				HandleKind.AssemblyDefinition or HandleKind.ModuleDefinition when unit.Index != 0 => default,
				HandleKind.AssemblyDefinition => EntityHandle.AssemblyDefinition,
				HandleKind.ModuleDefinition => EntityHandle.ModuleDefinition,
				_ => Map(unit, attribute.Parent),
			};
			if (parent.IsNil) continue;
			builder.AddCustomAttribute(parent, Map(unit, attribute.Constructor), Names(unit, attribute.Value));
		}
	}

	// A custom attribute's value holds no token. The type names serialized in it name a slot by placeholders of the part's
	// vocabulary, which the linker would write over: they become those of the merged vocabulary at the same width.
	private BlobHandle Names(Unit unit, BlobHandle value)
	{
		var bytes = unit.Md.GetBlobBytes(value);
		// A moved type's old name would no longer resolve.
		foreach (var moved in unit.MovedNames ?? [])
			if (bytes.AsSpan().IndexOf(moved) >= 0)
				throw new UnsupportedUnitMergeException($"Part {unit.Index} names its type {Encoding.UTF8.GetString(moved)} in an attribute value.");
		for (var at = 0; at <= bytes.Length - UnitNames.Width; at++)
		{
			var kind = bytes[at];
			if (kind is not ((byte)UnitNames.AssemblyKind or (byte)UnitNames.NamespaceKind)) continue;
			var end = at + UnitNames.Width;
			if (kind == UnitNames.AssemblyKind)
				while (end < bytes.Length && bytes[end] == '0') end++;
			var slot = UnitNames.SlotOf(bytes.AsSpan(at, end - at), (char)kind, unit.Vocabulary);
			if (slot < 0) continue;
			if (kind == UnitNames.NamespaceKind ? end >= bytes.Length || bytes[end] != '.'
				: at < 2 || bytes[at - 2] != ',' || bytes[at - 1] != ' ' || !bytes.AsSpan(end).StartsWith(", Version="u8))
				continue;
			var text = Encoding.ASCII.GetString(bytes, at, end - at);
			var written = Encoding.ASCII.GetBytes(Rewrite(unit, text, (char)kind, slot));
			written.CopyTo(bytes, at);
			at = end - 1;
		}
		return builder.GetOrAddBlob(bytes);
	}

	private void Constant(Unit unit, EntityHandle parent, ConstantHandle handle)
	{
		var constant = unit.Md.GetConstant(handle);
		var reader = unit.Md.GetBlobReader(constant.Value);
		if (constant.TypeCode == ConstantTypeCode.Invalid || !Enum.IsDefined(constant.TypeCode))
			throw new UnitMergeException($"Part {unit.Index} has a constant of type {constant.TypeCode}.");
		if (constant.TypeCode == ConstantTypeCode.NullReference && reader.Length != 4)
			throw new UnitMergeException($"Part {unit.Index} has a malformed null constant.");
		var value = reader.ReadConstant(constant.TypeCode);
		if (reader.RemainingBytes != 0) throw new UnitMergeException($"Part {unit.Index} has a constant with trailing data.");
		builder.AddConstant(parent, value);
	}

	private StringHandle Text(Unit unit, StringHandle handle)
	{
		if (handle.IsNil) return default;
		var at = unit.Md.GetHeapOffset(handle);
		if (unit.Strings[at].IsNil) unit.Strings[at] = builder.GetOrAddString(unit.Md.GetString(handle));
		return unit.Strings[at];
	}

	private StringHandle Str(string value) => string.IsNullOrEmpty(value) ? default : builder.GetOrAddString(value);

	private BlobHandle Raw(Unit unit, BlobHandle handle) => handle.IsNil ? default : builder.GetOrAddBlob(unit.Md.GetBlobBytes(handle));

	private BlobHandle Signature(Unit unit, BlobHandle handle)
	{
		var at = unit.Md.GetHeapOffset(handle);
		if (unit.Signatures[at].IsNil)
		{
			var reader = unit.Md.GetBlobReader(handle);
			scratch.Clear();
			CopySignature(unit, ref reader);
			if (reader.RemainingBytes != 0) throw new UnitMergeException($"Part {unit.Index} has a signature with trailing data.");
			unit.Signatures[at] = builder.GetOrAddBlob(scratch);
		}
		return unit.Signatures[at];
	}

	private BlobHandle TypeSignature(Unit unit, BlobHandle handle)
	{
		var reader = unit.Md.GetBlobReader(handle);
		scratch.Clear();
		CopyType(unit, ref reader);
		if (reader.RemainingBytes != 0) throw new UnitMergeException($"Part {unit.Index} has a type specification with trailing data.");
		return builder.GetOrAddBlob(scratch);
	}

	private void CopySignature(Unit unit, ref BlobReader reader, bool functionPointer = false, int depth = 0)
	{
		if (depth > MaximumNestingDepth) throw new UnsupportedUnitMergeException($"Part {unit.Index} has a signature nested too deeply.");
		var header = reader.ReadByte();
		scratch.WriteByte(header);
		switch (header & 0x0F)
		{
			case 0x06 when header == 0x06:
				CopyType(unit, ref reader, depth + 1);
				return;
			case 0x07 when header == 0x07:
				for (var count = CopyInteger(ref reader); count > 0; count--) CopyType(unit, ref reader, depth + 1);
				return;
			case 0x0A when header == 0x0A:
				var arguments = CopyInteger(ref reader);
				if (arguments == 0) throw new UnitMergeException($"Part {unit.Index} has an empty instantiation.");
				for (; arguments > 0; arguments--) CopyType(unit, ref reader, depth + 1);
				return;
			case 0x08 when (header & ~0x20) == 0x08:
			// 0x09 selects the platform's unmanaged calling convention for a function pointer.
			case >= 0x00 and <= 0x05 or 0x09 when (header & 0x80) == 0
				&& ((header & 0x40) == 0 || functionPointer && (header & 0x20) != 0)
				&& ((header & 0x10) == 0 || (header & 0x0F) == 0):
				if ((header & 0x10) != 0) CopyInteger(ref reader);
				var parameters = CopyInteger(ref reader);
				CopyType(unit, ref reader, depth + 1);
				for (var i = 0; i < parameters; i++) CopyType(unit, ref reader, depth + 1);
				return;
			default:
				throw new UnitMergeException($"Part {unit.Index} has a signature of kind 0x{header:X2}.");
		}
	}

	private int CopyInteger(ref BlobReader reader)
	{
		if (!reader.TryReadCompressedInteger(out var value)) throw new UnitMergeException("A signature has a malformed integer.");
		scratch.WriteCompressedInteger(value);
		return value;
	}

	private void CopyType(Unit unit, ref BlobReader reader, int depth = 0)
	{
		if (depth > MaximumNestingDepth) throw new UnsupportedUnitMergeException($"Part {unit.Index} has a signature nested too deeply.");
		while (true)
		{
			var code = reader.ReadByte();
			scratch.WriteByte(code);
			switch (code)
			{
				case >= 0x01 and <= 0x0E or 0x16 or 0x18 or 0x19 or 0x1C:
					return;
				// Pointer, by-reference, pinned and a vararg sentinel prefix the type that follows; modifiers name one first.
				case 0x0F or 0x10 or 0x45 or 0x41:
					continue;
				case 0x1F or 0x20:
					CopyTypeHandle(unit, ref reader, customModifier: true);
					continue;
				case 0x11 or 0x12:
					CopyTypeHandle(unit, ref reader);
					return;
				case 0x13 or 0x1E:
					CopyInteger(ref reader);
					return;
				case 0x1D:
					CopyType(unit, ref reader, depth + 1);
					return;
				case 0x1B:
					CopySignature(unit, ref reader, functionPointer: true, depth: depth + 1);
					return;
				case 0x14:
					CopyType(unit, ref reader, depth + 1);
					var rank = CopyInteger(ref reader);
					if (rank == 0) throw new UnitMergeException($"Part {unit.Index} has an array signature with no rank.");
					var sizes = CopyInteger(ref reader);
					if (sizes > rank) throw new UnitMergeException($"Part {unit.Index} has more array sizes than dimensions.");
					for (; sizes > 0; sizes--) CopyInteger(ref reader);
					var bounds = CopyInteger(ref reader);
					if (bounds > rank) throw new UnitMergeException($"Part {unit.Index} has more array bounds than dimensions.");
					for (; bounds > 0; bounds--)
					{
						if (!reader.TryReadCompressedSignedInteger(out var bound)) throw new UnitMergeException("A signature has a malformed bound.");
						scratch.WriteCompressedSignedInteger(bound);
					}
					return;
				case 0x15:
					var kind = reader.ReadByte();
					if (kind is not (0x11 or 0x12)) throw new UnitMergeException($"Part {unit.Index} has a generic instantiation of kind 0x{kind:X2}.");
					scratch.WriteByte(kind);
					CopyTypeHandle(unit, ref reader);
					var arguments = CopyInteger(ref reader);
					if (arguments == 0) throw new UnitMergeException($"Part {unit.Index} has an empty generic type instantiation.");
					for (; arguments > 0; arguments--) CopyType(unit, ref reader, depth + 1);
					return;
				default:
					throw new UnitMergeException($"Part {unit.Index} has a signature element of type 0x{code:X2}.");
			}
		}
	}

	private void CopyTypeHandle(Unit unit, ref BlobReader reader, bool customModifier = false)
	{
		var handle = reader.ReadTypeHandle();
		if (handle.IsNil) throw new UnitMergeException($"Part {unit.Index} has a nil signature type.");
		if (handle.Kind == HandleKind.TypeSpecification)
		{
			var row = MetadataTokens.GetRowNumber(handle);
			if (row > unit.Md.GetTableRowCount(TableIndex.TypeSpec))
				throw new UnitMergeException($"Part {unit.Index} has an invalid TypeSpecification row {row}.");
			if (customModifier) throw new UnsupportedUnitMergeException($"Part {unit.Index} has a custom modifier naming a TypeSpecification.");
		}
		if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference))
			throw new UnitMergeException($"Part {unit.Index} has a signature naming a {handle.Kind}.");
		scratch.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(Map(unit, handle)));
	}

	private static int Offset(Unit unit, int rva, int length)
	{
		foreach (var section in unit.Pe.PEHeaders.SectionHeaders)
		{
			var displacement = (long)rva - section.VirtualAddress;
			if (displacement < 0 || displacement >= section.VirtualSize) continue;
			var offset = displacement + section.PointerToRawData;
			if (length <= 0 || length > section.VirtualSize - displacement || section.PointerToRawData < 0 || section.SizeOfRawData < 0
				|| section.PointerToRawData > unit.Image.Length - (long)section.SizeOfRawData)
				throw new UnitMergeException($"Part {unit.Index} has data outside its image section.");
			if (length > section.SizeOfRawData - displacement)
				throw new UnsupportedUnitMergeException($"Part {unit.Index} has data in a zero-filled section range.");
			return (int)offset;
		}
		throw new UnitMergeException($"Part {unit.Index} has an address outside its image.");
	}

	private static int FieldSize(Unit unit, BlobHandle signature)
	{
		var reader = unit.Md.GetBlobReader(signature);
		if (reader.ReadByte() != 0x06) throw new UnitMergeException($"Part {unit.Index} has a malformed field signature.");
		switch (reader.ReadByte())
		{
			case 0x02 or 0x04 or 0x05: return 1;
			case 0x03 or 0x06 or 0x07: return 2;
			case 0x08 or 0x09 or 0x0C: return 4;
			case 0x0A or 0x0B or 0x0D: return 8;
			case 0x11:
				var handle = reader.ReadTypeHandle();
				if (handle.Kind == HandleKind.TypeDefinition && unit.Md.GetTypeDefinition((TypeDefinitionHandle)handle).GetLayout() is { IsDefault: false, Size: > 0 } layout)
					return layout.Size;
				break;
		}
		throw new UnsupportedUnitMergeException($"Part {unit.Index} has field data of a size the merger cannot tell.");
	}

	// The framework decodes headers and exception regions; only IL tokens change when the body moves.
	private int Body(Unit unit, int rva)
	{
		if (unit.Bodies.TryGetValue(rva, out var known)) return known;
		var source = unit.Pe.GetMethodBody(rva);
		var code = source.GetILBytes();
		var raw = unit.Image.AsSpan(Offset(unit, rva, source.Size));
		if ((raw[0] & 3) == 3)
		{
			var flags = BinaryPrimitives.ReadUInt16LittleEndian(raw);
			if ((flags >> 12) != 3 || (flags & 0x0FFF & ~(0x3 | 0x8 | 0x10)) != 0)
				throw new UnitMergeException($"Part {unit.Index} has a method body header 0x{flags:X4}.");
			if ((flags & 8) != 0)
			{
				var section = raw[((12 + code.Length + 3) & ~3)..];
				if ((section[0] & 0x3F) != 1)
					throw new UnitMergeException($"Part {unit.Index} has a method data section of kind 0x{section[0]:X2}.");
				// MethodBodyBlock reads one section; keeping the original image preserves any following handlers.
				if ((section[0] & 0x80) != 0)
					throw new UnsupportedUnitMergeException($"Part {unit.Index} has chained method data sections.");
				var fat = (section[0] & 0x40) != 0;
				var length = fat ? BinaryPrimitives.ReadInt32LittleEndian(section) >>> 8 : section[1];
				if (length < 4 || (length - 4) % (fat ? 24 : 12) != 0)
					throw new UnitMergeException($"Part {unit.Index} has a malformed exception section.");
			}
		}
		var allocates = PatchCode(unit, code);
		var regions = source.ExceptionRegions;
		var small = ExceptionRegionEncoder.IsSmallRegionCount(regions.Length) && regions.All(region =>
			ExceptionRegionEncoder.IsSmallExceptionRegion(region.TryOffset, region.TryLength)
			&& ExceptionRegionEncoder.IsSmallExceptionRegion(region.HandlerOffset, region.HandlerLength));
		var body = methodBodies.AddMethodBody(code.Length, source.MaxStack, regions.Length, small,
			source.LocalSignature.IsNil ? default : (StandaloneSignatureHandle)Map(unit, source.LocalSignature),
			source.LocalVariablesInitialized ? MethodBodyAttributes.InitLocals : MethodBodyAttributes.None, allocates);
		new BlobWriter(body.Instructions).WriteBytes(code);
		foreach (var region in regions)
			body.ExceptionRegions.Add(region.Kind, region.TryOffset, region.TryLength, region.HandlerOffset, region.HandlerLength,
				region.Kind == ExceptionRegionKind.Catch ? Map(unit, region.CatchType) : default,
				region.Kind == ExceptionRegionKind.Filter ? region.FilterOffset : 0);
		unit.Bodies[rva] = body.Offset;
		return body.Offset;
	}

	private static readonly OperandType[] operands = OperandTypes();

	private static OperandType[] OperandTypes()
	{
		var result = new OperandType[512];
		Array.Fill(result, (OperandType)(-1));
		foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
		{
			var code = (OpCode)field.GetValue(null);
			if (code.OpCodeType != OpCodeType.Nternal)
				result[code.Size == 1 ? (ushort)code.Value : 256 + ((ushort)code.Value & 0xFF)] = code.OperandType;
		}
		return result;
	}

	private bool PatchCode(Unit unit, byte[] code)
	{
		var allocates = false;
		for (var at = 0; at < code.Length;)
		{
			var op = (int)code[at++];
			if (op == 0xFE)
			{
				if (at >= code.Length) throw new UnitMergeException($"Part {unit.Index} has a truncated opcode.");
				op = 256 + code[at++];
				allocates |= op == 256 + 0x0F;
			}
			switch (operands[op])
			{
				case OperandType.InlineNone: break;
				case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: at++; break;
				case OperandType.InlineVar: at += 2; break;
				case OperandType.InlineBrTarget or OperandType.InlineI or OperandType.ShortInlineR: at += 4; break;
				case OperandType.InlineI8 or OperandType.InlineR: at += 8; break;
				case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig:
					Patch(unit, code, at, operands[op]);
					at += 4;
					break;
				case OperandType.InlineString:
					PatchString(unit, code, at);
					at += 4;
					break;
				case OperandType.InlineSwitch:
					if (at > code.Length - 4) throw new UnitMergeException($"Part {unit.Index} has a truncated switch instruction.");
					var count = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(at));
					if (count < 0 || count > (code.Length - at - 4) / 4)
						throw new UnitMergeException($"Part {unit.Index} has a malformed switch instruction.");
					at += 4 + 4 * count;
					break;
				default:
					throw new UnitMergeException($"Part {unit.Index} has an opcode the merger does not know: 0x{(op < 256 ? op : 0xFE):X2}.");
			}
			if (at > code.Length) throw new UnitMergeException($"Part {unit.Index} has an instruction past the end of its body.");
		}
		return allocates;
	}

	private void Patch(Unit unit, byte[] body, int at, OperandType operand)
	{
		var token = MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at)));
		if (token.IsNil) throw new UnitMergeException($"Part {unit.Index} has a nil IL token.");
		if (token.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification or HandleKind.FieldDefinition
			or HandleKind.MethodDefinition or HandleKind.MemberReference or HandleKind.MethodSpecification or HandleKind.StandaloneSignature))
			throw new UnitMergeException($"Part {unit.Index} has an IL token of kind {token.Kind}.");
		var mappedToken = Map(unit, token);
		var valid = operand switch
		{
			OperandType.InlineField => token.Kind == HandleKind.FieldDefinition || token.Kind == HandleKind.MemberReference
				&& unit.Md.GetMemberReference((MemberReferenceHandle)token).GetKind() == MemberReferenceKind.Field,
			OperandType.InlineMethod => token.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification || token.Kind == HandleKind.MemberReference
				&& unit.Md.GetMemberReference((MemberReferenceHandle)token).GetKind() == MemberReferenceKind.Method,
			OperandType.InlineType => token.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification,
			OperandType.InlineTok => token.Kind != HandleKind.StandaloneSignature,
			OperandType.InlineSig => token.Kind == HandleKind.StandaloneSignature,
			_ => false,
		};
		if (!valid) throw new UnitMergeException($"Part {unit.Index} has a token of the wrong kind for its opcode.");
		BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(at), MetadataTokens.GetToken(mappedToken));
	}

	private void PatchString(Unit unit, byte[] body, int at)
	{
		var token = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at));
		if (token >>> 24 != 0x70) throw new UnitMergeException($"Part {unit.Index} has ldstr without a string token.");
		var offset = token & 0xFFFFFF;
		if (offset == 0 || offset >= unit.Md.GetHeapSize(HeapIndex.UserString))
			throw new UnitMergeException($"Part {unit.Index} has an invalid string token.");
		if (unit.UserStrings[offset].IsNil)
		{
			var text = unit.Pe.GetMetadata().GetReader(unit.Md.GetHeapMetadataOffset(HeapIndex.UserString) + offset,
				unit.Md.GetHeapSize(HeapIndex.UserString) - offset);
			var length = text.ReadCompressedInteger();
			if (length < 1 || (length & 1) == 0 || length > text.RemainingBytes)
				throw new UnitMergeException($"Part {unit.Index} has an invalid string token.");
			unit.UserStrings[offset] = builder.GetOrAddUserString(unit.Md.GetUserString(MetadataTokens.UserStringHandle(offset)));
		}
		var merged = MetadataTokens.GetHeapOffset(unit.UserStrings[offset]);
		BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(at), 0x70000000 | merged);
	}
}
