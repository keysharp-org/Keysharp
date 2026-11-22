using System.Collections.Generic;
using System.Linq;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>A source group: its file, its modules with its initial module <see cref="Root"/> among them, and the
	/// groups it depends on.</summary>
	internal sealed record SourceUnitGroup(int Index, string Path, string Root, string[] Modules, int[] Dependencies, string[] MainMergeReasons)
	{
		public bool MustMergeWithMain => MainMergeReasons.Length != 0;
		/// <summary>Indexes into <see cref="SourceUnitPlan.Sealed"/> of the artifact instances the group binds.</summary>
		public int[] SealedDependencies { get; init; } = [];
	}

	/// <summary>
	/// The source groups of one request and their partition into units. <see cref="GroupFiles"/> gives each group's root
	/// file as an index into the program's source files. All indices are request-local.
	/// </summary>
	internal sealed record SourceUnitPlan(int MainGroup, SourceUnitGroup[] Groups,
		IReadOnlyDictionary<string, int> ModuleGroups, string[] ModuleExecutionOrder, SourceUnitPartition Partition,
		int[] GroupFiles)
	{
		/// <summary>Every instance of the artifacts imports selected, artifact by artifact in dependency order.</summary>
		public Lowerer.SealedInstance[] Sealed { get; init; } = [];
		public UnitPlanSchedule Schedule { get; init; }
	}

	/// <summary>
	/// The request's schedule and its modules' effects, by module code name: the entry module, the modules with a
	/// <c>#Startup</c> section in the order they run, the order declarations register in, and the modules whose
	/// auto-execute section runs in the auto-execute thread. <see cref="Capabilities"/>, <see cref="Persistent"/> and the
	/// scripting components and package providers a module's code needs at run time are per module, and
	/// <see cref="Operators"/> lists every source class's operator declaration.
	/// </summary>
	internal sealed record UnitPlanSchedule(string Entry, string[] Startup, string[] Declarations, string[] ScriptThread,
		IReadOnlyDictionary<string, List<string>> Capabilities, IReadOnlySet<string> Persistent, OperatorClass[] Operators,
		IReadOnlyDictionary<string, SortedSet<string>> Components, IReadOnlyDictionary<string, SortedSet<string>> Providers);

	/// <summary>
	/// A class's operator declaration, the module declaring the class, whether it declares an operator itself and the
	/// module declaring its base class, if a script declares that.
	/// </summary>
	internal sealed record OperatorClass(string Module, Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax Declaration, bool Declares, string BaseModule);

	internal sealed partial class Lowerer
	{
		// Groups whose own file opens a module another group declares, which only __Main and a custom AHK can be. The final
		// bindings do not say which file a module's statements came from.
		private readonly HashSet<(ModuleGroup Source, ModuleGroup Owner)> _foreignReopens = [];
		private readonly HashSet<ModuleGroup> _sourceCreatedStorage = new(ReferenceEqualityComparer.Instance);
		internal SourceUnitPlan UnitPlan { get; private set; }
		private void TrackSourceCreatedStorage(ModuleGroup group) => _sourceCreatedStorage.Add(group);

		/// <summary>
		/// Groups the bound modules by file and partitions them into units from their final imports and bindings. A group
		/// merges with the application's file when it imports or reopens __Main, needs a field its importer creates, holds
		/// inline C#, or the program has a custom AHK module.
		/// </summary>
		internal SourceUnitPlan CreateSourceUnitPlan()
		{
			if (_boundModules == null || Diagnostics.Count != 0)
				throw new InvalidOperationException("A source unit plan requires a successful build.");
			var groups = new List<ModuleGroup>();
			var indexes = new Dictionary<ModuleGroup, int>(ReferenceEqualityComparer.Instance);
			void AddGroup(ModuleGroup group)
			{
				if (group != null && indexes.TryAdd(group, groups.Count)) groups.Add(group);
			}
			AddGroup(_mainGroup);
			foreach (var group in _moduleFiles.Values) AddGroup(group);
			foreach (var module in _boundModules) AddGroup(module.Group);
			var dependencies = groups.Select(_ => new List<int>()).ToArray();
			var dependencySets = groups.Select(_ => new HashSet<int>()).ToArray();
			var reasons = groups.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
			var sealedInstances = _sealedArtifacts.Values.SelectMany(artifact => artifact.Instances).ToArray();
			var sealedIndexes = sealedInstances.Select((instance, index) => (instance, index)).ToDictionary(entry => entry.instance, entry => entry.index, ReferenceEqualityComparer.Instance);
			var sealedDependencies = groups.Select(_ => new SortedSet<int>()).ToArray();
			void Edge(ModuleGroup from, ModuleGroup to)
			{
				if (from == null || to == null || from == to) return;
				// A compiled artifact is not a source group: binding one of its instances pins that instance.
				if (to.Sealed != null)
				{
					if (from.Sealed == null) sealedDependencies[indexes[from]].Add(sealedIndexes[to.Sealed]);
					return;
				}
				var (owner, dependency) = (indexes[from], indexes[to]);
				if (dependencySets[owner].Add(dependency)) dependencies[owner].Add(dependency);
			}
			void Merge(ModuleGroup group, string reason) => reasons[indexes[group]].Add(reason);
			var owners = _boundModules.Concat(_sealedModules).Select(module => (Prefix: ModuleOwner(module), Module: module))
				.OrderByDescending(owner => owner.Prefix.Length).ToArray();
			ModuleInfo OwnerModule(string type)
			{
				if (type == null) return null;
				if (type.StartsWith("global::", StringComparison.Ordinal)) type = type[8..];
				if (type.StartsWith(Keywords.MainNamespaceName + ".", StringComparison.Ordinal)) type = type[(Keywords.MainNamespaceName.Length + 1)..];
				return owners.FirstOrDefault(owner => type == owner.Prefix || type.StartsWith(owner.Prefix + ".", StringComparison.Ordinal)).Module;
			}

			foreach (var module in _boundModules)
			{
				// Reopening depends on its owner even when the owner has no names to import.
				Edge(module.Group, module.Extends?.Group);
				foreach (var import in module.AllImports.OrderBy(import => import.SourceOrder))
				{
					var dependency = ImportSource(import)?.Script?.Group;
					Edge(module.Group, dependency);
					if (module.Group != _mainGroup && dependency == _mainGroup) Merge(module.Group, "ImportsMainModule");
				}
				foreach (var binding in module.Bindings.Values)
				{
					Edge(module.Group, binding.Module?.Group ?? OwnerModule(binding.Owner)?.Group);
					Edge(module.Group, binding.ImportedModule?.Script?.Group);
				}
				if (module.OwnBindings.Values.Any(binding => binding.Synthetic)) Merge(module.Group, "ImporterCreatedStorage");
				if (module.BodyDirectives.Any(directive => directive is CSharpDirective)) Merge(module.Group, "InlineCSharp");
			}
			foreach (var (source, owner) in _foreignReopens)
			{
				Edge(source, owner);
				Merge(source, owner == _mainGroup ? "ReopensMainModule" : "ReopensForeignModule");
			}
			foreach (var source in _sourceCreatedStorage) Merge(source, "ImporterCreatedStorage");
			if (_ahkModule is { Group.Sealed: null, Extends: null })
				foreach (var group in groups) Merge(group, "CustomAhk");
			// A compiled AHK module, with what earlier imports and this one reopened it with, is a dependency of every group: each
			// module falls back to AHK's names, which only lowering its code finds.
			else if (_ahkModule != null)
			{
				var compiledAhk = _ahkModule.Extends ?? _ahkModule;
				var ahkGroups = _sealedModules.Concat(_boundModules).Where(module => module == compiledAhk || module == _ahkModule || module.Extends == compiledAhk)
					.Select(module => module.Group).Distinct().ToArray();
				foreach (var group in groups.ToArray())
					foreach (var ahkGroup in ahkGroups)
						Edge(group, ahkGroup);
			}
			// An exported project is one assembly, so it has no unit to reference another through.
			if (_output == ScriptCompilationOutput.CSharpProject)
				foreach (var group in groups) Merge(group, "CSharpProject");

			var sourceGroups = groups.Select((group, index) => new SourceUnitGroup(index, group.Path, group.Root.CodeName,
				_boundModules.Where(module => module.Group == group).Select(module => module.CodeName).ToArray(),
				dependencies[index].ToArray(), reasons[index].Order(StringComparer.Ordinal).ToArray()) { SealedDependencies = [.. sealedDependencies[index]] }).ToArray();
			var execOrder = ComputeExecOrder(_boundModules).ToArray();
			var groupFiles = groups.Select(group => _sourceFiles.IndexOf(group.Path ?? _scriptPath)).ToArray();
			// An import that names a module the application or an artifact already has brings no source of its own.
			var mainGroup = _mainGroup == null ? -1 : indexes[_mainGroup];
			return UnitPlan = new SourceUnitPlan(mainGroup, sourceGroups,
				_boundModules.ToDictionary(module => module.CodeName, module => indexes[module.Group], StringComparer.Ordinal),
				execOrder, UnitPartitioner.Partition(sourceGroups, mainGroup), groupFiles)
			{
				Sealed = sealedInstances,
				// AHK's and __Main's sections run in the auto-execute thread, where a setting is a script default. An import
				// enters the module it names, and each of its sections runs in a thread of its own.
				Schedule = new((_importedModule ?? _mainGroup.Root).CodeName, [.. execOrder.Where(_startupModules.Contains)], _declarationModules,
					IsImport ? [] : [_mainGroup.Root.CodeName, .. _ahkModule == null ? [] : new[] { _ahkModule.CodeName }],
					_moduleCapabilities, _persistentModules,
					[.. _operatorClasses.Select(entry => new OperatorClass(entry.Module, entry.Declaration, entry.Declares,
						_classBases.GetValueOrDefault(entry.Class) is { Builtin: null } target ? (OwnerModule(target.Type) ?? target.Module)?.CodeName : null))],
					_moduleComponents, _moduleProviders),
			};
		}
	}
}
