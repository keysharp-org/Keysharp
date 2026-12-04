using System.Collections.Generic;
using System.Linq;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>A source group: a file with its #Includes, its modules with its initial module <see cref="Root"/> among them,
	/// the groups it depends on, and whether it holds inline C#.</summary>
	internal sealed record SourceUnitGroup(int Index, string Path, string Root, string[] Modules, int[] Dependencies, bool HasInline)
	{
		/// <summary>Indexes into <see cref="SourceUnitPlan.Sealed"/> of the artifact instances the group binds.</summary>
		public int[] SealedDependencies { get; init; } = [];
	}

	/// <summary>
	/// The source groups of one request and the units the planner made of them. <see cref="Units"/> lists each unit's
	/// groups; units may depend on each other in any direction. <see cref="ProgramUnit"/> is the unit a .cks, .dll,
	/// executable or transpiled project is the assembly of, or -1 for a run. <see cref="GroupFiles"/> gives each group's
	/// root file as an index into the program's source files. All indices are request-local.
	/// </summary>
	internal sealed record SourceUnitPlan(int MainGroup, SourceUnitGroup[] Groups,
		IReadOnlyDictionary<string, int> ModuleGroups, string[] ModuleExecutionOrder, int[][] Units, int ProgramUnit, int[] GroupFiles)
	{
		/// <summary>Every instance of the artifacts imports selected, artifact by artifact in dependency order.</summary>
		public Lowerer.SealedInstance[] Sealed { get; init; } = [];
		public UnitPlanSchedule Schedule { get; init; }
		/// <summary>For each unit, the sealed instances whose images its classes are compiled against: those that hold
		/// their bases and those the bases' chains pass through.</summary>
		public int[][] CompiledBases { get; init; } = [];
		/// <summary>The positions in <see cref="Units"/> of the units a run loads merged, as the planner decides, or none.</summary>
		public int[] Merging { get; init; } = [];
	}

	/// <summary>
	/// The request's schedule and its modules' effects, by module code name: the entry module, the modules with a
	/// <c>#Startup</c> section in the order they run, the order declarations register in, and the modules whose
	/// auto-execute section runs in the auto-execute thread. <see cref="Capabilities"/>, <see cref="Persistent"/> and the
	/// scripting components and package providers a module's code needs at run time are per module, and
	/// <see cref="Operators"/> lists every source class's operator declaration.
	/// </summary>
	internal sealed record UnitPlanSchedule(string Entry, string Ahk, string[] Startup, string[] Declarations, string[] ScriptThread,
		IReadOnlyDictionary<string, List<string>> Capabilities, IReadOnlySet<string> Persistent, OperatorClass[] Operators,
		IReadOnlyDictionary<string, SortedSet<string>> Components, IReadOnlyDictionary<string, SortedSet<string>> Providers);

	/// <summary>
	/// A class's operator declaration, the module declaring the class, whether it declares an operator itself, and, where
	/// its base is a class of a module of the program, that module and whether the base declares or inherits operators.
	/// </summary>
	internal sealed record OperatorClass(string Module, Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax Declaration, bool Declares, string BaseModule,
		bool BaseHasOperators);

	internal sealed partial class Lowerer
	{
		// Groups whose own file opens a module another group declares, which only __Main and a custom AHK can be. The final
		// bindings do not say which file a module's statements came from.
		private readonly HashSet<(ModuleGroup Source, ModuleGroup Owner)> _foreignReopens = [];
		internal SourceUnitPlan UnitPlan { get; private set; }

		/// <summary>
		/// Groups the bound modules by file and plans the units of the output: a unit per file for a run, a validation
		/// and a run-time import, where files joined by inheritance through inline C# share a unit; one unit of
		/// every file for a .cks, .dll, executable and transpiled project.
		/// </summary>
		internal SourceUnitPlan CreateSourceUnitPlan()
		{
			if (_boundModules == null || Diagnostics.Count != 0)
				throw new InvalidOperationException("A source unit plan requires a successful build.");
			var groups = new List<ModuleGroup>();
			var indexes = new Dictionary<ModuleGroup, int>(ReferenceEqualityComparer.Instance);
			void AddGroup(ModuleGroup group)
			{
				if (group != null && group.Sealed == null && indexes.TryAdd(group, groups.Count)) groups.Add(group);
			}
			AddGroup(_mainGroup);
			foreach (var group in _moduleFiles.Values) AddGroup(group);
			foreach (var module in _boundModules) AddGroup(module.UnitGroup);
			var dependencies = groups.Select(_ => new List<int>()).ToArray();
			var dependencySets = groups.Select(_ => new HashSet<int>()).ToArray();
			var sealedInstances = _sealedArtifacts.Values.SelectMany(artifact => artifact.Instances).ToArray();
			var sealedIndexes = sealedInstances.Select((instance, index) => (instance, index)).ToDictionary(entry => entry.instance, entry => entry.index);
			var sealedDependencies = groups.Select(_ => new SortedSet<int>()).ToArray();
			void Edge(ModuleGroup from, ModuleGroup to)
			{
				if (from == null || to == null || from == to || from.Sealed != null) return;
				// A compiled artifact is not a source group: binding one of its instances pins that instance.
				if (to.Sealed != null)
				{
					sealedDependencies[indexes[from]].Add(sealedIndexes[to.Sealed]);
					return;
				}
				var (owner, dependency) = (indexes[from], indexes[to]);
				if (dependencySets[owner].Add(dependency)) dependencies[owner].Add(dependency);
			}
			foreach (var module in _boundModules)
			{
				// Reopening depends on its owner even when the owner has no names to import.
				Edge(module.UnitGroup, module.Extends?.UnitGroup);
				foreach (var import in module.AllImports.OrderBy(Order))
					Edge(module.UnitGroup, ImportSource(import)?.Script?.UnitGroup);
				foreach (var binding in module.Bindings.Values)
				{
					Edge(module.UnitGroup, binding.Module?.UnitGroup ?? OwnerModule(binding.Owner)?.UnitGroup);
					Edge(module.UnitGroup, binding.ImportedModule?.Script?.UnitGroup);
				}
			}
			foreach (var (source, owner) in _foreignReopens)
				Edge(source, owner);
			// A compiled AHK module, with what earlier imports and this one reopened it with, is a dependency of every group: each
			// module falls back to AHK's names, which only lowering its code finds.
			if (_ahkModule != null && (_ahkModule.Group.Sealed != null || _ahkModule.Extends != null))
			{
				var compiledAhk = _ahkModule.Extends ?? _ahkModule;
				var ahkGroups = _sealedModules.Concat(_boundModules).Where(module => module == compiledAhk || module == _ahkModule || module.Extends == compiledAhk)
					.Select(module => module.UnitGroup).Distinct().ToArray();
				foreach (var group in groups.ToArray())
					foreach (var ahkGroup in ahkGroups)
						Edge(group, ahkGroup);
			}
			// A custom AHK module of the program's source is every module's fallback, so its file is too.
			else if (_ahkModule is { Group.Sealed: null } custom)
				foreach (var group in groups.ToArray())
					Edge(group, custom.UnitGroup);

			var inlineGroups = new HashSet<ModuleGroup>(ReferenceEqualityComparer.Instance);
			foreach (var block in _inlineBlocks ?? [])
				if (ModulesByCodeName.GetValueOrDefault(block.Module)?.UnitGroup is { } group)
					inlineGroups.Add(group);
			var joined = JoinInheritance(groups, indexes);
			var modulesByGroup = _boundModules.ToLookup(module => module.UnitGroup);
			var compiledBases = groups.Select(group => CompiledBases(modulesByGroup[group])
				.Select(instance => sealedIndexes[instance]).ToArray()).ToArray();

			var sourceGroups = groups.Select((group, index) => new SourceUnitGroup(index, group.Path, group.Root.CodeName,
				modulesByGroup[group].Select(module => module.CodeName).ToArray(),
				dependencies[index].ToArray(), inlineGroups.Contains(group)) { SealedDependencies = [.. sealedDependencies[index]] }).ToArray();
			var (units, programUnit) = PlanUnits(sourceGroups, joined);
			var execOrder = ComputeExecOrder(_boundModules).ToArray();
			var groupFiles = groups.Select(group => _sourceFiles.IndexOf(group.Path ?? _scriptPath)).ToArray();
			// An import that names a module the application or an artifact already has brings no source of its own.
			var mainGroup = _mainGroup == null || !indexes.TryGetValue(_mainGroup, out var main) ? -1 : main;
			return UnitPlan = new SourceUnitPlan(mainGroup, sourceGroups,
				_boundModules.ToDictionary(module => module.CodeName, module => indexes[module.UnitGroup], StringComparer.Ordinal),
				execOrder, units, programUnit, groupFiles)
			{
				Sealed = sealedInstances,
				Merging = MergingUnits(sourceGroups, units, programUnit),
				CompiledBases = [.. units.Select(unit => unit.SelectMany(group => compiledBases[group]).Distinct().ToArray())],
			};
		}

		private Dictionary<string, ModuleInfo> _modulesByCodeName;
		private Dictionary<string, ModuleInfo> ModulesByCodeName
		{
			get
			{
				if (_modulesByCodeName != null) return _modulesByCodeName;
				var names = new Dictionary<string, ModuleInfo>(_boundModules.Count + _sealedModules.Count, StringComparer.Ordinal);
				foreach (var module in _boundModules) names.TryAdd(module.CodeName, module);
				foreach (var module in _sealedModules) names.TryAdd(module.CodeName, module);
				return _modulesByCodeName = names;
			}
		}

		private ModuleInfo OwnerModule(string type)
		{
			var path = type.AsSpan();
			if (path.StartsWith("global::", StringComparison.Ordinal)) path = path[8..];
			if (path.StartsWith(Keywords.MainNamespaceName, StringComparison.Ordinal)
				&& path.Length > Keywords.MainNamespaceName.Length && path[Keywords.MainNamespaceName.Length] == '.')
				path = path[(Keywords.MainNamespaceName.Length + 1)..];
			return FindModuleOwner(path);
		}

		private ModuleInfo FindModuleOwner(ReadOnlySpan<char> owner)
		{
			if (!owner.StartsWith(Keywords.MainClassName, StringComparison.Ordinal)
				|| owner.Length <= Keywords.MainClassName.Length || owner[Keywords.MainClassName.Length] != '.') return null;
			var name = owner[(Keywords.MainClassName.Length + 1)..];
			var names = ModulesByCodeName.GetAlternateLookup<ReadOnlySpan<char>>();
			while (!name.IsEmpty)
			{
				if (names.TryGetValue(name, out var module)) return module;
				var dot = name.LastIndexOf('.');
				if (dot < 0) break;
				name = name[..dot];
			}
			return null;
		}

		/// <summary>Adds to the plan its schedule and its modules' effects, which lowering, or the compiled units taken in its
		/// place, gave.</summary>
		private void ScheduleUnits()
		{
			var ahk = _ahkModule;
			while (ahk?.Extends != null) ahk = ahk.Extends;
			// AHK's and __Main's sections run in the auto-execute thread, where a setting is a script default. An import
			// enters the module it names, and each of its sections runs in a thread of its own.
			UnitPlan = UnitPlan with
			{
				Schedule = new((_importedModule ?? _mainGroup.Root).CodeName, ahk?.CodeName, [.. UnitPlan.ModuleExecutionOrder.Where(_startupModules.Contains)],
					_declarationModules, IsImport ? [] : [_mainGroup.Root.CodeName, .. _ahkModule == null ? [] : new[] { _ahkModule.CodeName }],
					_moduleCapabilities, _persistentModules,
					[.. _operatorClasses.Select(entry =>
					{
						var target = _classBases.GetValueOrDefault(entry.Class) is { Builtin: null } resolved ? resolved : null;
						var baseModule = target == null ? null : (OwnerModule(target.Type) ?? target.Module)?.CodeName;
						var baseOperators = target != null && (target.Decl != null ? ClassChain(target.Decl).Operators
							: target.InlineDeclaration != null ? InlineChain(target.InlineDeclaration).Operators
							: CompiledClassAt(target.Type) is var (module, compiled) && compiled != null && CompiledChain(module, compiled).Operators);
						return new OperatorClass(entry.Module, entry.Declaration, entry.Declares, baseModule, baseOperators);
					})],
					_moduleComponents, _moduleProviders),
			};
		}

		/// <summary>
		/// The units of each output from its groups, in group order. A .cks, .dll, executable or transpiled project is one
		/// unit of every group, its program unit, so no code of the program's source is loaded other than from the program's
		/// file. Any other output has a unit for each group, groups inheritance through inline C# joins sharing one.
		/// </summary>
		private (int[][] Units, int ProgramUnit) PlanUnits(SourceUnitGroup[] groups, int[] joined)
		{
			if (_output is ScriptCompilationOutput.Assembly or ScriptCompilationOutput.Executable or ScriptCompilationOutput.CSharpProject)
				return ([[.. groups.Select(group => group.Index)]], 0);
			return ([.. groups.GroupBy(group => joined[group.Index]).Select(component => component.Select(group => group.Index).ToArray())
				.OrderBy(component => component.Min())], -1);
		}

		/// <summary>
		/// The units a run, a validation or a run-time import loads merged into one assembly: on Windows, every unit
		/// without inline C#, when there are two or more. A unit with inline C# keeps its assembly, as C# accessibility
		/// depends on it. Elsewhere loading costs little whatever the layout, so merging could only add its own cost, and
		/// compiled output is one unit already.
		/// </summary>
		private static int[] MergingUnits(SourceUnitGroup[] groups, int[][] units, int programUnit)
		{
			if (programUnit >= 0 || !(CompiledUnitLoader.MergingOverride ?? OperatingSystem.IsWindows())) return [];
			int[] merging = [.. Enumerable.Range(0, units.Length).Where(unit => units[unit].All(group => !groups[group].HasInline))];
			return merging.Length > 1 ? merging : [];
		}

		/// <summary>The most one assembly holds of a table's rows and of string literals, whose offsets an instruction holds in
		/// 24 bits. A test lowers it, which takes a small program past it.</summary>
		internal static int AssemblyLimit { get; set; } = 0xFFFFFF;

		/// <summary>
		/// Groups the merging units, in their order, into the assemblies they load as: the next unit starts another assembly
		/// before it would take the current one past a limit of one assembly, its string literals or a table's rows, each
		/// counted as the units' sum. <paramref name="sizes"/> gives each unit's string literal heap and its rows by table.
		/// A group of one is no merged assembly, and loads as its unit.
		/// </summary>
		internal static int[][] MergedAssemblies(int[] merging, Func<int, (int Strings, int[] Rows)> sizes)
		{
			var assemblies = new List<int[]>();
			var current = new List<int>();
			long strings = 0;
			long[] rows = null;
			foreach (var unit in merging)
			{
				var (unitStrings, unitRows) = sizes(unit);
				rows ??= new long[unitRows.Length];
				var fits = strings + unitStrings <= AssemblyLimit;
				for (var table = 0; fits && table < unitRows.Length; table++)
					fits = rows[table] + unitRows[table] <= AssemblyLimit;
				if (!fits && current.Count != 0)
				{
					assemblies.Add([.. current]);
					current.Clear();
					strings = 0;
					Array.Clear(rows);
				}
				current.Add(unit);
				strings += unitStrings;
				for (var table = 0; table < unitRows.Length; table++)
					rows[table] += unitRows[table];
			}
			if (current.Count != 0) assemblies.Add([.. current]);
			return [.. assemblies.Where(assembly => assembly.Length > 1)];
		}

		/// <summary>
		/// For each group, the group whose unit it is in by inheritance through inline C#: a class with a #CSharp
		/// block shares a unit with every class of its base chain, and a class whose base has a #CSharp block or is declared
		/// in C# with that base. A class of a sealed instance is in no source group, and a unit that extends it is compiled
		/// against the instance's image.
		/// </summary>
		private int[] JoinInheritance(List<ModuleGroup> groups, Dictionary<ModuleGroup, int> indexes)
		{
			var parent = Enumerable.Range(0, groups.Count).ToArray();
			int Find(int group) => parent[group] == group ? group : parent[group] = Find(parent[group]);
			void Join(ModuleInfo a, ModuleInfo b)
			{
				if (a?.UnitGroup is not { Sealed: null } left || b?.UnitGroup is not { Sealed: null } right) return;
				var (x, y) = (Find(indexes[left]), Find(indexes[right]));
				if (x != y) parent[Math.Max(x, y)] = Math.Min(x, y);
			}
			// A class's base as a class of the program's source: a script class, or one inline C# declares.
			(ModuleInfo Module, ClassDecl Decl, bool HasCSharp) Base(ClassDecl type) =>
				_classBases.GetValueOrDefault(type) is { Builtin: null } resolved && (resolved.Decl != null || resolved.InlineDeclaration != null)
					? (resolved.Module, resolved.Decl, resolved.InlineDeclaration != null || resolved.Decl?.CSharpBlocks != null) : default;
			void Visit(ModuleInfo module, ClassDecl type)
			{
				foreach (var nested in type.Nested) Visit(module, nested);
				var (baseModule, baseDecl, baseHasCSharp) = Base(type);
				if (baseModule == null) return;
				if (baseHasCSharp) Join(module, baseModule);
				if (type.CSharpBlocks == null) return;
				// Every level of the chain, which the class's C# reaches through its base.
				var seen = new HashSet<ClassDecl>(ReferenceEqualityComparer.Instance) { type };
				for (var (current, owner) = (baseDecl, baseModule); owner != null;)
				{
					Join(module, owner);
					if (current == null || !seen.Add(current)) break;
					(owner, current, _) = Base(current);
				}
			}
			foreach (var module in _boundModules)
				foreach (var type in module.Body.OfType<ClassDecl>())
					Visit(module, type);
			return [.. Enumerable.Range(0, groups.Count).Select(Find)];
		}

		/// <summary>
		/// The sealed instances whose images the classes of <paramref name="modules"/> are compiled against, in the order a walk
		/// of their classes meets them: the sealed instance that holds each base, then those its chain passes through.
		/// A unit's surface names them by their images' hashes and its plan compiles it against them, both from this walk.
		/// </summary>
		private List<SealedInstance> CompiledBases(IEnumerable<ModuleInfo> modules)
		{
			var compiled = new List<SealedInstance>();
			void Add(SealedInstance instance)
			{
				if (compiled.Contains(instance)) return;
				compiled.Add(instance);
				foreach (var dependency in instance.Instance.Bindings)
					Add(instance.Artifact.Instances[dependency]);
			}
			void Visit(ClassDecl type)
			{
				foreach (var nested in type.Nested) Visit(nested);
				var seen = new HashSet<ClassDecl>(ReferenceEqualityComparer.Instance);
				for (var current = type; current != null && seen.Add(current);)
				{
					if (_classBases.GetValueOrDefault(current) is not { Type: { } path } resolved) return;
					if (resolved is { Module: null, Decl: null, InlineDeclaration: null })
					{
						Add(CompiledOwner(path).Group.Sealed);
						return;
					}
					current = resolved.Decl;
				}
			}
			foreach (var module in modules)
				if (module.Group.Sealed == null)
					foreach (var type in module.Body.OfType<ClassDecl>())
						Visit(type);
			return compiled;
		}
	}
}
