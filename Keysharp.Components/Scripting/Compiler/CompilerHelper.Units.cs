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
		internal int[] Inputs = [];
		internal readonly List<string> Modules = [];
		// Each top-level module class's unit-local name.
		internal readonly Dictionary<string, string> TopLevelTypeNames = new(StringComparer.Ordinal);
		internal readonly List<int> Slots = [];
		// The first slots, which the code can name: those of the modules its surfaces number, then its compiled bases. Only
		// these are in the key and compiled against.
		internal int KeyedSlots;
		internal int[] Widths = [];
		internal StubType[] Stubs = [];
		internal HashSet<int> CompiledSlots = [];
		// For each slot, the slot whose reference has its code: a compiled base in a merged image is in the reference of the
		// first compiled slot of that image.
		internal int[] Holders = [];
		internal Dictionary<int, int> SlotOf = [];
		// A sealed instance's merged image, and the instances its slots bind: those outside it, then those it holds.
		internal MergedImage Merged;
		internal int[] MergedSlots = [];
		internal string Key;
		internal UnitEntry Entry;
		// The store holds a whole entry under the key that does not decode, which the unit this compile emits replaces.
		internal bool ReplacesEntry;
		internal string[] InlineWarnings = [];
		internal bool IsProgram;
		internal CompiledUnit Unit;
		internal string FixedNamespace;
		internal UnitInstance Instance;
		internal CompilationUnitSyntax Tree;
		internal SyntaxTree[] Inline = [];
		internal string[] InlineFiles = [];
		internal (string Name, string SourceFile)[] ScopeFiles = [];
		// Makes the tree and its compilation as the unit's emission starts, or only the tree for a kept image.
		internal Func<CSharpCompilation> Prepare;
		internal string Header;
		internal TimeSpan Elapsed;
		internal Microsoft.CodeAnalysis.Emit.EmitResult Result;
	}

	/// <summary>Where a module is in the graph: the instance holding it, its module slot there and its type's metadata
	/// name below the instance's namespace.</summary>
	internal readonly record struct ModulePlace(int Instance, int Slot, string TypeName);

	/// <summary>The request's units as the link step places them, which is known before anything is lowered.</summary>
	internal sealed class UnitLinks
	{
		internal PlannedUnit[] Units;
		internal Dictionary<string, ModulePlace> Places;
		internal IReadOnlyDictionary<string, byte[]>[] AssetScopes;
		internal MergedImage[] Merged;
		internal int ProgramWidth;
	}

	/// <summary>
	/// Places the request's units, from its plan and its files' inputs to lowering, before any is lowered: each unit's modules
	/// and slots, the stubs it compiles against and its key. The key is the build, each of the unit's files'
	/// source key and surface, and how the unit's slots are filled: what the unit's image can be is a function of it. A
	/// slot of a module the surfaces number comes first, in their order, then the instances of compiled bases; other
	/// dependencies follow, which the code never names.
	/// </summary>
	private static UnitLinks PlanLinks(ScriptCompilationResult compilation, string applicationName)
	{
		var plan = compilation.UnitPlan ?? throw new InvalidOperationException("The compilation has no unit plan.");
		var sealedCount = plan.Sealed.Length;
		var units = new PlannedUnit[sealedCount + plan.Units.Length];
		var places = new Dictionary<string, ModulePlace>(StringComparer.Ordinal);
		var assetScopes = new List<IReadOnlyDictionary<string, byte[]>>();
		var scopeIndexes = new Dictionary<IReadOnlyDictionary<string, byte[]>, int>(ReferenceEqualityComparer.Instance);
		var mergedImages = new List<MergedImage>();
		for (var index = 0; index < sealedCount; index++)
		{
			// An artifact's instances are listed together and in order, so its bindings are rebased onto this graph.
			var instance = plan.Sealed[index];
			var original = instance.Instance;
			var artifactOffset = index - instance.Index;
			int Rebase(int artifactIndex) => artifactOffset + artifactIndex;
			var unit = units[index] = new PlannedUnit { Index = index, Unit = instance.Unit, FixedNamespace = FixedHostNamespace(instance) };
			unit.Slots.AddRange(original.Bindings.Select(Rebase));
			if ((unit.Merged = instance.Merged) != null)
				unit.MergedSlots = [.. unit.Merged.Dependencies.Concat(unit.Merged.Instances).Select(Rebase)];
			if (instance.Index == 0)
				foreach (var image in instance.Artifact.Graph.Merged)
					mergedImages.Add(image with
					{
						Instances = [.. image.Instances.Select(Rebase)],
						Dependencies = [.. image.Dependencies.Select(Rebase)],
					});
			unit.Modules.AddRange(instance.ModuleNames);
			var modules = unit.Unit.Descriptor.Modules;
			for (var position = 0; position < modules.Length; position++)
				places[instance.ModuleNames[position]] = new(index, modules[position].Address.ModuleSlot, modules[position].Address.TypeName);
			var assetScope = -1;
			if (!instance.Artifact.IsCachedSource || original.AssetScope >= 0)
			{
				if (!scopeIndexes.TryGetValue(instance.Assets, out assetScope))
				{
					scopeIndexes.Add(instance.Assets, assetScope = assetScopes.Count);
					assetScopes.Add(instance.Assets);
				}
			}
			var continuesSourceContext = instance.Artifact.IsRunning || instance.Artifact.IsCachedSource;
			var inheritsAhk = continuesSourceContext && original.InheritsAhk;
			var ahkOwner = original.InheritsAhk ? instance.Artifact.Graph.Schedule.Ahk : original.Ahk;
			var capturedAhk = inheritsAhk || ahkOwner == null ? null : ahkOwner with { InstanceIndex = Rebase(ahkOwner.InstanceIndex) };
			var importScope = inheritsAhk && original.ImportScope >= 0 ? Rebase(original.ImportScope) : -1;
			unit.Instance = new UnitInstance
			{
				CodeId = original.CodeId, Bindings = [.. unit.Slots], Source = instance.Source, AssetScope = assetScope,
				InheritsAhk = inheritsAhk,
				ImportScope = importScope,
				Ahk = capturedAhk,
			};
		}

		var inputs = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var index = 0; index < compilation.LoweringInputs.Count; index++) inputs[compilation.LoweringInputs[index].Root] = index;
		for (var position = 0; position < plan.Units.Length; position++)
		{
			var index = sealedCount + position;
			var unit = units[index] = new PlannedUnit { Index = index, Groups = plan.Units[position], IsProgram = position == plan.ProgramUnit };
			foreach (var group in unit.Groups)
				unit.Modules.AddRange(plan.Groups[group].Modules);
			var taken = unit.Modules.Where(module => !module.Contains('.') && !unit.Groups.Any(group => plan.Groups[group].Root == module))
				.ToHashSet(StringComparer.Ordinal);
			for (var i = 0; i < unit.Groups.Length; i++)
			{
				var group = plan.Groups[unit.Groups[i]];
				var conflicts = inputs.TryGetValue(group.Root, out var input) ? compilation.LoweringInputs[input].FileTypeConflicts : null;
				unit.TopLevelTypeNames[group.Root] = compilation.ExportsProject
					? ProjectModuleName(compilation, group, taken) : AvailableModuleName(Keysharp.Internals.Scripting.ModulePaths.FileModuleName(i), taken, conflicts);
			}
			foreach (var top in unit.Modules.Where(module => !module.Contains('.')))
				unit.TopLevelTypeNames.TryAdd(top, top);
			for (var slot = 0; slot < unit.Modules.Count; slot++)
			{
				var module = unit.Modules[slot];
				var dot = module.IndexOf('.');
				places[module] = new(index, slot, Keywords.MainClassName + "+" + (unit.TopLevelTypeNames[dot < 0 ? module : module[..dot]] + (dot < 0 ? "" : module[dot..])).Replace('.', '+'));
			}
		}

		for (var position = 0; position < plan.Units.Length; position++)
		{
			var unit = units[sealedCount + position];
			unit.Inputs = [.. unit.Groups.Select(group => inputs.GetValueOrDefault(plan.Groups[group].Root, -1))];
			void Bind(int instance)
			{
				if (instance != unit.Index && !unit.Slots.Contains(instance)) unit.Slots.Add(instance);
			}
			foreach (var input in unit.Inputs)
				if (input >= 0)
					foreach (var top in compilation.LoweringInputs[input].Tops)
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
			if (!plan.Sealed[instance].Artifact.IsRunning || units[instance].Unit.GapLength != 0 || units[instance].Merged != null) return UnitNames.Width;
			if (sealedWidths[instance] == 0)
			{
				var image = units[instance].Unit.Image();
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
			// What each slot is compiled against: a sealed instance whose class the unit extends against its image, every
			// other slot against a stub made from the surfaces of the unit's files.
			unit.CompiledSlots = [];
			foreach (var instance in plan.CompiledBases[position]) unit.CompiledSlots.Add(unit.SlotOf[instance]);
			for (var slot = 0; slot < unit.KeyedSlots; slot++)
				if (units[unit.Slots[slot]].FixedNamespace != null) unit.CompiledSlots.Add(slot);
			unit.Holders = [.. Enumerable.Range(0, unit.Slots.Count).Select(slot => unit.CompiledSlots.Contains(slot) && units[unit.Slots[slot]].Merged is { } merged
				? unit.CompiledSlots.Where(other => units[unit.Slots[other]].Merged == merged).Min() : slot)];
			unit.Stubs = StubTypes(unit, places, compilation.LoweringInputs);

			using var key = new UnitKeyWriter();
			key.Add(buildKey);
			key.Add(unit.Groups.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var index in unit.Inputs)
			{
				// A group without input is a file without modules of its own to lower.
				if (index < 0)
				{
					key.Add("");
					continue;
				}
				var input = compilation.LoweringInputs[index];
				key.Add(input.SourceKey);
				key.Add(input.SurfaceKey);
				// Where each module the surface numbers is: the unit itself or a slot, and the type there.
				foreach (var top in input.Tops)
					key.Add(!places.TryGetValue(top, out var place) ? "?"
						: (place.Instance == unit.Index ? "-1" : unit.SlotOf[place.Instance].ToString(CultureInfo.InvariantCulture)) + ":" + place.TypeName);
			}
			key.Add(unit.KeyedSlots.ToString(CultureInfo.InvariantCulture));
			for (var slot = 0; slot < unit.KeyedSlots; slot++)
			{
				key.Add(unit.Widths[slot].ToString(CultureInfo.InvariantCulture));
				// A compiled base is named by its image's hash, as the surface names it, and by how the image's slots map to the unit's.
				key.Add(unit.CompiledSlots.Contains(slot)
					? "image:" + plan.Sealed[unit.Slots[slot]].ImageHash + ":" + string.Join(',', ImageSlots(unit, units[unit.Slots[slot]]))
					: StubType.Text(unit.Stubs[slot]));
			}
			key.Add(unit.IsProgram ? "program" : "");
			unit.Key = key.Finish();
		}
		return new UnitLinks { Units = units, Places = places, AssetScopes = [.. assetScopes], Merged = [.. mergedImages], ProgramWidth = programWidth };
	}

	private static string FixedHostNamespace(Lowerer.SealedInstance instance)
	{
		if (!instance.Artifact.IsRunning || instance.Unit.GapLength != 0 || instance.Merged != null || instance.Unit.CodeImage.Length == 0) return null;
		using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(instance.Unit.Image(), writable: false));
		var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
		var canonical = UnitNames.NamespacePlaceholder(instance.Unit.Descriptor.Vocabulary, 0);
		var fixedNamespace = false;
		foreach (var handle in reader.TypeDefinitions)
		{
			var type = reader.GetTypeDefinition(handle);
			if (!reader.StringComparer.Equals(type.Name, Keywords.MainClassName)) continue;
			if (reader.StringComparer.Equals(type.Namespace, canonical)) return null;
			fixedNamespace |= reader.StringComparer.Equals(type.Namespace, Keywords.MainNamespaceName);
		}
		return fixedNamespace ? Keywords.MainNamespaceName : null;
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
	private string BuildUnitGraph(ScriptCompilationResult compilation, string exeDir, string applicationName, List<UnitImageReport> images)
	{
		var plan = compilation.UnitPlan ?? throw new InvalidOperationException("The compilation has no unit plan.");
		var links = compilation.Links ??= PlanLinks(compilation, applicationName);
		var sealedCount = plan.Sealed.Length;
		var units = links.Units;
		var places = links.Places;
		foreach (var unit in units.Take(sealedCount))
			images?.Add(plan.Sealed[unit.Index].Artifact.IsCachedSource ? UnitImageReport.Reused(unit.Unit) : UnitImageReport.Pinned(unit.Unit));

		static string Top(string module) => module.IndexOf('.') is var dot and >= 0 ? module[..dot] : module;
		var topClasses = compilation.ModuleClasses;
		var programName = compilation.ExportsProject && (string.IsNullOrEmpty(applicationName) || applicationName == "*") ? "Script" : applicationName;
		if (plan.ProgramUnit >= 0
			&& ProgramNameProblem(programName, compilation.Manifest?.Name != null, compilation.ScriptPath, compilation.ReferenceSnapshot) is { } problem)
			return problem;

		var parseOptions = new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular);
		var inlineTrees = BuildInlineTrees(compilation, parseOptions);
		var libraryReferences = CompilationReferences(exeDir, false);
		var lowered = new List<PlannedUnit>(plan.Units.Length);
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
				var inlineFileNames = new InlineFileNames(ownInlineSources.DistinctBy(entry => entry.inline.TreePath, StringComparer.Ordinal)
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
				var capabilities = unit.Modules.SelectMany(module => plan.Schedule.Capabilities.GetValueOrDefault(module) ?? []).ToArray();
				var persistent = unit.Modules.Any(plan.Schedule.Persistent.Contains);
				string[] Requirements(IReadOnlyDictionary<string, SortedSet<string>> byModule) => [.. unit.Modules
					.SelectMany(module => (IEnumerable<string>)byModule.GetValueOrDefault(module) ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
					.Order(StringComparer.OrdinalIgnoreCase)];
				var components = Requirements(plan.Schedule.Components);
				var providers = Requirements(plan.Schedule.Providers);

				// The image is its key's. The interfaces are this program's, as a name a wildcard import supplies is in them and in
				// no key, so the CodeId holds both.
				string codeId;
				using (var key = new UnitKeyWriter())
				{
					key.Add(unit.Key);
					key.AddBytes(CompiledUnitFormat.WriteModules(modules));
					key.Add(unit.Slots.Count.ToString(CultureInfo.InvariantCulture));
					if (unit.IsProgram)
					{
						// The program's own unit carries the other units and the application, and is named by it.
						key.Add(applicationName);
						foreach (var other in units.Where(other => other != unit))
							key.Add(other.Index < sealedCount || other.Unit is { CodeImage.Length: > 0 } ? other.Unit.Descriptor.CodeId : other.Key ?? "");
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
				var descriptor = new UnitDescriptor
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
				unit.Unit = new CompiledUnit { Descriptor = descriptor };
				unit.Instance = new UnitInstance { CodeId = codeId, Bindings = [.. unit.Slots], Source = instanceSource with { CodeId = codeId } };
				unit.Header = $"// Unit {unit.Index}: {string.Join(", ", instanceSource.Files.Take(unit.Groups.Length).Select(file => file.Name))}";

				if (entry != null)
				{
					unit.Unit = unit.Unit with { CodeImage = entry.Image };
					unit.InlineWarnings = entry.InlineWarnings;
					images?.Add(UnitImageReport.Reused(unit.Unit));
					// Its C# is made only to be printed: the image is the entry's.
					if (!compilation.PrintsCode) continue;
				}

				var vocabulary = UnitNames.Vocabulary(unit.Key);
				// A transpiled project is one unit nothing links, and its C# keeps the namespace its users edit it in.
				var ns = compilation.ExportsProject ? Keywords.MainNamespaceName : UnitNames.NamespacePlaceholder(vocabulary, 0);
				NameSyntax Target((int Slot, string Path) target) => SyntaxFactory.ParseName("global::"
					+ (target.Slot < 0 ? ns : units[unit.Slots[target.Slot]].FixedNamespace ?? UnitNames.NamespacePlaceholder(vocabulary, target.Slot + 1)) + "." + target.Path.Replace('+', '.'));
				unit.Inline = [.. ownInline.Select(tree => tree.WithRootAndOptions(InUnitNamespace(tree.GetCompilationUnitRoot(), ns), tree.Options))];
				unit.InlineFiles = [.. ownInlineSources.Select(entry => SourceFile(plan, entry.inline.Module))];
				unit.ScopeFiles = [.. scopes.Select(scope => (scope.Name, SourceFile(plan, scope.Top)))];
				// Inline C# is compiled against the broader framework and package references; other code only needs the curated set.
				var references = ownInline.Length != 0 ? compilation.ReferenceSnapshot : libraryReferences;
				// The unit's tree and what it compiles against are made where it is emitted, in parallel with the other units.
				unit.Prepare = () =>
				{
					var aliases = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
					foreach (var input in unit.Inputs.Where(index => index >= 0).Select(index => compilation.LoweringInputs[index]))
						foreach (var (top, scope) in input.Code.Scopes)
							aliases.Add(input.Tops[top], scope.AliasNames);
					unit.Tree = CreateUnitTree(ns, topClasses, scopes.Select(scope => (scope.Top, scope.Name, scope.Offset, scope.Targets.Select(Target).ToArray())).ToList(),
						aliases, hasOperators, operatorScopes, unit.IsProgram && !compilation.ExportsProject ? compilation : null);
					if (entry != null) return null;
					// Only the slots the code can name are compiled against: no other is in the key.
					var slotReferences = new MetadataReference[unit.KeyedSlots];
					for (var slot = 0; slot < unit.KeyedSlots; slot++)
						slotReferences[slot] = unit.CompiledSlots.Contains(slot)
							? unit.Holders[slot] == slot ? CompiledBaseReference(unit, units[unit.Slots[slot]], slot, vocabulary) : null
							: CSharpCompilation.Create(UnitNames.AssemblyPlaceholder(vocabulary, slot + 1, unit.Widths[slot]),
								[SyntaxFactory.SyntaxTree(unit.Stubs[slot].Syntax(UnitNames.NamespacePlaceholder(vocabulary, slot + 1)), parseOptions)],
								libraryReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).ToMetadataReference();
					return CreateUnitCompilation(unit, ns, links.ProgramWidth, [.. references, .. slotReferences.Where(reference => reference != null)],
						inlineFileNames, unit.IsProgram && !compilation.ExportsProject ? applicationName : null);
				};
				lowered.Add(unit);
			}
			compilation.DescribeModules = null;

			// Units prepare in parallel; a compiled program's carrier is emitted last.
			var parallel = lowered.Where(unit => unit.Entry == null && (!unit.IsProgram || compilation.ExportsProject)).ToArray();
			// Inline C# diagnostics belong to each file, so only units without it share an emission.
			var imageOwners = new Dictionary<string, PlannedUnit>(StringComparer.Ordinal);
			foreach (var unit in parallel)
				if (unit.Inline.Length == 0) imageOwners.TryAdd(unit.Unit.Descriptor.CodeId, unit);
			InParallel(parallel.Length, index =>
			{
				var unit = parallel[index];
				if (unit.Inline.Length != 0 || imageOwners[unit.Unit.Descriptor.CodeId] == unit)
					EmitUnit(unit);
				else
				{
					_ = unit.Prepare();
					unit.Prepare = null;
				}
			});
			foreach (var unit in parallel)
			{
				var owner = unit.Inline.Length == 0 ? imageOwners[unit.Unit.Descriptor.CodeId] : unit;
				if (owner == unit)
					Complete(unit, images);
				else
				{
					unit.Unit = unit.Unit with { CodeImage = owner.Unit.CodeImage };
					images?.Add(UnitImageReport.Shared(unit.Unit));
				}
			}
			if (lowered.FirstOrDefault(unit => unit.IsProgram && !compilation.ExportsProject) is { } program)
			{
				// The graph the program carries holds the program's own unit, whose image is the one being emitted.
				EmitUnit(program, compilation, ProgramResources(compilation, Graph(compilation, plan, units, places, applicationName, carrying: true)));
				Complete(program, images);
				// The program runs under its own name, written over the slot its units reference it by.
				compilation.ProgramImage = UnitLinker.WriteName(program.Unit.CodeImage, applicationName);
			}
		}
		finally
		{
			compilation.InlineWarnings = [.. units.SelectMany(unit => unit.InlineWarnings)];
			compilation.DescribeModules = null;
			// Written also when a unit's C# fails to compile, for finding the fault in it. The units are printed in parallel:
			// printing a large program's units one by one took about a tenth of its compile.
			if (compilation.PrintsCode)
			{
				// A unit taken from the store makes its tree here, so its C# is printed also when another unit failed to compile.
				Parallel.ForEach(lowered.Where(unit => unit.Entry != null && unit.Tree == null), unit =>
				{
					_ = unit.Prepare();
					unit.Prepare = null;
				});
				var codes = lowered.Where(unit => unit.Tree != null).Select(unit => (unit.Header, unit.Tree)).ToArray();
				var printed = new string[codes.Length];
				InParallel(codes.Length, index => printed[index] = codes[index].Header + Environment.NewLine + PrettyPrinter.Print(codes[index].Tree));
				compilation.GeneratedCode = string.Join(Environment.NewLine, printed);
			}
		}
		compilation.UnitCode = [.. lowered.Select(unit => compilation.ExportsProject
			? new GeneratedUnit(unit.Tree, unit.Header, unit.Inline, unit.InlineFiles, unit.ScopeFiles) : new GeneratedUnit(unit.Tree, unit.Header))];
		compilation.RuntimeGraph = Graph(compilation, plan, units, places, applicationName, carrying: false);
		return null;
	}

	// Report the first failure in input order, unwrapped, after all independent work has finished.
	private static void InParallel(int count, Action<int> action)
	{
		var failures = new Exception[count];
		Parallel.For(0, count, index =>
		{
			try { action(index); }
			catch (Exception error) { failures[index] = error; }
		});
		if (failures.FirstOrDefault(error => error != null) is { } first)
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
	}

	/// <summary>
	/// Keeps every unit this request emitted under its key, for compiles of the same key to take, once the whole compile has
	/// succeeded: a failed compile is not kept. A unit of source without a file is kept in memory only, as such text can
	/// hold secrets and is rarely run twice. A program's own unit and a transpiled project are never kept.
	/// </summary>
	private static void KeepUnits(ScriptCompilationResult compilation)
	{
		if (!compilation.ReusesUnits || compilation.Links is not { } links) return;
		var plan = compilation.UnitPlan;
		var entries = new List<(string Key, byte[] Content, bool Persist, bool Replace)>();
		foreach (var unit in links.Units.Skip(plan.Sealed.Length))
		{
			if (unit.Entry != null || unit.IsProgram || unit.Unit.CodeImage.Length == 0) continue;
			var files = unit.Inputs.Select(index => index < 0 ? null : compilation.LoweringInputs[index].Code).ToArray();
			if (files.Any(file => file == null)) continue;
			entries.Add((unit.Key, new UnitEntry(unit.Unit.CodeImage, files, unit.InlineWarnings).Encode(),
				unit.Groups.All(group => IsFile(plan.Groups[group].Path)), unit.ReplacesEntry || compilation.RefreshesStore));
		}
		// One opening of the store's folder writes them all.
		CompiledStore.WriteAll(entries);
	}

	/// <summary>The graph of the program: its units, one per CodeId, its instances, schedule and application. In the graph a
	/// program carries, its own unit has no image, as it is the assembly.</summary>
	private static CompiledUnitGraph Graph(ScriptCompilationResult compilation, SourceUnitPlan plan, PlannedUnit[] units,
		Dictionary<string, ModulePlace> places, string applicationName, bool carrying)
	{
		GraphModuleReference Ref(string module) => new(places[module].Instance, places[module].Slot);
		GraphModuleReference[] Refs(IEnumerable<string> modules) => [.. modules.Select(Ref)];
		var schedule = plan.Schedule;
		return new CompiledUnitGraph
		{
			// A new instance of a unit the running program has only in a merged image takes the copy with the image.
			Units = [.. units.Select(unit => unit.IsProgram && carrying ? unit.Unit with { CodeImage = [] } : unit.Unit)
				.GroupBy(unit => unit.Descriptor.CodeId).Select(copies => copies.FirstOrDefault(unit => !unit.InMergedImage) ?? copies.First())],
			Instances = [.. units.Select(unit => unit.Instance)],
			AssetScopes = compilation.Links.AssetScopes,
			Merged = compilation.Links.Merged,
			Schedule = new GraphSchedule
			{
				Entry = Ref(schedule.Entry),
				Ahk = schedule.Ahk == null ? null : Ref(schedule.Ahk),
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
	/// an assembly and no assembly the program references. Without #App Name the name is the script file's.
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
			if (reference is PortableExecutableReference pe && pe.GetMetadata() is AssemblyMetadata metadata)
			{
				var reader = metadata.GetModules()[0].GetMetadataReader();
				if (string.Equals(reader.GetString(reader.GetAssemblyDefinition().Name), name, StringComparison.OrdinalIgnoreCase))
					return $"{subject} is the name of an assembly the program references. {remedy}";
			}
		return null;
	}

	private static string SourceFile(SourceUnitPlan plan, string module) =>
		plan.ModuleGroups.TryGetValue(module.IndexOf('.') is var dot and >= 0 ? module[..dot] : module, out var group) ? plan.Groups[group].Path : null;

	// The tree's members are the scopes' namespaces in order, then the program holder's.
	private static CompilationUnitSyntax CreateUnitTree(string ns, IReadOnlyDictionary<string, ClassDeclarationSyntax> topClasses,
		IReadOnlyList<(string Top, string Name, int Offset, NameSyntax[] Targets)> scopes, IReadOnlyDictionary<string, IReadOnlyList<string>> aliasNames,
		bool hasOperators, string[] operatorScopes,
		ScriptCompilationResult program)
	{
		var holder = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(ns))
			.WithUsings(SyntaxFactory.SingletonList(Lowerer.HolderUsing(ns)))
			.AddMembers(UnitProgram(hasOperators ? [Lowerer.OperatorManifest(operatorScopes)] : []));
		if (program != null)
			holder = holder.AddMembers(Bootstrap());
		var tree = SyntaxFactory.CompilationUnit()
			.AddMembers([.. scopes.Select(scope => Lowerer.ScopeNamespace(ns, RenameClass(topClasses[scope.Top], scope.Name)
				.AddMembers(Lowerer.ScopeSitesDeclaration(scope.Offset)), scope.Targets, aliasNames.GetValueOrDefault(scope.Top, []))), holder]);
		return program == null ? tree : tree.WithAttributeLists(ApplicationAttributeLists(program));
	}

	// The program holder reads the registration RunProgram makes, so the entry point has a type of its own.
	private static MemberDeclarationSyntax Bootstrap() => SyntaxFactory.ParseMemberDeclaration($$"""
		internal static class {{BootstrapClassName}}
		{
			[global::System.STAThread]
			private static int Main(string[] args) => global::Keysharp.Runtime.CompiledUnitLoader.RunProgram(typeof({{BootstrapClassName}}).Assembly, args);
		}
		""");

	private static string ProjectModuleName(ScriptCompilationResult compilation, SourceUnitGroup group, HashSet<string> taken)
	{
		var members = compilation.ModuleClasses[group.Root].DescendantTokens().Concat(compilation.InlineSources
			.Where(source => source.Module == group.Root).SelectMany(source => source.Unit.DescendantTokens()))
			.Where(token => token.IsKind(SyntaxKind.IdentifierToken)).Select(token => token.ValueText).ToHashSet(StringComparer.Ordinal);
		var stem = "Module_" + Lowerer.IdentifierStem(SourceStem(group.Path));
		return AvailableModuleName(stem, taken, members);
	}

	private static string AvailableModuleName(string stem, HashSet<string> taken, IReadOnlySet<string> members)
	{
		var name = stem;
		for (var suffix = 2; members?.Contains(name) == true || !taken.Add(name); suffix++) name = stem + "_" + suffix.ToString(CultureInfo.InvariantCulture);
		return name;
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
		var fileLocal = new Dictionary<(int File, int Root), int>();
		var files = new List<SourceFile>();
		var groupFiles = 0;
		void AddFile(int file, int root)
		{
			if (file < 0 || !fileLocal.TryAdd((file, root), files.Count)) return;
			var group = Array.IndexOf(plan.GroupFiles, root);
			var place = places[plan.Groups[group].Root];
			var slot = -1;
			if (place.Instance != unit.Index && !unit.SlotOf.TryGetValue(place.Instance, out slot))
			{
				unit.SlotOf.Add(place.Instance, slot = unit.Slots.Count);
				unit.Slots.Add(place.Instance);
			}
			files.Add(source.Files[file] with { FileModule = new(slot, place.Slot, place.TypeName) });
		}
		foreach (var group in unit.Groups)
		{
			AddFile(plan.GroupFiles[group], plan.GroupFiles[group]);
			if (plan.GroupFiles[group] >= 0) groupFiles++;
		}
		for (var i = 1; i < sites.Count; i++) AddFile(source.Sites[sites[i]].FileIndex, compilation.SourceFileModules[sites[i]]);
		var unitSites = new SourceSite[sites.Count];
		for (var i = 1; i < unitSites.Length; i++)
			unitSites[i] = source.Sites[sites[i]] with { FileIndex = fileLocal[(source.Sites[sites[i]].FileIndex, compilation.SourceFileModules[sites[i]])] };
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
		var renamed = inline.ReplaceNodes(programs.SelectMany(program => program.Members.OfType<ClassDeclarationSyntax>())
				.Where(type => topLevelTypeNames.TryGetValue(type.Identifier.ValueText, out var name) && name != type.Identifier.ValueText),
			(original, _) => RenameClass(original, topLevelTypeNames[original.Identifier.ValueText]));
		return LoweringSyntax.RelocateInlineSites(renamed, topLevelTypeNames);
	}

	// An inline tree's namespace, which lowering writes as the program's, is its unit's.
	private static CompilationUnitSyntax InUnitNamespace(CompilationUnitSyntax inline, string ns) =>
		LoweringSyntax.RelocateInlineSites(inline.ReplaceNodes(inline.Members.OfType<BaseNamespaceDeclarationSyntax>(),
			(original, _) => original.WithName(SyntaxFactory.ParseName(ns).WithTriviaFrom(original.Name))), namespaceName: ns);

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
			key.Add(ReferenceHashes(pe).Reference);
		}
		return key.Finish();
	}

	private sealed record MetadataHashes(string Reference, string Content);
	private static readonly ConditionalWeakTable<MetadataId, MetadataHashes> metadataHashes = new();

	private static MetadataHashes ReferenceHashes(PortableExecutableReference reference)
	{
		var id = reference.GetMetadataId();
		return metadataHashes.TryGetValue(id, out var hashes) ? hashes
			: metadataHashes.GetValue(id, _ => HashMetadata(reference.GetMetadata()));
	}

	/// <summary>
	/// What a key holds of a reference: the hash of each of its modules' metadata, the bytes Roslyn compiles against, never
	/// what the file claims to be, as an MVID is. It is hashed once per loaded metadata, which the framework's stays.
	/// </summary>
	private static unsafe MetadataHashes HashMetadata(Metadata metadata)
	{
		var modules = metadata is AssemblyMetadata assembly ? assembly.GetModules() : [(ModuleMetadata)metadata];
		using var key = new UnitKeyWriter();
		key.Add(modules.Length.ToString(CultureInfo.InvariantCulture));
		string content = null;
		foreach (var module in modules)
		{
			var reader = module.GetMetadataReader();
			key.Add(content = CompileInputs.Hash(new ReadOnlySpan<byte>(reader.MetadataPointer, reader.MetadataLength)));
		}
		return new(key.Finish(), modules.Length == 1 ? content : null);
	}
	/// <summary>
	/// The image of a sealed instance a unit's class extends, as a reference under the unit's name for its slot: the merged
	/// image holding it, when one does, which has the code of the unit's other compiled slots it holds. The instances the
	/// image binds or holds are named as the unit's compiled slots bound to them, and the rest as nothing the unit references.
	/// </summary>
	private static MetadataReference CompiledBaseReference(PlannedUnit unit, PlannedUnit target, int slot, ulong vocabulary)
	{
		// A transpiled host keeps editable names, so its actual image is the reference rather than a relinked copy.
		if (target.FixedNamespace != null) return MetadataReference.CreateFromImage(target.Unit.Image());
		UnitLinker.Identity Name(int at) => new(UnitNames.AssemblyPlaceholder(vocabulary, unit.Holders[at] + 1, unit.Widths[unit.Holders[at]]), UnitNames.NamespacePlaceholder(vocabulary, at + 1));
		var slots = ImageSlots(unit, target).Select((at, index) => at >= 0 ? Name(at)
			: new UnitLinker.Identity(UnitNames.AssemblyPlaceholder(vocabulary, 99999 - index), UnitNames.NamespacePlaceholder(vocabulary, 99999 - index))).ToArray();
		var linked = target.Merged is { } merged
			? UnitLinker.Link(merged.CodeImage, merged.Vocabulary, Name(slot) with { Namespace = UnitNames.NamespacePlaceholder(vocabulary, 99999 - slots.Length) }, slots)
			: UnitLinker.Link(target.Unit.Image(), target.Unit.Descriptor.Vocabulary, Name(slot), slots);
		return MetadataReference.CreateFromImage(linked);
	}

	// For each slot of a compiled base's image, the unit's compiled slot bound to the same instance, or -1.
	private static IEnumerable<int> ImageSlots(PlannedUnit unit, PlannedUnit target) => (target.Merged != null ? target.MergedSlots : (IEnumerable<int>)target.Slots)
		.Select(bound => unit.SlotOf.TryGetValue(bound, out var at) && unit.CompiledSlots.Contains(at) ? at : -1);

	/// <summary>
	/// For each slot of <paramref name="unit"/> whose instance is not compiled against an image, a stub that
	/// declares what the unit's files name of its modules, as their surfaces describe it: module classes, the fields and
	/// properties their code reads, and classes with their built-in root and the nested classes the code names. A stub's
	/// key text uses <see cref="StubNamespaceMark"/> for its namespace. Nothing of another unit's code or image goes into it.
	/// </summary>
	private static StubType[] StubTypes(PlannedUnit unit, IReadOnlyDictionary<string, ModulePlace> places, IReadOnlyList<LoweringInput> inputs)
	{
		var stubs = new StubType[unit.Slots.Count];
		// Without a slot to stub, no surface needs reading.
		if (unit.CompiledSlots.Count == stubs.Length) return stubs;
		for (var slot = 0; slot < stubs.Length; slot++) stubs[slot] = new StubType(Keywords.MainClassName, null, false);
		foreach (var index in unit.Inputs)
		{
			if (index < 0) continue;
			var input = inputs[index];
			var surface = input.Surface;
			// A module of the surface as a stub type of the slot holding it, or null when it is the unit's own.
			StubType ModuleType(int module)
			{
				var path = surface.Modules[module].Path;
				var dot = path.IndexOf('.');
				var topNumber = Lowerer.TopModuleNumber(path);
				var place = places[input.Tops[topNumber]];
				if (place.Instance == unit.Index) return null;
				// A module the surface names but the unit binds nothing of is no slot, and its code names none of it.
				if (!unit.SlotOf.TryGetValue(place.Instance, out var slot)) return null;
				if (unit.CompiledSlots.Contains(slot)) return null;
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
			foreach (var table in surface.Tables.Values)
				foreach (var name in table.Names.Values)
					Target(name.Target);
			foreach (var own in surface.Own)
				foreach (var binding in own.Bindings.Values)
					Target(binding.Target);
		}
		for (var slot = 0; slot < stubs.Length; slot++)
			if (unit.CompiledSlots.Contains(slot)) stubs[slot] = null;
		return stubs;
	}

	/// <summary>A type of a stub: a module class or a script class, with the static members code reads of it.</summary>
	internal sealed class StubType(string name, Type root, bool isModule)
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

		// AHK identifiers can contain characters C# accepts only in programmatically constructed tokens. The text is
		// deterministic key material; compiling the syntax directly preserves those names and formatting characters.
		internal CompilationUnitSyntax Syntax(string ns) => SyntaxFactory.CompilationUnit().AddMembers(
			SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(ns)).AddMembers(Declaration(true)));

		private ClassDeclarationSyntax Declaration(bool holder)
		{
			var declaration = SyntaxFactory.ClassDeclaration(LoweringSyntax.Tok(Name))
				.AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword), SyntaxFactory.Token(SyntaxKind.PartialKeyword));
			if (!holder)
				declaration = declaration.AddBaseListTypes(SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName("global::"
					+ (IsModule ? typeof(Keysharp.Runtime.Module) : Root ?? typeof(Keysharp.Builtins.KeysharpObject)).FullName.Replace('+', '.'))));
			var objectType = SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword));
			var members = new List<MemberDeclarationSyntax>(Fields.Count + Properties.Count + nested.Count);
			foreach (var field in Fields)
				if (!Properties.Contains(field))
					members.Add(SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(objectType)
						.AddVariables(SyntaxFactory.VariableDeclarator(LoweringSyntax.Tok(field))))
						.AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword), SyntaxFactory.Token(SyntaxKind.StaticKeyword)));
			foreach (var property in Properties)
				members.Add(SyntaxFactory.PropertyDeclaration(objectType, LoweringSyntax.Tok(property))
					.AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword), SyntaxFactory.Token(SyntaxKind.StaticKeyword))
					.WithExpressionBody(SyntaxFactory.ArrowExpressionClause(SyntaxFactory.ThrowExpression(
						SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))))
					.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)));
			members.AddRange(nested.Values.Select(type => type.Declaration(false)));
			return declaration.WithMembers(SyntaxFactory.List(members));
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

	private static CSharpCompilation CreateUnitCompilation(PlannedUnit unit, string ns, int programWidth, IReadOnlyList<MetadataReference> references,
		InlineFileNames inlineFileNames, string applicationName)
	{
		var generated = unit.Tree;
		var tree = SyntaxFactory.SyntaxTree(generated.WithLeadingTrivia(SyntaxFactory.ParseLeadingTrivia("#pragma warning disable CS0108\n")
			.AddRange(generated.GetLeadingTrivia())), new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular));
		var options = new CSharpCompilationOptions(applicationName != null ? OutputKind.WindowsApplication : OutputKind.DynamicallyLinkedLibrary)
			.WithOptimizationLevel(OptimizationLevel.Release)
			// AnyCpu, like the rest of Keysharp: the CLR rejects an assembly whose machine type doesn't match the process.
			.WithPlatform(Microsoft.CodeAnalysis.Platform.AnyCpu)
			// C#'s unsafe keyword is the opt-in; scripts already expose equivalent pointer operations.
			.WithAllowUnsafe(unit.Inline.Length != 0)
			.WithSourceReferenceResolver(inlineFileNames)
			// An unchanged script gives the same bytes, so a rebuilt executable keeps its extraction folder.
			.WithDeterministic(true)
			.WithConcurrentBuild(true);
		if (applicationName != null)
			options = options.WithMainTypeName(ns + "." + BootstrapClassName).WithModuleName(applicationName + ".exe");
		var compilation = CSharpCompilation.Create(UnitNames.AssemblyPlaceholder(UnitNames.Vocabulary(unit.Key), 0, applicationName != null ? programWidth : UnitNames.Width),
			[tree, .. unit.Inline], references, options);
		return LoweringSyntax.GuardInlineModuleFields(compilation, ref unit.Inline);
	}

	/// <summary>Emits a prepared unit, with <paramref name="resources"/> and Win32 resources for a program's own unit.</summary>
	private static void EmitUnit(PlannedUnit unit, ScriptCompilationResult program = null, IReadOnlyDictionary<string, byte[]> resources = null)
	{
		var started = Stopwatch.GetTimestamp();
		var compilation = unit.Prepare();
		unit.Prepare = null;
		using var stream = new MemoryStream();
		unit.Result = program != null ? EmitProgram(compilation, stream, resources, program.Manifest, program.OmitsDefaultIcon)
			: compilation.Emit(stream);
		unit.Elapsed = Stopwatch.GetElapsedTime(started);
		if (!unit.Result.Success)
		{
			if (unit.Result.Diagnostics.Any(diagnostic => diagnostic.Id == TooManyUserStrings))
				throw new UnitEmitException($"Compiling {UnitFiles(unit)} failed: its string literals exceed the 16 MB one assembly can hold "
					+ "(the #US heap of its metadata). Move some of the text into files the script reads.");
			throw new UnitEmitException(HandleCompilerErrors(unit.Result.Diagnostics, unit.Unit.Descriptor.CodeId, "Compiling C# code to executable"));
		}
		unit.Unit = unit.Unit with { CodeImage = stream.ToArray() };
	}

	private static string UnitFiles(PlannedUnit unit) => unit.ScopeFiles.Length == 0 ? "the program"
		: string.Join(", ", unit.ScopeFiles.Select(file => Path.GetFileName(file.SourceFile ?? "*")).Distinct(StringComparer.Ordinal));

	// Records an emitted unit: its diagnostics, its inline C#'s warnings, and its image.
	private static void Complete(PlannedUnit unit, List<UnitImageReport> images)
	{
		if (unit.Inline.Length != 0)
		{
			var inlinePaths = unit.Inline.Select(inline => inline.FilePath).ToHashSet(StringComparer.Ordinal);
			// A warning names its inline tree's file, so the text a kept unit holds is the same.
			unit.InlineWarnings = [.. unit.Result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning
				&& inlinePaths.Contains(diagnostic.Location.SourceTree?.FilePath ?? "")).Select(diagnostic => FormatDiagnostic(diagnostic, ""))];
		}
		images?.Add(UnitImageReport.Emitted(unit.Unit, unit.Elapsed));
	}

	/// <summary>A unit whose C# did not compile; its diagnostics include any inline C# it holds.</summary>
	private sealed class UnitEmitException(string message) : Exception(message);

	private static void SnapshotInputs(ScriptCompilationResult compilation, string runtimeDirectory)
	{
		compilation.ReferenceSnapshot = CompilationReferences(runtimeDirectory, compilation.InlineSources.Count != 0, compilation.Packages);
		foreach (PortableExecutableReference reference in compilation.ReferenceSnapshot) _ = reference.GetMetadataId();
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
	/// where it is deployed beside the program, which keeps the build machine's paths out of it.</summary>
	private static Dictionary<string, byte[]> CarriedResources(ScriptCompilationResult compilation)
	{
		var resources = new Dictionary<string, byte[]>(compilation.ResourceSnapshot, StringComparer.Ordinal);
		if (compilation.Packages is { } packages)
			resources[PackageManifest.ResourceName] = Encoding.UTF8.GetBytes(packages.WriteDeployed());
		return resources;
	}

	/// <summary>The managed resources a compiled program carries: its graph, whose one unit is the carrying assembly, and the
	/// application's own resources.</summary>
	private static Dictionary<string, byte[]> ProgramResources(ScriptCompilationResult compilation, CompiledUnitGraph graph)
	{
		var resources = CarriedResources(compilation);
		resources[CompiledUnitFormat.ResourceName] = CompiledUnitFormat.Pack(graph);
		return resources;
	}

	/// <summary>The #App assembly attributes a program's assembly carries.</summary>
	private static SyntaxList<AttributeListSyntax> ApplicationAttributeLists(ScriptCompilationResult compilation) =>
		SyntaxFactory.List(compilation.ApplicationAttributes.Select(attribute =>
			SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::" + attribute.Attr))
				.WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.AttributeArgument(
					SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(attribute.Value))))))))
			.WithTarget(SyntaxFactory.AttributeTargetSpecifier(SyntaxFactory.Token(SyntaxKind.AssemblyKeyword)))));

	// Hashed in one call at the end: an incremental hash opens an algorithm provider, which a process's first key pays for.
	internal sealed class UnitKeyWriter : IDisposable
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
