using System.Text.Json.Serialization;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// One canonical compiled unit: an immutable code image and the descriptor that binds it. Equal content has one
/// record wherever it is used; the instances of a <see cref="CompiledUnitGraph"/> carry per-execution data. The unit
/// whose code is the assembly carrying the graph, a program's own, has no image of its own here.
/// </summary>
public sealed record CompiledUnit
{
	public byte[] CodeImage { get; init; } = Array.Empty<byte>();
	public UnitDescriptor Descriptor { get; init; } = new();
	/// <summary>Whether the unit's code is the assembly that carries its graph.</summary>
	[JsonIgnore]
	public bool IsCarrier => CodeImage.Length == 0 && !InMergedImage;
	/// <summary>Whether the unit came without its image, as every instance of it loads from a merged image: a run's graph
	/// from the daemon carries only the merged one (D18).</summary>
	[JsonIgnore]
	public bool InMergedImage { get; internal init; }
	/// <summary>
	/// Where bytes were cut out of <see cref="CodeImage"/>, which loading reads back as zeros: an imported program's own file
	/// is carried without the data of its managed resources (D24), which hold what that program carries itself.
	/// </summary>
	public int GapOffset { get; init; }
	public int GapLength { get; init; }

	/// <summary>The image to link and load: <see cref="CodeImage"/> with its gap filled with zeros.</summary>
	public byte[] LoadImage()
	{
		if (GapLength == 0) return CodeImage;
		var image = new byte[CodeImage.Length + GapLength];
		CodeImage.AsSpan(0, GapOffset).CopyTo(image);
		CodeImage.AsSpan(GapOffset).CopyTo(image.AsSpan(GapOffset + GapLength));
		return image;
	}
}

/// <summary>
/// What a unit's code is and what its modules need, whichever role it is used in. It names no application, entry
/// point or other unit of a graph except through its dependency slots.
/// </summary>
public sealed record UnitDescriptor
{
	public string CreatorVersion { get; init; } = "";
	/// <summary>The unit's key: the build, its files' token streams and surfaces, and how its slots are filled, which name no
	/// path (D10). Its image is a function of it, and its first bytes are the vocabulary of the image's placeholder names
	/// (<see cref="UnitNames"/>).</summary>
	public string Key { get; init; } = "";
	/// <summary>The unit's key with what this descriptor adds for the program it is compiled in: its modules' interfaces,
	/// which binding describes. Units of a graph are one per CodeId.</summary>
	public string CodeId { get; init; } = "";
	/// <summary>The unit's modules. Each address's type name is below the instance's namespace, which loading gives.</summary>
	public ImmutableArray<CompiledModuleInterface> Modules { get; init; } = [];
	[JsonIgnore]
	public string[] ModuleTypeNames => Modules.Select(module => module.Address.TypeName).ToArray();
	/// <summary>The sites the code addresses, site zero included. An instance's metadata covers them and may add the
	/// locations only its warnings name.</summary>
	public int SourceSiteCount { get; init; }
	/// <summary>The number of dependency slots, which an instance binds in order.</summary>
	public int SlotCount { get; init; }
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
	[JsonIgnore]
	public ulong Vocabulary => UnitNames.Vocabulary(Key);
}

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
/// compiled program carries them in its own assembly instead.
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
/// of the instance it binds, which may come before or after it, as a cycle of imports binds both ways. Instances with
/// equal CodeIds keep separate state.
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
/// A program's graph: canonical units, one per CodeId, their instances, and the schedule and application metadata of
/// the application it was compiled for.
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
	/// <summary>The images that hold several instances' code, which load as one assembly each (D18). An instance is in at
	/// most one; every other instance loads its unit's image.</summary>
	public MergedImage[] Merged { get; init; } = Array.Empty<MergedImage>();

	/// <summary>The instance holding the entry module.</summary>
	[JsonIgnore]
	public UnitInstance EntryInstance => Instances[Schedule.Entry.InstanceIndex];
	[JsonIgnore]
	public CompiledUnit EntryUnit => GetUnit(EntryInstance.CodeId);

	public CompiledUnit GetUnit(string codeId) => Array.Find(Units, unit => unit.Descriptor.CodeId == codeId)
		?? throw new InvalidDataException($"The compiled graph has no unit {codeId}.");
}

/// <summary>
/// The code of several instances merged from their units' images into one canonical image of its own vocabulary (D18),
/// which links as a unit does. Its dependency slots bind <see cref="Dependencies"/>, the instances outside it that its
/// code binds, and then <see cref="Instances"/>, whose types keep a namespace each in its one assembly.
/// </summary>
public sealed record MergedImage
{
	public string CodeId { get; init; } = "";
	public byte[] CodeImage { get; init; } = Array.Empty<byte>();
	public int[] Instances { get; init; } = Array.Empty<int>();
	public int[] Dependencies { get; init; } = Array.Empty<int>();
	[JsonIgnore]
	public ulong Vocabulary => UnitNames.Vocabulary(CodeId);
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
	public int Site { get; init; }
}
