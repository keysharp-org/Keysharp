using System.Text.Json.Serialization;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// One canonical compiled unit: an immutable code image and the descriptor that binds it. Equal content has one
/// record wherever it is used; the instances of a <see cref="CompiledUnitGraph"/> carry per-execution data.
/// </summary>
public sealed record CompiledUnit
{
	public byte[] CodeImage { get; init; } = Array.Empty<byte>();
	public UnitDescriptor Descriptor { get; init; } = new();
}

/// <summary>
/// What a unit's code is and what its modules need, whichever role it is used in. It names no application, entry
/// point or other unit of a graph except through its dependency slots.
/// </summary>
public sealed record UnitDescriptor
{
	/// <summary>The unit format this build writes and reads.</summary>
	public const int CurrentFormatVersion = 2;
	public int FormatVersion { get; init; } = CurrentFormatVersion;
	public string CreatorVersion { get; init; } = "";
	public string CodeId { get; init; } = "";
	public string CodeImageHash { get; init; } = "";
	/// <summary>
	/// What code compiled against the unit can observe: its module interfaces and the public metadata of its image. An
	/// importer's CodeId includes this rather than the unit's CodeId, so an edit that leaves it unchanged rebuilds only
	/// the unit itself.
	/// </summary>
	public string InterfaceId { get; init; } = "";
	/// <summary>The id the unit's assembly is named by, which its importers reference: the hash of its module interfaces,
	/// so an edit that keeps them keeps the name its importers were compiled against.</summary>
	public string NameId { get; init; } = "";
	/// <summary>The type holding the unit's modules and its shared script and site base.</summary>
	public string ProgramTypeName { get; init; } = "Keysharp.CompiledMain.Program";
	public ImmutableArray<CompiledModuleInterface> Modules { get; init; } = [];
	[JsonIgnore]
	public string[] ModuleTypeNames => Modules.Select(module => module.Address.TypeName).ToArray();
	/// <summary>The sites the code addresses, site zero included. An instance's metadata covers them and may add the
	/// locations only its warnings name.</summary>
	public int SourceSiteCount { get; init; }
	/// <summary>Dependency slots 0..n-1, in slot order, each with the ids its instance's unit must have.</summary>
	public UnitDependency[] Dependencies { get; init; } = Array.Empty<UnitDependency>();
	/// <summary>The capability requirements its modules declare, checked once <c>#Startup</c> has run.</summary>
	public string[] Capabilities { get; init; } = Array.Empty<string>();
	/// <summary>Its code makes the script persistent: a hotkey, a hotstring or <c>#Persistent</c>.</summary>
	public bool IsPersistent { get; init; }
	/// <summary>Its program class holds an operator manifest for its classes, registered before <c>#Startup</c>.</summary>
	public bool HasOperators { get; init; }
	/// <summary>The scripting components its code calls at run time, such as the parser for <c>Ks.ValidateScript</c>. An
	/// application deploys those of every unit of its graph, imported artifacts included.</summary>
	public string[] RequiredComponents { get; init; } = Array.Empty<string>();
	/// <summary>The package providers its code loads packages through at run time.</summary>
	public string[] RequiredProviders { get; init; } = Array.Empty<string>();
}

/// <summary>
/// A dependency slot: the InterfaceId its instance's unit must have and the NameId the code references it by and, for
/// each of that unit's own slots in order, the slot of this unit bound to the same instance. The code was compiled and
/// hashed against that sharing, so a graph must bind it exactly; equal ids alone do not tell separate instances apart.
/// </summary>
public sealed record UnitDependency(int Slot, string InterfaceId, string NameId, int[] Slots);

/// <summary>A module of a graph: the instance holding it and its slot in that instance's unit.</summary>
public sealed record GraphModuleReference(int InstanceIndex, int ModuleSlot);

/// <summary>
/// How the application a graph was compiled for starts it. <see cref="Entry"/> is the module a run enters and an
/// import of the artifact exposes. Each phase lists its modules in the order it runs them: those with a
/// <c>#Startup</c> section, those whose generated declarations register, and every auto-execute section, which runs
/// in the auto-execute thread itself for the modules in <see cref="ScriptThread"/> and in a thread of its own for the
/// others. A host that imports the artifact runs these modules through its own schedule instead.
/// </summary>
public sealed record GraphSchedule
{
	public GraphModuleReference Entry { get; init; }
	public GraphModuleReference[] Startup { get; init; } = Array.Empty<GraphModuleReference>();
	public GraphModuleReference[] Declarations { get; init; } = Array.Empty<GraphModuleReference>();
	public GraphModuleReference[] AutoExecute { get; init; } = Array.Empty<GraphModuleReference>();
	public GraphModuleReference[] ScriptThread { get; init; } = Array.Empty<GraphModuleReference>();
}

/// <summary>
/// The application a graph was compiled as: its identity, its launch data and how its startup reports errors. None
/// of it is part of a unit. <see cref="Resources"/> holds the application's icons, files and package manifest; a
/// single-file artifact carries them in its bootstrap assembly instead.
/// </summary>
public sealed record ApplicationMetadata
{
	public string Name { get; init; } = "";
	/// <summary>Compiled for this run from source rather than written as an artifact.</summary>
	public bool IsSourceRun { get; init; }
	public bool IsStdin { get; init; }
	public string ScriptPath { get; init; }
	public string StartupName { get; init; }
	/// <summary><c>#ErrorStdOut</c> applies from launch, before any <c>#Startup</c>.</summary>
	public bool ErrorStdOut { get; init; }
	/// <summary><c>#ErrorStdOut</c> preceded the first capability requirement.</summary>
	public bool CapabilityErrorStdOut { get; init; }
	/// <summary>The application declares packages, which load before auto-execution.</summary>
	public bool LoadPackages { get; init; }
	/// <summary>The mode of a warning that is "On": the last lone <c>#Warn Mode</c> the program loaded, or MsgBox.</summary>
	public string WarningMode { get; init; } = "MsgBox";
	/// <summary>The application's <c>#App</c> manifest in the binary form the runtime reads, or null without one.</summary>
	public byte[] Manifest { get; init; }
	[JsonIgnore]
	public IReadOnlyDictionary<string, byte[]> Resources { get; init; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);
}

/// <summary>
/// One independent use of a canonical unit. <see cref="Bindings"/> gives, for each dependency slot in slot order, the index
/// of the instance it binds, which always precedes this one. Instances with equal CodeIds keep separate state.
/// </summary>
public sealed record UnitInstance
{
	public string CodeId { get; init; } = "";
	public int[] Bindings { get; init; } = Array.Empty<int>();
	/// <summary>
	/// Whose embedded files the instance's code installs: -1 for the application's, otherwise an entry of
	/// <see cref="CompiledUnitGraph.AssetScopes"/>, the files of the compiled artifact the instance was imported from.
	/// </summary>
	public int AssetScope { get; init; } = -1;
	public SourceMetadata Source { get; init; } = new();
}

/// <summary>
/// A flat dependency graph: canonical units, one per CodeId, their instances in dependency order, and the schedule
/// and application metadata of the application it was compiled for.
/// </summary>
public sealed record CompiledUnitGraph
{
	public CompiledUnit[] Units { get; init; } = Array.Empty<CompiledUnit>();
	public UnitInstance[] Instances { get; init; } = Array.Empty<UnitInstance>();
	public GraphSchedule Schedule { get; init; } = new();
	public ApplicationMetadata Application { get; init; } = new();
	/// <summary>The embedded files of each imported artifact whose instances the graph holds, by resource name. Unlike the
	/// application's resources they travel inside the graph, so a bundle needs none of its original artifacts.</summary>
	[JsonIgnore]
	public IReadOnlyList<IReadOnlyDictionary<string, byte[]>> AssetScopes { get; init; } = Array.Empty<IReadOnlyDictionary<string, byte[]>>();

	/// <summary>The instance holding the entry module.</summary>
	[JsonIgnore]
	public UnitInstance EntryInstance => Instances[Schedule.Entry.InstanceIndex];
	[JsonIgnore]
	public CompiledUnit EntryUnit => GetUnit(EntryInstance.CodeId);

	public CompiledUnit GetUnit(string codeId) => Array.Find(Units, unit => unit.Descriptor.CodeId == codeId)
		?? throw new InvalidDataException($"The compiled graph has no unit {codeId}.");
}

/// <summary>Locations and presentation data of one instance, independent of the reusable image.</summary>
public sealed record SourceMetadata
{
	public string CodeId { get; init; } = "";
	public SourceFile[] Files { get; init; } = Array.Empty<SourceFile>();
	/// <summary>For each source group of the instance, in its canonical order, the index of the group's root file in
	/// <see cref="Files"/>. Other files are includes.</summary>
	public int[] GroupFiles { get; init; } = Array.Empty<int>();
	public SourceSite[] Sites { get; init; } = new SourceSite[1];
	public SourceWarning[] Warnings { get; init; } = Array.Empty<SourceWarning>();
	public ModuleSourceName[] ModuleNames { get; init; } = Array.Empty<ModuleSourceName>();
	public SourceDllLoad[] DllLoads { get; init; } = Array.Empty<SourceDllLoad>();
	/// <summary>The #Warn settings of the instance's modules that differ from the defaults.</summary>
	public SourceWarningSettings[] WarningSettings { get; init; } = Array.Empty<SourceWarningSettings>();
	/// <summary>The names each of the instance's modules imports, for dynamic lookup.</summary>
	public SourceImportTable[] ImportTables { get; init; } = Array.Empty<SourceImportTable>();
}

public sealed record SourceFile
{
	public string Name { get; init; } = "";
	/// <summary>Empty for the application's main script, at its runtime path; otherwise an absolute or artifact-relative path.</summary>
	public string LineFile { get; init; } = "";
	public string Text { get; init; }
}

public readonly record struct SourceSite(int FileIndex, int Line, int Column);
public sealed record SourceWarning
{
	public string Mode { get; init; } = "";
	public string Message { get; init; } = "";
	public int Site { get; init; }
}

/// <summary>One module's #Warn settings, each "Off", "On" or a mode, which a run-time import that reopens it starts from.</summary>
public sealed record SourceWarningSettings
{
	public string TypeName { get; init; } = "";
	public string VarUnset { get; init; } = "";
	public string Unreachable { get; init; } = "";
	public string LocalSameAsGlobal { get; init; } = "";
	public string NamedArg { get; init; } = "";
	public string Experimental { get; init; } = "";
}

/// <summary>One module's import table, encoded as <c>CompiledImportTable</c> writes it.</summary>
public sealed record SourceImportTable
{
	public string TypeName { get; init; } = "";
	public byte[] Data { get; init; }
}

public sealed record ModuleSourceName
{
	public string TypeName { get; init; } = "";
	public string Name { get; init; } = "";
}

public sealed record SourceDllLoad
{
	public string Path { get; init; } = "";
	public bool IgnoreMissing { get; init; }
	public string Directory { get; init; }
	public int Site { get; init; }
}
