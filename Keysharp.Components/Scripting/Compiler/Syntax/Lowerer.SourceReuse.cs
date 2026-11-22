using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>A source unit's lowering was taken from <see cref="UnitCodeCache"/> but this request differs where the
	/// record cannot tell; the request is compiled again without reusing any.</summary>
	internal sealed class SourceReuseMismatchException(string message) : Exception(message);

	/// <summary>
	/// This request's side of <see cref="UnitCodeCache"/>: the units it takes from records, by partition unit, the state
	/// of each group a record may describe, by group index, and what lowering each module added, by code name.
	/// </summary>
	internal sealed class SourceReuseState(string fingerprint, Func<int, ParsedSite?> toParsed, Func<ParsedSite, int> fromParsed)
	{
		public string Fingerprint { get; } = fingerprint;
		public Dictionary<int, SourceUnitRecord> Reused { get; } = [];
		/// <summary>The graph instances of the units in <see cref="Reused"/>.</summary>
		public HashSet<int> ReusedInstances { get; } = [];
		public Dictionary<int, SourceGroupState> GroupStates { get; } = [];
		public Dictionary<string, ModuleEffects> Effects { get; } = new(StringComparer.Ordinal);
		public ParsedSite? ToParsed(int site) => toParsed(site);
		public int FromParsed(ParsedSite site) => fromParsed(site);
	}

	internal sealed partial class Lowerer
	{
		/// <summary>Set by a compile that reuses unchanged units across requests: units whose records match are not lowered,
		/// unless <see cref="LowerAllUnits"/> is set, and every lowered unit's record is kept for later requests.</summary>
		internal bool ReuseSourceUnits { get; set; }
		/// <summary>Lowers every unit while still recording them: a request no record could describe.</summary>
		internal bool LowerAllUnits { get; set; }
		internal SourceReuseState SourceReuse { get; private set; }
		private readonly Dictionary<ModuleInfo, ModuleEffects> _replayedEffects = new(ReferenceEqualityComparer.Instance);

		/// <summary>
		/// Finds the units of this request whose record matches, dependencies first: equal group files, includes and import
		/// targets, equal request inputs and dependencies that match too. Their modules are not lowered; what their lowering
		/// added is replayed in its place. Called once the modules are bound, before any is lowered.
		/// </summary>
		private void FindReusableUnits()
		{
			if (!ReuseSourceUnits || _ahkModule != null) return;
			var context = LoweringContextStamp.Current();
			if (context == null) return;
			var reuse = SourceReuse = new SourceReuseState(SourceFingerprint(context), ToParsedSite, FromParsedSite);
			// The partition depends only on the bound modules, so this plan has the final plan's groups and units.
			var plan = CreateSourceUnitPlan();
			var partition = plan.Partition;
			var groupsByPath = plan.Groups.ToDictionary(group => group.Path ?? "", group => group.Index, SourcePathComparer);
			var reopened = _foreignReopens.Select(reopen => reopen.Owner).ToHashSet(ReferenceEqualityComparer.Instance);
			var groupObjects = new ModuleGroup[plan.Groups.Length];
			foreach (var group in _moduleFiles.Values.Append(_mainGroup))
				if (group.Path != null && groupsByPath.TryGetValue(group.Path, out var index)) groupObjects[index] = group;
			var byName = _boundModules.ToDictionary(module => module.CodeName, StringComparer.Ordinal);
			foreach (var group in plan.Groups)
				if (group.Index != plan.MainGroup && !group.MustMergeWithMain && group.SealedDependencies.Length == 0
					&& groupObjects[group.Index] is { ParseWitness: not null } source && !reopened.Contains(source))
					reuse.GroupStates[group.Index] = GroupState(source, [.. group.Modules.Select(name => byName[name])]);

			for (var position = 0; !LowerAllUnits && position < partition.RootUnit; position++)
			{
				var unit = partition.Units[position];
				if (!unit.Groups.All(reuse.GroupStates.ContainsKey)) continue;
				var record = UnitCodeCache.FindSource(reuse.Fingerprint, SourceUnitRecord.UnitKey(unit.Groups.Select(group => plan.Groups[group].Path)));
				if (record == null || record.Groups.Length != unit.Groups.Length
					|| !record.Groups.All(state => groupsByPath.TryGetValue(state.Path, out var index) && state.Equals(reuse.GroupStates.GetValueOrDefault(index))))
					continue;
				// A dependency matches when it is reused itself with the CodeId the record was derived with.
				var dependencies = unit.Dependencies.Select(dependency => reuse.Reused.GetValueOrDefault(dependency)).ToArray();
				if (dependencies.Any(dependency => dependency == null)
					|| !dependencies.Select(dependency => (dependency.Key, dependency.CodeId)).Order().SequenceEqual(record.Dependencies.Order()))
					continue;
				reuse.Reused[position] = record;
				for (var i = 0; i < record.Groups.Length; i++)
				{
					var modules = plan.Groups[groupsByPath[record.Groups[i].Path]].Modules;
					for (var m = 0; m < modules.Length; m++)
						_replayedEffects[byName[modules[m]]] = record.Effects[i][m];
				}
			}
		}

		// The inputs every unit's lowering shares: this build of the compiler and runtime, the defines, and where the
		// application and its output are. A record made under others is never consulted.
		private string SourceFingerprint(string context) => HashInputWriter.Hash(writer =>
		{
			void Add(string text) => HashInputWriter.Text(writer, text);
			Add("source-unit-2");
			Add(context);
			foreach (var assembly in new[] { typeof(Lowerer).Assembly, typeof(Parser).Assembly, typeof(Script).Assembly,
				typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly })
				Add(assembly.ManifestModule.ModuleVersionId.ToString());
			var defines = (_defines ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
			writer.Write(defines.Length);
			foreach (var define in defines) Add(define);
			Add(_output.ToString()); Add(_outputDirectory); Add(MainScriptPath); Add(_scriptPath); Add(_includeDir);
		});

		/// <summary>The consumed parser inputs, resolved imports and ordered bound state of the group.</summary>
		private SourceGroupState GroupState(ModuleGroup group, ModuleInfo[] modules)
		{
			// A module by its path below its file's initial module, whose class name the request numbers.
			static string Relative(ModuleInfo module) => module.CodeName[module.Group.Root.CodeName.Length..];
			var imports = new List<string>();
			foreach (var module in modules)
			{
				imports.Add("module " + Relative(module));
				foreach (var import in module.AllImports.OrderBy(import => import.SourceOrder))
					imports.Add(ImportSource(import) switch
					{
						null => "-",
						{ Script: { } script } => (script.Group == group ? "" : script.Group?.Path) + "|" + Relative(script),
						{ BuiltinType: { } type } => "builtin|" + type.FullName,
						_ => "?",
					});
			}
			return new SourceGroupState(group.Path, group.ParseWitness, [.. modules.Select(Relative)], [.. imports], BindingWitness(modules));
		}

		// Incoming imports can seed a module's bindings before its own names are visited. Their final order is code.
		private static string BindingWitness(ModuleInfo[] modules) => HashInputWriter.Hash(writer =>
		{
			void Text(string text) => HashInputWriter.Text(writer, text);
			void Strings(IEnumerable<string> values)
			{
				var items = values.ToArray();
				writer.Write(items.Length);
				foreach (var value in items) Text(value);
			}
			void Source(ModuleSource source)
			{
				Text(source?.Script?.CodeName);
				Text(source?.Script?.Group.Path);
				Text(source?.BuiltinType?.AssemblyQualifiedName);
			}
			void Target(MemberBinding target)
			{
				Text(target.Owner); Text(target.Member); writer.Write((int)target.Storage); writer.Write((int)target.Kind);
				Text(target.Name); Text(target.Constant); Text(target.Module?.CodeName); Text(target.Module?.Group.Path);
				writer.Write(target.Inline); writer.Write(target.Synthetic); Source(target.ImportedModule);
				Text(target.Builtin?.DeclaringType?.AssemblyQualifiedName); Text(target.Builtin?.Name);
				Text(target.Builtin is Type type ? type.AssemblyQualifiedName : target.Builtin?.ToString());
				Text(target.Declaration?.GetType().Name); Text(target.Declaration?.File);
				writer.Write(target.Declaration?.Line ?? 0); writer.Write(target.Declaration?.Column ?? 0);
			}
			void Bindings(Dictionary<string, MemberBinding> bindings)
			{
				writer.Write(bindings.Count);
				foreach (var binding in bindings) { Text(binding.Key); Target(binding.Value); }
			}
			writer.Write(modules.Length);
			foreach (var module in modules)
			{
				Text(module.Name); Text(module.CodeName); Text(module.Enclosing?.CodeName); Text(module.Dir);
				Text((module.Compat ?? module.Group.Root.Compat)?.ToString()); writer.Write(module.CompatSet); writer.Write(module.IsAhk);
				Strings(module.GlobalDeclarations); Strings(module.DirectVariables); Strings(module.ExportNames);
				writer.Write(module.Exports.Count);
				foreach (var export in module.Exports) { Text(export.Key); writer.Write((int)export.Value); }
				Bindings(module.OwnBindings); Bindings(module.Bindings);
				writer.Write(module.NamedBindings.Count);
				foreach (var binding in module.NamedBindings)
				{
					Text(binding.Key); Source(binding.Value.Bound.Source);
					Text(binding.Value.Bound.Member); Text(binding.Value.Bound.Constant); Text(binding.Value.Bound.Name);
				}
			}
		});

		// A site by the imported file whose parse numbered it, or null for one of the application's file, which no record describes.
		private ParsedSite? ToParsedSite(int site)
		{
			if (site == 0) return new ParsedSite(null, 0);
			foreach (var group in _moduleFiles.Values)
				if (group != _mainGroup && site >= group.FirstSite && site < group.FirstSite + group.SiteCount)
					return new ParsedSite(group.Path, site - group.FirstSite);
			return null;
		}

		private int FromParsedSite(ParsedSite site)
		{
			if (site.Group == null) return 0;
			if (_moduleFiles.TryGetValue(site.Group, out var group) && (uint)site.Offset < (uint)group.SiteCount)
				return group.FirstSite + site.Offset;
			throw new SourceReuseMismatchException($"A reused unit names a site its file no longer has.");
		}

		// The top-level module class a module's code name is under: its file's initial module, or a custom AHK module.
		private static string TopModule(string codeName) => codeName.IndexOf('.') is var dot and >= 0 ? codeName[..dot] : codeName;

		private WarnState CaptureWarnState() => new(_warnVarUnset, _warnUnreachable, _warnLocalSameAsGlobal, _warnNamedArg, _warnExperimental,
			_warnDefaultMode, [.. _experimentalWarned.OrderBy(type => type.FullName, StringComparer.Ordinal)]);

		private void RestoreWarnState(WarnState state)
		{
			(_warnVarUnset, _warnUnreachable, _warnLocalSameAsGlobal, _warnNamedArg, _warnExperimental, _warnDefaultMode) =
				(state.VarUnset, state.Unreachable, state.LocalSameAsGlobal, state.NamedArg, state.Experimental, state.Default);
			_experimentalWarned.Clear();
			_experimentalWarned.UnionWith(state.ExperimentalWarned);
		}

		/// <summary>Adds what lowering a reused module added, as its record gives it, in the place its lowering had.</summary>
		private void ReplayModule(ModuleInfo module)
		{
			var effects = _replayedEffects[module];
			// Warnings follow the #Warn settings modules lowered before it left, which its record was made under.
			if (!CaptureWarnState().Equals(effects.Entry))
				throw new SourceReuseMismatchException($"Module {module.CodeName} is lowered under other #Warn settings.");
			var top = TopModule(module.CodeName);
			CompileWarnings.AddRange(effects.CompileWarnings);
			foreach (var (warning, site) in effects.Warnings)
			{
				_warnings.Add(warning with { Site = FromParsedSite(site) });
				_warningScopes.Add(top);
			}
			foreach (var (load, site) in effects.DllLoads)
				_sourceDllLoads.Add(load with { Site = FromParsedSite(site) });
			if (effects.Startup) _startupModules.Add(module.CodeName);
			if (effects.Persistent) _persistentModules.Add(module.CodeName);
			_currentModuleClass = module.CodeName;
			foreach (var component in effects.Components) Require(_requiredComponents, _moduleComponents, component);
			foreach (var provider in effects.Providers) Require(_requiredProviders, _moduleProviders, provider);
			RestoreWarnState(effects.Exit);
		}

		/// <summary>Records what lowering <paramref name="module"/> added since the counts were taken. A module whose
		/// effects name a site of the application's file has none, so no record is made of its unit.</summary>
		private void RecordModuleEffects(ModuleInfo module, WarnState entry, int compileWarnings, int warnings, int dllLoads)
		{
			if (SourceReuse == null || module.Group == _mainGroup) return;
			var warningSites = _warnings.Skip(warnings).Select(warning => ToParsedSite(warning.Site)).ToArray();
			var loadSites = _sourceDllLoads.Skip(dllLoads).Select(load => ToParsedSite(load.Site)).ToArray();
			if (warningSites.Contains(null) || loadSites.Contains(null)) return;
			SourceReuse.Effects[module.CodeName] = new ModuleEffects(entry, CaptureWarnState(),
				[.. CompileWarnings.Skip(compileWarnings)],
				[.. _warnings.Skip(warnings).Zip(warningSites, (warning, site) => (warning, site.Value))],
				[.. _sourceDllLoads.Skip(dllLoads).Zip(loadSites, (load, site) => (load, site.Value))],
				_startupModules.Contains(module.CodeName), _persistentModules.Contains(module.CodeName),
				[.. _moduleComponents.GetValueOrDefault(module.CodeName) ?? []], [.. _moduleProviders.GetValueOrDefault(module.CodeName) ?? []]);
		}

	}
}
