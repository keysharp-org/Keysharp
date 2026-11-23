using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Keysharp.Compilation;

/// <summary>A unit the merger cannot take, or a form of compiler output it does not know.</summary>
internal sealed class UnitMergeException(string message) : Exception(message);

/// <summary>
/// Merges canonical unit images into one canonical image, which loads as one assembly (D18). Nothing is lowered or
/// emitted: tables are concatenated, references are mapped, and IL is copied with only its tokens patched. The merged
/// image is a unit of its own vocabulary, which <see cref="UnitLinker"/> links as it links any unit: slot 0 is the image,
/// and each other slot is an instance outside it or one of the parts, whose types keep a namespace of their own. Every
/// table, token, signature and attribute form it does not handle is refused, as are parts whose assembly or module
/// attributes differ, so nothing is skipped or copied unread.
/// </summary>
internal sealed class UnitMerger
{
	/// <summary>A part: a canonical unit image of <paramref name="Vocabulary"/>. <paramref name="Self"/> is the merged slot its
	/// types' namespace takes, and <paramref name="Slots"/> gives the merged slot of each of its dependency slots, which is
	/// another part's <paramref name="Self"/> where the dependency is merged with it.</summary>
	internal readonly record struct Part(byte[] Image, ulong Vocabulary, int Self, int[] Slots);

	private const int MaximumSlot = 99_999;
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
	}

	private readonly MetadataBuilder builder = new();
	private readonly Unit[] units;
	private readonly ulong vocabulary;
	private readonly Dictionary<int, Unit> parts = [];
	private readonly BlobBuilder scratch = new(256);
	private readonly BlobBuilder il = new(4096);
	private readonly BlobBuilder mapped = new();

	private UnitMerger(IReadOnlyList<Part> inputs, ulong vocabulary)
	{
		this.vocabulary = vocabulary;
		units = new Unit[inputs.Count];
		for (var index = 0; index < inputs.Count; index++)
		{
			var input = inputs[index];
			var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(input.Image));
			units[index] = new Unit
			{
				Index = index, Image = input.Image, Pe = pe, Md = pe.GetMetadataReader(), Vocabulary = input.Vocabulary,
				Self = input.Self, Slots = input.Slots,
			};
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
			merger = new UnitMerger(inputs, vocabulary);
			return merger.Run();
		}
		catch (BadImageFormatException e)
		{
			throw new UnitMergeException("A unit's image is malformed: " + e.Message);
		}
		finally
		{
			foreach (var unit in merger?.units ?? [])
				unit?.Pe.Dispose();
		}
	}

	private byte[] Run()
	{
		foreach (var unit in units) Check(unit);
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
			for (var row = 1; row < unit.TypeRefs.Length; row++) MapTypeReference(unit, row);
		}
		foreach (var unit in units) TypeSpecifications(unit);
		foreach (var unit in units) MemberReferences(unit);
		foreach (var unit in units) MethodSpecifications(unit);
		foreach (var unit in units) StandAloneSignatures(unit);
		foreach (var unit in units) Types(unit);
		foreach (var unit in units) Fields(unit);
		foreach (var unit in units) Methods(unit);
		foreach (var unit in units) PropertiesAndEvents(unit);
		GenericParameters();
		var shared = SharedAttributes();
		foreach (var unit in units) Attributes(unit, shared);

		var debug = new DebugDirectoryBuilder();
		debug.AddReproducibleEntry();
		var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(builder), il,
			mappedFieldData: mapped.Count == 0 ? null : mapped, debugDirectoryBuilder: debug, flags: CorFlags.ILOnly,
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

	// What a part may hold: a library of IL with the tables listed above and the names of its own vocabulary.
	private void Check(Unit unit)
	{
		var where = $"part {unit.Index}";
		var headers = unit.Pe.PEHeaders;
		var cor = headers.CorHeader ?? throw new UnitMergeException($"{where} has no CLI header.");
		if (cor.Flags != CorFlags.ILOnly || cor.EntryPointTokenOrRelativeVirtualAddress != 0 || cor.ResourcesDirectory.Size != 0
			|| cor.StrongNameSignatureDirectory.Size != 0 || cor.CodeManagerTableDirectory.Size != 0 || cor.VtableFixupsDirectory.Size != 0
			|| cor.ExportAddressTableJumpsDirectory.Size != 0 || cor.ManagedNativeHeaderDirectory.Size != 0)
			throw new UnitMergeException($"{where} is not a library of IL only, without an entry point, resources or a signature.");
		var pe = headers.PEHeader;
		if (pe.ExportTableDirectory.Size != 0 || pe.ThreadLocalStorageTableDirectory.Size != 0 || pe.DelayImportTableDirectory.Size != 0
			|| pe.CertificateTableDirectory.Size != 0)
			throw new UnitMergeException($"{where} has a PE directory the merger does not handle.");
		if (pe.ResourceTableDirectory.Size != 0 && !IsVersionResourceOnly(unit))
			throw new UnitMergeException($"{where} has Win32 resources other than its version.");
		foreach (var entry in unit.Pe.ReadDebugDirectory())
			if (entry.Type != DebugDirectoryEntryType.Reproducible)
				throw new UnitMergeException($"{where} has a debug directory entry of type {entry.Type}.");

		var md = unit.Md;
		foreach (var table in Enum.GetValues<TableIndex>())
			if (md.GetTableRowCount(table) != 0 && Array.IndexOf(handledTables, table) < 0)
				throw new UnitMergeException($"{where} has a {table} table, which the merger does not handle.");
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
		var globals = md.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1));
		if (globals.GetFields().Count != 0 || globals.GetMethods().Count != 0)
			throw new UnitMergeException($"{where} has global fields or methods.");
	}

	// The resource directory: a root with one named or numbered type, which is the version resource.
	private static bool IsVersionResourceOnly(Unit unit)
	{
		var directory = unit.Pe.PEHeaders.PEHeader.ResourceTableDirectory;
		if (!unit.Pe.PEHeaders.TryGetDirectoryOffset(directory, out var offset)) return false;
		var root = unit.Image.AsSpan(offset);
		var named = BinaryPrimitives.ReadUInt16LittleEndian(root[12..]);
		var numbered = BinaryPrimitives.ReadUInt16LittleEndian(root[14..]);
		return named == 0 && numbered == 1 && BinaryPrimitives.ReadUInt32LittleEndian(root[16..]) == VersionResourceType;
	}

	// Definitions are concatenated part by part, so their rows are offsets. A part's top-level type outside its namespace,
	// which only the compiler emits, internal and alike in every part, takes the part's namespace in the merged image.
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
			unit.Moved = new bool[md.TypeDefinitions.Count + 1];
			var own = UnitNames.NamespacePlaceholder(unit.Vocabulary, 0);
			var topNames = new HashSet<string>(StringComparer.Ordinal);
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
				}
				if (!topNames.Add(name))
					throw new UnitMergeException($"Part {unit.Index} has two top-level types named {name}.");
			}
		}
		if (type > 0xFFFFFF || field > 0xFFFFFF || method > 0xFFFFFF || param > 0xFFFFFF)
			throw new UnitMergeException("The parts hold more rows than one assembly can.");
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

	private EntityHandle MapTypeReference(Unit unit, int row)
	{
		if (!unit.TypeRefs[row].IsNil) return unit.TypeRefs[row];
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
				if (nsSlot >= 0 && nsSlot != assemblySlot)
					throw new UnitMergeException($"Part {unit.Index} references {name} in the namespace of one slot and the assembly of another.");
				if (unit.AssemblyRefParts[assembly] is var target and >= 0)
				{
					if (nsSlot < 0) throw new UnitMergeException($"Part {unit.Index} references {ns}.{name} outside the namespace of the unit it binds.");
					return unit.TypeRefs[row] = Find(units[target], 0, UnitNames.NamespacePlaceholder(units[target].Vocabulary, 0), name);
				}
				scope = unit.AssemblyRefs[assembly];
				if (nsSlot > 0) ns = Rewrite(unit, ns, UnitNames.NamespaceKind, nsSlot);
				break;
			case HandleKind.TypeReference:
				scope = MapTypeReference(unit, MetadataTokens.GetRowNumber(reference.ResolutionScope));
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
			if (!definition.GetMarshallingDescriptor().IsNil) throw new UnitMergeException($"Part {unit.Index} has a marshalled field.");
			if (!definition.GetDefaultValue().IsNil) Constant(unit, added, definition.GetDefaultValue());
			if (definition.GetRelativeVirtualAddress() is var rva and not 0)
			{
				mapped.Align(8);
				builder.AddFieldRelativeVirtualAddress(added, mapped.Count);
				mapped.WriteBytes(unit.Image, Offset(unit, rva), FieldSize(unit, definition.Signature));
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
				if (!parameter.GetMarshallingDescriptor().IsNil) throw new UnitMergeException($"Part {unit.Index} has a marshalled parameter.");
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
				property++;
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
				ev++;
				var entry = md.GetEventDefinition(eventHandle);
				var added = builder.AddEvent(entry.Attributes, Text(unit, entry.Name), Map(unit, entry.Type));
				var accessors = entry.GetAccessors();
				if (!accessors.Adder.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Adder, (MethodDefinitionHandle)Map(unit, accessors.Adder));
				if (!accessors.Remover.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Remover, (MethodDefinitionHandle)Map(unit, accessors.Remover));
				if (!accessors.Raiser.IsNil) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Raiser, (MethodDefinitionHandle)Map(unit, accessors.Raiser));
				foreach (var other in accessors.Others) builder.AddMethodSemantics(added, MethodSemanticsAttributes.Other, (MethodDefinitionHandle)Map(unit, other));
			}
		}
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
	private HashSet<CustomAttributeHandle> SharedAttributes()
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
					throw new UnitMergeException($"Part {unit.Index} has other {(target.Kind == HandleKind.AssemblyDefinition ? "assembly" : "module")} attributes than the first part.");
		}
		return [.. units[0].Md.CustomAttributes.Where(handle => units[0].Md.GetCustomAttribute(handle).Parent.Kind is HandleKind.AssemblyDefinition or HandleKind.ModuleDefinition)];
	}

	// An attribute constructor as its type's full name in its part, which a moved type keeps there, and its mapped signature.
	private string AttributeConstructor(Unit unit, EntityHandle constructor)
	{
		var md = unit.Md;
		string TypeName(EntityHandle type) => type.Kind switch
		{
			HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)type).Namespace) + "." + md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)type).Name),
			_ => MetadataTokens.GetToken(Map(unit, type)).ToString("X8", CultureInfo.InvariantCulture),
		};
		return constructor.Kind switch
		{
			HandleKind.MethodDefinition => TypeName(md.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()) + ":"
				+ MetadataTokens.GetHeapOffset(Signature(unit, md.GetMethodDefinition((MethodDefinitionHandle)constructor).Signature)),
			HandleKind.MemberReference => MetadataTokens.GetToken(Map(unit, constructor)).ToString("X8", CultureInfo.InvariantCulture),
			_ => throw new UnitMergeException($"Part {unit.Index} has an attribute constructor of kind {constructor.Kind}."),
		};
	}

	private void Attributes(Unit unit, HashSet<CustomAttributeHandle> shared)
	{
		foreach (var handle in unit.Md.CustomAttributes)
		{
			var attribute = unit.Md.GetCustomAttribute(handle);
			var parent = attribute.Parent.Kind switch
			{
				HandleKind.AssemblyDefinition or HandleKind.ModuleDefinition when unit.Index != 0 || !shared.Contains(handle) => default,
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
			if (written.Length != end - at) throw new UnitMergeException("A name in an attribute value changed its width.");
			written.CopyTo(bytes, at);
			at = end - 1;
		}
		return builder.GetOrAddBlob(bytes);
	}

	private void Constant(Unit unit, EntityHandle parent, ConstantHandle handle)
	{
		var constant = unit.Md.GetConstant(handle);
		var reader = unit.Md.GetBlobReader(constant.Value);
		object value = constant.TypeCode switch
		{
			ConstantTypeCode.Boolean => reader.ReadBoolean(),
			ConstantTypeCode.Char => reader.ReadChar(),
			ConstantTypeCode.SByte => reader.ReadSByte(),
			ConstantTypeCode.Byte => reader.ReadByte(),
			ConstantTypeCode.Int16 => reader.ReadInt16(),
			ConstantTypeCode.UInt16 => reader.ReadUInt16(),
			ConstantTypeCode.Int32 => reader.ReadInt32(),
			ConstantTypeCode.UInt32 => reader.ReadUInt32(),
			ConstantTypeCode.Int64 => reader.ReadInt64(),
			ConstantTypeCode.UInt64 => reader.ReadUInt64(),
			ConstantTypeCode.Single => reader.ReadSingle(),
			ConstantTypeCode.Double => reader.ReadDouble(),
			ConstantTypeCode.String => reader.ReadUTF16(reader.Length),
			ConstantTypeCode.NullReference => null,
			_ => throw new UnitMergeException($"Part {unit.Index} has a constant of type {constant.TypeCode}."),
		};
		if (constant.TypeCode == ConstantTypeCode.NullReference && reader.Length != 4)
			throw new UnitMergeException($"Part {unit.Index} has a malformed null constant.");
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

	private void CopySignature(Unit unit, ref BlobReader reader)
	{
		var header = reader.ReadByte();
		scratch.WriteByte(header);
		switch (header & 0x0F)
		{
			case 0x06 when header == 0x06:
				CopyType(unit, ref reader);
				return;
			case 0x07 when header == 0x07:
				for (var count = CopyInteger(ref reader); count > 0; count--) CopyType(unit, ref reader);
				return;
			case 0x0A when header == 0x0A:
				var arguments = CopyInteger(ref reader);
				if (arguments == 0) throw new UnitMergeException($"Part {unit.Index} has an empty instantiation.");
				for (; arguments > 0; arguments--) CopyType(unit, ref reader);
				return;
			case 0x08 when (header & ~0x20) == 0x08:
			case >= 0x00 and <= 0x05 when (header & 0x80) == 0 && (header & 0x40) == 0 && ((header & 0x10) == 0 || (header & 0x0F) == 0):
				if ((header & 0x10) != 0) CopyInteger(ref reader);
				var parameters = CopyInteger(ref reader);
				CopyType(unit, ref reader);
				for (var i = 0; i < parameters; i++) CopyType(unit, ref reader);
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

	private void CopyType(Unit unit, ref BlobReader reader)
	{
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
					CopyTypeHandle(unit, ref reader);
					continue;
				case 0x11 or 0x12:
					CopyTypeHandle(unit, ref reader);
					return;
				case 0x13 or 0x1E:
					CopyInteger(ref reader);
					return;
				case 0x1D:
					CopyType(unit, ref reader);
					return;
				case 0x1B:
					CopySignature(unit, ref reader);
					return;
				case 0x14:
					CopyType(unit, ref reader);
					CopyInteger(ref reader);
					for (var sizes = CopyInteger(ref reader); sizes > 0; sizes--) CopyInteger(ref reader);
					for (var bounds = CopyInteger(ref reader); bounds > 0; bounds--)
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
					for (var count = CopyInteger(ref reader); count > 0; count--) CopyType(unit, ref reader);
					return;
				default:
					throw new UnitMergeException($"Part {unit.Index} has a signature element of type 0x{code:X2}.");
			}
		}
	}

	private void CopyTypeHandle(Unit unit, ref BlobReader reader)
	{
		var handle = reader.ReadTypeHandle();
		if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference))
			throw new UnitMergeException($"Part {unit.Index} has a signature naming a {handle.Kind}.");
		scratch.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(Map(unit, handle)));
	}

	private static int Offset(Unit unit, int rva)
	{
		foreach (var section in unit.Pe.PEHeaders.SectionHeaders)
			if (rva >= section.VirtualAddress && rva < section.VirtualAddress + section.VirtualSize)
				return rva - section.VirtualAddress + section.PointerToRawData;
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
		throw new UnitMergeException($"Part {unit.Index} has field data of a size the merger cannot tell.");
	}

	// Copies a method body as it is and patches its tokens in place, as their width never changes. Bodies the compiler shares
	// stay shared.
	private int Body(Unit unit, int rva)
	{
		if (unit.Bodies.TryGetValue(rva, out var known)) return known;
		var source = unit.Image;
		var from = Offset(unit, rva);
		var first = source[from];
		int header, size, total;
		switch (first & 3)
		{
			case 2:
				header = 1;
				size = first >> 2;
				total = header + size;
				break;
			case 3:
				var flags = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(from));
				header = (flags >> 12) * 4;
				if (header != 12 || (flags & 0x0FFF & ~(0x3 | 0x8 | 0x10)) != 0)
					throw new UnitMergeException($"Part {unit.Index} has a method body header 0x{flags:X4}.");
				size = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(from + 4));
				total = header + size;
				if ((flags & 8) != 0)
					for (var more = true; more;)
					{
						total = (total + 3) & ~3;
						var kind = source[from + total];
						if ((kind & 0x3F) != 1) throw new UnitMergeException($"Part {unit.Index} has a method data section of kind 0x{kind:X2}.");
						total += (kind & 0x40) != 0 ? BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(from + total)) >>> 8 : source[from + total + 1];
						more = (kind & 0x80) != 0;
					}
				il.Align(4);
				break;
			default:
				throw new UnitMergeException($"Part {unit.Index} has a malformed method body.");
		}
		var at = il.Count;
		var body = new byte[total];
		Array.Copy(source, from, body, 0, total);
		if (header > 1)
		{
			if (BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8)) != 0) Patch(unit, body, 8);
			if ((body[0] & 8) != 0) PatchHandlers(unit, body, header + size);
		}
		PatchCode(unit, body, header, size);
		il.WriteBytes(body);
		unit.Bodies[rva] = at;
		return at;
	}

	private void PatchHandlers(Unit unit, byte[] body, int section)
	{
		while (true)
		{
			section = (section + 3) & ~3;
			var kind = body[section];
			var fat = (kind & 0x40) != 0;
			var length = fat ? BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(section)) >>> 8 : body[section + 1];
			var clause = fat ? 24 : 12;
			if ((length - 4) % clause != 0) throw new UnitMergeException($"Part {unit.Index} has a malformed exception section.");
			for (var at = section + 4; at + clause <= section + length; at += clause)
			{
				var flags = fat ? BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at)) : BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at));
				switch (flags)
				{
					case 0: Patch(unit, body, at + clause - 4); break;
					case 1 or 2 or 4: break;
					default: throw new UnitMergeException($"Part {unit.Index} has an exception clause of kind {flags}.");
				}
			}
			section += length;
			if ((kind & 0x80) == 0) return;
		}
	}

	// Operand kinds of one-byte opcodes: 0 none, 1 one byte, 2 four bytes, 3 eight bytes, 4 token, 5 string, 6 switch,
	// 7 a signature token, -1 not an opcode. Two-byte opcodes follow 0xFE.
	private static readonly sbyte[] oneByte = OneByteOperands();
	private static readonly sbyte[] twoByte =
	[
		0, 0, 0, 0, 0, 0, 4, 4, -1, 8, 8, 8, 8, 8, 8, 0,  // 0x00-0x0F: arglist..stloc, localloc
		-1, 0, 1, 0, 0, 4, 4, 0, 0, 1, 0, -1, 4, 0, 0,    // 0x10-0x1E: endfilter..readonly
	];

	private static sbyte[] OneByteOperands()
	{
		var kinds = new sbyte[256];
		Array.Fill(kinds, (sbyte)-1);
		void Set(int from, int to, sbyte kind) { for (var op = from; op <= to; op++) kinds[op] = kind; }
		Set(0x00, 0x0D, 0);   // nop, break, ldarg.0-3, ldloc.0-3, stloc.0-3
		Set(0x0E, 0x13, 1);   // ldarg.s, ldarga.s, starg.s, ldloc.s, ldloca.s, stloc.s
		Set(0x14, 0x1E, 0);   // ldnull, ldc.i4.m1-8
		Set(0x1F, 0x1F, 1);   // ldc.i4.s
		Set(0x20, 0x20, 2);   // ldc.i4
		Set(0x21, 0x21, 3);   // ldc.i8
		Set(0x22, 0x22, 2);   // ldc.r4
		Set(0x23, 0x23, 3);   // ldc.r8
		Set(0x25, 0x26, 0);   // dup, pop
		Set(0x27, 0x28, 4);   // jmp, call
		Set(0x29, 0x29, 7);   // calli
		Set(0x2A, 0x2A, 0);   // ret
		Set(0x2B, 0x37, 1);   // short branches
		Set(0x38, 0x44, 2);   // branches
		Set(0x45, 0x45, 6);   // switch
		Set(0x46, 0x6E, 0);   // ldind, stind, arithmetic, conversions
		Set(0x6F, 0x75, 4);   // callvirt, cpobj, ldobj, (ldstr below), newobj, castclass, isinst
		Set(0x72, 0x72, 5);   // ldstr
		Set(0x76, 0x76, 0);   // conv.r.un
		Set(0x79, 0x79, 4);   // unbox
		Set(0x7A, 0x7A, 0);   // throw
		Set(0x7B, 0x81, 4);   // field access, stobj
		Set(0x82, 0x8B, 0);   // conv.ovf.*.un
		Set(0x8C, 0x8D, 4);   // box, newarr
		Set(0x8E, 0x8E, 0);   // ldlen
		Set(0x8F, 0x8F, 4);   // ldelema
		Set(0x90, 0xA2, 0);   // ldelem.*, stelem.*
		Set(0xA3, 0xA5, 4);   // ldelem, stelem, unbox.any
		Set(0xB3, 0xBA, 0);   // conv.ovf.*
		Set(0xC2, 0xC2, 4);   // refanyval
		Set(0xC3, 0xC3, 0);   // ckfinite
		Set(0xC6, 0xC6, 4);   // mkrefany
		Set(0xD0, 0xD0, 4);   // ldtoken
		Set(0xD1, 0xDC, 0);   // conversions, checked arithmetic, endfinally
		Set(0xDD, 0xDD, 2);   // leave
		Set(0xDE, 0xDE, 1);   // leave.s
		Set(0xDF, 0xE0, 0);   // stind.i, conv.u
		return kinds;
	}

	private void PatchCode(Unit unit, byte[] body, int start, int size)
	{
		var end = start + size;
		for (var at = start; at < end;)
		{
			int kind;
			var op = body[at++];
			if (op == 0xFE)
			{
				if (at >= end) throw new UnitMergeException($"Part {unit.Index} has a truncated opcode.");
				var second = body[at++];
				kind = second < twoByte.Length ? twoByte[second] : -1;
				// The two-byte operands of local and argument opcodes.
				if (kind == 8) { at += 2; continue; }
			}
			else
				kind = oneByte[op];
			switch (kind)
			{
				case 0: break;
				case 1: at += 1; break;
				case 2: at += 4; break;
				case 3: at += 8; break;
				case 4 or 7:
					var token = MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at)));
					if (kind == 7 && token.Kind != HandleKind.StandaloneSignature || kind == 4 && token.Kind is HandleKind.StandaloneSignature)
						throw new UnitMergeException($"Part {unit.Index} has a token of the wrong kind for its opcode.");
					Patch(unit, body, at);
					at += 4;
					break;
				case 5:
					PatchString(unit, body, at);
					at += 4;
					break;
				case 6:
					at += 4 + 4 * BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at));
					break;
				default:
					throw new UnitMergeException($"Part {unit.Index} has an opcode the merger does not know: 0x{op:X2}.");
			}
			if (at > end) throw new UnitMergeException($"Part {unit.Index} has an instruction past the end of its body.");
		}
	}

	private void Patch(Unit unit, byte[] body, int at)
	{
		var token = MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at)));
		if (token.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification or HandleKind.FieldDefinition
			or HandleKind.MethodDefinition or HandleKind.MemberReference or HandleKind.MethodSpecification or HandleKind.StandaloneSignature))
			throw new UnitMergeException($"Part {unit.Index} has an IL token of kind {token.Kind}.");
		BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(at), MetadataTokens.GetToken(Map(unit, token)));
	}

	private void PatchString(Unit unit, byte[] body, int at)
	{
		var token = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at));
		if (token >>> 24 != 0x70) throw new UnitMergeException($"Part {unit.Index} has ldstr without a string token.");
		var offset = token & 0xFFFFFF;
		if (unit.UserStrings[offset].IsNil)
			unit.UserStrings[offset] = builder.GetOrAddUserString(unit.Md.GetUserString(MetadataTokens.UserStringHandle(offset)));
		var merged = MetadataTokens.GetHeapOffset(unit.UserStrings[offset]);
		if (merged > 0xFFFFFF) throw new UnitMergeException("The parts' string literals exceed what one assembly can hold.");
		BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(at), 0x70000000 | merged);
	}
}
