using Keysharp.Compilation.Syntax;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	private const string BootstrapClassName = "Bootstrap";
	// Stands for a stub's namespace in the text the CodeId hashes, which the vocabulary names only after it.
	private const string StubNamespaceMark = "\u0001";
	// Roslyn's error for a program whose string literals exceed one assembly's user string heap.
	private const string TooManyUserStrings = "CS8103";

	/// <summary>One unit of the request's graph: its source groups, its modules, the instances its slots bind, its key, and
	/// what emitting it takes and gives, or the entry an earlier compile of its key kept.</summary>
	internal sealed class PlannedUnit
	{
		internal int Index;
		internal int[] Groups = [];
		internal readonly List<string> Modules = [];
		// Each top-level module class's unit-local name.
		internal readonly Dictionary<string, string> TopLevelTypeNames = new(StringComparer.Ordinal);
		internal readonly List<int> Slots = [];
		// The first slots, which the code can name: those of the modules its surfaces number, then its compiled bases. Only
		// these are in the key and compiled against.
		internal int KeyedSlots;
		internal int[] Widths = [];
		internal string[] Stubs = [];
		internal HashSet<int> CompiledSlots = [];
		internal Dictionary<int, int> SlotOf = [];
		internal string Key;
		internal UnitEntry Entry;
		internal string[] InlineWarnings = [];
		internal bool IsProgram;
		internal CompiledUnit Unit;
		internal UnitInstance Instance;
		internal UnitDescriptor Descriptor;
		internal CompilationUnitSyntax Tree;
		internal SyntaxTree[] Inline = [];
		internal string[] InlineFiles = [];
		internal InlineFileNames InlineFileNames;
		internal (string Name, string SourceFile)[] ScopeFiles = [];
		internal IReadOnlyList<MetadataReference> References;
		internal MetadataReference[] SlotReferences = [];
		// Makes the tree and the slot references, as the unit's emission starts.
		internal Action Prepare;
		internal string AssemblyName;
		internal string Namespace;
		internal string Header;
		internal TimeSpan Elapsed;
		internal Microsoft.CodeAnalysis.Emit.EmitResult Result;
		internal CSharpCompilation Compilation;
		internal byte[] Image;
		// What only the program's own unit has: its module's name, its #App manifest, and whether it leaves out Keysharp's icon.
		internal string ProgramModuleName;
		internal Keysharp.Internals.Scripting.AppManifest ProgramManifest;
		internal bool ProgramOmitsIcon;
	}

	/// <summary>Where a module is in the graph: the instance holding it, its module slot there and its type's metadata
	/// name below the instance's namespace.</summary>
	internal readonly record struct ModulePlace(int Instance, int Slot, string TypeName);

	/// <summary>The request's units as the link step places them, which is known before anything is lowered.</summary>
	internal sealed class UnitLinks
	{
		internal PlannedUnit[] Units;
		internal Dictionary<string, ModulePlace> Places;
		internal List<IReadOnlyDictionary<string, byte[]>> AssetScopes;
		internal int ProgramWidth;
	}

	/// <summary>
	/// Places the request's units, from its plan and its files' inputs to lowering, before any is lowered: each unit's modules
	/// and slots, the stubs it compiles against and its key (D10, design 3.4). The key is the build, each of the unit's files'
	/// token streams and surface, and how the unit's slots are filled: what the unit's image can be is a function of it. A
	/// slot of a module the surfaces number comes first, in their order, then the instances of compiled bases; other
	/// dependencies follow, which the code never names.
	/// </summary>
	private static UnitLinks PlanLinks(ScriptCompilationResult compilation, string applicationName)
	{
		var plan = compilation.UnitPlan ?? throw new InvalidOperationException("The compilation has no unit plan.");
		var sealedCount = plan.Sealed.Length;
		var units = new PlannedUnit[sealedCount + plan.Units.Length];
		var places = new Dictionary<string, ModulePlace>(StringComparer.Ordinal);
		// An imported instance installs the files of the artifact that compiled it; each such table is stored once.
		var assetScopes = new List<IReadOnlyDictionary<string, byte[]>>();
		var scopeIndexes = new Dictionary<IReadOnlyDictionary<string, byte[]>, int>(ReferenceEqualityComparer.Instance);
		for (var index = 0; index < sealedCount; index++)
		{
			// An artifact's instances are listed together and in order, so its bindings are rebased onto this graph.
			var instance = plan.Sealed[index];
			var unit = units[index] = new PlannedUnit { Index = index, Unit = instance.Unit, Descriptor = instance.Unit.Descriptor };
			unit.Slots.AddRange(instance.Instance.Bindings.Select(binding => index - instance.Index + binding));
			unit.Modules.AddRange(instance.ModuleNames);
			var modules = unit.Descriptor.Modules;
			for (var position = 0; position < modules.Length; position++)
				places[instance.ModuleNames[position]] = new(index, modules[position].Address.ModuleSlot, modules[position].Address.TypeName);
			if (!scopeIndexes.TryGetValue(instance.Assets, out var assetScope))
			{
				scopeIndexes.Add(instance.Assets, assetScope = assetScopes.Count);
				assetScopes.Add(instance.Assets);
			}
			unit.Instance = new UnitInstance { CodeId = instance.Instance.CodeId, Bindings = [.. unit.Slots], Source = instance.Source, AssetScope = assetScope };
		}

		for (var position = 0; position < plan.Units.Length; position++)
		{
			var index = sealedCount + position;
			var unit = units[index] = new PlannedUnit { Index = index, Groups = plan.Units[position], IsProgram = position == plan.ProgramUnit };
			foreach (var group in unit.Groups)
				unit.Modules.AddRange(plan.Groups[group].Modules);
			// Each group's initial module is named by its place in the unit. Any other top-level module, which only a custom AHK
			// module is, keeps its name.
			for (var i = 0; i < unit.Groups.Length; i++)
				unit.TopLevelTypeNames[plan.Groups[unit.Groups[i]].Root] = Keysharp.Internals.Scripting.ModulePaths.FileModuleName(i);
			foreach (var top in unit.Modules.Where(module => !module.Contains('.')))
				unit.TopLevelTypeNames.TryAdd(top, top);
			for (var slot = 0; slot < unit.Modules.Count; slot++)
			{
				var module = unit.Modules[slot];
				var dot = module.IndexOf('.');
				places[module] = new(index, slot, Keywords.MainClassName + "+" + (unit.TopLevelTypeNames[dot < 0 ? module : module[..dot]] + (dot < 0 ? "" : module[dot..])).Replace('.', '+'));
			}
		}

		var inputs = new Dictionary<string, LoweringInput>(StringComparer.Ordinal);
		foreach (var input in compilation.LoweringInputs ?? []) inputs[input.Root] = input;
		// Decoded when a stub needs one.
		var surfaces = new Dictionary<string, UnitSurface>(StringComparer.Ordinal);
		for (var position = 0; position < plan.Units.Length; position++)
		{
			var unit = units[sealedCount + position];
			void Bind(int instance)
			{
				if (instance != unit.Index && !unit.Slots.Contains(instance)) unit.Slots.Add(instance);
			}
			foreach (var group in unit.Groups)
				if (inputs.TryGetValue(plan.Groups[group].Root, out var input))
					foreach (var top in input.Tops)
						if (places.TryGetValue(top, out var place)) Bind(place.Instance);
			foreach (var instance in plan.CompiledBases[position])
				Bind(instance);
			unit.KeyedSlots = unit.Slots.Count;
			foreach (var group in unit.Groups)
			{
				foreach (var dependency in plan.Groups[group].Dependencies)
					Bind(places[plan.Groups[dependency].Root].Instance);
				foreach (var instance in plan.Groups[group].SealedDependencies)
					Bind(instance);
			}
		}

		var programWidth = UnitNames.Width;
		if (plan.ProgramUnit >= 0 && !compilation.ExportsProject)
			programWidth = Math.Max(programWidth, Math.Max(Encoding.UTF8.GetByteCount(applicationName),
				Encoding.UTF8.GetByteCount(UnitLinker.EscapeAssemblyName(applicationName))));

		// A program run from its file keeps the name it was written under, which a unit a run-time import adds binds it by. Any
		// other compiled instance is loaded under a name of its own.
		var sealedWidths = new int[sealedCount];
		int SealedWidth(int instance)
		{
			if (!plan.Sealed[instance].Artifact.IsRunning) return UnitNames.Width;
			if (sealedWidths[instance] == 0)
			{
				var image = units[instance].Unit.CodeImage;
				string name;
				if (image.Length == 0)
					name = plan.Sealed[instance].Artifact.Graph.Application.Name ?? "";
				else
				{
					using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image, writable: false));
					var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
					name = reader.GetString(reader.GetAssemblyDefinition().Name);
				}
				sealedWidths[instance] = Math.Max(UnitNames.Width, Math.Max(Encoding.UTF8.GetByteCount(name), Encoding.UTF8.GetByteCount(UnitLinker.EscapeAssemblyName(name))));
			}
			return sealedWidths[instance];
		}

		var buildKey = Build;
		for (var position = 0; position < plan.Units.Length; position++)
		{
			var unit = units[sealedCount + position];
			unit.SlotOf = new Dictionary<int, int>(unit.Slots.Count);
			unit.Widths = new int[unit.Slots.Count];
			for (var slot = 0; slot < unit.Slots.Count; slot++)
			{
				var instance = unit.Slots[slot];
				unit.SlotOf[instance] = slot;
				unit.Widths[slot] = instance < sealedCount ? SealedWidth(instance) : instance == sealedCount + plan.ProgramUnit ? programWidth : UnitNames.Width;
			}
			// What each slot is compiled against: a class of a .cks the unit extends is compiled against that file's image, every
			// other slot against a stub made from the surfaces of the unit's files.
			unit.CompiledSlots = [];
			foreach (var instance in plan.CompiledBases[position]) unit.CompiledSlots.Add(unit.SlotOf[instance]);
			unit.Stubs = StubTexts(unit, unit.CompiledSlots, unit.SlotOf, units, places, inputs, surfaces);

			using var key = new UnitKeyWriter();
			key.Add(buildKey);
			key.Add(unit.Groups.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var group in unit.Groups)
			{
				// A group without input is a file without modules of its own to lower.
				if (!inputs.TryGetValue(plan.Groups[group].Root, out var input))
				{
					key.Add("");
					continue;
				}
				key.Add(input.Streams.Count.ToString(CultureInfo.InvariantCulture));
				foreach (var stream in input.Streams) key.AddBytes(stream);
				key.AddBytes(input.Surface);
				// Where each module the surface numbers is: the unit itself or a slot, and the type there.
				foreach (var top in input.Tops)
					key.Add(!places.TryGetValue(top, out var place) ? "?"
						: (place.Instance == unit.Index ? "-1" : unit.SlotOf[place.Instance].ToString(CultureInfo.InvariantCulture)) + ":" + place.TypeName);
			}
			key.Add(unit.KeyedSlots.ToString(CultureInfo.InvariantCulture));
			for (var slot = 0; slot < unit.KeyedSlots; slot++)
			{
				key.Add(unit.Widths[slot].ToString(CultureInfo.InvariantCulture));
				// A compiled base is named by its image's hash, as the surface names it (D24), and by how its own slots map to the unit's.
				key.Add(unit.CompiledSlots.Contains(slot)
					? "image:" + plan.Sealed[unit.Slots[slot]].ImageHash + ":" + string.Join(',', units[unit.Slots[slot]].Slots
						.Select(bound => unit.SlotOf.TryGetValue(bound, out var at) ? at : -1))
					: unit.Stubs[slot]);
			}
			key.Add(unit.IsProgram ? "program" : "");
			unit.Key = key.Finish();
		}
		return new UnitLinks { Units = units, Places = places, AssetScopes = assetScopes, ProgramWidth = programWidth };
	}

	/// <summary>
	/// Emits the request's units, as its planner grouped them and <see cref="PlanLinks"/> placed them, and links the
	/// program's graph. The selected artifacts' instances come first, unchanged. A unit whose key an earlier compile kept is
	/// taken from that entry, with nothing lowered or emitted. Each other unit takes its part of the program's source
	/// metadata and is emitted under its key's names against declaration stubs made from its surface, in any order and in
	/// parallel. Its CodeId is its key with the interfaces its modules have in this program, which binding describes. A
	/// .cks, .dll or executable's program unit is emitted last, as the assembly carrying the graph. Adds one record per
	/// instance to <paramref name="images"/> unless it is null. Returns the error text when a unit fails to emit.
	/// </summary>
	private string BuildUnitGraph(ScriptCompilationResult compilation, string exeDir, string applicationName, List<UnitImageReport> images, bool emitCode)
	{
		var plan = compilation.UnitPlan ?? throw new InvalidOperationException("The compilation has no unit plan.");
		var links = compilation.Links ?? throw new InvalidOperationException("The compilation's units are not placed.");
		var sealedCount = plan.Sealed.Length;
		var units = links.Units;
		var places = links.Places;
		foreach (var unit in units.Take(sealedCount))
			images?.Add(UnitImageReport.Pinned(unit.Unit));

		static string Top(string module) => module.IndexOf('.') is var dot and >= 0 ? module[..dot] : module;
		var topClasses = compilation.ModuleClasses;
		if (plan.ProgramUnit >= 0 && !compilation.ExportsProject
			&& ProgramNameProblem(applicationName, compilation.Manifest?.Name != null, compilation.ScriptPath, compilation.ReferenceSnapshot) is { } problem)
			return problem;

		var parseOptions = new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular);
		var inlineTrees = BuildInlineTrees(compilation, parseOptions);
		var libraryReferences = CompilationReferences(exeDir, false);
		var emitted = new List<PlannedUnit>(plan.Units.Length);
		try
		{
			for (var position = 0; position < plan.Units.Length; position++)
			{
				var unit = units[sealedCount + position];
				var entry = unit.Entry;
				bool Owns(string module) => places.TryGetValue(Top(module), out var place) && place.Instance == unit.Index;
				var slotOf = unit.SlotOf;

				// The scopes in the unit's order, under their unit-local names. Each addresses its sites from its base, which
				// follows the sites of the classes before it in the instance's table, and its aliases name the unit's own
				// classes or those of the slots, abstractly here, as the vocabulary is made from the key.
				var siteOrder = new List<int> { 0 };
				var scopes = new List<(string Top, string Name, int Offset, (int Slot, string Path)[] Targets)>();
				foreach (var (top, name) in unit.TopLevelTypeNames)
				{
					scopes.Add((top, name, siteOrder.Count, [.. compilation.ScopeAliases.GetValueOrDefault(top, []).Select(alias =>
					{
						var place = places[alias];
						return (place.Instance == unit.Index ? -1 : slotOf[place.Instance], place.TypeName);
					})]));
					siteOrder.AddRange(compilation.ScopeSites.GetValueOrDefault(top, []));
				}
				var codeSites = siteOrder.Count;
				// The unit's classes go into its own operator manifest when one declares an operator or derives from a class of
				// another unit that declares or inherits one, so a derived class finds what it inherits however the program is split.
				var operatorClasses = plan.Schedule.Operators.Where(entry => Owns(entry.Module)).ToArray();
				var hasOperators = operatorClasses.Any(entry => entry.Declares || entry.BaseModule != null && !Owns(entry.BaseModule) && entry.BaseHasOperators);
				var operatorScopes = scopes.Where(scope => operatorClasses.Any(entry => Top(entry.Module) == scope.Top)).Select(scope => scope.Name).ToArray();
				var ownInlineSources = compilation.InlineSources.Select((inline, index) => (inline, index)).Where(entry => Owns(entry.inline.Module)).ToArray();
				var ownInline = ownInlineSources.Select(entry => inlineTrees[entry.index].WithRootAndOptions(
					RenameInlineModules(inlineTrees[entry.index].GetCompilationUnitRoot(), unit.TopLevelTypeNames), inlineTrees[entry.index].Options)).ToArray();
				// Files of one name in two folders give their trees one path, for one file name.
				unit.InlineFileNames = new(ownInlineSources.DistinctBy(entry => entry.inline.TreePath, StringComparer.Ordinal)
					.ToDictionary(entry => entry.inline.TreePath, entry => entry.inline.FileName ?? "*", StringComparer.Ordinal));
				var instanceSource = UnitSource(compilation, plan, unit, siteOrder, places);
				// What the unit's names bind in other units, through re-exports too, is reached through slots, which the
				// interfaces then name.
				var modules = compilation.DescribeModules(unit.Modules, module =>
				{
					if (!places.TryGetValue(module, out var place)) return new(-2, 0, Keywords.MainClassName + "+" + module.Replace('.', '+'));
					if (place.Instance == unit.Index) return new(-1, place.Slot, place.TypeName);
					if (!slotOf.TryGetValue(place.Instance, out var slot))
					{
						slotOf.Add(place.Instance, slot = unit.Slots.Count);
						unit.Slots.Add(place.Instance);
					}
					return new(slot, place.Slot, place.TypeName);
				});
				instanceSource = instanceSource with { ImportTables = [.. modules
					.Select(module => new SourceImportTable { TypeName = module.Address.TypeName, Data = CompiledImportTable.Write(module) })
					.Where(table => table.Data != null)] };
				var capabilities = unit.Modules.SelectMany(module => plan.Schedule.Capabilities.GetValueOrDefault(module) ?? []).ToArray();
				var persistent = unit.Modules.Any(plan.Schedule.Persistent.Contains);
				string[] Requirements(IReadOnlyDictionary<string, SortedSet<string>> byModule) => [.. unit.Modules
					.SelectMany(module => (IEnumerable<string>)byModule.GetValueOrDefault(module) ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
					.Order(StringComparer.OrdinalIgnoreCase)];
				var components = Requirements(plan.Schedule.Components);
				var providers = Requirements(plan.Schedule.Providers);

				// The image is its key's. The interfaces are this program's, as a name a wildcard import supplies is in them and in
				// no key (D16), so the CodeId holds both.
				string codeId;
				using (var key = new UnitKeyWriter())
				{
					key.Add(unit.Key);
					// The interfaces as they are before the shapes inline C# declares are read, which leaves those parts unset.
					key.AddBytes(CompiledUnitFormat.WriteModules(modules));
					key.Add(unit.Slots.Count.ToString(CultureInfo.InvariantCulture));
					if (unit.IsProgram)
					{
						// The program's own unit carries the other units and the application, and is named by it.
						key.Add(applicationName);
						foreach (var other in units.Where(other => other != unit)) key.Add(other.Unit?.Descriptor.CodeId ?? other.Key ?? "");
						foreach (var attribute in compilation.ApplicationAttributes) key.Add(attribute.Attr + "=" + attribute.Value);
						foreach (var (name, bytes) in CarriedResources(compilation).OrderBy(resource => resource.Key, StringComparer.Ordinal))
						{
							key.Add(name);
							key.AddBytes(bytes);
						}
						key.AddBytes(compilation.Manifest?.WriteBinary() ?? []);
						key.AddBytes(JsonSerializer.SerializeToUtf8Bytes(compilation.Application));
					}
					codeId = key.Finish();
				}
				unit.Descriptor = new UnitDescriptor
				{
					CreatorVersion = CompiledUnitFormat.CreatorVersion,
					Key = unit.Key,
					CodeId = codeId,
					Modules = modules,
					SourceSiteCount = codeSites,
					SlotCount = unit.Slots.Count,
					Capabilities = capabilities,
					IsPersistent = persistent,
					HasOperators = hasOperators,
					RequiredComponents = components,
					RequiredProviders = providers,
				};
				unit.Instance = new UnitInstance { CodeId = codeId, Bindings = [.. unit.Slots], Source = instanceSource with { CodeId = codeId } };
				unit.Header = $"// Unit {unit.Index}: {string.Join(", ", instanceSource.Files.Take(unit.Groups.Length).Select(file => file.Name))}";

				if (entry != null)
				{
					unit.Descriptor = unit.Descriptor with { Modules = entry.CompleteInterfaces(modules) };
					unit.Unit = new CompiledUnit { CodeImage = entry.Image, Descriptor = unit.Descriptor };
					unit.InlineWarnings = entry.InlineWarnings;
					compilation.InlineWarnings = [.. compilation.InlineWarnings ?? [], .. entry.InlineWarnings];
					images?.Add(UnitImageReport.Reused(unit.Unit));
					continue;
				}

				var vocabulary = UnitNames.Vocabulary(unit.Key);
				// A transpiled project is one unit nothing links, and its C# keeps the namespace its users edit it in (D8).
				var ns = compilation.ExportsProject ? Keywords.MainNamespaceName : UnitNames.NamespacePlaceholder(vocabulary, 0);
				unit.Namespace = ns;
				unit.AssemblyName = UnitNames.AssemblyPlaceholder(vocabulary, 0, unit.IsProgram && !compilation.ExportsProject ? links.ProgramWidth : UnitNames.Width);
				NameSyntax Target((int Slot, string Path) target) => SyntaxFactory.ParseName("global::"
					+ (target.Slot < 0 ? ns : UnitNames.NamespacePlaceholder(vocabulary, target.Slot + 1)) + "." + target.Path.Replace('+', '.'));
				unit.Inline = [.. ownInline.Select(tree => tree.WithRootAndOptions(InUnitNamespace(tree.GetCompilationUnitRoot(), ns), tree.Options))];
				unit.InlineFiles = [.. ownInlineSources.Select(entry => SourceFile(plan, entry.inline.Module))];
				unit.ScopeFiles = [.. scopes.Select(scope => (scope.Name, SourceFile(plan, scope.Top)))];
				// Inline C# is compiled against the broader framework and package references; other code only needs the curated set.
				unit.References = ownInline.Length != 0 ? compilation.ReferenceSnapshot : libraryReferences;
				// The unit's tree and what it compiles against are made where it is emitted, in parallel with the other units.
				unit.Prepare = () =>
				{
					unit.Tree = CreateUnitTree(ns, topClasses, scopes.Select(scope => (scope.Top, scope.Name, scope.Offset, scope.Targets.Select(Target).ToArray())).ToList(),
						hasOperators, operatorScopes, unit.IsProgram && !compilation.ExportsProject ? compilation : null);
					// Only the slots the code can name are compiled against: no other is in the key.
					unit.SlotReferences = new MetadataReference[unit.KeyedSlots];
					for (var slot = 0; slot < unit.KeyedSlots; slot++)
						unit.SlotReferences[slot] = unit.CompiledSlots.Contains(slot)
							? CompiledBaseReference(units, unit.Slots[slot], slotOf, vocabulary, slot, unit.Widths)
							: CSharpCompilation.Create(UnitNames.AssemblyPlaceholder(vocabulary, slot + 1, unit.Widths[slot]),
								[SyntaxFactory.ParseSyntaxTree(unit.Stubs[slot].Replace(StubNamespaceMark, UnitNames.NamespacePlaceholder(vocabulary, slot + 1)), parseOptions)],
								libraryReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).ToMetadataReference();
				};
				emitted.Add(unit);
			}
			compilation.DescribeModules = null;

			// Every unit but the program's is emitted in parallel: none needs another's image. The program's own carries them.
			var parallel = emitted.Where(unit => !unit.IsProgram || compilation.ExportsProject).ToArray();
			var failures = new Exception[parallel.Length];
			Parallel.For(0, parallel.Length, index =>
			{
				try { EmitUnit(parallel[index], null); }
				catch (Exception error) { failures[index] = error; }
			});
			// The first failing unit in the plan's order, as emitting them one by one would report.
			if (failures.FirstOrDefault(error => error != null) is { } first)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
			foreach (var unit in emitted.Where(unit => !unit.IsProgram || compilation.ExportsProject))
				Complete(compilation, unit, images);
			if (emitted.FirstOrDefault(unit => unit.IsProgram && !compilation.ExportsProject) is { } program)
			{
				program.Unit = new CompiledUnit { Descriptor = program.Descriptor };
				program.ProgramModuleName = applicationName + ".exe";
				program.ProgramManifest = compilation.Manifest;
				program.ProgramOmitsIcon = compilation.OmitsDefaultIcon;
				var graph = Graph(compilation, plan, units, places, links.AssetScopes, applicationName, carrying: true);
				EmitUnit(program, ProgramResources(compilation, graph));
				Complete(compilation, program, images);
				// The program runs under its own name, written over the slot its units reference it by (D24).
				compilation.ProgramImage = UnitLinker.WriteName(program.Image, applicationName);
			}
		}
		finally
		{
			compilation.DescribeModules = null;
			// Written also when a unit's C# fails to compile, for finding the fault in it.
			if (emitCode)
				compilation.GeneratedCode = string.Join(Environment.NewLine, emitted.Where(unit => unit.Tree != null).Select(unit =>
					unit.Header + Environment.NewLine + PrettyPrinter.Print(unit.Tree)));
		}
		compilation.UnitTrees = [.. emitted.Select(unit => unit.Tree)];
		compilation.UnitCodeHeaders = [.. emitted.Select(unit => unit.Header)];
		compilation.UnitParts = compilation.ExportsProject
			? [.. emitted.Select(unit => new UnitSourceParts(unit.Inline, unit.InlineFiles, unit.ScopeFiles))] : null;
		compilation.CompiledGraph = Graph(compilation, plan, units, places, links.AssetScopes, applicationName, carrying: false);
		return null;
	}

	/// <summary>
	/// Keeps every unit this request emitted under its key, for compiles of the same key to take, once the whole compile has
	/// succeeded: a failed compile is not kept (D16). A unit of source without a file is kept in memory only, as such text can
	/// hold secrets and is rarely run twice. A program's own unit and a transpiled project are never kept.
	/// </summary>
	private static void KeepUnits(ScriptCompilationResult compilation)
	{
		if (!compilation.ReusesUnits || compilation.Links is not { } links) return;
		var plan = compilation.UnitPlan;
		var inputs = compilation.LoweringInputs.ToDictionary(input => input.Root, StringComparer.Ordinal);
		var units = new List<PlannedUnit>();
		var unitFiles = new List<LoweredUnit[]>();
		foreach (var unit in links.Units.Skip(plan.Sealed.Length))
		{
			if (unit.Entry != null || unit.IsProgram || unit.Image == null) continue;
			var files = unit.Groups.Select(group => inputs.GetValueOrDefault(plan.Groups[group].Root)?.Code).ToArray();
			if (files.Any(file => file == null)) continue;
			units.Add(unit);
			unitFiles.Add(files);
		}
		// Each entry is a file of its own, whose creation waits mostly on the file system, so they are written in parallel.
		Parallel.For(0, units.Count, index =>
		{
			var unit = units[index];
			var content = new UnitEntry(unit.Image, unitFiles[index], unit.Inline.Length == 0 ? [] : unit.Descriptor.Modules, unit.InlineWarnings).Encode();
			CompiledStore.Write(unit.Key, content, persist: unit.Groups.All(group => IsFile(plan.Groups[group].Path)));
		});
		CompiledStore.TrimIfDue();
	}

	/// <summary>The graph of the program: its units, one per CodeId, its instances, schedule and application. In the graph a
	/// program carries, its own unit has no image, as it is the assembly.</summary>
	private static CompiledUnitGraph Graph(ScriptCompilationResult compilation, SourceUnitPlan plan, PlannedUnit[] units,
		Dictionary<string, ModulePlace> places, List<IReadOnlyDictionary<string, byte[]>> assetScopes, string applicationName, bool carrying)
	{
		GraphModuleReference Ref(string module) => new(places[module].Instance, places[module].Slot);
		GraphModuleReference[] Refs(IEnumerable<string> modules) => [.. modules.Select(Ref)];
		var schedule = plan.Schedule;
		return new CompiledUnitGraph
		{
			Units = [.. units.Select(unit => unit.IsProgram && carrying ? new CompiledUnit { Descriptor = unit.Descriptor } : unit.Unit)
				.DistinctBy(unit => unit.Descriptor.CodeId)],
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
				// A compiled program carries the application's resources in its own assembly.
				Resources = carrying ? new Dictionary<string, byte[]>(StringComparer.Ordinal) : compilation.ResourceSnapshot,
				Manifest = compilation.Manifest?.WriteBinary(),
			},
		};
	}


	/// <summary>
	/// Why <paramref name="name"/> cannot name a compiled program's assembly, or null: it must be a name Roslyn accepts for
	/// an assembly and no assembly the program references (D24). Without #App Name the name is the script file's.
	/// </summary>
	private static string ProgramNameProblem(string name, bool fromApp, string scriptPath, IReadOnlyList<MetadataReference> references)
	{
		var fromFile = !fromApp && !string.IsNullOrEmpty(scriptPath) && scriptPath != "*" && Path.GetFileNameWithoutExtension(scriptPath) == name;
		var subject = fromApp ? $"#App Name '{name}'" : fromFile ? $"The script file name '{Path.GetFileName(scriptPath)}'" : $"The program name '{name}'";
		var remedy = fromApp ? "Choose another name." : "Rename the file, or name the program with #App Name.";
		var check = CSharpCompilation.Create(name, options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
			.Emit(Stream.Null, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(metadataOnly: true));
		if (!check.Success)
			return $"{subject} cannot name a compiled program: {check.Diagnostics.First(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).GetMessage(CultureInfo.InvariantCulture)}"
				+ (fromApp ? "" : " " + remedy);
		foreach (var reference in references ?? [])
			if (reference is PortableExecutableReference { FilePath: { } path } && string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase))
				return $"{subject} is the name of an assembly the program references. {remedy}";
		return null;
	}

	private static string SourceFile(SourceUnitPlan plan, string module) =>
		plan.ModuleGroups.TryGetValue(module.IndexOf('.') is var dot and >= 0 ? module[..dot] : module, out var group) ? plan.Groups[group].Path : null;

	// The tree's members are the scopes' namespaces in order, then the program holder's.
	private static CompilationUnitSyntax CreateUnitTree(string ns, IReadOnlyDictionary<string, ClassDeclarationSyntax> topClasses,
		IReadOnlyList<(string Top, string Name, int Offset, NameSyntax[] Targets)> scopes, bool hasOperators, string[] operatorScopes,
		ScriptCompilationResult program)
	{
		var holder = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(ns))
			.WithUsings(SyntaxFactory.SingletonList(Lowerer.HolderUsing(ns)))
			.AddMembers(UnitProgram(hasOperators ? [Lowerer.OperatorManifest(operatorScopes)] : []));
		if (program != null)
			holder = holder.AddMembers(SyntaxFactory.ParseMemberDeclaration($$"""
				internal static class {{BootstrapClassName}}
				{
					[global::System.STAThread]
					private static int Main(string[] args) => global::Keysharp.Runtime.CompiledUnitLoader.RunProgram(typeof({{BootstrapClassName}}).Assembly, args);
				}
				"""));
		var tree = SyntaxFactory.CompilationUnit()
			.AddMembers([.. scopes.Select(scope => Lowerer.ScopeNamespace(ns, RenameClass(topClasses[scope.Top], scope.Name)
				.AddMembers(Lowerer.ScopeSitesDeclaration(scope.Offset)), scope.Targets)), holder]);
		return program == null ? tree : tree.WithAttributeLists(ApplicationAttributeLists(program));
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
		var holdsApplication = Array.IndexOf(unit.Groups, plan.MainGroup) >= 0;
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
		// Loops rather than LINQ over value types, which a first compile in a process would have to JIT.
		var fileLocal = new Dictionary<int, int>();
		var files = new List<SourceFile>();
		var groupFiles = 0;
		void AddFile(int file)
		{
			if (file >= 0 && fileLocal.TryAdd(file, files.Count)) files.Add(source.Files[file]);
		}
		foreach (var group in unit.Groups)
		{
			AddFile(plan.GroupFiles[group]);
			if (plan.GroupFiles[group] >= 0) groupFiles++;
		}
		for (var i = 1; i < sites.Count; i++) AddFile(source.Sites[sites[i]].FileIndex);
		var unitSites = new SourceSite[sites.Count];
		for (var i = 1; i < unitSites.Length; i++)
			unitSites[i] = source.Sites[sites[i]] with { FileIndex = fileLocal[source.Sites[sites[i]].FileIndex] };
		var groupFileIndexes = new int[groupFiles];
		for (var i = 0; i < groupFileIndexes.Length; i++) groupFileIndexes[i] = i;
		var typeNames = unit.Modules.ToDictionary(module => Keywords.MainClassName + "+" + module.Replace('.', '+'), module => places[module].TypeName, StringComparer.Ordinal);
		return source with
		{
			Files = [.. files],
			GroupFiles = groupFileIndexes,
			Sites = unitSites,
			Warnings = [.. warnings],
			WarningSettings = [.. source.WarningSettings.Where(settings => typeNames.ContainsKey(settings.TypeName))
				.Select(settings => settings with { TypeName = typeNames[settings.TypeName] }).OrderBy(settings => settings.TypeName, StringComparer.Ordinal)],
			DllLoads = [.. source.DllLoads.Where(load => local.TryGetValue(load.Site, out var at) && at < codeSites.Count)
				.Select(load => load with { Site = local[load.Site] })],
			// The runtime reads these by type name, so sorting them keeps the program's module order out of the unit's metadata.
			ModuleNames = [.. source.ModuleNames.Where(name => typeNames.ContainsKey(name.TypeName))
				.Select(name => name with { TypeName = typeNames[name.TypeName] }).OrderBy(name => name.TypeName, StringComparer.Ordinal)],
		};
	}

	internal static ClassDeclarationSyntax RenameClass(ClassDeclarationSyntax type, string name)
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
			public partial class {{Keywords.MainClassName}}
			{
				private static readonly global::Keysharp.Runtime.Script MainScript = global::Keysharp.Runtime.Script.ForProgram(typeof({{Keywords.MainClassName}}));
				private static readonly int {{NameMangler.SourceBaseField}} = MainScript.Units.GetSiteBase(typeof({{Keywords.MainClassName}}));
				static {{Keywords.MainClassName}}()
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
			.Where(type => type.Identifier.ValueText == Keywords.MainClassName);
		return inline.ReplaceNodes(programs.SelectMany(program => program.Members.OfType<ClassDeclarationSyntax>())
				.Where(type => topLevelTypeNames.TryGetValue(type.Identifier.ValueText, out var name) && name != type.Identifier.ValueText),
			(original, _) => RenameClass(original, topLevelTypeNames[original.Identifier.ValueText]));
	}

	// An inline tree's namespace, which lowering writes as the program's, is its unit's.
	private static CompilationUnitSyntax InUnitNamespace(CompilationUnitSyntax inline, string ns) =>
		inline.ReplaceNodes(inline.Members.OfType<BaseNamespaceDeclarationSyntax>(),
			(original, _) => original.WithName(SyntaxFactory.ParseName(ns).WithTriviaFrom(original.Name)));

	internal static string ReferenceKey(IReadOnlyList<MetadataReference> references)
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
			key.Add(referenceIdentities.GetValue(pe.GetMetadata(), ReferenceIdentity));
		}
		return key.Finish();
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Metadata, string> referenceIdentities = new();

	/// <summary>
	/// What a key holds of a reference: the hash of each of its modules' metadata, the bytes Roslyn compiles against, never
	/// what the file claims to be, as an MVID is. It is hashed once per loaded metadata, which the framework's stays.
	/// </summary>
	private static unsafe string ReferenceIdentity(Metadata metadata)
	{
		var modules = metadata is AssemblyMetadata assembly ? assembly.GetModules() : [(ModuleMetadata)metadata];
		using var key = new UnitKeyWriter();
		key.Add(modules.Length.ToString(CultureInfo.InvariantCulture));
		foreach (var module in modules)
		{
			var reader = module.GetMetadataReader();
			key.Add(Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(reader.MetadataPointer, reader.MetadataLength))));
		}
		return key.Finish();
	}
	/// <summary>
	/// The image of a sealed instance a unit's class extends, as a reference under the unit's name for its slot. The
	/// instances it binds are named as the unit's slots bound to them, and the rest as nothing the unit references.
	/// </summary>
	private static MetadataReference CompiledBaseReference(PlannedUnit[] units, int instance, IReadOnlyDictionary<int, int> slotOf, ulong vocabulary, int slot,
		int[] widths)
	{
		var target = units[instance];
		UnitLinker.Identity Name(int at) => new(UnitNames.AssemblyPlaceholder(vocabulary, at + 1, widths[at]), UnitNames.NamespacePlaceholder(vocabulary, at + 1));
		var slots = target.Slots.Select((bound, index) => slotOf.TryGetValue(bound, out var at) ? Name(at)
			: new UnitLinker.Identity(UnitNames.AssemblyPlaceholder(vocabulary, 99999 - index), UnitNames.NamespacePlaceholder(vocabulary, 99999 - index))).ToArray();
		var linked = UnitLinker.Link(target.Unit.LoadImage(), target.Unit.Descriptor.Vocabulary, Name(slot), slots);
		return MetadataReference.CreateFromImage(linked);
	}

	/// <summary>
	/// For each slot of <paramref name="unit"/> whose instance is not compiled against an image, the C# of a stub that
	/// declares what the unit's files name of its modules, as their surfaces describe it: module classes, the fields and
	/// properties their code reads, and classes with their built-in root and the nested classes the code names. A stub's
	/// namespace is <see cref="StubNamespaceMark"/>. Nothing of another unit's code or image goes into it.
	/// </summary>
	private static string[] StubTexts(PlannedUnit unit, HashSet<int> compiledSlots, IReadOnlyDictionary<int, int> slotOf, PlannedUnit[] units,
		IReadOnlyDictionary<string, ModulePlace> places, Dictionary<string, LoweringInput> inputs, Dictionary<string, UnitSurface> surfaces)
	{
		var stubs = new StubType[unit.Slots.Count];
		for (var slot = 0; slot < stubs.Length; slot++) stubs[slot] = new StubType(Keywords.MainClassName, null, false);
		// Without a slot to stub, no surface needs reading.
		if (compiledSlots.Count == stubs.Length) return new string[stubs.Length];
		foreach (var top in unit.TopLevelTypeNames.Keys)
		{
			if (!inputs.TryGetValue(top, out var input)) continue;
			if (!surfaces.TryGetValue(top, out var surface)) surfaces.Add(top, surface = UnitSurface.Decode(input.Surface));
			// A module of the surface as a stub type of the slot holding it, or null when it is the unit's own.
			StubType ModuleType(int module)
			{
				var path = surface.Modules[module].Path;
				var dot = path.IndexOf('.');
				var topNumber = Lowerer.TopModuleNumber(path);
				var place = places[input.Tops[topNumber]];
				if (place.Instance == unit.Index) return null;
				// A module the surface names but the unit binds nothing of is no slot, and its code names none of it.
				if (!slotOf.TryGetValue(place.Instance, out var slot)) return null;
				if (compiledSlots.Contains(slot)) return null;
				var type = stubs[slot];
				foreach (var part in place.TypeName.Split('+').Skip(1))
					type = type.Nested(part, null, isModule: true);
				if (dot >= 0)
					foreach (var part in path[(dot + 1)..].Split('.'))
						type = type.Nested(part, null, isModule: true);
				return type;
			}
			// A class path of the surface below one of its modules, as the stub type it names.
			StubType PathType(int module, string path, Type root)
			{
				if (ModuleType(module) is not { } type) return null;
				var modulePath = Keywords.MainClassName + "." + surface.Modules[module].Path;
				if (path == modulePath) return type;
				if (!path.StartsWith(modulePath + ".", StringComparison.Ordinal)) return null;
				var parts = path[(modulePath.Length + 1)..].Split('.');
				for (var i = 0; i < parts.Length; i++)
					type = type.Nested(parts[i], i == parts.Length - 1 ? root : null, isModule: false);
				return type;
			}
			void Class(int module, SurfaceClass shape)
			{
				if (shape == null) return;
				_ = PathType(module, shape.Type, shape.Root ?? (shape.IsStruct ? typeof(Keysharp.Builtins.Struct) : typeof(Keysharp.Builtins.KeysharpObject)));
				foreach (var nested in shape.Nested.IsDefault ? [] : shape.Nested) Class(module, nested);
			}
			void Target(SurfaceTarget target)
			{
				if (target == null || target.Builtin != null || target.Module < 0) return;
				if (target.ImportedModule.Module >= 0) _ = ModuleType(target.ImportedModule.Module);
				var owner = PathType(target.Module, target.Owner, target.Class?.Root);
				if (owner != null && !target.IsInline && target.Member != null)
					switch (target.Storage)
					{
						case Keysharp.Runtime.ModuleBindingKind.Field:
						case Keysharp.Runtime.ModuleBindingKind.Function:
							owner.Fields.Add(target.Member);
							break;
						case Keysharp.Runtime.ModuleBindingKind.Property:
							owner.Properties.Add(target.Member);
							break;
					}
				if (target.Function?.Field is { } field && ModuleType(target.Module) is { } holder)
					holder.Fields.Add(field);
				Class(target.Module, target.Class);
			}
			for (var module = 0; module < surface.Modules.Length; module++)
				_ = ModuleType(module);
			foreach (var table in surface.Tables)
				foreach (var name in table.Names)
					Target(name.Target);
			foreach (var own in surface.Own)
				foreach (var binding in own.Bindings)
					Target(binding.Target);
		}
		return [.. stubs.Select((stub, slot) => compiledSlots.Contains(slot) ? null : StubType.Text(stub))];
	}

	/// <summary>A type of a stub: a module class or a script class, with the static members code reads of it.</summary>
	private sealed class StubType(string name, Type root, bool isModule)
	{
		internal readonly string Name = name;
		internal Type Root = root;
		internal readonly bool IsModule = isModule;
		internal readonly SortedSet<string> Fields = new(StringComparer.Ordinal);
		internal readonly SortedSet<string> Properties = new(StringComparer.Ordinal);
		private readonly SortedDictionary<string, StubType> nested = new(StringComparer.Ordinal);

		internal StubType Nested(string child, Type childRoot, bool isModule)
		{
			if (!nested.TryGetValue(child, out var type))
				nested.Add(child, type = new StubType(child, childRoot, isModule));
			else if (childRoot != null)
				type.Root ??= childRoot;
			return type;
		}

		internal static string Text(StubType program)
		{
			var text = new StringBuilder();
			text.Append("namespace ").Append(StubNamespaceMark).Append("\n{\n");
			Write(text, program, true);
			return text.Append("}\n").ToString();
		}

		private static void Write(StringBuilder text, StubType type, bool holder)
		{
			var baseType = holder ? "" : type.IsModule ? " : global::Keysharp.Runtime.Module"
				: " : global::" + (type.Root ?? typeof(Keysharp.Builtins.KeysharpObject)).FullName.Replace('+', '.');
			text.Append("public partial class ").Append(type.Name).Append(baseType).Append("\n{\n");
			foreach (var field in type.Fields)
				if (!type.Properties.Contains(field))
					text.Append("public static object ").Append(field).Append(";\n");
			foreach (var property in type.Properties)
				text.Append("public static object ").Append(property).Append(" => throw null;\n");
			foreach (var child in type.nested.Values)
				Write(text, child, false);
			text.Append("}\n");
		}
	}

	/// <summary>
	/// Emits a unit against its slots' stubs and images, under its placeholder names. The program's own unit is an
	/// executable assembly with the application's attributes and Win32 resources and <paramref name="resources"/>.
	/// </summary>
	private void EmitUnit(PlannedUnit unit, IReadOnlyDictionary<string, byte[]> resources)
	{
		var started = Stopwatch.GetTimestamp();
		unit.Prepare?.Invoke();
		unit.Prepare = null;
		var generated = unit.Tree;
		var tree = SyntaxFactory.SyntaxTree(generated.WithLeadingTrivia(SyntaxFactory.ParseLeadingTrivia("#pragma warning disable CS0108\n")
			.AddRange(generated.GetLeadingTrivia())), new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular));
		var program = resources != null;
		var options = new CSharpCompilationOptions(program ? OutputKind.WindowsApplication : OutputKind.DynamicallyLinkedLibrary)
			.WithOptimizationLevel(OptimizationLevel.Release)
			// AnyCpu, like the rest of Keysharp: the CLR rejects an assembly whose machine type doesn't match the process.
			.WithPlatform(Microsoft.CodeAnalysis.Platform.AnyCpu)
			// C#'s unsafe keyword is the opt-in; scripts already expose equivalent pointer operations.
			.WithAllowUnsafe(unit.Inline.Length != 0)
			.WithSourceReferenceResolver(unit.InlineFileNames)
			// An unchanged script gives the same bytes, so a rebuilt executable keeps its extraction folder.
			.WithDeterministic(true)
			.WithConcurrentBuild(true);
		if (program)
			options = options.WithMainTypeName(unit.Namespace + "." + BootstrapClassName).WithModuleName(unit.ProgramModuleName);
		var compilation = CSharpCompilation.Create(unit.AssemblyName, [tree, .. unit.Inline], [.. unit.References, .. unit.SlotReferences], options);
		unit.Compilation = compilation;
		using var stream = new MemoryStream();
		unit.Result = program ? EmitProgram(compilation, stream, resources, unit.ProgramManifest, unit.ProgramOmitsIcon)
			: compilation.Emit(stream);
		unit.Elapsed = Stopwatch.GetElapsedTime(started);
		if (!unit.Result.Success)
		{
			if (unit.Result.Diagnostics.Any(diagnostic => diagnostic.Id == TooManyUserStrings))
				throw new UnitEmitException(unit.Result, $"Compiling {UnitFiles(unit)} failed: its string literals exceed the 16 MB one assembly can hold "
					+ "(the #US heap of its metadata). Move some of the text into files the script reads.");
			throw new UnitEmitException(unit.Result, HandleCompilerErrors(unit.Result.Diagnostics, unit.Descriptor.CodeId, "Compiling C# code to executable"));
		}
		unit.Image = stream.ToArray();
	}

	private static string UnitFiles(PlannedUnit unit) => unit.ScopeFiles.Length == 0 ? "the program"
		: string.Join(", ", unit.ScopeFiles.Select(file => Path.GetFileName(file.SourceFile ?? "*")).Distinct(StringComparer.Ordinal));

	// Records an emitted unit: its diagnostics, its inline C#'s warnings and shapes, and its image.
	private static void Complete(ScriptCompilationResult compilation, PlannedUnit unit, List<UnitImageReport> images)
	{
		compilation.DiagnosticSink?.AddRange(unit.Result.Diagnostics);
		var descriptor = unit.Descriptor;
		if (unit.Inline.Length != 0)
		{
			var inlinePaths = unit.Inline.Select(inline => inline.FilePath).ToHashSet(StringComparer.Ordinal);
			// A warning names its inline tree's file, so the text a kept unit holds is the same.
			unit.InlineWarnings = [.. unit.Result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning
				&& inlinePaths.Contains(diagnostic.Location.SourceTree?.FilePath ?? "")).Select(diagnostic => FormatDiagnostic(diagnostic, ""))];
			compilation.InlineWarnings = [.. compilation.InlineWarnings ?? [], .. unit.InlineWarnings];
			descriptor = descriptor with { Modules = InlineShapes.Complete(descriptor.Modules, unit.Compilation, unit.Inline, unit.Namespace) };
			unit.Descriptor = descriptor;
		}
		unit.Unit = new CompiledUnit { CodeImage = unit.Image, Descriptor = descriptor };
		images?.Add(UnitImageReport.Emitted(unit.Unit, unit.Elapsed));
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
			IEnumerable<SyntaxTree> inlineTrees, string ns)
		{
			var shapes = new InlineShapes(compilation, inlineTrees);
			var types = modules.ToDictionary(module => module.Address.ModuleSlot, module => compilation.Assembly.GetTypeByMetadataName(ns + "." + module.Address.TypeName)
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
				resources.Add(Keysharp.Internals.Scripting.AppManifest.IconResourceName, CompileInputs.ReadAllBytes(icon));
			if (manifest.HasCustomTrayIcon && manifest.TrayIconBytes is { } tray)
				resources.Add(Keysharp.Internals.Scripting.AppManifest.TrayIconResourceName, tray);
			foreach (var (name, file) in manifest.FileSources)
				resources.Add(Keysharp.Internals.Scripting.AppManifest.FileResourceName(name), CompileInputs.ReadAllBytes(file));
		}
		compilation.ResourceSnapshot = resources;
	}

	/// <summary>The application's resources as a compiled program carries them: its package manifest names each asset only by
	/// where it is deployed beside the program, which keeps the build machine's paths out of it (D12).</summary>
	private static Dictionary<string, byte[]> CarriedResources(ScriptCompilationResult compilation)
	{
		var resources = new Dictionary<string, byte[]>(compilation.ResourceSnapshot, StringComparer.Ordinal);
		if (compilation.Packages is { } packages)
			resources[PackageManifest.ResourceName] = Encoding.UTF8.GetBytes(packages.WriteDeployed());
		return resources;
	}

	/// <summary>The managed resources a compiled program carries: its graph, with every other unit's image, and the
	/// application's own resources.</summary>
	private static Dictionary<string, byte[]> ProgramResources(ScriptCompilationResult compilation, CompiledUnitGraph graph)
	{
		var resources = CarriedResources(compilation);
		resources[CompiledUnitFormat.ResourceName] = CompiledUnitFormat.Pack(graph);
		return resources;
	}

	/// <summary>The program's assembly: a .cks, .dll or an executable's, which is its own unit with the other units inside it.</summary>
	internal byte[] BuildArtifact(ScriptCompilationResult compilation) =>
		compilation.ProgramImage ?? throw new InvalidOperationException("The compilation has no program assembly.");

	/// <summary>The #App assembly attributes a program's assembly carries.</summary>
	private static SyntaxList<AttributeListSyntax> ApplicationAttributeLists(ScriptCompilationResult compilation) =>
		SyntaxFactory.List(compilation.ApplicationAttributes.Select(attribute =>
			SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::" + attribute.Attr))
				.WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.AttributeArgument(
					SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(attribute.Value))))))))
			.WithTarget(SyntaxFactory.AttributeTargetSpecifier(SyntaxFactory.Token(SyntaxKind.AssemblyKeyword)))));

	// Hashed in one call at the end: an incremental hash opens an algorithm provider, which a process's first key pays for.
	private sealed class UnitKeyWriter : IDisposable
	{
		private readonly MemoryStream data = new(1024);
		internal void Add(string text)
		{
			Span<byte> length = stackalloc byte[4];
			System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, text?.Length ?? -1);
			data.Write(length);
			if (text != null) data.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()));
		}
		internal void AddBytes(byte[] bytes) => Add(Convert.ToHexString(SHA256.HashData(bytes)));
		internal string Finish()
		{
			var key = Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
			data.SetLength(0);
			return key;
		}
		public void Dispose() => data.Dispose();
	}
}
