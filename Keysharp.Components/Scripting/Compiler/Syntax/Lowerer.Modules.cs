using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		private sealed class ModuleGroup
		{
			public string Path;
			public ModuleInfo Root;
			public List<string> SearchPath;
			// The artifact instance whose modules a sealed group holds.
			public SealedInstance Sealed;
			public readonly Dictionary<string, ModuleInfo> Names = new(StringComparer.OrdinalIgnoreCase);
		}

		private sealed record ModuleSource(ModuleInfo Script = null, Type BuiltinType = null)
		{
			public bool IsAhk => Script?.IsAhk ?? BuiltinType == typeof(Ahk);
		}

		private ModuleGroup _mainGroup;
		private ModuleInfo _ahkModule;
		private readonly Dictionary<string, ModuleGroup> _moduleFiles = new(SourcePathComparer);
		private readonly Dictionary<ModuleInfo, long> _moduleDefinitions = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<ImportDirective, ModuleSource> _importModules = new();
		private readonly List<int> _includeParents = [];   // by inclusion, see AppendInclusions
		private long _lastSourceOrder;   // what the next parsed file's statements are ordered after
		private int _fileModuleNumber;
		internal Func<string, (string Text, ProgramNode Program, List<string> Diagnostics)> ParseLibrary { get; set; }

		// File slots keep generated names independent of the paths used to resolve imports. No unit declares this prefix,
		// so a reference that bypassed a scope's aliases fails to compile instead of binding a unit's own class.
		private string FileModuleClass() => Keywords.InternalPrefix + "Group_" + _fileModuleNumber++;

		// Each file numbers its #Include splices from zero but a module's body can span files, so the numbers are made unique
		// across the script. Returns the number of the file's own splice, which has no parent.
		private int AppendInclusions(ProgramNode program)
		{
			var root = _includeParents.Count;
			_includeParents.Add(-1);
			foreach (var parent in program.IncludeParents) _includeParents.Add(parent + root);
			return root;
		}

		private ModuleSource ImportSource(ImportDirective directive) => _importModules.GetValueOrDefault(directive);
		private ModuleSource AhkSource => new(_ahkModule, _ahkModule == null ? typeof(Ahk) : null);

		// The module __Main names.
		private ModuleInfo MainRoot => IsImport ? _hostEntry : _mainGroup.Root;

		// The file whose declaration settings Hotkey, Hotstring and the A_ variables use in a module: the one that declares
		// its root, which is the main script for __Main's modules and AHK, whichever files create or reopen them.
		private ModuleGroup OwningFile(ModuleInfo module) => module.IsAhk ? MainRoot.Group : (module.Extends ?? module).Group;

		private ModuleSource FindNamedModule(ModuleGroup group, string name)
		{
			if (ModuleNames.IsMain(name)) return new(MainRoot);
			if (ModuleNames.IsInitial(name) || name.Length == 0) return new(group.Root);
			if (ModuleNames.IsAhk(name)) return AhkSource;
			if (group.Names.TryGetValue(name, out var module)) return new(module);
			return Script.TheScript.ReflectionsData.stringToTypes.TryGetValue(name, out var type)
				&& Script.IsModule(type) ? new(BuiltinType: type) : null;
		}

		// The child a script declared with `#Module Parent:Name`, a file's module under the file's initial module, or a nested
		// type of a built-in module.
		private ModuleSource NestedChild(ModuleSource parent, string name)
		{
			if (parent?.Script is { } script)
			{
				var owner = script.Extends ?? script;
				var current = _reopened.GetValueOrDefault(owner) ?? script;
				return current.Nested.TryGetValue(name, out var child) || owner.Nested.TryGetValue(name, out child)
					|| owner == owner.Group.Root && owner.Group.Names.TryGetValue(name, out child) ? new(child) : null;
			}
			return parent?.BuiltinType is { } builtin && NestedModule(builtin, name) is { } nested ? new(BuiltinType: nested) : null;
		}

		// AutoHotkey's Var::ValidateName, for a module name or one segment of a nested one.
		private static string ModuleNameError(string name) =>
			char.IsAsciiDigit(name[0]) ? $"This module name starts with a number, which is not allowed: \"{name}\""
			: !IsIdentifierText(name) ? $"The following module name contains an illegal character: \"{name}\""
			: Parser.IsReservedWord(name) ? $"The following reserved word must not be used as a module name: \"{name}\""
			: null;

		// Whether a #Module directive in this body names `name` itself, which makes it the group's own module however late.
		private static bool DeclaresModule(List<Stmt> body, string name) => body.Any(statement => statement is DirectiveStmt directive
			&& StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "Module")
			&& StringComparer.OrdinalIgnoreCase.Equals((directive.Args ?? "").Trim(), name));

		// The module a #Module directive names, reopened or created with any parent it lacks, or null when the name is
		// rejected. A nested module belongs to its parent's group but is not one of its names: only its parent finds it.
		private ModuleInfo DeclareModule(DirectiveStmt directive, List<Stmt> body, ModuleGroup group, List<ModuleInfo> mods, WarnSettings inheritedWarnings)
		{
			var name = (directive.Args ?? "").Trim();
			var segments = name.Split(':');
			var error = name.Length == 0 ? "Parameter #1 required."
				: segments.Length > 1 && segments.Any(segment => segment.Length == 0 || segment[0] == ' ' || segment[^1] == ' ')
					? "a nested module name is written A:B, with no spaces around the colon"
				: segments.Select(ModuleNameError).FirstOrDefault(message => message != null);
			var fileGroup = group;
			ModuleInfo declaringParent = null;
			// A file's initial module holds the file's modules, so `__Init:Name` and `__Main:Name` are that file's module Name,
			// as "Path:Name" is from another file.
			if (error == null)
			{
				var start = ModuleNames.SkipInitialQualifiers(segments, out var main);
				if (main)
				{
					group = MainRoot.Group;
					if (group.Sealed != null) declaringParent = Reopen(MainRoot, fileGroup, mods);
				}
				segments = segments[start..];
			}
			var first = declaringParent == null ? FindNamedModule(group, segments[0]) : NestedChild(new(MainRoot), segments[0]);
			error ??= segments.Length > 1 && (first is { IsAhk: true } && !(IsImport && first.Script != null)
				|| first is { Script: null } && !DeclaresModule(body, segments[0]))
				? "a built-in module cannot be a parent: " + segments[0] : null;
			if (error != null)
			{
				ActivateErrorStdOutBefore(FirstErrorStdOut(body), Order(directive));
				Diag(NodeAnchor(directive) + error);
				return null;
			}

			ModuleInfo Create(string segment, ModuleInfo parent)
			{
				// AHK belongs to the application's main file, while each contribution is emitted in the declaring file's unit.
				var ahk = ModuleNames.IsAhk(segment) && !IsImport;
				var owner = parent?.Group ?? (ahk ? _mainGroup : group);
				// The class is named once every module's members are known. A file's initial module declares its file's
				// modules, the application's file as any other, so the file's code is the same whichever role it has.
				var created = new ModuleInfo { Name = parent == null ? segment : parent.Name + ":" + segment,
					Enclosing = parent ?? owner.Root, Group = owner, Home = ahk && owner != fileGroup ? fileGroup : null,
					Dir = System.IO.Path.GetDirectoryName(owner.Path) ?? _includeDir, Warn = inheritedWarnings };
				_moduleDefinitions.Add(created, Order(directive));
				mods.Add(created);
				return created;
			}

			var module = first?.Script;
			if (module?.Group.Sealed != null) module = Reopen(module, fileGroup, mods);
			if (module == null)
			{
				module = Create(segments[0], declaringParent);
				if (declaringParent == null) group.Names.Add(segments[0], module);
				if (ModuleNames.IsAhk(segments[0]))
				{
					module.IsAhk = true;
					// It exists already, so its directive only reopens it and, as in AutoHotkey, no #Requires sets its mode.
					(module.Compat, module.CompatSet) = (DefaultCompatibilityVersion, true);
					module.Warn = WarnSettings.Default;
					(module.ClassName, module.Enclosing) = ("AHK", null);
					_ahkModule = module;
				}
			}
			if (declaringParent != null)
			{
				module.Enclosing = declaringParent;
				declaringParent.Nested[segments[0]] = module;
			}
			foreach (var segment in segments.Skip(1))
			{
				var child = NestedChild(new(module), segment)?.Script;
				if (child == null) child = Create(segment, module);
				else if (child.Group.Sealed != null) child = Reopen(child, fileGroup, mods);
				child.Enclosing = module;
				module.Nested[segment] = child;
				module = child;
			}
			// A parent created for a child takes this from its own directive, which can be in another splice than the child's.
			if (module.MainInclusion < 0) module.MainInclusion = InclusionOf(directive);
			_moduleDefinitions.TryAdd(module, Order(directive));
			if (!mods.Contains(module)) mods.Add(module);
			return module;
		}

		private List<ModuleInfo> PartitionModules(ProgramNode program, ModuleGroup group)
		{
			_programPlacements[program] = _programPlacements[program] with { FileGroup = group };
			var body = program.Body;
			// The program-wide number of the file's own splice, which its tokens' numbers are added to.
			var root = group.Root.MainInclusion;
			var mods = new List<ModuleInfo> { group.Root };
			var current = group.Root;
			current.Compat = DefaultCompatibilityVersion;
			current.Warn = WarnSettings.Default;
			// The mode a definition takes, as AutoHotkey's load-time mBackCompatMode: a file starts in v2.0 mode whatever imports
			// it, an #Include in the mode its includer had there, and the end of an #Include restores that. Only creating a module
			// changes it, not reopening one.
			var modes = new Dictionary<int, Semver.SemVersion>();
			Semver.SemVersion ModeOf(int inclusion) => modes.TryGetValue(inclusion, out var mode) ? mode
				: modes[inclusion] = _includeParents[inclusion] < 0 ? DefaultCompatibilityVersion : ModeOf(_includeParents[inclusion]);
			// The module each #Include is in: it starts in its includer's, and its end returns there, as AutoHotkey reopens the
			// module that was open before the file.
			var modules = new Dictionary<int, ModuleInfo>();
			ModuleInfo ModuleOf(int inclusion) => modules.TryGetValue(inclusion, out var module) ? module
				: modules[inclusion] = _includeParents[inclusion] < 0 ? group.Root : ModuleOf(_includeParents[inclusion]);
			// What one top-level statement of the source yields starts in one mode, and the directives in it that set the
			// running mode apply after it. A function's own directives end with the function, so they are not among these.
			// #Warn counts wherever it is, as in AutoHotkey.
			var setting = new List<(DirectiveStmt Directive, int Inclusion, ModuleInfo Module)>();
			void ApplySettings()
			{
				// A stable insertion sort of a statement's few directives, where LINQ's ordering would be JIT compiled.
				for (var i = 1; i < setting.Count; i++)
				{
					var entry = setting[i];
					var at = i;
					for (; at > 0 && Order(setting[at - 1].Directive) > Order(entry.Directive); at--) setting[at] = setting[at - 1];
					setting[at] = entry;
				}
				for (var i = 0; i < setting.Count; i++)
				{
					var (directive, inclusion, module) = setting[i];
					if (!directive.SetsModuleMode)
					{
						ApplyWarnDirective(directive, module);
						continue;
					}
					var required = MapRequires(directive.Args);
					modes[inclusion] = required;
					// Only the file declaring a module sets the module's own mode, as IsFileMain has it.
					if (!module.CompatSet && inclusion == module.MainInclusion) (module.Compat, module.CompatSet) = (required, true);
				}
				setting.Clear();
			}
			Stmt first = null;
			ImmutableArray<bool> starts = [];
			var place = 0;
			foreach (var statement in body)
			{
				if (first == null || statement.Span != first.Span)
				{
					ApplySettings();
					(first, place) = (statement, 0);
					// What takes the mode a splice runs in where the statement starts gets it now, which can be the mode of the
					// file including the one the statement starts in.
					var pending = program.Statements[statement.Span - 1].Modes;
					var given = new bool[pending.Count];
					for (var i = 0; i < given.Length; i++)
						given[i] = IsBackCompat(ModeOf(root + pending[i].Splice));
					starts = ImmutableCollectionsMarshal.AsImmutableArray(given);
				}
				else
					place++;
				if (ModuleOf(InclusionOf(statement)) is var opened && opened != current)
					current = opened;
				if (statement is DirectiveStmt directive && StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "Module"))
				{
					var next = DeclareModule(directive, body, group, mods, WarningsOf(current)) ?? current;
					// A new module starts from the settings of the module open before it.
					next.Warn ??= WarningsOf(current);
					current = next;
					if (current.UnitGroup != group) _foreignReopens.Add((group, current.UnitGroup));
					if (OwningFile(current) != group && current.OtherFiles.TryAdd(group, directive))
						current.Statements.Add(new(null, 0, [], [], []));
					modules[InclusionOf(directive)] = current;
					if (current.Compat == null) modes[InclusionOf(directive)] = current.Compat = group.Root.Compat;
					continue;
				}
				if (current.Statements.Count > 0 && current.Statements[^1] is var last && last.Program == program && last.Statement == statement.Span)
				{
					last.Body.Add(statement);
					last.Places.Add(place);
				}
				else
					current.Statements.Add(new(program, statement.Span, starts, [statement], [place]));
				if (statement is ImportDirective import)
				{
					current.ModuleBindings.Add(import);
					current.AllImports.Add(import);
				}
				else
				{
					var directives = current.BodyDirectives.Count;
					AddModuleStatement(current, statement);
					CollectNestedImports(statement, current.ModuleBindings);
					for (var i = directives; i < current.BodyDirectives.Count; i++)
						if (current.BodyDirectives[i] is var found && (found.SetsModuleMode || StringComparer.OrdinalIgnoreCase.Equals(found.Name, "Warn")))
						{
							// It applies where it is written, which can be the includer of the file the statement starts in.
							var written = root + found.Splice;
							setting.Add((found, written, ModuleOf(written)));
						}
				}
			}
			ApplySettings();
			return mods;
		}

		private void AddModuleStatement(ModuleInfo module, Stmt statement)
		{
			module.Body.Add(statement);
			CollectModuleStatements(statement, module);
		}

		private void CollectModuleStatements(Node node, ModuleInfo module)
		{
			if (node == null) return;
			if (node is DirectiveStmt directive)
			{
				module.BodyDirectives.Add(directive);
				if (directive is ImportDirective import) module.AllImports.Add(import);
				else if (StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "ErrorStdOut"))
					module.FirstErrorStdOutSourceOrder = Math.Min(module.FirstErrorStdOutSourceOrder, Order(directive));
			}
			else if (node is DeclStmt { Keyword: "global" } declaration)
				module.GlobalDeclarationStatements.Add(declaration);

			foreach (var child in AstChildren.Of(node)) CollectModuleStatements(child, module);
		}

		private void LoadFileModules(List<ModuleInfo> mods, List<ModuleInfo> pending = null)
		{
			// AutoHotkey resolves the last declared module first, finishing each file's imports before the next import.
			foreach (var module in (pending ?? mods).AsEnumerable().Reverse())
				foreach (var import in module.AllImports.OrderBy(Order).ToArray())
				{
					if (_importModules.ContainsKey(import)) continue;
					ActivateErrorStdOutBefore(module.FirstErrorStdOutSourceOrder, Order(import));
					// Reopening another module leaves the importing file's module context intact.
					var fileGroup = Placement(import).FileGroup ?? module.Group;
					var (path, segments) = SplitModuleSpecifier(import.Module);
					// A nested path resolves only where a nested child exists, which an AutoHotkey script cannot declare, so what
					// it writes reaches its file.
					var source = segments.Aggregate(FindNamedModule(fileGroup, path), NestedChild);
					if (source == null)
					{
						var group = fileGroup;
						if (path.Length > 0)
						{
							var localDir = (import.File == null ? module.Dir : System.IO.Path.GetDirectoryName(import.File)) ?? _includeDir;
							string file = null;
							foreach (var name in ModulePaths.ImportNames(path))
								if ((file = ResolveModuleFile(name, localDir, fileGroup)) != null) break;
							if (file == null) { _importModules[import] = null; continue; }
							file = System.IO.Path.GetFullPath(file);
							if (_projectSnapshot != null)
							{
								if (!_projectFiles.TryGetValue(file, out var cached))
									throw new InvalidOperationException("The project's module graph changed.");
								_importModules[import] = segments.Aggregate(new ModuleSource(cached), NestedChild);
								continue;
							}
							// A file the running application loaded is its module as loaded, whatever the file holds now.
							if (HostModule(file) is { } loaded)
							{
								_importModules[import] = segments.Aggregate(new ModuleSource(loaded), NestedChild);
								continue;
							}
							if (ModulePaths.IsCompiledArtifact(file))
							{
								var compiled = LoadSealedArtifact(file, path, import);
								_importModules[import] = compiled == null ? null : segments.Aggregate(new ModuleSource(compiled), NestedChild);
								continue;
							}
							if (!_moduleFiles.TryGetValue(file, out group))
							{
								group = new ModuleGroup { Path = file };
								group.Root = new ModuleInfo { Name = path, ClassName = FileModuleClass(), Group = group,
									Dir = System.IO.Path.GetDirectoryName(file) };
								_moduleFiles.Add(file, group);
								try
								{
									var parsed = ParseLibrary?.Invoke(file);
									var text = parsed?.Text ?? CompileInputs.ReadAllText(file);
									var (program, diagnostics) = parsed is { } cached ? (cached.Program, cached.Diagnostics)
										: Parser.ParseWithDiagnostics(text, group.Root.Dir, file, _defines, MainScriptPath, scriptDir: _includeDir, imported: true);
									if (diagnostics.Count > 0) _errorStdOutActive |= program.ErrorStdOut;
									var fileName = System.IO.Path.GetFileName(file);
									foreach (var diagnostic in diagnostics)
										Diag(diagnostic.StartsWith(fileName + ":", System.StringComparison.Ordinal) ? diagnostic : fileName + ":" + diagnostic);
									if (diagnostics.Count > 0) continue;
									AddSourceTexts(file, text, program);
									group.Root.MainInclusion = AppendInclusions(program);
									var discoveredModules = PartitionModules(program, group);
									foreach (var discovered in discoveredModules)
									{
										if (!mods.Contains(discovered)) mods.Add(discovered);
										ApplyManifestDirectives(discovered.BodyDirectives);
									}
									LoadFileModules(mods, discoveredModules);
								}
								catch (System.Exception error) { Diag($"#Import: failed to read module '{path}' from {System.IO.Path.GetFileName(file)}: {error.Message}"); }
							}
						}
						source = segments.Length == 0 ? new(group.Root)
							: segments.Skip(1).Aggregate(NestedChild(new(group.Root), segments[0]) ?? FindNamedModule(group, segments[0]), NestedChild);
					}
					_importModules[import] = source;
				}
		}

		// Splits a specifier into the head and the module names after it: colons are taken from the right while the text
		// after each is an identifier, or nothing after a trailing colon, as AutoHotkey takes its one. The rest is the head,
		// whatever files exist, so a path ending in `:name` is written with its extension ("C:Lib.ahk:Sub").
		private static (string Head, string[] Segments) SplitModuleSpecifier(string specifier) =>
			Keysharp.Internals.Scripting.ModulePaths.SplitSpecifier(specifier);

		private static bool IsIdentifierText(System.ReadOnlySpan<char> name)
		{
			if (name.IsEmpty) return false;
			foreach (var character in name)
				if (!Keysharp.Parsing.Lexing.Lexer.IsIdentPart(character)) return false;
			return true;
		}

		private List<string> ComputeExecOrder(List<ModuleInfo> modules)
		{
			var groups = new List<ModuleInfo[]>();
			var dependencies = new List<HashSet<int>>();
			var places = new Dictionary<ModuleInfo, int>(ReferenceEqualityComparer.Instance);
			int Add(ModuleInfo module)
			{
				if (places.TryGetValue(module, out var existing)) return existing;
				// A closed artifact keeps its internal schedule when the host orders its own modules.
				var members = module.Group.Sealed is { } instance
					? instance.Artifact.Graph.Schedule.AutoExecute.Select(entry => SealedModule(instance.Artifact, entry)).ToArray()
					: new[] { module };
				var index = groups.Count;
				groups.Add(members);
				dependencies.Add([]);
				foreach (var member in members) places[member] = index;
				return index;
			}
			// An import's canonical graph keeps the host's whole schedule even when its new code references none of it.
			var host = IsImport ? Add(_hostEntry) : -1;
			var byFile = modules.ToLookup(module => module.UnitGroup);
			var files = new HashSet<ModuleGroup>(ReferenceEqualityComparer.Instance);
			void Definitions(ModuleGroup file)
			{
				if (file == null || !files.Add(file)) return;
				Add(file.Root);
				var entries = new List<(long Order, ModuleInfo Module, ImportDirective Import)>();
				foreach (var module in byFile[file])
				{
					if (module != file.Root) entries.Add((_moduleDefinitions.GetValueOrDefault(module, long.MaxValue), module, null));
					foreach (var import in module.AllImports) entries.Add((Order(import), null, import));
				}
				// Binding discovers files in reverse module order; launch ties use the first import written in each file.
				foreach (var entry in entries.OrderBy(entry => entry.Order))
					if (entry.Module != null) Add(entry.Module);
					else if (ImportSource(entry.Import)?.Script is { } target)
					{
						if (target.Group.Sealed != null) Add(target);
						else Definitions(target.UnitGroup);
					}
			}
			Definitions(_mainGroup);
			foreach (var module in modules) Add(module);
			if (_ahkModule != null) Add(_ahkModule);
			if (IsImport && _importedModule?.Group.Sealed != null) Add(_importedModule);
			for (var index = 0; index < groups.Count; index++)
			{
				foreach (var module in groups[index])
					foreach (var import in module.AllImports)
						if (ImportSource(import)?.Script is { } dependency && Add(dependency) is var target && target != index)
							dependencies[index].Add(target);
				if (host >= 0 && host != index) dependencies[index].Add(host);
			}

			// Collapse cycles before sorting, so a dependency of any member precedes the whole cycle.
			var numbers = Enumerable.Repeat(-1, groups.Count).ToArray();
			var low = new int[groups.Count];
			var stacked = new bool[groups.Count];
			var stack = new Stack<int>();
			var components = new List<List<int>>();
			var componentOf = new int[groups.Count];
			var next = 0;
			void Visit(int group)
			{
				numbers[group] = low[group] = next++;
				stack.Push(group);
				stacked[group] = true;
				foreach (var dependency in dependencies[group])
					if (numbers[dependency] < 0)
					{
						Visit(dependency);
						low[group] = Math.Min(low[group], low[dependency]);
					}
					else if (stacked[dependency]) low[group] = Math.Min(low[group], numbers[dependency]);
				if (low[group] != numbers[group]) return;
				var component = new List<int>();
				int member;
				do
				{
					member = stack.Pop();
					stacked[member] = false;
					componentOf[member] = components.Count;
					component.Add(member);
				} while (member != group);
				components.Add(component);
			}
			for (var index = 0; index < groups.Count; index++)
				if (numbers[index] < 0) Visit(index);

			(int Priority, int Definition) Priority(int group) => (group == host ? -1
				: groups[group].Any(module => module.IsAhk) ? 0
				: groups[group].Contains(MainRoot) ? 2 : 1, group);
			var waiting = new int[components.Count];
			var dependents = components.Select(_ => new List<int>()).ToArray();
			var priorities = components.Select(component => component.Select(Priority).Min()).ToArray();
			var requirements = components.Select((component, index) => component.SelectMany(group => dependencies[group]).Select(group => componentOf[group])
				.Where(dependency => dependency != index).Distinct().ToArray()).ToArray();
			// Run what unblocks AHK before independent modules, without changing member order within a cycle.
			void Prioritize(int component)
			{
				foreach (var dependency in requirements[component])
					if (priorities[dependency].Priority > 0)
					{
						priorities[dependency].Priority = 0;
						Prioritize(dependency);
					}
			}
			for (var component = 0; component < components.Count; component++)
				if (priorities[component].Priority == 0) Prioritize(component);
			var ready = new SortedSet<(int Priority, int Definition, int Component)>();
			for (var component = 0; component < components.Count; component++)
			{
				waiting[component] = requirements[component].Length;
				foreach (var dependency in requirements[component]) dependents[dependency].Add(component);
				if (waiting[component] == 0) ready.Add((priorities[component].Priority, priorities[component].Definition, component));
			}
			var order = new List<string>();
			while (ready.Count != 0)
			{
				var selected = ready.Min;
				ready.Remove(selected);
				foreach (var group in components[selected.Component].OrderBy(Priority))
					order.AddRange(groups[group].Select(module => module.CodeName));
				foreach (var dependent in dependents[selected.Component])
					if (--waiting[dependent] == 0) ready.Add((priorities[dependent].Priority, priorities[dependent].Definition, dependent));
			}
			return order;
		}
	}
}
