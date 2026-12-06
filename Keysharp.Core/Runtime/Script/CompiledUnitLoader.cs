using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Keysharp.Builtins;
using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;

namespace Keysharp.Runtime;

public static class CompiledUnitLoader
{
	private static readonly ConditionalWeakTable<Assembly, ScriptUnits> registrations = new();
	// The units a failed load left loaded, which no program will register.
	private static readonly ConditionalWeakTable<Assembly, object> abandoned = new();

	/// <summary>Whether a run's units are merged before they load, which only tests set: null leaves it to the planner's
	/// rule for the platform. It is here because a run-time import compiles in the compiler component's own copy.</summary>
	internal static bool? MergingOverride { get; set; }

	/// <summary>Whether a program loads into a context that can be unloaded, which only tests set: they load hundreds of
	/// programs into one process. A script's process ends with its program, and collectible code reaches its statics
	/// more slowly.</summary>
	internal static bool UnloadablePrograms { get; set; }

	/// <summary>
	/// Unloads the program of a script that has ended, which was loaded while <see cref="UnloadablePrograms"/> was set; it is
	/// collected once nothing refers to it. The runtime's caches are keyed by the types and members they describe so that a
	/// lookup is one probe, which holds a program in memory; what they hold of collectible code is dropped here instead of
	/// being held weakly. Any other program ends with its process, and nothing is done for it.
	/// </summary>
	internal static void Unload(ScriptUnits units)
	{
		if (units.Context is not ProgramLoadContext { IsCollectible: true } context) return;
		Keysharp.Internals.Invoke.MethodPropertyHolder.ForgetCollectible();
		Keysharp.Internals.Invoke.FastCtor.ForgetCollectible();
		ModuleData.ForgetCollectible();
		Keysharp.Builtins.TypeResolver.ForgetCollectible();
		context.Unload();
	}

	/// <summary>
	/// Validates a graph compiled for a run, which no assembly carries, loads every instance into a new context of the
	/// program's own and registers their metadata. Returns the assembly of the instance holding the entry module. Nothing
	/// in the graph is initialized or run here.
	/// </summary>
	public static Assembly Load(CompiledUnitGraph graph, bool? isCompiled = null)
	{
		CompiledUnitFormat.Validate(graph);
		return LoadProgram(graph, null, isCompiled);
	}

	/// <summary>
	/// Loads a program. <paramref name="carrier"/> is the assembly carrying the graph, whose context the program shares:
	/// its slots bind instances under the names it was written with. Every other instance gets a name of its own.
	/// </summary>
	private static Assembly LoadProgram(CompiledUnitGraph graph, Assembly carrier, bool? isCompiled)
	{
		var units = UnitsOf(graph);
		var context = carrier == null ? new ProgramLoadContext() : ContextOf(carrier);
		var identities = new UnitLinker.Identity[graph.Instances.Length];
		var carried = System.Array.FindIndex(units, unit => unit.IsCarrier);
		if (carried >= 0)
		{
			if (carrier == null)
				throw new InvalidDataException("The compiled graph describes its carrying assembly, which is missing.");
			var vocabulary = units[carried].Descriptor.Vocabulary;
			// A transpiled project's code keeps the namespace its users edit, which no unit links.
			var ns = UnitNames.NamespacePlaceholder(vocabulary, 0);
			if (carrier.GetType(ns + "." + Keywords.MainClassName) == null) ns = Keywords.MainNamespaceName;
			identities[carried] = new(carrier.GetName().Name, ns);
			var bindings = graph.Instances[carried].Bindings;
			for (var slot = 0; slot < bindings.Length; slot++)
				identities[bindings[slot]] = new(UnitNames.AssemblyPlaceholder(vocabulary, slot + 1), UnitNames.NamespacePlaceholder(vocabulary, slot + 1));
			UnitNames.Reserve(identities.Where(identity => identity.AssemblyName != null).SelectMany(identity => new[] { identity.AssemblyName, identity.Namespace }));
		}
		var phase = LaunchDiagnostics.Start();
		Name(graph, identities, 0);
		var loading = new List<Assembly>();
		try
		{
			var assemblies = LoadInstances(graph, units, context, identities, 0, carried >= 0 ? carrier : null, [], loading);
			LaunchDiagnostics.End("client-assemblies", phase);
			phase = LaunchDiagnostics.Start();
			var fromSource = carrier == null && graph.Application.IsSourceRun;
			var registry = new ScriptUnits(graph, units, assemblies, identities, context, carrier,
				isCompiled ?? (fromSource ? false : Accessors.IsCompiledHost(carrier)), fromSource);
			LaunchDiagnostics.End("client-registry", phase);
			foreach (var assembly in assemblies.Distinct())
				registrations.AddOrUpdate(assembly, registry);
			return registry.EntryAssembly;
		}
		finally
		{
			Abandon(loading);
		}
	}

	private static void Abandon(List<Assembly> loaded)
	{
		foreach (var assembly in loaded)
			if (!registrations.TryGetValue(assembly, out _))
				abandoned.AddOrUpdate(assembly, null);
	}

	// A name for each instance from the one it is named after, from `first` on, which no assembly of the process has had.
	// The instances of a merged image share its assembly's name, and each keeps a namespace of its own.
	private static void Name(CompiledUnitGraph graph, UnitLinker.Identity[] identities, int first)
	{
		string Logical(int index)
		{
			var source = graph.Instances[index].Source;
			return source.GroupFiles.Length != 0 ? source.Files[source.GroupFiles[0]].Name : graph.Instances[index].CodeId;
		}
		foreach (var merged in graph.Merged)
		{
			if (merged.Instances[0] < first) continue;
			// Named after its first file rather than its code, so that an instance outside it, which binds it by name, links
			// to the same bytes while its own code is unchanged: loading bytes not loaded before costs far more on Windows.
			var assembly = UnitNames.NewInstanceName("merged:" + Logical(merged.Instances[0]));
			foreach (var index in merged.Instances)
				identities[index] = new(assembly, UnitNames.NewInstanceName(Logical(index)));
		}
		for (var index = first; index < identities.Length; index++)
		{
			if (identities[index].AssemblyName != null) continue;
			var name = UnitNames.NewInstanceName(Logical(index));
			identities[index] = new(name, name);
		}
	}

	/// <summary>
	/// Loads what an import's graph adds to the running graph of <paramref name="registry"/>, or returns null with the
	/// reason in <paramref name="error"/>. The graph starts with the instances the registry has loaded, at their places,
	/// which its new instances bind to under the names they were loaded with. Nothing in them is initialized or run here.
	/// A failed code load or resolution sets <paramref name="retry"/> so the caller can request a fresh image.
	/// </summary>
	internal static ScriptUnits.Added LoadImport(ScriptUnits registry, CompiledUnitGraph graph, out string error, out bool retry)
	{
		retry = false;
		var loaded = registry.LoadedInstances;
		// A graph that does not start with the loaded instances as they are cannot be added to them.
		for (var index = 0; index < loaded.Length; index++)
			if (index >= graph.Instances.Length || graph.Instances[index].CodeId != loaded[index].Descriptor.CodeId
				|| graph.Instances[index].ImportScope != loaded[index].ImportScope
				|| !graph.Instances[index].Bindings.AsSpan().SequenceEqual(loaded[index].Bindings))
			{
				var source = loaded[index].Source;
				var file = source.GroupFiles.Length != 0 && source.Files[source.GroupFiles[0]].Name is { Length: > 0 } name && name != "*"
					? Path.GetFileName(name) : "the script";
				error = $"Module.Import: {file} changed since the script started, so nothing can be imported into it.";
				return null;
			}
		var loading = new List<Assembly>();
		var loadingCode = false;
		try
		{
			var units = UnitsOf(graph);
			if (graph.Application.Resources.TryGetValue(PackageManifest.ResourceName, out var manifest))
			{
				using var stream = new MemoryStream(manifest, writable: false);
				if (!NuGetPackageLoader.TryLoad(stream, registry.ArtifactOwner, out var failure, "Module.Import"))
				{
					error = failure;
					return null;
				}
			}
			var identities = new UnitLinker.Identity[graph.Instances.Length];
			for (var index = 0; index < loaded.Length; index++)
				identities[index] = loaded[index].Identity;
			Name(graph, identities, loaded.Length);
			loadingCode = true;
			var assemblies = LoadInstances(graph, units, registry.Context, identities, loaded.Length, null, registry.Assemblies, loading);
			loadingCode = false;
			error = null;
			return registry.Add(graph, units, assemblies, identities, loaded.Length, out retry);
		}
		catch (Exception e) when (e is InvalidDataException or TypeLoadException or BadImageFormatException or InvalidOperationException
			or IndexOutOfRangeException or IOException or ArgumentException or OverflowException)
		{
			retry |= loadingCode;
			error = "Module.Import: " + e.Message;
			return null;
		}
		finally
		{
			Abandon(loading);
		}
	}

	private static CompiledUnit[] UnitsOf(CompiledUnitGraph graph)
	{
		var units = graph.Units.ToDictionary(unit => unit.Descriptor.CodeId, StringComparer.Ordinal);
		return [.. graph.Instances.Select(instance => units.TryGetValue(instance.CodeId, out var unit) ? unit
			: throw new InvalidDataException($"The compiled graph has no unit {instance.CodeId}."))];
	}

	// Links and loads the instances from `first` on into the program's context; the carrier is loaded already. Every one is
	// loaded before any type of them is resolved, so the references between them bind by name in any order. Each assembly
	// loaded is added to `loading` as it is.
	private static Assembly[] LoadInstances(CompiledUnitGraph graph, CompiledUnit[] units, AssemblyLoadContext context,
		UnitLinker.Identity[] identities, int first, Assembly carrier, Assembly[] loaded, List<Assembly> loading)
	{
		var assemblies = new Assembly[graph.Instances.Length];
		loaded.CopyTo(assemblies, 0);
		// A merged image is linked as a unit whose slots bind the instances outside it and then those it holds.
		foreach (var merged in graph.Merged)
		{
			var added = 0;
			foreach (var index in merged.Instances)
				if (index >= first) added++;
			if (added == 0) continue;
			if (added != merged.Instances.Length)
				throw new InvalidDataException("A merged image holds instances that are loaded already.");
			var slots = new UnitLinker.Identity[merged.Dependencies.Length + merged.Instances.Length];
			for (var slot = 0; slot < merged.Dependencies.Length; slot++)
				slots[slot] = identities[merged.Dependencies[slot]];
			for (var held = 0; held < merged.Instances.Length; held++)
				slots[merged.Dependencies.Length + held] = identities[merged.Instances[held]];
			var name = identities[merged.Instances[0]].AssemblyName;
			var linked = UnitLinker.Link(merged.CodeImage, merged.Vocabulary, new(name, name), slots);
			using var stream = new MemoryStream(linked, writable: false);
			var assembly = context.LoadFromStream(stream);
			loading.Add(assembly);
			foreach (var index in merged.Instances)
				assemblies[index] = assembly;
		}
		for (var index = first; index < assemblies.Length; index++)
		{
			if (assemblies[index] != null) continue;
			if (units[index].IsCarrier)
			{
				assemblies[index] = carrier ?? throw new InvalidDataException("A run-time import cannot carry its own program.");
				continue;
			}
			var slots = new UnitLinker.Identity[graph.Instances[index].Bindings.Length];
			for (var slot = 0; slot < slots.Length; slot++)
				slots[slot] = identities[graph.Instances[index].Bindings[slot]];
			var linked = UnitLinker.Link(units[index].Image(), units[index].Descriptor.Vocabulary, identities[index], slots);
			using var stream = new MemoryStream(linked, writable: false);
			loading.Add(assemblies[index] = context.LoadFromStream(stream));
		}
		return assemblies;
	}

	/// <summary>The context a program shares with the assembly carrying it, which finds the host's assemblies as a unit's does.</summary>
	private static AssemblyLoadContext ContextOf(Assembly carrier)
	{
		var context = AssemblyLoadContext.GetLoadContext(carrier) ?? AssemblyLoadContext.Default;
		if (context is not ProgramLoadContext && context != AssemblyLoadContext.Default && context != AssemblyLoadContext.GetLoadContext(typeof(Script).Assembly))
		{
			context.Resolving += (_, name) => ProgramLoadContext.ResolveShared(name);
			context.ResolvingUnmanagedDll += ProgramLoadContext.ResolveNative;
		}
		return context;
	}

	internal static void WriteRuntimeGraph(Stream stream, CompiledUnitGraph graph)
	{
		var phase = LaunchDiagnostics.Start();
		CompiledUnitFormat.Write(stream, graph);
		LaunchDiagnostics.End("reply-write", phase);
	}

	/// <summary>An owned graph, read from a carrier or built in this process; its arrays never escape into caller code.</summary>
	internal sealed class Snapshot
	{
		private readonly CompiledUnitGraph graph;
		private Snapshot(CompiledUnitGraph graph) => this.graph = graph;
		internal static Snapshot Read(Stream stream)
		{
			var phase = LaunchDiagnostics.Start();
			var snapshot = new Snapshot(CompiledUnitFormat.Read(stream, skipInterfaces: true));
			LaunchDiagnostics.End("receive-decode-validate", phase);
			return snapshot;
		}
		internal static Snapshot FromGraph(CompiledUnitGraph graph) => graph == null ? null : new(graph);
		internal string ScriptPath => graph.Application.ScriptPath;
		internal long CodeBytes
		{
			get
			{
				if (graph.Merged.Length == 0) return graph.Units.Sum(unit => (long)unit.CodeImage.Length);
				// A local graph keeps original images that writing replaces with merged code.
				var merged = graph.Merged.SelectMany(image => image.Instances).ToHashSet();
				var held = graph.Instances.Select(instance => instance.CodeId).ToHashSet(StringComparer.Ordinal);
				for (var index = 0; index < graph.Instances.Length; index++)
					if (!merged.Contains(index)) held.Remove(graph.Instances[index].CodeId);
				return graph.Units.Where(unit => !held.Contains(unit.Descriptor.CodeId)).Sum(unit => (long)unit.CodeImage.Length)
					+ graph.Merged.Sum(image => (long)image.CodeImage.Length);
			}
		}
		internal Assembly Load(bool? isCompiled = null) => LoadProgram(graph, null, isCompiled);
		internal void Write(Stream stream) => WriteRuntimeGraph(stream, graph);
	}

	/// <summary>
	/// Runs the application of the graph <see cref="Load"/> returned <paramref name="entry"/> for: creates its one
	/// script, applies its launch data and runs the three startup phases across the whole graph. Returns the exit code.
	/// </summary>
	public static int Execute(Assembly entry, string[] args) => registrations.TryGetValue(entry, out var units)
		? units.Run(args) : throw new InvalidOperationException("The assembly has no compiled-unit registration.");

	/// <summary>
	/// Runs a compiled program: <paramref name="program"/> is its assembly, already loaded, which carries the metadata its
	/// code was lowered with and the units it binds. A .cks, .dll and executable that Keysharp wrote and a program built from
	/// a transpiled C# project all start here. Its startup type must not be the program type, whose fields read this
	/// registration when they initialize.
	/// </summary>
	public static int RunProgram(Assembly program, string[] args)
	{
		Assembly entry;
		try { entry = LoadCompiled(program); }
		// A program this runtime cannot load is reported as the launcher reports a .cks it cannot load.
		catch (Exception error) when (error is InvalidDataException or BadImageFormatException or EndOfStreamException or FileLoadException or TypeLoadException)
		{
			return Runner.Message($"Loading the compiled script failed.\n\n{error.GetType().Name}: {error.Message}", true);
		}
		return Execute(entry, args);
	}

	/// <summary>
	/// Runs a program compiled outside Keysharp without metadata, such as Keysharp.OutputTest, from the graph
	/// <see cref="DescribeProgram"/> gives it. As with a transpiled project, the caller is not the program type.
	/// </summary>
	public static int RunProgram(Type program, string[] args)
	{
		var graph = DescribeProgram(program);
		if (graph.Schedule.Entry == null)
			throw new InvalidOperationException($"{program.FullName} has no module to run.");
		var registry = AsOneInstance(program, graph, isCompiled: null);
		registrations.AddOrUpdate(program.Assembly, registry);
		ScriptExecutionState.Assembly = program.Assembly;
		return Execute(program.Assembly, args);
	}

	/// <summary>Loads what a compiled program's assembly carries and returns the assembly of its entry module.</summary>
	internal static Assembly LoadCompiled(Assembly compiled, bool? isCompiled = null)
	{
		using var stream = compiled.GetManifestResourceStream(CompiledUnitFormat.ResourceName)
			?? throw new InvalidDataException("The compiled script has no supported compiled-unit record. Recompile it with this version of Keysharp.");
		var graph = CompiledUnitFormat.Decode(stream, skipInterfaces: true);
		_ = CompiledUnitFormat.Validate(graph, IsTranspiledProject(compiled, graph));
		return ScriptExecutionState.Assembly = LoadProgram(graph, compiled, isCompiled);
	}

	/// <summary>
	/// Whether a program's assembly was built from a transpiled C# project: its one unit is the assembly itself, whose code
	/// is in the namespace the project keeps, where a linked unit's is under a placeholder. All of its code was then built
	/// against this runtime, which is what lets it accept the metadata of an earlier release.
	/// </summary>
	private static bool IsTranspiledProject(Assembly carrier, CompiledUnitGraph graph) =>
		graph.Units is [{ IsCarrier: true }] && carrier.GetType(Keywords.MainNamespaceName + "." + Keywords.MainClassName) != null;

	private static ScriptUnits AsOneInstance(Type program, CompiledUnitGraph graph, bool? isCompiled) =>
		new(graph, UnitsOf(graph), [program.Assembly], [new(program.Assembly.GetName().Name, program.Namespace)],
			AssemblyLoadContext.GetLoadContext(program.Assembly), program.Assembly, isCompiled, isSourceExecution: false, host: program);

	/// <summary>
	/// The graph of code compiled outside Keysharp without metadata, a hand-written program or the C# host of a script:
	/// one instance holding the public modules nested in <paramref name="program"/>. A host usually has none and nothing
	/// to run. A program enters its main module, else its first, and runs that one last. Only metadata records the rest of
	/// what a compilation knows, such as operators and source lines.
	/// </summary>
	private static CompiledUnitGraph DescribeProgram(Type program)
	{
		var modules = new List<Type>();
		void AddModules(Type owner)
		{
			foreach (var type in owner.GetNestedTypes(BindingFlags.Public))
				if (Script.IsModule(type))
				{
					modules.Add(type);
					AddModules(type);
				}
		}
		AddModules(program);

		var schedule = new GraphSchedule();
		if (modules.Count != 0)
		{
			var entry = Math.Max(0, modules.FindIndex(type => type.DeclaringType == program && type.Name == Keywords.MainModuleName));
			var ahk = modules.FindIndex(Variables.IsCustomAhk);
			var order = Enumerable.Range(0, modules.Count).OrderBy(slot => slot == entry).ToArray();
			GraphModuleReference[] Defining(string section) => [.. order
				.Where(slot => modules[slot].GetMethod(section, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, Type.EmptyTypes) != null)
				.Select(slot => new GraphModuleReference(0, slot))];
			schedule = new()
			{
				Entry = new(0, entry),
				Ahk = ahk < 0 ? null : new(0, ahk),
				Startup = Defining(Keywords.StartupSectionName),
				Declarations = Defining(Keywords.DeclarationsSectionName),
				AutoExecute = Defining(Keywords.AutoExecSectionName),
				ScriptThread = [new(0, entry)],
			};
		}

		var prefix = string.IsNullOrEmpty(program.Namespace) ? 0 : program.Namespace.Length + 1;
		var descriptor = new UnitDescriptor
		{
			Modules = [.. modules.Select((type, slot) => new CompiledModuleInterface
			{
				Address = new(-1, slot, type.FullName[prefix..]), Name = Variables.IsCustomAhk(type) ? "AHK" : null,
			})],
		};
		return new()
		{
			Units = [new() { Descriptor = descriptor }],
			Instances = [new()],
			Schedule = schedule,
			Application = new() { Name = program.Assembly.GetName().Name },
		};
	}

	/// <summary>
	/// The units of a script created for <paramref name="program"/>: those its assembly is registered with, or for a C#
	/// host its description. A host is not registered, as one assembly can create scripts for several of its types.
	/// </summary>
	internal static ScriptUnits ForScript(Type program) =>
		ForProgram(program) ?? AsOneInstance(program, DescribeProgram(program), isCompiled: null);

	/// <summary>The units the assembly of <paramref name="program"/> is registered with, or null.</summary>
	internal static ScriptUnits ForProgram(Type program) => registrations.TryGetValue(program.Assembly, out var units) ? units : null;

	/// <summary>The holder type of the entry module of the program <paramref name="entry"/> was loaded as, which a script is
	/// created for.</summary>
	internal static Type EntryProgram(Assembly entry) => registrations.TryGetValue(entry, out var units) ? units.EntryProgram
		: throw new InvalidOperationException("The assembly has no compiled-unit registration.");

	/// <summary>Whether a program has registered <paramref name="assembly"/> as one of its units.</summary>
	internal static bool IsRegistered(Assembly assembly) => registrations.TryGetValue(assembly, out _);

	/// <summary>Whether <paramref name="assembly"/> is a unit a failed load left, which no program registers.</summary>
	internal static bool IsAbandoned(Assembly assembly) => abandoned.TryGetValue(assembly, out _);

	internal static void Register(ScriptUnits registry, IEnumerable<Assembly> assemblies)
	{
		foreach (var assembly in assemblies)
			registrations.AddOrUpdate(assembly, registry);
	}

	internal static string GetModuleName(Type type) => registrations.TryGetValue(type.Assembly, out var units)
		? units.GetModuleName(type) : null;
}

/// <summary>
/// The context of one program: its units, a run-time import's and imported artifacts' included. A reference between
/// them binds by exact name to an assembly already loaded here, which is the CLR's ordinary rule, so nothing resolves
/// between units. Every other reference falls to the context of the host.
/// </summary>
internal sealed class ProgramLoadContext : AssemblyLoadContext
{
	private static readonly (string Name, Assembly Assembly)[] sharedAnchors =
		[Anchor(typeof(Script).Assembly), Anchor(typeof(object).Assembly)];

	// The runtime compares the name of an assembly a context returns culture-sensitively, which starts ICU collation, about
	// 20 ms of a launch. Where the host runs in the default context, that context binds its assemblies natively instead,
	// and only what it cannot bind, such as a package assembly, reaches the shared resolver.
	private static readonly bool hostBindsNatively = GetLoadContext(typeof(Script).Assembly) == Default;

	internal ProgramLoadContext() : base("Keysharp program", isCollectible: CompiledUnitLoader.UnloadablePrograms)
	{
		Resolving += (_, name) => UnitNames.IsUnitName(name.Name) ? null : ResolveShared(name);
		ResolvingUnmanagedDll += ResolveNative;
	}

	protected override Assembly Load(AssemblyName name) =>
		hostBindsNatively || UnitNames.IsUnitName(name.Name) ? null : ResolveShared(name);

	private static (string Name, Assembly Assembly) Anchor(Assembly assembly) => (assembly.GetName().Name, assembly);

	internal static Assembly ResolveShared(AssemblyName name)
	{
		foreach (var (anchorName, assembly) in sharedAnchors)
			if (string.Equals(name.Name, anchorName, StringComparison.OrdinalIgnoreCase)) return assembly;
		var host = GetLoadContext(typeof(Script).Assembly) ?? Default;
		try { return host.LoadFromAssemblyName(name); }
		catch (FileNotFoundException) when (host != Default)
		{
			return Default.LoadFromAssemblyName(name);
		}
	}

	internal static nint ResolveNative(Assembly assembly, string name) =>
#if LINUX
		Keysharp.Internals.Os.DeploymentPaths.ResolveNativeFallback(name) is not 0 and var shipped ? shipped :
#endif
		Keysharp.Internals.Os.NuGetPackageLoader.ResolveNative(name);
}

/// <summary>
/// The loaded instances of one running graph, their source metadata, its schedule and its application. Generated code
/// addresses locations as its instance's site base plus a unit-local site, so a location stored in any frame
/// identifies its emitting instance. A run-time import adds instances after the others, which keep their places; what
/// describes the loaded instances is replaced as a whole when it does, so a reader on any thread sees one state. An
/// instance is known by its holder type, not by its assembly, which may hold others.
/// </summary>
public sealed class ScriptUnits
{
	internal readonly record struct ImportedName(string Name, Type Owner, string Member, ModuleBindingKind Kind);

	internal sealed class Instance
	{
		internal Assembly Assembly;
		internal UnitLinker.Identity Identity;
		internal Assembly[] Dependencies;
		internal int[] Bindings;
		internal Type Program;
		internal UnitDescriptor Descriptor;
		internal Lazy<CompiledUnit[]> InterfaceUnits;
		internal SourceMetadata Source;
		internal int SiteBase;
		internal int FileBase;
		internal Type[] ModuleTypes;
		// Resolved once, so a runtime import does not rebuild every loaded file's path and root type.
		internal (string File, Type Module)[] FileRoots { get; init; } = [];
		// The custom #Module AHK the instance itself declares.
		internal Type CustomAhk;
		internal Type CapturedAhk;
		internal bool InheritsAhk;
		internal int ImportScope = -1;
		// The embedded files of the run-time import that added the instance, or null for the application's.
		internal IReadOnlyDictionary<string, byte[]> Assets;
		internal string[] DllPaths;
		internal string[] DllDirectories;

		internal Type ModuleType(int slot)
		{
			for (var index = 0; index < Descriptor.Modules.Length; index++)
				if (Descriptor.Modules[index].Address.ModuleSlot == slot) return ModuleTypes[index];
			throw new InvalidDataException($"Compiled unit {Descriptor.CodeId} has no module slot {slot}.");
		}
	}

	/// <summary>A scheduled module and the generated method a phase runs on it.</summary>
	internal readonly record struct Section(Type Module, MethodInfo Method, bool InScriptThread = false)
	{
		internal Func<object> Bind() => Method.CreateDelegate<Func<object>>();
	}

	/// <summary>The instances one graph added to the running ones, the startup phases that run their modules and the
	/// module its schedule enters.</summary>
	internal sealed class Added
	{
		internal Instance[] Instances;
		internal Section[] Startup, Declarations, AutoExecute;
		internal string[] Capabilities;
		internal bool IsPersistent;
		// Whether the code was written by hand, whose modules have no generated type initializer to start them at first use.
		internal bool HandWritten;
		internal Type Entry;
		internal string WarningMode;
	}

	private sealed class RegistryState
	{
		internal Instance[] Instances { get; init; } = [];
		internal Dictionary<Type, Instance> ByProgram { get; init; } = [];
		internal Dictionary<Type, Type> CanonicalModules { get; init; } = [];
		// Every module is indexed, even when its presentation metadata omits its name.
		internal Dictionary<Type, string> ModuleNames { get; init; } = [];
		internal SourceFile[] Files { get; init; } = [];
		internal string[] SourceFiles { get; init; } = [];
		internal int[] SourceFileIndices { get; init; } = [];
		internal Type[] ModuleTypes { get; init; } = [];
		// The AHK module the application's code falls back to: its own, or the one a run-time import declared first.
		internal (Type Type, GraphModuleReference Reference) ApplicationAhk { get; init; }
		private string[][] sourceLines;
		internal string[][] SourceLines => LazyInitializer.EnsureInitialized(ref sourceLines,
			() => Files.Any(file => file.Text != null) ? Files.Select(file => file.Text?.Split('\n') ?? []).ToArray() : []);
	}

	private RegistryState state = new();
	// The auto-execute sections waiting for their module's first use, guarded by their dictionary.
	private readonly Dictionary<Type, List<Section>> bodies = [];
	// CLR completion belongs to the physical type; reopened sections share the pending body state.
	private sealed class ModuleGate(Type type, ModuleGate owner)
	{
		internal readonly Type Type = type;
		internal readonly ModuleGate Owner = owner;
		internal volatile bool DeclaredReady, ConstructorReady, SetupFailed;
		internal volatile bool Pending = true, Scheduled, Early;
		internal volatile int Bootstraps;
	}
	private readonly ConcurrentDictionary<Type, ModuleGate> gates = new();
	private ModuleGate Gate(Type module) => gates.TryGetValue(module, out var gate) ? gate
		: gates.GetOrAdd(module, static (type, units) =>
			new(type, units.CanonicalModule(type) is var owner && owner != type ? units.Gate(owner) : null), this);
	private sealed class PendingStart(int threadId)
	{
		internal readonly int ThreadId = threadId;
	}
	private readonly Dictionary<Type, PendingStart> pendingStarts = [];
	internal sealed class BootstrapContext
	{
		internal int Depth;
		internal readonly List<(Added Added, bool Launching)> Starts = [];
		internal readonly List<Type> Used = [];
	}
	private RegistryState Current => Volatile.Read(ref state);
	private Instance[] instances => Current.Instances;
	private Dictionary<Type, string> moduleNames => Current.ModuleNames;
	private SourceFile[] files => Current.Files;
	private readonly bool isSourceExecution;
	private readonly ApplicationMetadata application;
	private readonly Instance entry;
	private readonly GraphModuleReference entryReference;
	// The graph the program was loaded from, which Module.Import compiles against.
	private readonly CompiledUnitGraph launchGraph;
	private readonly Added launch;
	internal ScriptUnits(CompiledUnitGraph graph, CompiledUnit[] units, Assembly[] assemblies, UnitLinker.Identity[] identities,
		AssemblyLoadContext context, Assembly artifactOwner, bool? isCompiled, bool isSourceExecution, Type host = null)
	{
		ArtifactOwner = artifactOwner;
		Context = context;
		IsCompiled = isCompiled;
		this.isSourceExecution = isSourceExecution;
		launchGraph = graph;
		application = graph.Application;
		launch = Add(graph, units, assemblies, identities, 0, out _, host);
		entryReference = graph.Schedule.Entry;
		// A host's graph has no module to enter.
		if (entryReference != null)
			entry = instances[entryReference.InstanceIndex];
		EntryModuleType = launch.Entry;
	}

	/// <summary>
	/// Adds the instances of <paramref name="graph"/> from <paramref name="first"/> on, whose assemblies are loaded, and
	/// describes the phases that start them. Types, phase methods and reopened modules' import bindings are checked before
	/// the registry is published or #Startup runs. Launch and <see cref="ModuleImports"/> serialize the calls.
	/// <paramref name="host"/> is the program type of a C# host's one instance, which may have any name; every compiled
	/// unit's is <see cref="Keywords.MainClassName"/>.
	/// </summary>
	internal Added Add(CompiledUnitGraph graph, CompiledUnit[] units, Assembly[] assemblies, UnitLinker.Identity[] identities, int first,
		out bool codeFailure, Type host = null)
	{
		codeFailure = true;
		var previous = Current;
		// Export names are decoded once, only when dynamic lookup or a later import needs them.
		var interfaces = DeferredInterfaces(graph);
		// An import's own embedded files are its application's resources; the running application keeps its own.
		var importAssets = first == 0 ? null : graph.Application.Resources;
		var created = new Instance[assemblies.Length - first];
		var allFiles = new List<SourceFile>(previous.Files);
		var siteBase = first == 0 ? 0 : previous.Instances[^1].SiteBase + previous.Instances[^1].Source.Sites.Length;
		var scriptPath = ScriptFullPath is { Length: > 0 } programPath && programPath != "*" ? programPath : null;
		var scriptDirectory = Path.GetDirectoryName(scriptPath) ?? ScriptExecutionState.CompileRequest?.IncludeDirectory ?? Directory.GetCurrentDirectory();
		// Keep the launch loop free of LINQ instantiations that a ReadyToRun image cannot hold.
		for (var index = first; index < assemblies.Length; index++)
		{
			var source = graph.Instances[index].Source;
			var descriptor = units[index].Descriptor;
			var bindings = graph.Instances[index].Bindings;
			var dependencies = new Assembly[bindings.Length];
			for (var slot = 0; slot < bindings.Length; slot++)
				dependencies[slot] = assemblies[bindings[slot]];
			var prefix = string.IsNullOrEmpty(identities[index].Namespace) ? "" : identities[index].Namespace + ".";
			var moduleTypes = new Type[descriptor.Modules.Length];
			for (var module = 0; module < moduleTypes.Length; module++)
				moduleTypes[module] = assemblies[index].GetType(prefix + descriptor.Modules[module].Address.TypeName, throwOnError: true);
			var roots = new List<(string File, Type Module)>();
			for (var module = 0; module < moduleTypes.Length; module++)
				if (descriptor.Modules[module].Name == null) roots.Add((null, moduleTypes[module]));
			var fileRoots = roots.ToArray();
			foreach (var (group, file) in ModulePaths.GroupFiles(source, scriptDirectory))
			{
				if ((uint)group >= (uint)fileRoots.Length) throw new InvalidDataException("The loaded module has no source group root.");
				fileRoots[group] = (file, fileRoots[group].Module);
			}
			var instance = created[index - first] = new Instance
			{
				Assembly = assemblies[index],
				Identity = identities[index],
				Dependencies = dependencies,
				Bindings = bindings,
				Program = host ?? assemblies[index].GetType(prefix + Keywords.MainClassName, throwOnError: true),
				Descriptor = descriptor,
				InterfaceUnits = interfaces,
				Source = source,
				SiteBase = siteBase,
				FileBase = allFiles.Count,
				ModuleTypes = moduleTypes,
				FileRoots = fileRoots,
				InheritsAhk = graph.Instances[index].InheritsAhk,
				ImportScope = graph.Instances[index].ImportScope,
			};
			foreach (var type in moduleTypes)
				if (Variables.IsCustomAhk(type))
				{
					instance.CustomAhk = type;
					break;
				}
			var scope = graph.Instances[index].AssetScope;
			instance.Assets = scope < 0 ? importAssets : graph.AssetScopes[scope];
			siteBase = checked(siteBase + source.Sites.Length);
			allFiles.AddRange(source.Files);
		}
		Instance At(int index) => index < first ? previous.Instances[index] : created[index - first];

		Type ModuleType(GraphModuleReference module) => At(module.InstanceIndex).ModuleType(module.ModuleSlot);
		for (var index = first; index < assemblies.Length; index++)
			if (graph.Instances[index].Ahk is { } captured)
				created[index - first].CapturedAhk = ModuleType(captured);

		Section SectionOf(GraphModuleReference module, string name, bool inScriptThread = false)
		{
			var type = ModuleType(module);
			var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
			// A module that registers nothing has no declarations method, so loading it does not use it.
			if (method == null && name == Keywords.DeclarationsSectionName) return default;
			return new(type, method is { ReturnType: var returns } && returns == typeof(object) ? method
				: throw new InvalidDataException($"Compiled module {type.FullName} has no {name} method."), inScriptThread);
		}

		// A graph lists the modules it was compiled with; the ones loaded before it have been started already.
		var schedule = graph.Schedule;
		Section[] Sections(GraphModuleReference[] modules, string name, HashSet<GraphModuleReference> scriptThreads = null)
		{
			var sections = new List<Section>();
			foreach (var module in modules)
				if (module.InstanceIndex >= first && SectionOf(module, name, scriptThreads?.Contains(module) ?? false) is { Method: not null } section)
					sections.Add(section);
			return [.. sections];
		}
		var scriptThread = new HashSet<GraphModuleReference>(schedule.ScriptThread);
		// The units' own effects compose in dependency order.
		var capabilities = new List<string>();
		var seenCapabilities = new HashSet<string>(StringComparer.Ordinal);
		var isPersistent = false;
		var canonicalModules = new Dictionary<Type, Type>(previous.CanonicalModules);
		foreach (var instance in created)
		{
			foreach (var capability in instance.Descriptor.Capabilities)
				if (seenCapabilities.Add(capability))
					capabilities.Add(capability);
			isPersistent |= instance.Descriptor.IsPersistent;
			if (instance.Descriptor.HasOperators)
				_ = GetOperatorManifestField(instance);
			for (var index = 0; index < instance.Descriptor.Modules.Length; index++)
				if (instance.Descriptor.Modules[index].Extends is { } extends)
					canonicalModules[instance.ModuleTypes[index]] = At(instance.Bindings[extends.UnitSlot]).ModuleType(extends.ModuleSlot);
		}
		var added = new Added
		{
			Instances = created,
			Startup = Sections(schedule.Startup, Keywords.StartupSectionName),
			Declarations = Sections(schedule.Declarations, Keywords.DeclarationsSectionName),
			AutoExecute = Sections(schedule.AutoExecute, Keywords.AutoExecSectionName, scriptThread),
			Capabilities = [.. capabilities],
			IsPersistent = isPersistent,
			HandWritten = host != null,
			Entry = schedule.Entry is { } entered ? ModuleType(entered) : null,
			WarningMode = graph.Application.WarningMode,
		};

		// The loaded types and their phase methods are checked. What remains validates metadata and publishes state.
		codeFailure = false;
		// Launch data is captured before any #Startup can change what it expands.
		foreach (var instance in created)
		{
			var loads = instance.Source.DllLoads;
			instance.DllPaths = new string[loads.Length];
			instance.DllDirectories = new string[loads.Length];
			for (var i = 0; i < loads.Length; i++)
			{
				var file = ResolveLineFile(instance, loads[i].Site);
				instance.DllPaths[i] = ExpandDllPath(loads[i].Path, file);
				instance.DllDirectories[i] = file is { Length: > 0 } && file != "*" ? Path.GetDirectoryName(file) : null;
			}
		}

		var programMap = new Dictionary<Type, Instance>(previous.ByProgram);
		var names = new Dictionary<Type, string>(previous.ModuleNames);
		foreach (var instance in created)
		{
			programMap.Add(instance.Program, instance);
			foreach (var type in instance.ModuleTypes)
				names.Add(type, null);
			var prefix = string.IsNullOrEmpty(instance.Identity.Namespace) ? "" : instance.Identity.Namespace + ".";
			foreach (var name in instance.Source.ModuleNames)
				names[instance.Assembly.GetType(prefix + name.TypeName, throwOnError: true)] = name.Name;
		}
		(Type Type, GraphModuleReference Reference) applicationAhk = schedule.Ahk is { } ahk ? (ModuleType(ahk), ahk) : default;
		if (applicationAhk.Type != null && (!Variables.IsCustomAhk(applicationAhk.Type) || canonicalModules.ContainsKey(applicationAhk.Type)))
			throw new InvalidDataException("The compiled graph's AHK fallback is not a custom AHK owner.");
		if (previous.ApplicationAhk.Reference != null && applicationAhk.Reference != previous.ApplicationAhk.Reference)
			throw new InvalidDataException("A run-time import cannot replace the application's AHK owner.");
		var sourceFiles = new string[allFiles.Count];
		var sourceFileIndices = new int[allFiles.Count];
		var filesByPath = new Dictionary<string, int>(ModulePaths.Comparer);
		for (var i = 0; i < sourceFiles.Length; i++)
		{
			sourceFiles[i] = allFiles[i].Name;
			var path = Path.IsPathRooted(sourceFiles[i]) ? Path.GetFullPath(sourceFiles[i]) : sourceFiles[i];
			if (!filesByPath.TryGetValue(path, out var firstFile))
				filesByPath[path] = firstFile = i;
			sourceFileIndices[i] = firstFile;
		}
		var registeredTypes = new List<Type>(previous.ModuleTypes);
		// A module holding reopened sections is part of the module it reopens, not a module of its own.
		foreach (var instance in created)
			for (var index = 0; index < instance.ModuleTypes.Length; index++)
				if (instance.Descriptor.Modules[index].Extends == null)
					registeredTypes.Add(instance.ModuleTypes[index]);
		var next = new RegistryState
		{
			Files = [.. allFiles],
			SourceFiles = sourceFiles,
			SourceFileIndices = sourceFileIndices,
			ModuleTypes = [.. registeredTypes],
			ModuleNames = names,
			ByProgram = programMap,
			CanonicalModules = canonicalModules,
			Instances = [.. previous.Instances, .. created],
			ApplicationAhk = applicationAhk,
		};
		List<Action> extensions = null;
		if (first != 0)
		{
			foreach (var instance in created)
				for (var index = 0; index < instance.Descriptor.Modules.Length; index++)
					if (instance.Descriptor.Modules[index].Extends != null)
					{
						var extension = instance.ModuleTypes[index];
						(extensions ??= []).Add(Script.TheScript.Vars.Extend(extension, canonicalModules[extension], ImportsOf(next, extension)));
					}
			// Reflecting inline members needs the new program to identify its assembly and source locations.
			CompiledUnitLoader.Register(this, created.Select(instance => instance.Assembly));
		}
		Volatile.Write(ref state, next);
		if (extensions != null)
			foreach (var extend in extensions)
				extend();
		return added;
	}

	private static Lazy<CompiledUnit[]> DeferredInterfaces(CompiledUnitGraph graph)
	{
		if (graph.Interfaces == null) return null;
		// A deferred reader owns only descriptors and their bytes, not the source and images of earlier imports.
		var header = new CompiledUnitGraph
		{
			Units = System.Array.ConvertAll(graph.Units, static unit => new CompiledUnit { Descriptor = unit.Descriptor }),
			Interfaces = graph.Interfaces,
		};
		return new(() => CompiledUnitFormat.WithInterfaces(header).Units);
	}

	// The instance whose registered holder contains the type.
	private static Instance InstanceOf(RegistryState state, Type type)
	{
		for (; type != null; type = type.DeclaringType)
			if (state.ByProgram.TryGetValue(type, out var instance)) return instance;
		return null;
	}

	internal bool IsSourceExecution => isSourceExecution;
	internal bool? IsCompiled { get; }
	/// <summary>The assembly of the compiled program the graph was read from, which is one of its units, the assembly of a
	/// program or host that is its graph's one instance, or null for a run from source.</summary>
	internal Assembly ArtifactOwner { get; }
	/// <summary>The program's load context, which a run-time import loads its units into.</summary>
	internal AssemblyLoadContext Context { get; }
	internal Assembly EntryAssembly => entry.Assembly;
	/// <summary>The holder of the entry module, which identifies the running script.</summary>
	internal Type EntryProgram => entry?.Program;
	internal Type EntryModuleType { get; }
	/// <summary>The entry module by its place in the running graph.</summary>
	internal GraphModuleReference EntryReference => entryReference;
	internal GraphModuleReference ModuleReference(Type module)
	{
		while (module != null && !Script.IsModule(module)) module = module.DeclaringType;
		var state = Current;
		var instance = InstanceOf(state, module);
		if (instance == null) return null;
		var position = System.Array.IndexOf(instance.ModuleTypes, module);
		return position < 0 ? null : new(System.Array.IndexOf(state.Instances, instance), instance.Descriptor.Modules[position].Address.ModuleSlot);
	}
	internal ApplicationMetadata Application => application;
	internal string ApplicationName => application.Name is { Length: > 0 } name ? name : ArtifactOwner?.GetName().Name;
	internal Type[] ModuleTypes => Current.ModuleTypes;
	internal Type[] ProgramTypes => [.. Current.ByProgram.Keys];
	internal Type CanonicalModule(Type type)
	{
		var aliases = Current.CanonicalModules;
		while (type != null && aliases.TryGetValue(type, out var owner)) type = owner;
		return type;
	}
	/// <summary>Whether the module's storage is available for inspection and cleanup.</summary>
	internal bool HasBeenUsed(Type module)
	{
		module = MethodPropertyHolder.ResolveModuleType(module) ?? module;
		if (gates.TryGetValue(module, out var physical)) return physical.ConstructorReady || physical.DeclaredReady;
		if (!launch.HandWritten && Current.ModuleNames.ContainsKey(module)) return false;
		lock (bodies)
			return !bodies.ContainsKey(CanonicalModule(module));
	}
	internal bool Owns(Type type) => type != null && Current.Instances.Any(instance => instance.Assembly == type.Assembly);
	/// <summary>The loaded instances in graph order, which an import's graph has to start with.</summary>
	internal Instance[] LoadedInstances => Current.Instances;
	internal Assembly[] Assemblies => [.. instances.Select(instance => instance.Assembly)];
	internal Assembly[] ResolutionAssemblies(Type module)
	{
		var instance = InstanceOf(Current, module) ?? entry;
		return instance != null ? [instance.Assembly, .. instance.Dependencies] : module != null ? [module.Assembly] : [];
	}
	/// <summary>
	/// Whether <paramref name="type"/> is code of the instance holding <paramref name="module"/> or of one it binds, or of no
	/// instance of a merged assembly. A merged assembly holds several instances, each known by its namespace, which every
	/// type of it, the compiler's own included, is in.
	/// </summary>
	internal bool InResolutionScope(Type module, Type type)
	{
		var state = Current;
		var instance = InstanceOf(state, module) ?? entry;
		if (instance == null) return true;
		// Types nested in a known holder can be checked against the caller's slots without scanning the whole graph.
		if (InstanceOf(state, type) is { } owner)
		{
			if (owner == instance) return true;
			var sharesAssembly = owner.Assembly == instance.Assembly;
			foreach (var binding in instance.Bindings)
			{
				var bound = state.Instances[binding];
				if (bound == owner) return true;
				sharesAssembly |= bound.Assembly == owner.Assembly;
			}
			if (sharesAssembly) return false;
		}
		var shared = 0;
		foreach (var candidate in state.Instances)
			if (candidate.Assembly == type.Assembly) shared++;
		if (shared < 2) return true;
		var top = type;
		while (top.DeclaringType is { } outer) top = outer;
		if (instance.Assembly == type.Assembly && instance.Identity.Namespace == top.Namespace) return true;
		foreach (var binding in instance.Bindings)
			if (state.Instances[binding] is var bound && bound.Assembly == type.Assembly && bound.Identity.Namespace == top.Namespace)
				return true;
		return false;
	}

	internal string ScriptFullPath => IsCompiled == true && ArtifactOwner != null
		&& ArtifactOwner == Assembly.GetEntryAssembly() ? Accessors.A_AhkPath
		: isSourceExecution ? application.ScriptPath
		: !string.IsNullOrEmpty(ArtifactOwner?.Location) ? ArtifactOwner.Location : ScriptExecutionState.SourcePath;

	internal string[] SourceFiles => Current.SourceFiles;
	internal string[][] SourceLines => Current.SourceLines;

	/// <summary>
	/// The original graph with its carrying assembly's image, which is read only now, as only an import needs it.
	/// </summary>
	internal CompiledUnitGraph ReadLaunchGraph()
	{
		var graph = launchGraph;
		try
		{
			if (instances[0].InterfaceUnits?.Value is { } interfaces)
				graph = graph with
				{
					Units = [.. graph.Units.Select((unit, index) => unit with { Descriptor = interfaces[index].Descriptor })],
					Interfaces = null,
				};
		}
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
		{
			throw new InvalidDataException("Module.Import: " + e.Message, e);
		}
		graph = CaptureLaunchGraph(graph, ArtifactOwner);
		if (graph.Units.Any(unit => unit.IsCarrier))
			throw new InvalidDataException("Module.Import: the original loaded program image is unavailable.");
		using var packageStream = OpenApplicationResource(PackageManifest.ResourceName);
		if (packageStream == null) return graph;
		var packages = PackageManifest.FromStream(packageStream)
			?? throw new InvalidDataException("The running script's package manifest is invalid.");
		if (!packages.TryLocate(ArtifactOwner, out _, out var missing))
			throw new InvalidDataException(missing);
		// Imports compile against the same deployed or extracted files the running script loaded.
		var resources = new Dictionary<string, byte[]>(graph.Application.Resources, StringComparer.Ordinal)
		{
			[PackageManifest.ResourceName] = Encoding.UTF8.GetBytes(packages.Write()),
		};
		return graph with { Application = graph.Application with { Resources = resources } };
	}

	private static CompiledUnitGraph CaptureLaunchGraph(CompiledUnitGraph graph, Assembly carrier)
	{
		if (carrier == null || !graph.Units.Any(unit => unit.IsCarrier)) return graph;
		var image = ScriptExecutionState.Assembly == carrier ? ScriptExecutionState.AssemblyImage : null;
		if (image == null)
			try
			{
				image = string.IsNullOrEmpty(carrier.Location) ? Keysharp.Internals.Os.DeploymentPaths.CarriedProgram(carrier)
					: File.ReadAllBytes(carrier.Location);
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
		// A C# host can run without retaining its PE; only compiling new imports needs that image.
		if (image == null) return graph;
		using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image, writable: false));
		var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
		if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != carrier.ManifestModule.ModuleVersionId)
			throw new InvalidDataException("The compiled program image differs from the loaded program.");
		return graph with { Units = [.. graph.Units.Select(unit => unit.IsCarrier ? unit with { CodeImage = image } : unit)] };
	}

	/// <summary>
	/// One of the application's resources: its manifest, icons, embedded files or package manifest. A run from source
	/// carries them in its graph, a compiled artifact in its bootstrap assembly. Null when there is none of that name.
	/// </summary>
	internal Stream OpenApplicationResource(string name)
	{
		if (application.Resources.TryGetValue(name, out var bytes)) return new MemoryStream(bytes, writable: false);
		return ArtifactOwner?.GetManifestResourceStream(name);
	}

	internal IEnumerable<string> ApplicationResourceNames =>
		application.Resources.Keys.Concat(ArtifactOwner?.GetManifestResourceNames() ?? []);

	/// <summary>
	/// One of the embedded files the code of <paramref name="module"/> installs: those a run-time import compiled with it,
	/// or the application's. Null when there is none of that name.
	/// </summary>
	internal Stream OpenAsset(Type module, string name) => AssetsOf(module) is { } assets
		? assets.TryGetValue(name, out var bytes) ? new MemoryStream(bytes, writable: false) : null
		: OpenApplicationResource(name);

	internal IEnumerable<string> AssetNames(Type module) => AssetsOf(module)?.Keys ?? ApplicationResourceNames;

	private IReadOnlyDictionary<string, byte[]> AssetsOf(Type module) =>
		InstanceOf(Current, module)?.Assets;

	/// <summary>Whether <paramref name="type"/> is the generated holder of one of the graph's instances.</summary>
	internal bool IsProgramType(Type type) => type != null && Current.ByProgram.ContainsKey(type);

	/// <summary>The names <paramref name="module"/> imports, resolved from its compiled interface.</summary>
	internal ImportedName[] ImportsOf(Type module) => ImportsOf(Current, module);

	private static ImportedName[] ImportsOf(RegistryState state, Type module)
	{
		if (InstanceOf(state, module) is not { } instance)
			return [];
		var position = System.Array.IndexOf(instance.ModuleTypes, module);
		if (position < 0)
			return [];
		var descriptor = instance.InterfaceUnits == null ? instance.Descriptor
			: System.Array.Find(instance.InterfaceUnits.Value, unit => unit.Descriptor.CodeId == instance.Descriptor.CodeId)?.Descriptor
				?? throw new InvalidDataException($"The compiled graph has no unit {instance.Descriptor.CodeId}.");
		var names = descriptor.Modules[position].Names;
		if (names.IsDefaultOrEmpty) return [];
		return [.. names.Where(name => name.Provenance is CompiledNameProvenance.Imported or CompiledNameProvenance.Wildcard).Select(name =>
		{
			Type owner;
			string member;
			if (name.Target.External is { } external)
			{
				owner = Type.GetType(external.TypeName + ", " + external.AssemblyName, throwOnError: true);
				member = external.MemberName;
			}
			else
			{
				var target = name.Target.Script;
				owner = (target.UnitSlot == -1 ? instance : state.Instances[instance.Bindings[target.UnitSlot]]).ModuleType(target.ModuleSlot);
				if (target.TypePath.Length != 0)
					owner = owner.Assembly.GetType(owner.FullName + "+" + target.TypePath, throwOnError: true);
				member = target.MemberName;
			}
			var kind = name.Storage switch
			{
				CompiledBindingStorage.Field => ModuleBindingKind.Field,
				CompiledBindingStorage.Property => ModuleBindingKind.Property,
				CompiledBindingStorage.BuiltinVariable => ModuleBindingKind.BuiltinVariable,
				CompiledBindingStorage.Function => ModuleBindingKind.Function,
				CompiledBindingStorage.Class => ModuleBindingKind.Class,
				CompiledBindingStorage.Module => ModuleBindingKind.Module,
				_ => throw new InvalidDataException("Invalid compiled import storage."),
			};
			return new ImportedName(name.Name, owner, member, kind);
		})];
	}

	public int GetSiteBase(Type owner) => GetInstance(owner).SiteBase;

	/// <summary>
	/// The custom AHK module the code of <paramref name="module"/> falls back to, or null: its instance's own, or the
	/// application's, which a run-time import can declare after the code was compiled.
	/// </summary>
	internal Type AhkTypeOf(Type module) => InstanceOf(Current, module) is { } instance
		? instance.CustomAhk ?? (instance.InheritsAhk ? Current.ApplicationAhk.Type : instance.CapturedAhk) : null;
	internal bool FollowsApplicationAhk(Type module) => InstanceOf(Current, module)?.InheritsAhk ?? true;

	internal Type ApplicationAhkType => Current.ApplicationAhk.Type;

	/// <summary>The application's own AHK module by its place in the running graph, or null when it has none.</summary>
	internal GraphModuleReference ApplicationAhkReference => Current.ApplicationAhk.Reference;

	/// <summary>
	/// Runs the application: the one script is created before any unit code needs it, then the launch data is
	/// applied and <see cref="AutoExecSection"/> runs the startup phases in the main window's thread.
	/// </summary>
	internal int Run(string[] args)
	{
		var script = new Script(EntryProgram);
		try
		{
			script.SetApplicationName();
			_ = Env.HandleCommandLineParams(args);
			// After the arguments, so a compiled host given --script checks only the script it runs. Without the directive a
			// script acts as Prompt, as in AHK, which runs source read from stdin as Off.
			if (script.HandleApplicationSingleInstance(application.ErrorStdOut))
				return Environment.ExitCode;
			// After the runtime identity and error options, before auto-execution can resolve package-backed members.
			if (application.LoadPackages)
			{
				// A package that cannot be loaded, as one not deployed beside a program run elevated, is a load-time error, which
				// the directive and the --errorstdout switch both send to standard error. The switch leaves runtime errors alone.
				var errorStdOut = script.ErrorStdOut;
				script.ErrorStdOut = errorStdOut || application.ErrorStdOut || Env.FindCommandLineArg("errorstdout") != null;
				script.LoadPackages();
				script.ErrorStdOut = errorStdOut;
			}
			// The reload handshake runs before auto-execution applies #ErrorStdOut, so the declaration is passed here.
			script.RunMainWindow(script.ScriptName, AutoExecSection, false, application.ErrorStdOut);
		}
		catch (Exception error)
		{
			if (Script.ReportUncaught(error))
				return Environment.ExitCode;
			Script.SafeExit(1);
		}
		return Environment.ExitCode;
	}

	/// <summary>
	/// The application's auto-execute thread, which runs each startup phase across the whole graph before the next:
	/// operators and warnings, every #Startup section, the capability check, global recognizer settings and generated
	/// declarations, hook setup, and then the auto-execute sections that do not wait for their module's first use.
	/// </summary>
	internal object AutoExecSection()
	{
		Start(launch, launching: true);
		return "";
	}

	/// <summary>
	/// Runs the startup phases of <paramref name="added"/>, each across all its modules before the next. A run-time
	/// import runs them in the importing thread, each #Startup and auto-execute section as a thread of its own, and a
	/// denied capability raises an error there rather than exiting. Bodies start for AHK, the entered module, static
	/// automation declarations, explicit requests and new sections of modules that have already started.
	/// </summary>
	internal void Start(Added added, bool launching = false)
	{
		var thread = Script.TheScript.Threads.CurrentThread;
		var bootstrap = thread.bootstrap ??= new BootstrapContext();
		lock (bodies)
		{
			bootstrap.Depth++;
			bootstrap.Starts.Add((added, launching));
			foreach (var section in added.AutoExecute) Gate(section.Module).Bootstraps++;
		}
		List<(Type Module, bool Launching)> starts = null;
		var completed = false;
		try
		{
			completed = Bootstrap(added, launching);
		}
		finally
		{
			lock (bodies)
			{
				if (!completed)
				{
					foreach (var instance in added.Instances)
						foreach (var module in instance.ModuleTypes) Gate(module).SetupFailed = true;
					_ = bootstrap.Starts.Remove((added, launching));
					foreach (var section in added.AutoExecute) Gate(section.Module).Bootstraps--;
				}
				if (--bootstrap.Depth == 0)
				{
					starts = [];
					foreach (var start in bootstrap.Starts)
					{
						foreach (var section in start.Added.AutoExecute) Gate(section.Module).Bootstraps--;
						QueueBodies(start.Added, completed && start.Launching, starts);
					}
					thread.bootstrap = null;
				}
			}
		}
		if (!completed || starts == null) return;
		// Keep the enclosing graph's launch order ahead of imports made by its bootstrap code.
		foreach (var start in starts)
			StartModule(Gate(start.Module), start.Launching, reportErrors: false, force: true);
		foreach (var module in bootstrap.Used)
			if (Gate(module).Pending) StartModule(Gate(module), launching: false, reportErrors: true, force: true);
	}

	private bool Bootstrap(Added added, bool launching)
	{
		var script = Script.TheScript;
		// A warning dialog lets a timer run, which may import a module whose classes extend these.
		RegisterOperators(added.Instances);
		EmitWarnings(added.Instances, added.WarningMode);
		// Bootstrap runs in module context before native input or capability checks can need its providers.
		if (launching && added.Startup.Length != 0 && application.ErrorStdOut) script.ErrorStdOut = true;
		foreach (var section in added.Startup)
		{
			_ = launching ? CallStack.RunModule(section.Module, section.Bind(), startup: true)
				: CallStack.RunModuleThread(section.Module, section.Bind(), launching, startup: true);
		}
		// A denied capability and a failing #DllLoad are load-time errors, which the --errorstdout switch also covers, while
		// the errors the script raises once it runs are the program's own to route.
		var errorStdOutSwitch = launching && !script.ErrorStdOut && Env.FindCommandLineArg("errorstdout") != null;
		if (errorStdOutSwitch) script.ErrorStdOut = true;
		if (added.Capabilities.Length != 0)
		{
			if (launching && application.CapabilityErrorStdOut) script.ErrorStdOut = true;
			if (!Script.RequireCapabilities(launching ? ErrorMode.ExitApp : ErrorMode.Return, added.Capabilities))
				return false;
		}
		foreach (var section in added.Declarations)
		{
			_ = CallStack.RunModuleDeclarations(section.Module, section.Bind());
		}
		if (errorStdOutSwitch) script.ErrorStdOut = application.ErrorStdOut;
		if (launching) _ = Keysharp.Builtins.Keyboard.HotIf("");
		if (added.IsPersistent) _ = Keysharp.Builtins.Flow.Persistent();
		// Only a hotkey, a hotstring or #Persistent makes an import persistent, so no other import redoes the hooks.
		if (launching || added.IsPersistent) Keysharp.Runtime.Keyboard.HotkeyDefinition.ManifestAllHotkeysHotstringsHooks();
		return true;
	}

	private void QueueBodies(Added added, bool launching, List<(Type Module, bool Launching)> starts)
	{
		// Declarations and bootstrap code request bodies explicitly; directives alone leave them pending.
		var entry = CanonicalModule(added.Entry);
		foreach (var section in added.AutoExecute)
		{
			var module = CanonicalModule(section.Module);
			var gate = Gate(module);
			gate.Pending = true;
			if ((!gate.Scheduled || launching)
				&& (module == entry || section.InScriptThread || added.HandWritten || Variables.IsCustomAhk(module)
					|| gate.Early || Script.TheScript.HasModuleStarted(module)))
			{
				starts.Add((module, launching));
				if (launching) gate.Scheduled = true;
			}
			if (!bodies.TryGetValue(module, out var waiting)) bodies[module] = waiting = [];
			if (section.Module == module) waiting.Insert(0, section);
			else waiting.Add(section);
		}
	}

	internal void ModuleReady(Type module)
	{
		Gate(module).DeclaredReady = true;
	}

	internal void PrepareModule(Type module)
	{
		var physical = Gate(module);
		RuntimeHelpers.RunClassConstructor(module.TypeHandle);
		physical.ConstructorReady = true;
	}

	internal void ModuleBodyEntered(Type module)
	{
		var gate = Gate(module);
		gate = gate.Owner ?? gate;
		lock (bodies)
		{
			if (pendingStarts.Remove(gate.Type)) System.Threading.Monitor.PulseAll(bodies);
			gate.Pending = bodies.ContainsKey(gate.Type);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void UseModule(Type module, bool force = false, bool reportErrors = true)
	{
		if (module == null) return;
		if (gates.TryGetValue(module, out var physical))
		{
			var owner = physical.Owner ?? physical;
			if (physical.SetupFailed || owner.SetupFailed) throw new Keysharp.Builtins.Error("The module's setup did not complete.");
			if (physical.ConstructorReady && (!owner.Pending || !force && owner.Scheduled)) return;
			// An own-module reference must wait for the physical reopened section's CLR setup.
			var context = CallStack.Current.ImportFrame()?.ModuleType;
			if (context != null && context != module && CanonicalModule(context) == owner.Type
				&& gates.TryGetValue(context, out var preparing) && !preparing.DeclaredReady)
			{
				owner.Early = true;
				return;
			}
		}
		if (module.Assembly == typeof(Module).Assembly) return;
		physical ??= Gate(module);
		UseModule(physical, physical.Owner ?? physical, force, reportErrors);
	}

	internal bool HasSetupFailed(Type module) => module != null && gates.TryGetValue(module, out var gate)
		&& (gate.SetupFailed || gate.Owner?.SetupFailed == true);

	private void UseModule(ModuleGate physical, ModuleGate owner, bool force, bool reportErrors)
	{
		var startup = Script.TheScript.Threads.CurrentThread.runsStartup;
		_ = CallStack.RunModule(physical.Type, static () => null, startup);
		var ownBootstrap = !force && (physical.Bootstraps != 0 || Script.TheScript.Threads.CurrentThread.bootstrap != null)
			&& CallStack.Current.InvocationModule?.ModuleType == owner.Type;
		// A same-thread constructor use can return before its CLR setup has completed.
		if (!physical.DeclaredReady)
		{
			if (!ownBootstrap) owner.Early = true;
			return;
		}
		if (physical != owner) _ = CallStack.RunModule(owner.Type, static () => null, startup);
		if (!owner.DeclaredReady)
		{
			if (!ownBootstrap) owner.Early = true;
			return;
		}
		physical.ConstructorReady = true;
		if (!ownBootstrap) StartModule(owner, launching: false, reportErrors, force);
	}

	// Claim before running user code. Reentrant and concurrent users see the state the body has reached.
	private void StartModule(ModuleGate gate, bool launching, bool reportErrors, bool force)
	{
		var module = gate.Type;
		List<Section> sections = null;
		PendingStart pending;
		while (true)
		{
			lock (bodies)
			{
				var bootstrap = Script.TheScript.Threads.CurrentThread.bootstrap;
				if (bootstrap != null || gate.Bootstraps != 0)
				{
					gate.Early = true;
					if (bootstrap != null && !bootstrap.Used.Contains(module)) bootstrap.Used.Add(module);
					return;
				}
				if (gate.Scheduled && !force) return;
				gate.Scheduled = false;
				if (pendingStarts.TryGetValue(module, out pending))
				{
					if (Script.TheScript.HasModuleStarted(module) || pending.ThreadId == Environment.CurrentManagedThreadId) return;
					System.Threading.Monitor.Wait(bodies);
					continue;
				}
				else
				{
					if (!bodies.Remove(module, out sections))
					{
						gate.Early = true;
						gate.Pending = false;
						return;
					}
					pendingStarts[module] = pending = new(Environment.CurrentManagedThreadId);
					break;
				}
			}
		}
		try
		{
			for (var index = 0; index < sections.Count; index++)
			{
				var entered = false;
				try
				{
					var section = sections[index];
					_ = section.InScriptThread ? CallStack.RunModule(section.Module, section.Bind(), startup: false, body: true, out entered)
						: CallStack.RunModuleThread(section.Module, section.Bind(), launching, startup: false, body: true, out entered);
				}
				catch (Exception ex) when (CallStack.RememberAndCatch(ex))
				{
					if (!entered) RestorePending(module, sections, index);
					if (!entered || !reportErrors || Script.TheScript.hasExited
						|| Keysharp.Internals.Flow.TryGetException<Keysharp.Builtins.Flow.UserRequestedExitException>(ex, out _)) throw;
					using var unguarded = Keysharp.Runtime.Flow.EnterUnguarded();
					_ = Errors.ReportUncaught(ex);
					return;
				}
			}
		}
		finally
		{
			lock (bodies)
			{
				if (pendingStarts.GetValueOrDefault(module) == pending) _ = pendingStarts.Remove(module);
				gate.Pending = bodies.ContainsKey(module) || pendingStarts.ContainsKey(module) && !Script.TheScript.HasModuleStarted(module);
				System.Threading.Monitor.PulseAll(bodies);
			}
		}
	}

	private void RestorePending(Type module, List<Section> sections, int index)
	{
		lock (bodies)
		{
			Gate(module).Pending = true;
			if (!bodies.TryGetValue(module, out var waiting)) bodies[module] = waiting = [];
			waiting.InsertRange(0, sections.GetRange(index, sections.Count - index));
		}
	}

	private static void RegisterOperators(Instance[] added)
	{
		// One registration, as a base and a derived class can be in units added together that bind each other.
		var manifests = added.Where(instance => instance.Descriptor.HasOperators)
			.Select(instance => (OperatorManifest)GetOperatorManifestField(instance).GetValue(null)).ToArray();
		if (manifests.Length != 0)
			Script.TheScript.Operators.Register(manifests.Length == 1 ? manifests[0] : new OperatorManifest([.. manifests.SelectMany(manifest => manifest.Declarations)]));
	}

	private static FieldInfo GetOperatorManifestField(Instance instance) =>
		instance.Program.GetField(Keywords.OperatorManifestFieldName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
			is { FieldType: var type } field && type == typeof(OperatorManifest) ? field
			: throw new InvalidDataException($"Compiled unit {instance.Descriptor.CodeId} has no operator manifest.");

	internal (string File, int Line, int FileIndex) Resolve(int location) =>
		Find(location) is var (instance, site) && instance != null ? Resolve(instance, site) : ("", 0, -1);

	internal int CanonicalFileIndex(int index) => Current.SourceFileIndices[index];

	/// <summary>The instance whose code wrote <paramref name="location"/> and its site there, or no instance.</summary>
	private (Instance Instance, int Site) Find(int location)
	{
		var all = instances;
		if (location <= 0 || all.Length == 0) return (null, 0);
		// Bases ascend, and an instance's locations lie strictly between its base and the next one.
		int low = 0, high = all.Length - 1;
		while (low < high)
		{
			var middle = (low + high + 1) >>> 1;
			if (all[middle].SiteBase < location) low = middle;
			else high = middle - 1;
		}
		var instance = all[low];
		var local = location - instance.SiteBase;
		return (uint)local < (uint)instance.Source.Sites.Length ? (instance, local) : (null, 0);
	}

	private (string File, int Line, int FileIndex) Resolve(Instance instance, int site)
	{
		if (site == 0 || (uint)site >= (uint)instance.Source.Sites.Length) return ("", 0, -1);
		var entry = instance.Source.Sites[site];
		var state = Current;
		var index = instance.FileBase + entry.FileIndex;
		return (state.SourceFiles[index], entry.Line, index);
	}

	internal string[] GetSourceLines(int location)
	{
		var site = Resolve(location);
		return GetSourceLines(site.FileIndex, site.Line);
	}
	internal int GetSourceColumn(int location) => Find(location) is var (instance, site) && instance != null
		? instance.Source.Sites[site].Column : 0;

	internal string[] GetSourceLines(string file, long line)
	{
		var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
			? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		return GetSourceLines(System.Array.FindIndex(SourceFiles, name => name.Equals(file, comparison)), line);
	}

	private string[] GetSourceLines(int index, long line) => SourceLines is var lines && (uint)index < (uint)lines.Length
		&& (ulong)(line - 1) < (ulong)lines[index].Length ? lines[index] : null;

	internal int GetSourceLine(int location) => Resolve(location).Line;

	internal string GetSourceFile(int location) => Find(location) is var (instance, site) && instance != null ? ResolveLineFile(instance, site) : "";
	internal string GetSourcePath(int location) => Find(location) is var (instance, site) && instance != null
		? ResolveLookupPath(instance.Source.Files[instance.Source.Sites[site].FileIndex]) : "";

	private string ResolveLookupPath(SourceFile file) => string.IsNullOrEmpty(file.LookupPath) ? ResolveLineFile(file)
		: file.LookupPath == "*" || Path.IsPathRooted(file.LookupPath) ? file.LookupPath
		: Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ScriptFullPath) ?? "", file.LookupPath));

	private string ResolveLineFile(Instance instance, int site)
	{
		if (site == 0 || (uint)site >= (uint)instance.Source.Sites.Length) return "";
		return ResolveLineFile(instance.Source.Files[instance.Source.Sites[site].FileIndex]);
	}

	private string ResolveLineFile(SourceFile file)
	{
		if (string.IsNullOrEmpty(file.LineFile)) return ScriptFullPath ?? "";
		if (Path.IsPathRooted(file.LineFile)) return file.LineFile;
		var root = ScriptFullPath ?? "";
		return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(root) ?? Directory.GetCurrentDirectory(), file.LineFile));
	}

	internal string GetModuleName(Type type) => moduleNames.GetValueOrDefault(type);

	/// <summary>Runs the <c>#DllLoad</c> at <paramref name="location"/>, its path as it was expanded before <c>#Startup</c>.</summary>
	internal void LoadDll(Script script, int location)
	{
		var (load, directory) = GetDllLoad(location);
		script.LoadDll(load.Path, !load.IgnoreMissing, directory);
	}

	/// <summary>The <c>#DllLoad</c> at <paramref name="location"/> as expanded at launch, with the folder of the file it is
	/// written in, which the load searches.</summary>
	internal (SourceDllLoad Load, string Directory) GetDllLoad(int location)
	{
		var (instance, site) = Find(location);
		var index = instance == null ? -1 : System.Array.FindIndex(instance.Source.DllLoads, load => load.Site == site);
		if (index < 0) throw new InvalidOperationException("No #DllLoad is recorded at this location.");
		return (instance.Source.DllLoads[index] with { Path = instance.DllPaths[index] }, instance.DllDirectories[index]);
	}

	private string ExpandDllPath(string path, string lineFile) => PathVariables.Expand(path, name =>
		{
			var literal = "%" + name + "%";
			var root = ScriptFullPath;
			return name.ToUpperInvariant() switch
			{
				"A_LINEFILE" => lineFile.Length != 0 ? lineFile : literal,
				"A_SCRIPTDIR" => root is null or "*" ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(root) ?? literal,
				"A_SCRIPTFULLPATH" => root is null or "*" ? literal : root,
				"A_SCRIPTNAME" => (isSourceExecution ? application.StartupName : null)
					?? (root is null or "*" ? literal : Path.GetFileName(root)),
				"A_ISCOMPILED" => (IsCompiled == true).ToString(),
				_ => null,
			};
		});

	internal bool OwnsClass(Type type)
	{
		for (var current = type; current != null; current = current.DeclaringType)
		{
			if (moduleNames.ContainsKey(current)) return true;
			if (!current.IsNestedPublic) return false;
		}
		return false;
	}

	/// <summary>Writes the load-time warnings of <paramref name="added"/>, the entry instance's first and then the others nearest first.</summary>
	private void EmitWarnings(Instance[] added, string defaultMode)
	{
		// The entry instance's warnings come first, then the others from the last added back.
		foreach (var instance in added)
			if (instance == entry)
				EmitWarnings(instance, defaultMode);
		for (var i = added.Length - 1; i >= 0; i--)
			if (added[i] != entry)
				EmitWarnings(added[i], defaultMode);
	}

	private void EmitWarnings(Instance instance, string defaultMode)
	{
		foreach (var warning in instance.Source.Warnings)
		{
			// One that is on follows the running program's default, also in an imported compiled file.
			var mode = warning.Mode == "On" ? defaultMode : warning.Mode;
			if (mode == "Off") continue;
			var site = Resolve(instance, warning.Site);
			// The application's own file is the one a warning need not name.
			var isMainFile = site.FileIndex >= 0 && files[site.FileIndex].LineFile.Length == 0;
			var file = site.FileIndex >= 0 && !isMainFile ? site.File : null;
			var where = site.Line > 0 && file != null ? " of " + Path.GetFileName(file) : "";
			if (mode == "StdOut")
				Files.FileAppend((site.Line > 0 ? $"{(file != null ? file + " " : "")}({site.Line}) : ==> " : "")
					+ "Warning: " + warning.Message + "\n", "*");
			else if (mode == "OutputDebug")
				Keysharp.Builtins.Debug.OutputDebug("Warning: " + warning.Message
					+ (site.Line > 0 ? $"\n\nLine: {site.Line}{where}" : ""));
			else
				Errors.ShowWarning("Warning: " + warning.Message + CreateWarningContext(site.FileIndex, site.Line, file, where));
		}
	}

	private string CreateWarningContext(int index, int line, string file, string where)
	{
		if (line <= 0) return "";
		if (GetSourceLines(index, line) is not { } lines) return $"\n\nLine: {line}{where}";
		var text = new System.Text.StringBuilder("\n\n");
		if (file != null) text.Append("In ").Append(Path.GetFileName(file)).Append(":\n");
		for (int current = line, shown = 0; current <= lines.Length && shown < 3; current++)
		{
			var content = lines[current - 1].Trim();
			if (current != line && content.Length == 0) continue;
			text.Append(current == line ? "▶\t" : "\t").Append(current).Append(": ").Append(content).Append('\n');
			shown++;
		}
		return text.Append("\nFor more details, read the documentation for #Warn.").ToString();
	}

	private Instance GetInstance(Type owner) => InstanceOf(Current, owner) is { } instance ? instance
		: throw new InvalidOperationException("The source site belongs to another compiled unit.");
}

public partial class Script
{
	// Generated code passes the location a frame stamp would record, its scope's base plus a site.
	public static object GetSourceLine(int location) => (long)TheScript.Units.GetSourceLine(location);
	public static object GetSourceFile(int location) => TheScript.Units.GetSourceFile(location);
	public static void LoadUnitDll(int location) => TheScript.Units.LoadDll(TheScript, location);
	/// <summary>Records successful CLR setup without executing a module body under the CLR lock.</summary>
	public static void ModuleReady(Type module) => TheScript.Units.ModuleReady(module);
	/// <summary>Starts a module at a shared first-use boundary.</summary>
	public static void UseModule(Type module) => TheScript.Units.UseModule(module);
	public static ref T ModuleField<T>(Type module, ref T value)
	{
		UseModule(module);
		return ref value;
	}
	public static ref readonly T ModuleValue<T>(Type module, in T value)
	{
		UseModule(module);
		return ref value;
	}

	/// <summary>
	/// The script a generated program class uses. Its graph is registered and its script exists before any of its code
	/// runs, so every unit shares it.
	/// </summary>
	public static Script ForProgram(Type program) => TheScript is { } script && script.Units == CompiledUnitLoader.ForProgram(program) ? script
		: throw new InvalidOperationException("A compiled unit was initialized before its application's script.");

	public void SetApplicationName()
	{
		var application = Units.Application;
		SetName(Units.IsSourceExecution ? application.IsStdin ? "*" : application.ScriptPath : Units.ScriptFullPath,
			Units.IsSourceExecution ? application.StartupName : null);
	}

	public bool HandleApplicationSingleInstance(bool errorStdOut)
	{
		var mode = Manifest?.SingleInstance ?? (Units.IsSourceExecution && Units.Application.IsStdin ? null : "Prompt");
		return mode != null && HandleSingleInstance(ScriptName, SingleInstanceMode(mode), errorStdOut);
	}

	// Every launch reaches this with "Prompt" at least, and Enum.Parse JIT-compiles its generic parser.
	private static eScriptInstance SingleInstanceMode(string mode) =>
		mode.Equals("Force", StringComparison.OrdinalIgnoreCase) ? eScriptInstance.Force
		: mode.Equals("Ignore", StringComparison.OrdinalIgnoreCase) ? eScriptInstance.Ignore
		: mode.Equals("Prompt", StringComparison.OrdinalIgnoreCase) ? eScriptInstance.Prompt
		: mode.Equals("Off", StringComparison.OrdinalIgnoreCase) ? eScriptInstance.Off
		: throw new ArgumentException($"Invalid #SingleInstance mode '{mode}'. Expected Force, Ignore, Prompt or Off.");
}
