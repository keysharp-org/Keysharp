using Keysharp.Components.Scripting;
using Keysharp.Compilation.Syntax;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	// The CodeId hashes the interface before the shapes inline C# declares are read, which leaves their parts unset.
	private static readonly JsonSerializerOptions unitInterfaceJsonOptions = new()
	{
		MaxDepth = 256, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
	};
	private const string ProgramTypeName = "Keysharp.CompiledMain.Program";
	private const string DependencyAlias = "KSDep";

	/// <summary>One unit of the request's graph: its source groups in canonical order, its modules, the instances its slots
	/// bind, its descriptor and instance once described, and its canonical unit once emitted.</summary>
	private sealed class PlannedUnit
	{
		internal int[] Groups = [];
		internal readonly List<string> Modules = [];
		// Each top-level module class's unit-local name.
		internal readonly Dictionary<string, string> TopLevelTypeNames = new(StringComparer.Ordinal);
		internal readonly List<int> Slots = [];
		internal CompiledUnit Unit;
		internal UnitDescriptor Descriptor => Unit.Descriptor;
		internal UnitInstance Instance;
	}

	/// <summary>Where a module is in the graph: the instance holding it, its module slot there and its type's metadata name.</summary>
	private readonly record struct ModulePlace(int Instance, int Slot, string TypeName);

	/// <summary>
	/// Emits the request's unit plan as a dependency graph. The selected artifacts' instances come first, unchanged; each
	/// other unit, dependencies first, is ordered and named, binds its slots, takes its part of the program's source
	/// metadata, computes its CodeId from its code and the InterfaceIds of the instances it binds, and is emitted
	/// against the images those instances use. Every unit is built the same way, the one holding the application's file
	/// included: which module a run enters, and how the application starts, are the graph's schedule and application
	/// metadata. Returns the error text when a unit fails to emit.
	/// </summary>
	private string BuildUnitGraph(ScriptCompilationResult compilation, string exeDir, IEnumerable<string> defines,
		string applicationName, UnitEmissionScope scope, bool emitCode)
	{
		var plan = compilation.UnitPlan ?? throw new InvalidOperationException("The compilation has no unit plan.");
		var partition = plan.Partition;
		var sealedCount = plan.Sealed.Length;
		var units = new PlannedUnit[sealedCount + partition.Units.Length];
		// Every module's place, filled as units are named. Nothing a selected artifact holds depends on this request's source.
		var places = new Dictionary<string, ModulePlace>(StringComparer.Ordinal);
		// An imported instance installs the files of the artifact that compiled it; each such table is stored once.
		var assetScopes = new List<IReadOnlyDictionary<string, byte[]>>();
		var scopeIndexes = new Dictionary<IReadOnlyDictionary<string, byte[]>, int>(ReferenceEqualityComparer.Instance);
		for (var index = 0; index < sealedCount; index++)
		{
			// An artifact's instances are listed together and in order, so its bindings are rebased onto this graph.
			var instance = plan.Sealed[index];
			var unit = units[index] = new PlannedUnit { Unit = instance.Unit };
			unit.Slots.AddRange(instance.Instance.Bindings.Select(binding => index - instance.Index + binding));
			unit.Modules.AddRange(instance.ModuleNames);
			var modules = unit.Unit.Descriptor.Modules;
			for (var position = 0; position < modules.Length; position++)
				places[instance.ModuleNames[position]] = new(index, modules[position].Address.ModuleSlot, modules[position].Address.TypeName);
			if (!scopeIndexes.TryGetValue(instance.Assets, out var assetScope))
			{
				scopeIndexes.Add(instance.Assets, assetScope = assetScopes.Count);
				assetScopes.Add(instance.Assets);
			}
			unit.Instance = new UnitInstance { CodeId = instance.Instance.CodeId, Bindings = [.. unit.Slots], Source = instance.Source, AssetScope = assetScope };
			scope.UsePinned(unit.Unit);
		}

		var topClasses = compilation.ModuleClasses;
		// Each top-level class's code with its own name left out. It names other module classes only through its aliases
		// and its sites only from its base, so the hash depends on nothing outside the class.
		var scopeHashes = topClasses.ToDictionary(type => type.Key, type => UnitKeyWriter.HashOf(writer =>
			UnitKeyWriter.WriteTree(writer, RenameClass(type.Value, "_"))), StringComparer.Ordinal);
		// A module of a unit built before this one, which only a dependency can be, by what an importer can observe of that
		// unit and the module's place in it, so an edit that leaves the unit's interface unchanged does not reorder a cycle.
		string ExternalColor(string top) => places.TryGetValue(top, out var place)
			? ShapeHash("unit", units[place.Instance].Descriptor.InterfaceId, place.Slot.ToString(CultureInfo.InvariantCulture), place.TypeName)
			: throw new InvalidOperationException($"Module {top} is referenced before its unit is built.");

		var trees = new List<Lazy<CompilationUnitSyntax>>(units.Length);
		var headers = new List<string>(units.Length);
		var parts = compilation.ExportsProject ? new List<UnitSourceParts>(units.Length) : null;
		// Units taken from earlier requests' lowerings, and records of this request's for later ones, stored once all are built.
		var reuse = compilation.SourceReuse;
		var groupsByPath = reuse == null ? null : plan.Groups.ToDictionary(group => group.Path ?? "", group => group.Index, Keysharp.Parsing.Syntax.Parser.SourcePathComparer);
		var records = new List<SourceUnitRecord>();
		try
		{
		var libraryReferences = CompilationReferences(exeDir, false);
		string libraryReferenceKey = null, inlineReferenceKey = null;
		var defineSet = (defines ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
		var parseOptions = new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular);
		var inlineTrees = BuildInlineTrees(compilation, parseOptions);
		static string Top(string module) => module.IndexOf('.') is var dot and >= 0 ? module[..dot] : module;
		// Units are ordered, named, slotted, described and emitted dependencies first: an importer's CodeId has its
		// dependencies' InterfaceIds, which a unit not cached has only once it is emitted.
		for (var position = 0; position < partition.Units.Length; position++)
		{
			var index = sealedCount + position;
			var record = reuse?.Reused.GetValueOrDefault(position);
			var unit = units[index] = new PlannedUnit { Groups = record != null ? [.. record.Groups.Select(group => groupsByPath[group.Path])]
				: CanonicalOrder(plan, partition.Units[position].Groups, scopeHashes, compilation.ScopeAliases, ExternalColor) };
			foreach (var group in unit.Groups)
				unit.Modules.AddRange(plan.Groups[group].Modules);
			// Each group's initial module is named by its place in the unit, whichever file the application is. Any other
			// top-level module, which only a custom AHK module is, keeps its name.
			for (var i = 0; i < unit.Groups.Length; i++)
				unit.TopLevelTypeNames[plan.Groups[unit.Groups[i]].Root] = Keysharp.Internals.Scripting.ModulePaths.FileModuleName(i);
			foreach (var top in unit.Modules.Where(module => !module.Contains('.')))
				unit.TopLevelTypeNames.TryAdd(top, top);
			for (var slot = 0; slot < unit.Modules.Count; slot++)
			{
				var module = unit.Modules[slot];
				var dot = module.IndexOf('.');
				places[module] = new(index, slot, GetModuleMetadataName(unit.TopLevelTypeNames[dot < 0 ? module : module[..dot]] + (dot < 0 ? "" : module[dot..])));
			}
			bool Owns(string module) => places.TryGetValue(Top(module), out var place) && place.Instance == index;
			void Bind(int instance)
			{
				if (instance != index && !unit.Slots.Contains(instance)) unit.Slots.Add(instance);
			}
			foreach (var group in unit.Groups)
				foreach (var dependency in plan.Groups[group].Dependencies)
					Bind(sealedCount + partition.GroupUnits[dependency]);
			foreach (var group in unit.Groups)
				foreach (var instance in plan.Groups[group].SealedDependencies)
					Bind(instance);
			// A dependency's own slots are reachable through its signatures, so they bind the same instances here.
			for (var slot = 0; slot < unit.Slots.Count; slot++)
				foreach (var transitive in units[unit.Slots[slot]].Slots)
					Bind(transitive);
			if (unit.Slots.Any(slot => slot >= index))
				throw new InvalidOperationException("A unit depends on a unit that is emitted after it.");

			// A unit taken from an earlier request's lowering: its code is that request's, and its source metadata this one's.
			if (record != null)
			{
				if (record.ReferenceKey != (libraryReferenceKey ??= ReferenceKey(libraryReferences)))
					throw new SourceReuseMismatchException("The framework references changed.");
				unit.Unit = scope.Reuse(record.CodeId) ?? throw new SourceReuseMismatchException($"Unit {record.CodeId} is no longer cached.");
				var reusedSites = new List<int> { 0 };
				reusedSites.AddRange(record.Sites.Select(reuse.FromParsed));
				if (unit.Unit.Descriptor.SourceSiteCount != reusedSites.Count)
					throw new SourceReuseMismatchException($"Unit {record.CodeId} addresses another number of sites.");
				trees.Add(null);
				headers.Add(null);
				reuse.ReusedInstances.Add(index);
				unit.Instance = new UnitInstance
				{
					CodeId = record.CodeId,
					Bindings = [.. unit.Slots],
					Source = UnitSource(compilation, plan, unit, reusedSites, places) with { CodeId = record.CodeId },
				};
				continue;
			}

			// What an alias stands for in this unit's code: its own class, or the class of the instance bound to a slot.
			NameSyntax ReferenceTo(string top)
			{
				var place = places.TryGetValue(top, out var found) ? found
					: throw new InvalidOperationException($"Module {top} is referenced before its unit is built.");
				if (place.Instance == index)
					return SyntaxFactory.ParseName("global::" + ProgramTypeName + "." + unit.TopLevelTypeNames[top]);
				var slot = unit.Slots.IndexOf(place.Instance);
				if (slot < 0)
					throw new InvalidOperationException($"Module {top} is referenced outside its importer's dependency closure.");
				return SyntaxFactory.ParseName(DependencyAlias + slot + "::" + place.TypeName.Replace('+', '.'));
			}

			// The top-level classes in the unit's canonical order, under their unit-local names. Each addresses its sites from
			// its base, which follows the sites of the classes before it in the instance's table, and its aliases name the
			// unit's own classes or those of the dependencies bound to its slots.
			var siteOrder = new List<int> { 0 };
			var scopes = new List<(string Top, string Name, int Offset, NameSyntax[] Targets)>();
			foreach (var (top, name) in unit.TopLevelTypeNames)
			{
				scopes.Add((top, name, siteOrder.Count, [.. compilation.ScopeAliases.GetValueOrDefault(top, []).Select(ReferenceTo)]));
				siteOrder.AddRange(compilation.ScopeSites.GetValueOrDefault(top, []));
			}
			// The code addresses only these. The sites only warnings name follow them in the instance's metadata and are
			// not part of the unit's layout, so which warnings a #Warn policy selects never changes its CodeId.
			var codeSites = siteOrder.Count;
			// The unit's classes go into its own operator manifest when one declares an operator or derives from a class of
			// another unit that has one, so a derived class finds what it inherits however the program is split.
			var operatorClasses = plan.Schedule.Operators.Where(entry => Owns(entry.Module)).ToArray();
			var hasOperators = operatorClasses.Any(entry => entry.Declares || entry.BaseModule != null
				&& places.TryGetValue(Top(entry.BaseModule), out var basePlace) && basePlace.Instance != index && units[basePlace.Instance].Descriptor.HasOperators);
			var operatorScopes = scopes.Where(scope => operatorClasses.Any(entry => Top(entry.Module) == scope.Top)).Select(scope => scope.Name).ToArray();
			// The inline C# that extends the unit's module classes, its compiler-written declarations renamed with them.
			var ownInlineSources = compilation.InlineSources.Select((inline, position) => (inline, position))
				.Where(entry => Owns(entry.inline.Module)).ToArray();
			var ownInline = ownInlineSources
				.Select(entry => inlineTrees[entry.position].WithRootAndOptions(RenameInlineModules(inlineTrees[entry.position].GetCompilationUnitRoot(), unit.TopLevelTypeNames), inlineTrees[entry.position].Options))
				.ToArray();
			var instanceSource = UnitSource(compilation, plan, unit, siteOrder, places);

			// The tree is needed only to emit or print the unit, so a cache hit never builds it.
			var isPartial = ownInline.Length != 0;
			var tree = CreateUnitTree(topClasses, scopes, unit.Slots.Count, hasOperators, operatorScopes);
			trees.Add(tree);
			headers.Add($"// Unit {index}: {string.Join(", ", instanceSource.Files.Take(unit.Groups.Length).Select(file => file.Name))}");
			if (compilation.ExportsProject)
			{
				string SourceFile(string module) => plan.Groups[plan.ModuleGroups[module]].Path;
				parts.Add(new UnitSourceParts(ownInline, [.. ownInlineSources.Select(entry => SourceFile(entry.inline.Module))],
					[.. scopes.Select(scope => (scope.Name, SourceFile(scope.Top)))]));
			}

			// A module outside the unit's closure, a unit not built yet included, gets an address no interface may name, so
			// validation rejects any binding to it.
			var modules = compilation.DescribeModules(unit.Modules, module => places.TryGetValue(module, out var place)
				? new(place.Instance == index ? -1 : unit.Slots.IndexOf(place.Instance) is var slot and >= 0 ? slot : -2, place.Slot, place.TypeName)
				: new(-2, 0, GetModuleMetadataName(module)));
			if (position == partition.Units.Length - 1) compilation.DescribeModules = null;
			var capabilities = unit.Modules.SelectMany(module => plan.Schedule.Capabilities.GetValueOrDefault(module) ?? []).ToArray();
			var persistent = unit.Modules.Any(plan.Schedule.Persistent.Contains);
			string[] Requirements(IReadOnlyDictionary<string, SortedSet<string>> byModule) => [.. unit.Modules
				.SelectMany(module => (IEnumerable<string>)byModule.GetValueOrDefault(module) ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
				.Order(StringComparer.OrdinalIgnoreCase)];
			var components = Requirements(plan.Schedule.Components);
			var providers = Requirements(plan.Schedule.Providers);
			// Slot topology: each slot's own slots, as slots of this unit. Equal CodeIds bound to separate instances
			// and one instance shared by two dependencies therefore differ.
			var slotMaps = unit.Slots.Select(instance => units[instance].Slots.Select(inner => unit.Slots.IndexOf(inner)).ToArray()).ToArray();
			var dependencies = unit.Slots.Select((instance, slot) => new UnitDependency(slot, units[instance].Descriptor.InterfaceId,
				units[instance].Descriptor.NameId, slotMaps[slot])).ToArray();
			// Inline C# is compiled against the broader framework and package references; other code only needs the curated set.
			var references = isPartial ? compilation.ReferenceSnapshot : libraryReferences;
			var referenceKey = isPartial ? inlineReferenceKey ??= ReferenceKey(references)
				: libraryReferenceKey ??= ReferenceKey(libraryReferences);
			var moduleBytes = JsonSerializer.SerializeToUtf8Bytes(modules, unitInterfaceJsonOptions);

			string codeId;
			using (var key = new UnitKeyWriter())
			{
				key.Add(CompiledUnitFormat.Version.ToString(CultureInfo.InvariantCulture));
				// The contracts fix the identity policy and the carriers.
				key.Add(typeof(CompiledUnitIdentity).Module.ModuleVersionId.ToString());
				key.Add(typeof(CompilerHelper).Module.ModuleVersionId.ToString());
				key.Add(typeof(CSharpCompilation).Module.ModuleVersionId.ToString());
				// The emitted code is a function of these: each class's code, name, site base and alias targets, and whether
				// the holder, whose other members are fixed, collects their operator declarations.
				key.Add(scopes.Count.ToString(CultureInfo.InvariantCulture));
				foreach (var (top, name, offset, targets) in scopes)
				{
					key.Add(scopeHashes[top]);
					key.Add(name);
					key.Add(offset.ToString(CultureInfo.InvariantCulture));
					key.Add(targets.Length.ToString(CultureInfo.InvariantCulture));
					foreach (var target in targets) key.Add(target.ToString());
				}
				key.Add(hasOperators ? "operators" : "");
				key.AddBytes(moduleBytes);
				key.Add(codeSites.ToString(CultureInfo.InvariantCulture));
				key.Add(dependencies.Length.ToString(CultureInfo.InvariantCulture));
				for (var slot = 0; slot < dependencies.Length; slot++)
				{
					key.Add(dependencies[slot].InterfaceId);
					key.Add(string.Join(',', slotMaps[slot]));
				}
				key.Add(defineSet.Length.ToString(CultureInfo.InvariantCulture));
				foreach (var define in defineSet) key.Add(define);
				key.Add(referenceKey);
				key.Add(string.Join('\n', capabilities));
				key.Add(persistent ? "persistent" : "");
				key.Add(string.Join('\n', components));
				key.Add(string.Join('\n', providers));
				AddInlineInputs(key, ownInline, compilation);
				codeId = key.Finish();
			}

			string nameId;
			using (var key = new UnitKeyWriter())
			{
				key.AddBytes(moduleBytes);
				key.Add(hasOperators ? "operators" : "");
				nameId = key.Finish();
			}
			var descriptor = new UnitDescriptor
			{
				CreatorVersion = CompiledUnitFormat.CreatorVersion,
				CodeId = codeId,
				NameId = nameId,
				Modules = modules,
				SourceSiteCount = codeSites,
				Dependencies = dependencies,
				Capabilities = capabilities,
				IsPersistent = persistent,
				HasOperators = hasOperators,
				RequiredComponents = components,
				RequiredProviders = providers,
			};
			// A unit with inline C# reports that C#'s warnings from its emission, so it is never reused across requests.
			unit.Unit = scope.GetOrEmit(codeId, () => EmitUnit(compilation, tree.Value, ownInline, descriptor,
				[.. unit.Slots.Select(instance => units[instance].Unit)], references, exeDir), reusable: ownInline.Length == 0);
			unit.Instance = new UnitInstance
			{
				CodeId = codeId,
				Bindings = [.. unit.Slots],
				Source = instanceSource with { CodeId = codeId },
			};
			// A later request may take this lowering when nothing it read differs: not the application's unit, whose
			// lowering holds the request's own data, nor one with inline C# or a selected artifact's code in reach.
			var recordedSites = reuse == null ? null : siteOrder.Skip(1).Select(reuse.ToParsed).ToArray();
			if (reuse != null && ownInline.Length == 0 && unit.Groups.All(reuse.GroupStates.ContainsKey) && unit.Slots.All(slot => slot >= sealedCount)
				&& unit.Modules.All(reuse.Effects.ContainsKey) && !recordedSites.Contains(null))
				records.Add(new SourceUnitRecord(reuse.Fingerprint, referenceKey, [.. unit.Groups.Select(group => reuse.GroupStates[group])],
					[.. unit.Groups.Select(group => plan.Groups[group].Modules.Select(module => reuse.Effects[module]).ToArray())],
					[.. recordedSites.Select(site => site.Value)], codeId,
					[.. partition.Units[position].Dependencies.Select(dependency => (SourceUnitRecord.UnitKey(partition.Units[dependency].Groups
						.Select(group => plan.Groups[group].Path)), units[sealedCount + dependency].Descriptor.CodeId))]));
		}
		foreach (var unitRecord in records) UnitCodeCache.StoreSource(unitRecord);
		}
		finally
		{
			compilation.DescribeModules = null;
			// Written also when a unit's C# fails to compile, for finding the fault in it.
			if (emitCode)
				compilation.GeneratedCode = string.Join(Environment.NewLine, trees.Select((tree, index) =>
					headers[index] + Environment.NewLine + PrettyPrinter.Print(tree.Value)));
		}
		compilation.UnitTrees = trees;
		compilation.UnitCodeHeaders = headers;
		compilation.UnitParts = parts;
		// The schedule addresses each module by its instance and slot in this graph, a selected artifact's included.
		GraphModuleReference Ref(string module) => new(places[module].Instance, places[module].Slot);
		GraphModuleReference[] Refs(IEnumerable<string> modules) => [.. modules.Select(Ref)];
		var schedule = plan.Schedule;
		compilation.CompiledGraph = new CompiledUnitGraph
		{
			Units = [.. units.Select(unit => unit.Unit).DistinctBy(unit => unit.Descriptor.CodeId)],
			Instances = [.. units.Select(unit => unit.Instance)],
			AssetScopes = assetScopes,
			Schedule = new GraphSchedule
			{
				Entry = Ref(schedule.Entry),
				Startup = Refs(schedule.Startup),
				Declarations = Refs(schedule.Declarations),
				AutoExecute = Refs(plan.ModuleExecutionOrder),
				ScriptThread = Refs(schedule.ScriptThread),
			},
			Application = compilation.Application with
			{
				Name = applicationName,
				Resources = compilation.ResourceSnapshot,
				Manifest = compilation.Manifest?.WriteBinary(),
			},
		};
		return null;
	}

	// Keep the lazy factory independent of the request's binding and source-reuse state. The tree's members are the scopes'
	// namespaces in order, then the program holder's.
	private static Lazy<CompilationUnitSyntax> CreateUnitTree(IReadOnlyDictionary<string, ClassDeclarationSyntax> topClasses,
		IReadOnlyList<(string Top, string Name, int Offset, NameSyntax[] Targets)> scopes, int slotCount, bool hasOperators, string[] operatorScopes)
		=> new(() => SyntaxFactory.CompilationUnit()
			.WithExterns(SyntaxFactory.List(Enumerable.Range(0, slotCount).Select(slot => SyntaxFactory.ExternAliasDirective(DependencyAlias + slot))))
			.AddMembers([.. scopes.Select(scope => Lowerer.ScopeNamespace(RenameClass(topClasses[scope.Top], scope.Name)
					.AddMembers(Lowerer.ScopeSitesDeclaration(scope.Offset)), scope.Targets)),
				SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName("Keysharp.CompiledMain"))
					.AddMembers(UnitProgram(hasOperators ? [Lowerer.OperatorManifest(operatorScopes)] : []))]));

	private static string GetModuleMetadataName(string codeName) => ProgramTypeName + "+" + codeName.Replace('.', '+');

	/// <summary>
	/// Compiles each request that takes units from earlier lowerings once more, lowering all, and requires the same graph,
	/// source metadata and warnings. Replay reproduces only the lowering effects it lists, so Debug builds always check
	/// that the list is complete; <c>KEYSHARP_VERIFY_SOURCE_REUSE=1</c> enables the check in a release daemon.
	/// </summary>
	internal static bool VerifySourceReuse { get; set; } =
#if DEBUG
		true;
#else
		Environment.GetEnvironmentVariable("KEYSHARP_VERIFY_SOURCE_REUSE") == "1";
#endif

	private static void CompareWithLowered(ScriptCompilationResult reused, (byte[] Bytes, string Text, ScriptCompilationResult Compilation) lowered)
	{
		var full = lowered.Compilation?.CompiledGraph ?? throw new InvalidOperationException("Lowering every unit failed where reusing some succeeded: " + lowered.Text);
		var graph = reused.CompiledGraph;
		string Json<T>(T value) => JsonSerializer.Serialize(value, unitInterfaceJsonOptions);
		void Same(string what, string left, string right)
		{
			if (left != right)
				throw new InvalidOperationException($"A request reusing source units differs in {what} from one lowering them:\n{left}\n{right}");
		}
		Same("instances", Json(graph.Instances.Select(instance => new { instance.CodeId, instance.Bindings, instance.AssetScope })),
			Json(full.Instances.Select(instance => new { instance.CodeId, instance.Bindings, instance.AssetScope })));
		for (var index = 0; index < graph.Instances.Length; index++)
			Same($"instance {index}'s source metadata", Json(graph.Instances[index].Source), Json(full.Instances[index].Source));
		Same("schedule", Json(graph.Schedule), Json(full.Schedule));
		Same("application", Json(graph.Application with { Resources = null }), Json(full.Application with { Resources = null }));
		Same("warnings", reused.Warnings ?? "", lowered.Compilation.Warnings ?? "");
		Same("components", string.Join(',', reused.RequiredComponents.Order()), string.Join(',', lowered.Compilation.RequiredComponents.Order()));
		Same("providers", string.Join(',', reused.RequiredProviders.Order()), string.Join(',', lowered.Compilation.RequiredProviders.Order()));
	}

	/// <summary>
	/// The unit's part of the program's source metadata, in its own layout: the sites of its classes as
	/// <paramref name="codeSites"/> orders them, then those only its warnings name. A warning goes with the class it was
	/// found in, and one without a site or class with the application's file. Each group's root file comes first, in
	/// group order, and the files sites name follow in first-use order; only presentation data moves, as the code
	/// addresses sites, not files.
	/// </summary>
	private static SourceMetadata UnitSource(ScriptCompilationResult compilation, SourceUnitPlan plan, PlannedUnit unit, IReadOnlyList<int> codeSites,
		IReadOnlyDictionary<string, ModulePlace> places)
	{
		var source = compilation.SourceMetadata;
		var sites = codeSites.ToList();
		var local = new Dictionary<int, int>();
		for (var i = 1; i < sites.Count; i++) local.TryAdd(sites[i], i);
		var holdsApplication = unit.Groups.Contains(plan.MainGroup);
		var warnings = new List<SourceWarning>();
		for (var i = 0; i < source.Warnings.Length; i++)
		{
			var warning = source.Warnings[i];
			var scope = compilation.WarningScopes[i];
			if (!(warning.Site == 0 || scope == null ? holdsApplication : unit.TopLevelTypeNames.ContainsKey(scope))) continue;
			if (warning.Site != 0 && !local.ContainsKey(warning.Site))
			{
				local.Add(warning.Site, sites.Count);
				sites.Add(warning.Site);
			}
			warnings.Add(warning with { Site = warning.Site == 0 ? 0 : local[warning.Site] });
		}
		var fileLocal = new Dictionary<int, int>();
		var files = new List<int>();
		foreach (var file in unit.Groups.Select(group => plan.GroupFiles[group]).Concat(sites.Skip(1).Select(site => source.Sites[site].FileIndex)))
			if (fileLocal.TryAdd(file, files.Count)) files.Add(file);
		var typeNames = unit.Modules.ToDictionary(module => GetModuleMetadataName(module), module => places[module].TypeName, StringComparer.Ordinal);
		return source with
		{
			Files = [.. files.Select(file => source.Files[file])],
			GroupFiles = [.. Enumerable.Range(0, unit.Groups.Length)],
			Sites = [.. sites.Select((site, index) => index == 0 ? default : source.Sites[site] with { FileIndex = fileLocal[source.Sites[site].FileIndex] })],
			Warnings = [.. warnings],
			DllLoads = [.. source.DllLoads.Where(load => local.TryGetValue(load.Site, out var at) && at < codeSites.Count)
				.Select(load => load with { Site = local[load.Site] })],
			// The runtime reads these by type name, so sorting them keeps the program's module order out of the unit's metadata.
			ModuleNames = [.. source.ModuleNames.Where(name => typeNames.ContainsKey(name.TypeName))
				.Select(name => name with { TypeName = typeNames[name.TypeName] }).OrderBy(name => name.TypeName, StringComparer.Ordinal)],
		};
	}

	private static ClassDeclarationSyntax RenameClass(ClassDeclarationSyntax type, string name)
	{
		var renamed = type.WithIdentifier(SyntaxFactory.Identifier(name).WithTriviaFrom(type.Identifier));
		return renamed.WithMembers(SyntaxFactory.List(renamed.Members.Select(member => member is ConstructorDeclarationSyntax constructor
			? constructor.WithIdentifier(SyntaxFactory.Identifier(name).WithTriviaFrom(constructor.Identifier)) : member)));
	}

	/// <summary>
	/// The holder of a unit's modules, the same in every unit but for its operator manifest. It shares the running
	/// script, which the runtime creates before any unit code runs. Each module class and any inline C# adds to it in a
	/// declaration of its own. Its empty static constructor, like a module class's, keeps its fields from initializing
	/// before the loader has registered the unit.
	/// </summary>
	private static ClassDeclarationSyntax UnitProgram(IEnumerable<MemberDeclarationSyntax> members)
	{
		var holder = (ClassDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration($$"""
			public partial class Program
			{
				private static readonly global::Keysharp.Runtime.Script MainScript = global::Keysharp.Runtime.Script.ForProgram(typeof(Program));
				private static readonly int {{NameMangler.SourceBaseField}} = global::{{ProgramTypeName}}.MainScript.Units.GetSiteBase(typeof(Program));
				static Program()
				{
				}
			}
			""");
		return holder.AddMembers([.. members]);
	}

	/// <summary>
	/// Renames the module classes an inline tree declares under <c>Program</c> to their unit-local names, as
	/// <see cref="RenameClass"/> renames the lowered ones, constructors included. The rest of the C# is the script's.
	/// </summary>
	private static CompilationUnitSyntax RenameInlineModules(CompilationUnitSyntax inline, IReadOnlyDictionary<string, string> topLevelTypeNames)
	{
		var programs = inline.Members.OfType<BaseNamespaceDeclarationSyntax>().SelectMany(ns => ns.Members.OfType<ClassDeclarationSyntax>())
			.Where(type => type.Identifier.ValueText == "Program");
		return inline.ReplaceNodes(programs.SelectMany(program => program.Members.OfType<ClassDeclarationSyntax>())
				.Where(type => topLevelTypeNames.TryGetValue(type.Identifier.ValueText, out var name) && name != type.Identifier.ValueText),
			(original, _) => RenameClass(original, topLevelTypeNames[original.Identifier.ValueText]));
	}

	/// <summary>
	/// Orders the source groups of a unit by their bound code rather than by the order the request reached them,
	/// so a unit's canonical code does not depend on which member of a cycle an import enters through.
	/// <para>A group's shape is the code of its top-level classes, which holds no program-wide name or site, together with
	/// the module classes their aliases stand for, in alias order: those are the roles of its imports. A module of another
	/// unit, which is built first, takes <paramref name="external"/>'s color. Colors start from shapes and are refined by
	/// each group's ordered references and by who references it at which place, until the partition is stable. While
	/// groups are still alike, the first of the first such cell is individualized and the colors refined again. Where
	/// alike groups are not interchangeable, the request order picks among them, which can only cost a cache miss: the
	/// CodeId hashes the code that order produces.</para>
	/// </summary>
	private static int[] CanonicalOrder(SourceUnitPlan plan, int[] groups, IReadOnlyDictionary<string, string> scopeHashes,
		IReadOnlyDictionary<string, string[]> scopeAliases, Func<string, string> external)
	{
		if (groups.Length == 1) return groups;
		var local = new Dictionary<int, int>();
		for (var i = 0; i < groups.Length; i++) local[groups[i]] = i;
		// Each group's references in alias order: another group of the unit by its local index, any other by a color.
		var references = new (int Local, string Color)[groups.Length][];
		var colors = new string[groups.Length];
		for (var i = 0; i < groups.Length; i++)
		{
			var tops = plan.Groups[groups[i]].Modules.Where(module => !module.Contains('.')).ToArray();
			var shape = ShapeHash([.. tops.Select(top => scopeHashes[top])]);
			var names = tops.SelectMany(top => scopeAliases.GetValueOrDefault(top, []));
			references[i] = [.. names.Select(name => plan.ModuleGroups.TryGetValue(name, out var group) && local.TryGetValue(group, out var member)
				? (member, null) : (-1, external(name)))];
			colors[i] = ShapeHash([shape, .. references[i].Select(reference => reference.Color ?? "@")]);
		}
		var members = Enumerable.Range(0, groups.Length).ToArray();
		while (true)
		{
			colors = Refine(members, colors, references);
			var cell = members.GroupBy(member => colors[member]).Where(same => same.Count() > 1)
				.OrderBy(same => same.Key, StringComparer.Ordinal).FirstOrDefault();
			if (cell == null) break;
			var first = cell.First();
			colors[first] = ShapeHash(colors[first], "individual");
		}
		return [.. members.OrderBy(member => colors[member], StringComparer.Ordinal).Select(member => groups[member])];
	}

	// Refines colors by each group's ordered references and the places it is referenced from, until no class splits.
	private static string[] Refine(int[] members, string[] colors, (int Local, string Color)[][] references)
	{
		var classes = colors.Distinct(StringComparer.Ordinal).Count();
		while (true)
		{
			var incoming = members.ToDictionary(member => member, _ => new List<string>());
			foreach (var member in members)
				for (var position = 0; position < references[member].Length; position++)
					if (references[member][position].Local is var target and >= 0)
						incoming[target].Add(colors[member] + "/" + position.ToString(CultureInfo.InvariantCulture));
			var next = members.Select(member => ShapeHash([colors[member], .. references[member].Select(reference => reference.Local >= 0 ? colors[reference.Local] : ""),
				.. incoming[member].Order(StringComparer.Ordinal)])).ToArray();
			var split = next.Distinct(StringComparer.Ordinal).Count();
			if (split == classes) return colors;
			(colors, classes) = (next, split);
		}
	}

	private static string ShapeHash(params string[] parts)
	{
		using var key = new UnitKeyWriter();
		foreach (var part in parts) key.Add(part);
		return key.Finish();
	}

	/// <summary>
	/// The inputs of a unit's inline C# beyond its lowered code: each tree with its path, which C# caller-info attributes
	/// can observe, and the inline defines. A unit without inline C# adds an empty list.
	/// </summary>
	private static void AddInlineInputs(UnitKeyWriter key, IReadOnlyList<SyntaxTree> inlineTrees, ScriptCompilationResult compilation)
	{
		key.Add(inlineTrees.Count.ToString(CultureInfo.InvariantCulture));
		if (inlineTrees.Count == 0) return;
		foreach (var tree in inlineTrees)
		{
			key.AddTree(tree.GetRoot());
			key.Add(tree.FilePath);
		}
		key.Add(compilation.InlineDefines.Count.ToString(CultureInfo.InvariantCulture));
		foreach (var define in compilation.InlineDefines) key.Add(define);
	}

	private static string ReferenceKey(IReadOnlyList<MetadataReference> references)
	{
		using var key = new UnitKeyWriter();
		key.Add(references.Count.ToString(CultureInfo.InvariantCulture));
		foreach (var reference in references)
		{
			key.Add(reference.Properties.Kind.ToString());
			key.Add(reference.Properties.EmbedInteropTypes.ToString());
			key.Add(reference.Properties.Aliases.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var alias in reference.Properties.Aliases) key.Add(alias);
			if (reference is not PortableExecutableReference pe) throw new InvalidOperationException("A compiled unit requires PE references.");
			var metadata = pe.GetMetadata();
			var modules = metadata is AssemblyMetadata assembly ? assembly.GetModules() : [(ModuleMetadata)metadata];
			key.Add(modules.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var module in modules)
			{
				var reader = module.GetMetadataReader();
				key.Add(reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString());
			}
		}
		return key.Finish();
	}

	/// <summary>
	/// Emits one public-signed canonical unit against compiler-only views of its dependencies in its slot vocabulary.
	/// A unit with inline C# records the shapes that C# declares or extends from the compilation that emitted it, so its
	/// descriptor is complete.
	/// </summary>
	private CompiledUnit EmitUnit(ScriptCompilationResult compilation, CompilationUnitSyntax tree, IReadOnlyList<SyntaxTree> inlineTrees,
		UnitDescriptor descriptor, CompiledUnit[] dependencies, IReadOnlyList<MetadataReference> references, string exeDir)
	{
		var parseOptions = new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular);
		var syntaxTree = SyntaxFactory.SyntaxTree(tree, parseOptions);
		CSharpCompilation emitted = null;
		var linked = references.ToList();
		var contexts = new UnitReferenceImage[dependencies.Length];
		UnitReferenceImage Context(int slot) => contexts[slot] ??= new(dependencies[slot].CodeImage,
			[.. descriptor.Dependencies[slot].Slots.Select(Context)]);
		for (var slot = 0; slot < dependencies.Length; slot++)
		{
			var map = descriptor.Dependencies[slot].Slots;
			linked.Add(UnitReferenceView.Create(dependencies[slot].CodeImage, slot,
				Enumerable.Range(0, map.Length).ToDictionary(inner => inner, inner => map[inner]),
				DependencyAlias + slot, Context(slot), references));
		}
		using var metadata = new MemoryStream();
		var (result, stream, error) = CompileFromTree(syntaxTree, CompiledUnitIdentity.CanonicalName(descriptor.NameId), exeDir,
			inlineTrees, win32Resources: false, referenceSnapshot: linked,
			outputKind: OutputKind.DynamicallyLinkedLibrary, canonicalUnit: true, created: value => emitted = value, metadataStream: metadata);
		using (stream)
		{
			if (error != null) throw error;
			if (result != null) compilation.DiagnosticSink?.AddRange(result.Diagnostics);
			if (result?.Success != true)
				throw new UnitEmitException(result, HandleCompilerErrors(result?.Diagnostics ?? [], descriptor.CodeId, "Compiling C# code to executable"));
			if (inlineTrees.Count != 0)
			{
				var inlinePaths = inlineTrees.Select(inline => inline.FilePath).ToHashSet(StringComparer.Ordinal);
				compilation.InlineWarnings = [.. result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning
					&& inlinePaths.Contains(diagnostic.Location.SourceTree?.FilePath ?? ""))];
			}
			var image = stream.ToArray();
			if (inlineTrees.Count != 0)
				descriptor = descriptor with { Modules = InlineShapes.Complete(descriptor.Modules, emitted, inlineTrees) };
			// What an importer's code can observe: the public metadata C# compiles it against, and the module interfaces and
			// operator manifest the lowerer binds it with. What the lowerer reads of the unit beyond those is in the importer's
			// own code, which its CodeId hashes. The assembly is named by its NameId, so the metadata names nothing that
			// changes with its code.
			string interfaceId;
			using (var key = new UnitKeyWriter())
			{
				key.AddBytes(metadata.ToArray());
				key.AddBytes(JsonSerializer.SerializeToUtf8Bytes(descriptor.Modules, unitInterfaceJsonOptions));
				key.Add(descriptor.HasOperators ? "operators" : "");
				interfaceId = key.Finish();
			}
			return new CompiledUnit
			{
				CodeImage = image,
				Descriptor = descriptor with { CodeImageHash = Convert.ToHexString(SHA256.HashData(image)), InterfaceId = interfaceId },
			};
		}
	}

	/// <summary>
	/// Completes the shapes inline C# declares or extends from the compilation that emitted them, by the rules the
	/// lowerer applies to inline C# in source: a public class deriving from Any that is not hidden is a script class,
	/// named by its declared name; a public method marked as inline C# is a script method; a parameter is named by its
	/// declared name, and a leading this parameter is the receiver, which a call does not pass.
	/// </summary>
	private sealed class InlineShapes
	{
		private readonly HashSet<string> inlinePaths;
		private readonly INamedTypeSymbol any, structType, declaredName, hidden, inline;

		private InlineShapes(CSharpCompilation compilation, IEnumerable<SyntaxTree> inlineTrees)
		{
			inlinePaths = inlineTrees.Select(inlineTree => inlineTree.FilePath).ToHashSet(StringComparer.Ordinal);
			INamedTypeSymbol Known(Type type) => compilation.GetTypeByMetadataName(type.FullName)
				?? throw new InvalidOperationException($"The unit's compilation cannot see {type.FullName}.");
			any = Known(typeof(Keysharp.Builtins.Any));
			structType = Known(typeof(Keysharp.Builtins.Struct));
			declaredName = Known(typeof(UserDeclaredNameAttribute));
			hidden = Known(typeof(PublicHiddenFromUser));
			inline = Known(typeof(Keysharp.Runtime.InlineCSharpAttribute));
		}

		internal static ImmutableArray<CompiledModuleInterface> Complete(ImmutableArray<CompiledModuleInterface> modules, CSharpCompilation compilation,
			IEnumerable<SyntaxTree> inlineTrees)
		{
			var shapes = new InlineShapes(compilation, inlineTrees);
			var types = modules.ToDictionary(module => module.Address.ModuleSlot, module => compilation.Assembly.GetTypeByMetadataName(module.Address.TypeName)
				?? throw new InvalidOperationException($"The unit's compilation has no module {module.Address.TypeName}."));
			return [.. modules.Select(module => module with { Names = [.. module.Names.Select(name =>
			{
				// Only a name the module declares describes a shape, and its owner is that module.
				if (name.Callable == null && name.Class == null || name.Target.Script is not { UnitSlot: -1 } owner) return name;
				var type = types[owner.ModuleSlot];
				return name with
				{
					Callable = shapes.Complete(Nested(type, owner.TypePath), name.Callable),
					Class = name.Class == null ? null : shapes.Complete(Nested(type, name.Class.TypePath), name.Class),
				};
			})] })];
		}

		private static INamedTypeSymbol Nested(INamedTypeSymbol type, string path)
		{
			foreach (var segment in path.Split('+', StringSplitOptions.RemoveEmptyEntries))
				type = type?.GetTypeMembers(segment).FirstOrDefault();
			return type ?? throw new InvalidOperationException($"The unit's compilation has no class {path}.");
		}

		private CompiledClass Complete(INamedTypeSymbol type, CompiledClass shape)
		{
			var nested = (shape.NestedClasses.IsDefault ? [] : shape.NestedClasses).Select(child => Complete(Nested(type, Leaf(child.TypePath)), child)).ToList();
			var constructor = Complete(type, shape.Constructor);
			var members = (shape.Members.IsDefault ? [] : shape.Members).Select(member => member with
			{
				Call = Complete(type, member.Call), Get = Complete(type, member.Get), Set = Complete(type, member.Set),
			}).ToList();
			// What inline C# adds to a class it declares or extends.
			if (shape.IsInlineCSharp || type.DeclaringSyntaxReferences.Any(reference => inlinePaths.Contains(reference.SyntaxTree.FilePath)))
			{
				foreach (var member in type.GetTypeMembers())
					if (IsScriptClass(member) && !nested.Any(child => Leaf(child.TypePath) == member.MetadataName))
						nested.Add(Complete(member, new CompiledClass
						{
							Name = DeclaredName(member) ?? member.Name,
							TypePath = shape.TypePath + "+" + member.MetadataName,
							IsStruct = DerivesFrom(member, structType),
							IsInlineCSharp = true,
						}));
				constructor ??= Method(type, "__New") is { } created ? Callable(created) : null;
				foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
				{
					if (method.MethodKind != MethodKind.Ordinary || method.Name == "__New" || !IsVisible(method) || !Has(method, inline)) continue;
					var name = DeclaredName(method) ?? method.Name;
					if (!members.Any(member => StringComparer.OrdinalIgnoreCase.Equals(member.Name, name)))
						members.Add(new CompiledClassMember { Name = name, IsStatic = method.IsStatic, Call = Callable(method) });
				}
			}
			return shape with { Constructor = constructor, Members = [.. members], NestedClasses = [.. nested] };
		}

		// A signature inline C# declares, from the method its image has.
		private CompiledCallable Complete(INamedTypeSymbol type, CompiledCallable callable) => callable is { Parameters.IsDefault: true }
			? Callable(Method(type, callable.ImplementationMethodName)
				?? throw new InvalidOperationException($"The unit's compilation has no public method {callable.ImplementationMethodName}."))
			: callable;

		// Inline C# declares a script method as a CLR method of either kind, so only its name and visibility find it.
		private IMethodSymbol Method(INamedTypeSymbol type, string name) =>
			type.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(method => method.MethodKind == MethodKind.Ordinary && IsVisible(method));

		private CompiledCallable Callable(IMethodSymbol method) => new()
		{
			ImplementationMethodName = method.Name,
			Parameters = [.. method.Parameters.SkipWhile((parameter, index) => index == 0 && parameter.Name == "this").Select(parameter => new CompiledParameter(DeclaredName(parameter) ?? parameter.Name,
				parameter.IsOptional || parameter.HasExplicitDefaultValue, parameter.RefKind != RefKind.None, parameter.IsParams))],
		};

		private bool IsScriptClass(INamedTypeSymbol type) => type.TypeKind == TypeKind.Class && IsVisible(type) && DerivesFrom(type, any);

		private bool IsVisible(ISymbol symbol) => symbol.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public && !Has(symbol, hidden);

		private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol ancestor)
		{
			for (var current = type.BaseType; current != null; current = current.BaseType)
				if (SymbolEqualityComparer.Default.Equals(current, ancestor)) return true;
			return false;
		}

		private static bool Has(ISymbol symbol, INamedTypeSymbol attribute) =>
			symbol.GetAttributes().Any(item => SymbolEqualityComparer.Default.Equals(item.AttributeClass, attribute));

		private string DeclaredName(ISymbol symbol) => symbol.GetAttributes().FirstOrDefault(item =>
			SymbolEqualityComparer.Default.Equals(item.AttributeClass, declaredName)) is { ConstructorArguments: [{ Value: string name }, ..] } ? name : null;

		private static string Leaf(string path) => path[(path.LastIndexOf('+') + 1)..];
	}

	/// <summary>A unit whose C# did not compile; its diagnostics include any inline C# it holds.</summary>
	private sealed class UnitEmitException(Microsoft.CodeAnalysis.Emit.EmitResult result, string message) : Exception(message)
	{
		internal Microsoft.CodeAnalysis.Emit.EmitResult Result { get; } = result;
	}

	private static void SnapshotInputs(ScriptCompilationResult compilation, string runtimeDirectory)
	{
		compilation.ReferenceSnapshot = CompilationReferences(runtimeDirectory, compilation.InlineSources.Count != 0, compilation.Packages);
		foreach (PortableExecutableReference reference in compilation.ReferenceSnapshot) _ = reference.GetMetadata();
		var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
		if (compilation.Packages is { } packages)
			resources.Add(PackageManifest.ResourceName, Encoding.UTF8.GetBytes(packages.Write()));
		if (compilation.Manifest is { } manifest)
		{
			if (manifest.IconSourcePath is { } icon)
				resources.Add(Keysharp.Internals.Scripting.AppManifest.IconResourceName, File.ReadAllBytes(icon));
			if (manifest.HasCustomTrayIcon && manifest.TrayIconBytes is { } tray)
				resources.Add(Keysharp.Internals.Scripting.AppManifest.TrayIconResourceName, tray);
			foreach (var (name, file) in manifest.FileSources)
				resources.Add(Keysharp.Internals.Scripting.AppManifest.FileResourceName(name), File.ReadAllBytes(file));
		}
		compilation.ResourceSnapshot = resources;
	}

	/// <summary>
	/// Writes the single-file artifact: a bootstrap carrying the application's attributes and resources, and the whole
	/// graph's unchanged canonical images with their instances' source metadata, schedule and application metadata. The
	/// bootstrap holds the resources once, so the graph inside it does not repeat them.
	/// </summary>
	internal byte[] BuildArtifact(ScriptCompilationResult compilation, string outputname, string currentDir, bool win32Resources)
	{
		var graph = compilation.CompiledGraph ?? throw new InvalidOperationException("The compilation has no compiled graph.");
		var bootstrap = SyntaxFactory.ParseCompilationUnit("""
			namespace Keysharp.CompiledMain {
			    public static class Program {
			        [global::System.STAThread]
			        public static int Main(string[] args) => global::Keysharp.Runtime.CompiledUnitLoader.Run(typeof(Program).Assembly, args);
			    }
			}
			""");
		bootstrap = bootstrap.WithAttributeLists(ApplicationAttributeLists(compilation));
		graph = graph with { Application = graph.Application with { Resources = new Dictionary<string, byte[]>(StringComparer.Ordinal) } };
		var (result, stream, error) = CompileFromTree(SyntaxFactory.SyntaxTree(bootstrap), outputname, currentDir,
			packages: compilation.Packages, appManifest: compilation.Manifest,
			win32Resources: win32Resources, compiledGraph: graph,
			referenceSnapshot: CompilationReferences(currentDir, false), resourceSnapshot: compilation.ResourceSnapshot);
		using (stream)
		{
			if (error != null) throw error;
			if (result?.Success != true)
				throw new InvalidOperationException(HandleCompilerErrors(result?.Diagnostics ?? [], outputname, "Packaging compiled unit"));
			return stream.ToArray();
		}
	}

	/// <summary>The #App assembly attributes an application's bootstrap carries.</summary>
	private static SyntaxList<AttributeListSyntax> ApplicationAttributeLists(ScriptCompilationResult compilation) =>
		SyntaxFactory.List(compilation.ApplicationAttributes.Select(attribute =>
			SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::" + attribute.Attr))
				.WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.AttributeArgument(
					SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(attribute.Value))))))))
			.WithTarget(SyntaxFactory.AttributeTargetSpecifier(SyntaxFactory.Token(SyntaxKind.AssemblyKeyword)))));

	private sealed class UnitKeyWriter : IDisposable
	{
		private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		internal void Add(string text)
		{
			Span<byte> length = stackalloc byte[4];
			System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, text?.Length ?? -1);
			hash.AppendData(length);
			if (text != null) hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()));
		}
		internal void AddBytes(byte[] bytes) => Add(Convert.ToHexString(SHA256.HashData(bytes)));
		internal void AddTree(SyntaxNode node) => Add(HashOf(writer => WriteTree(writer, node)));

		/// <summary>The SHA-256 of what <paramref name="write"/> writes, as hex.</summary>
		internal static string HashOf(Action<BinaryWriter> write) => HashInputWriter.Hash(write);

		/// <summary>A tree's structural encoding: each node's kind and child count before its children, in order, and each
		/// token's kind, text and trivia.</summary>
		internal static void WriteTree(BinaryWriter writer, SyntaxNode node)
		{
			var pending = new Stack<SyntaxNodeOrToken>();
			pending.Push(node);
			while (pending.TryPop(out var current))
			{
				if (current.IsToken)
				{
					WriteToken(writer, current.AsToken());
					continue;
				}
				writer.Write(current.RawKind);
				var children = current.AsNode().ChildNodesAndTokens();
				writer.Write(children.Count);
				for (var i = children.Count - 1; i >= 0; i--) pending.Push(children[i]);
			}
		}

		// An escaped identifier, @where or one with a \u escape, also writes the name it declares or binds, so two tokens
		// printed alike but naming different members do not hash alike. Only such text can bind another name, and the
		// text is written first, so whether the name follows is part of the stream.
		private static void WriteToken(BinaryWriter writer, SyntaxToken token)
		{
			var text = token.Text;
			writer.Write(token.RawKind);
			writer.Write(text);
			writer.Write(token.LeadingTrivia.Count == 0 ? "" : token.LeadingTrivia.ToFullString());
			writer.Write(token.TrailingTrivia.Count == 0 ? "" : token.TrailingTrivia.ToFullString());
			if (text.Length == 0 || text[0] != '@' && !text.Contains('\\') || !token.IsKind(SyntaxKind.IdentifierToken)) return;
			var name = token.ValueText;
			if (name.StartsWith('@'))
				throw new InvalidOperationException($"Generated identifier '{text}' names the member '{name}', which no script name has.");
			writer.Write(name);
		}
		internal string Finish() => Convert.ToHexString(hash.GetHashAndReset());
		public void Dispose() => hash.Dispose();
	}

}
