using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	// The program hands each unit's statements and surface to lowering and links what comes back: it maps the unit's
	// numbers to this request's modules and sites, and adds what is not code (positions, spellings, the #Warn policy,
	// directories).
	internal sealed partial class Lowerer
	{
		private readonly Dictionary<string, int[]> _scopeSites = new(StringComparer.Ordinal);
		private readonly Dictionary<string, string[]> _scopeAliases = new(StringComparer.Ordinal);
		private readonly List<string> _warningScopes = [];

		/// <summary>Each unit's inputs to lowering, in the order of <see cref="SourceUnits"/>, with its code once it is lowered or
		/// taken from a compiled unit.</summary>
		internal IReadOnlyList<LoweringInput> LoweringInputs { get; private set; } = [];
		/// <summary>
		/// Asked once the units' inputs and the plan are known and before anything is lowered: for each input, by its index in
		/// <see cref="LoweringInputs"/>, what an earlier compile of the same key gave, which is then not lowered. Its modules
		/// have no class and no inline C#: the compiled unit holds their code.
		/// </summary>
		internal Func<IReadOnlyDictionary<int, LoweredUnit>> ReusedUnits { get; init; }
		private UnitInput[] _unitInputs;
		private readonly HashSet<ModuleInfo> _reusedModules = new(ReferenceEqualityComparer.Instance);
		/// <summary>The sites each top-level module class addresses, in its local order.</summary>
		internal IReadOnlyDictionary<string, int[]> ScopeSites => _scopeSites;
		/// <summary>The top-level module class each alias of a top-level module class stands for, by alias number.</summary>
		internal IReadOnlyDictionary<string, string[]> ScopeAliases => _scopeAliases;
		/// <summary>The top-level module class each warning was found in, by warning index.</summary>
		internal IReadOnlyList<string> WarningScopes => _warningScopes;

		private List<(ModuleInfo Module, LinkedUnit Unit, int Number, LoweredModule Code)> _loweredInline;

		private sealed class LinkedUnit
		{
			public UnitInput Input;
			public LoweredUnit Code;
		}

		/// <summary>Makes each unit's inputs to lowering, its surface and source key, before anything is lowered.</summary>
		private void PrepareUnits(List<ModuleInfo> modules)
		{
			var units = SourceUnits(modules);
			ResolveClassBases(modules, units);
			_unitInputs = [.. units.Select(CreateUnitInput)];
			LoweringInputs = [.. _unitInputs.Select(input => new LoweringInput(input.Own[0].Group.Path ?? _scriptPath, input.SourceKey, input.Surface,
				input.SurfaceKey, null, input.Own[0].Group.Root.CodeName, [.. input.Tops.Select(top => top.CodeName)])
				{ FileTypeConflicts = _inlineBlocks == null ? null : InlineFileTypeConflicts(input.Own) })];
		}

		private IReadOnlySet<string> InlineFileTypeConflicts(IEnumerable<ModuleInfo> modules)
		{
			HashSet<string> names = null;
			foreach (var module in modules)
				foreach (var block in InlineBlocksOf(module))
					foreach (var token in Parsed(block).Probe.DescendantTokens())
						if (token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText.StartsWith(ModulePaths.FileModulePrefix, StringComparison.Ordinal))
							(names ??= new(StringComparer.Ordinal)).Add(token.ValueText);
			return names;
		}

		/// <summary>
		/// Lowers each unit, or takes what an earlier compile of its key gave, and links it. Returns the classes of the modules
		/// it lowered, or null with the first failing module's errors.
		/// </summary>
		private Dictionary<ModuleInfo, ClassDeclarationSyntax> LowerUnits(List<ModuleInfo> modules, IReadOnlyDictionary<int, LoweredUnit> reused)
		{
			var inputs = _unitInputs;
			var places = new Dictionary<ModuleInfo, (int Unit, int Number)>(ReferenceEqualityComparer.Instance);
			for (var unit = 0; unit < inputs.Length; unit++)
				for (var number = 0; number < inputs[unit].Own.Length; number++)
					places.Add(inputs[unit].Own[number], (unit, number));

			// Lowering reads a unit's statements and surface and writes nothing of the program's, so with more than one core units
			// lower in parallel. Building the surfaces parsed every #CSharp block, so they only read that cache. What each gives,
			// or the exception it raised, is taken in load order below, as lowering them one by one would.
			var lowered = new LoweredUnit[inputs.Length];
			var failures = new System.Runtime.ExceptionServices.ExceptionDispatchInfo[inputs.Length];
			LoweredUnit Lower(int index) => UnitLowering.Lower([.. inputs[index].Own.Select(module => module.Statements)], inputs[index].Nodes,
				inputs[index].Surface, Parsed);
			if (Environment.ProcessorCount > 1 && inputs.Length - reused.Count > 1)
				Parallel.For(0, inputs.Length, index =>
				{
					if (reused.ContainsKey(index)) return;
					try { lowered[index] = Lower(index); }
					catch (Exception error) { failures[index] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
				});
			LoweredUnit Lowered(int index)
			{
				failures[index]?.Throw();
				return lowered[index] ?? Lower(index);
			}

			var linked = new LinkedUnit[inputs.Length];
			var classes = new Dictionary<ModuleInfo, ClassDeclarationSyntax>(ReferenceEqualityComparer.Instance);
			var inline = new List<(ModuleInfo Module, LinkedUnit Unit, int Number, LoweredModule Code)>();
			// Units lower whole, and their modules report in load order: the first one with errors ends the compile.
			foreach (var module in modules)
			{
				var (index, number) = places[module];
				var unit = linked[index] ??= new LinkedUnit
				{
					Input = inputs[index],
					Code = reused.GetValueOrDefault(index) ?? Lowered(index),
				};
				var code = unit.Code.Modules[number];
				RecordWarningSettings(module);
				LinkWarnings(module, unit, number, code);
				if (code.Diagnostics.Count > 0)
				{
					ReportLowered(unit, number, code.Diagnostics);
					return null;
				}
				if (reused.ContainsKey(index))
					_reusedModules.Add(module);
				else
					classes.Add(module, module.Enclosing == null ? CompilerHelper.RenameClass(code.Class, module.CodeName) : code.Class);
				LinkEffects(module, unit, number, code);
				_errorStdOutActive |= code.SetsErrorStdOut;
				if (code.Inline != null) inline.Add((module, unit, number, code));
			}

			foreach (var unit in linked)
				foreach (var (top, scope) in unit.Code.Scopes)
				{
					var name = unit.Input.Tops[top].CodeName;
					_scopeSites.Add(name, [.. scope.Sites.Select(site => SiteNumber(unit, site))]);
					_scopeAliases.Add(name, [.. scope.Aliases.Select(alias => unit.Input.Tops[alias].CodeName)]);
				}
			_loweredInline = inline;
			LoweringInputs = [.. LoweringInputs.Select((input, index) => input with { Code = linked[index].Code })];
			return classes;
		}

		private static Node FrontNode(LinkedUnit unit, UnitSite site) => unit.Input.Nodes[site.Module][site.Ordinal - 1];

		// The program's number of a unit's site, whose position this parse gives.
		private int SiteNumber(LinkedUnit unit, UnitSite site) => site.Ordinal == 0 ? 0 : SiteOf(FrontNode(unit, site));

		private void ReportLowered(LinkedUnit unit, int number, IEnumerable<LoweredDiagnostic> diagnostics)
		{
			foreach (var diagnostic in diagnostics)
			{
				_errorStdOutAtDiagnostic ??= _errorStdOutActive || diagnostic.ErrorStdOut;
				Diagnostics.Add(LinkText(unit, number, diagnostic.Message));
			}
		}

		// Replaces what lowering marked in a message: a node's place, a line in a #CSharp block, a declaration's spelling.
		private string LinkText(LinkedUnit unit, int number, string text)
		{
			if (text.AsSpan().IndexOfAny([SiteMark, SpellingMark, BlockLineMark, ParameterMark]) < 0) return text;
			var linked = new StringBuilder(text.Length + 32);
			for (var i = 0; i < text.Length; i++)
			{
				if (text[i] is not (SiteMark or SpellingMark or BlockLineMark or ParameterMark))
				{
					linked.Append(text[i]);
					continue;
				}
				var end = text.IndexOf(MarkEnd, i + 1);
				if (end < 0)
				{
					linked.Append(text.AsSpan(i));
					break;
				}
				if (TryMarker(text[i], text[(i + 1)..end].Split(',', 3), out var replacement))
					linked.Append(replacement);
				else
					linked.Append(text.AsSpan(i, end - i + 1));
				i = end;
			}
			return linked.ToString();

			bool TryMarker(char mark, string[] parts, out string replacement)
			{
				replacement = null;
				if (parts.Length < 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var module)
					|| (uint)module >= (uint)unit.Input.Modules.Count)
					return false;
				switch (mark)
				{
					case SiteMark:
						if (parts.Length != 2 || (uint)module >= (uint)unit.Input.Nodes.Length
							|| !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal)
							|| (uint)ordinal > (uint)unit.Input.Nodes[module].Count)
							return false;
						replacement = ordinal == 0 ? "0:0: " : NodeAnchor(FrontNode(unit, new(module, ordinal)));
						return true;
					case SpellingMark:
						if (parts.Length != 2) return false;
						replacement = DeclaredSpelling(unit.Input.Modules[module], parts[1], inModule: module == number);
						return true;
					case ParameterMark:
						if (parts.Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
							return false;
						var target = ResolveMemberBinding(new ModuleSource(unit.Input.Modules[module]), parts[2]);
						replacement = SpelledParameters(target) is { } spelled && index < spelled.Length ? spelled[index] : "";
						return true;
					default:
						if (parts.Length != 3 || (uint)module >= (uint)unit.Input.Nodes.Length
							|| !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var blockOrdinal)
							|| blockOrdinal < 1 || blockOrdinal > unit.Input.Nodes[module].Count
							|| FrontNode(unit, new(module, blockOrdinal)) is not CSharpDirective block
							|| _resolvedBlocks == null || !_resolvedBlocks.TryGetValue(block, out var source)
							|| !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
							|| (long)source.Line + offset > int.MaxValue)
							return false;
						replacement = string.Create(CultureInfo.InvariantCulture, $"{System.IO.Path.GetFileName(source.File ?? "*")}:{source.Line + offset}:1: ");
						return true;
				}
			}
		}

		// A name's spelling in the module binding it, or, for one another module supplies, its declaration's.
		private static string DeclaredSpelling(ModuleInfo module, string name, bool inModule)
		{
			if (!inModule && module.Bindings.TryGetValue(name, out var target)) return target.Name ?? name;
			return module.Bindings.Keys.FirstOrDefault(key => StringComparer.OrdinalIgnoreCase.Equals(key, name)) ?? name;
		}

		private void LinkWarnings(ModuleInfo module, LinkedUnit unit, int number, LoweredModule code)
		{
			foreach (var message in code.DirectiveWarnings)
				CompileWarnings.Add(LinkText(unit, number, message));

			var settings = WarningsOf(module);
			var top = module;
			while (top.Enclosing is { } enclosing) top = enclosing;
			foreach (var warning in code.Warnings)
			{
				var mode = warning.Kind switch
				{
					WarningKind.VarUnset => settings.VarUnset,
					WarningKind.Unreachable => settings.Unreachable,
					WarningKind.LocalSameAsGlobal => settings.LocalSameAsGlobal,
					_ => settings.NamedArg,
				};
				if (mode == WarnOff) continue;
				_warnings.Add(new SourceWarning { Mode = mode, Message = LinkText(unit, number, warning.Message), Site = SiteNumber(unit, warning.Site) });
				_warningScopes.Add(top.CodeName);
			}

			if ((settings.Experimental == WarnOn ? _warnDefaultMode : settings.Experimental) == WarnOff) return;
			foreach (var type in code.Experimental)
				if (_experimentalWarned.Add(type))
					CompileWarnings.Add($"0:0: {Script.GetUserDeclaredName(type) ?? type.Name} is experimental and may change or be removed without deprecation.");
		}

		private void LinkEffects(ModuleInfo module, LinkedUnit unit, int number, LoweredModule code)
		{
			var name = module.CodeName;
			if (code.HasStartup) _startupModules.Add(name);
			if (code.IsPersistent) _persistentModules.Add(name);
			if (code.Components.Count != 0)
			{
				_requiredComponents.UnionWith(code.Components);
				_moduleComponents[name] = code.Components;
			}
			if (code.Providers.Count != 0)
			{
				_requiredProviders.UnionWith(code.Providers);
				_moduleProviders[name] = code.Providers;
			}
			// The folder a load searches is the one of the file it is written in, which the runtime has from the site.
			foreach (var load in code.DllLoads)
				_sourceDllLoads.Add(new SourceDllLoad { Path = load.Path, IgnoreMissing = load.IgnoreMissing, Site = SiteNumber(unit, load.Site) });
			foreach (var entry in code.Operators)
				_operatorClasses.Add(((ClassDecl)FrontNode(unit, entry.Class), name, entry.Declaration, entry.Declares));
		}

		// The sources, and after every module their errors, in the order each module's first block is written.
		private void LinkInlineSources()
		{
			var sources = new List<InlineCSharpSource>();
			foreach (var codeName in (_inlineBlocks ?? []).Select(block => block.Module).Distinct(StringComparer.Ordinal))
			{
				// A compiled unit holds the C# of a module it was taken from, whose name this program gives may still clash.
				if (_reusedModules.FirstOrDefault(reused => reused.CodeName == codeName) is { } compiled)
				{
					if (compiled.Enclosing == null) CheckTopModuleName(compiled);
					continue;
				}
				var (module, unit, number, code) = _loweredInline.First(entry => entry.Module.CodeName == codeName);
				ReportLowered(unit, number, code.InlineDiagnostics);
				if (module.Enclosing == null) CheckTopModuleName(module);
				var tree = code.Inline.Unit;
				var names = unit.Input.Tops.Select((top, index) => (Local: TopModuleName(index), top.CodeName)).ToDictionary(entry => entry.Local, entry => entry.CodeName, StringComparer.Ordinal);
				var named = tree.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(type => names.ContainsKey(type.Identifier.ValueText)
					&& type.Parent is ClassDeclarationSyntax { Identifier.ValueText: Keywords.MainClassName, Parent: NamespaceDeclarationSyntax }).ToArray();
				tree = tree.ReplaceNodes(named, (original, rewritten) => rewritten.WithIdentifier(
					SyntaxFactory.Identifier(names[original.Identifier.ValueText]).WithTriviaFrom(original.Identifier)));
				tree = RelocateInlineSites(tree, names);
				// A diagnostic names the generated C# after the file, and after the module where it is not the file's first.
				var fileName = ModuleFileName(module);
				var treePath = fileName + ".inline" + (module == module.Group.Root ? "" : "." + module.Name.Replace(':', '.')) + ".cs";
				sources.Add(new InlineCSharpSource(codeName, tree, code.Inline.Symbols, fileName, treePath));
			}
			InlineSources = sources;
		}

		// C# can't declare a member named like its class, and only the program knows a top-level module's class's name.
		private void CheckTopModuleName(ModuleInfo module)
		{
			foreach (var block in InlineBlocksOf(module))
			{
				if (_inlineBlocks.First(entry => entry.Dir == block).ClassPath != null) continue;
				var parsed = Parsed(block);
				foreach (var member in parsed.Members)
				{
					var isFunction = member is MethodDeclarationSyntax method && IsScriptVisible(method)
						&& method.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword));
					foreach (var name in DeclaredNames(member))
					{
						var clashes = isFunction ? name.Equals(module.CodeName, StringComparison.Ordinal)
							: StringComparer.OrdinalIgnoreCase.Equals(name, module.CodeName);
						if (!clashes) continue;
						var source = _resolvedBlocks[block];
						var line = source.Line + member.GetLocation().GetLineSpan().StartLinePosition.Line - parsed.WrapperOffset;
						var at = $"{System.IO.Path.GetFileName(source.File ?? "*")}:{line}:1: ";
						Diag(at + (isFunction ? ModuleNameFunctionMessage(name) : $"#CSharp: '{name}' is a name Keysharp generates into this class; rename it"));
					}
				}
			}
		}

		/// <summary>
		/// Resolves each class's base by code generation's own resolver, over the binding part of each unit's surface: the
		/// surfaces then hold what follows from bases, and interfaces and operator manifests need no lowering for them.
		/// </summary>
		private void ResolveClassBases(List<ModuleInfo> modules, List<ModuleInfo[]> units)
		{
			static bool HasBase(ClassDecl type) => type.Base != null || type.Nested.Any(HasBase);
			var derived = units.Where(unit => unit.Any(module => module.Body.OfType<ClassDecl>().Any(HasBase))).ToList();
			if (derived.Count == 0) return;

			var declared = DeclaredClasses(modules);
			var found = new List<(ClassDecl Class, ClassBase Base)>();
			foreach (var unit in derived)
			{
				var builder = _surfaceBuilders[unit] = new SurfaceBuilder(this, unit);
				var view = builder.Build();
				for (var number = 0; number < unit.Length; number++)
				{
					foreach (var (type, builtin, path) in new ModuleLowerer(view, number, unit[number].Statements, SiteNodes(unit[number]), new CodeScope(), Parsed, numberSites: false).ResolveBases())
					{
						if (builtin != null)
						{
							found.Add((type, new ClassBase(Builtin: builtin)));
							continue;
						}
						// The resolver names a class under the surface's number of its top-level class.
						var rest = path.AsSpan(Keywords.MainClassName.Length + 1);
						var dot = rest.IndexOf('.');
						var program = Keywords.MainClassName + "." + builder.Tops[TopModuleNumber(rest)].CodeName + (dot < 0 ? "" : rest[dot..].ToString());
						var (module, decl, inline) = declared.GetValueOrDefault(program);
						found.Add((type, new ClassBase(Type: program, Module: module, Decl: decl, InlineDeclaration: inline)));
					}
				}
			}
			// A surface's shapes read them, so every unit resolves over the same binding part.
			foreach (var (type, resolved) in found) _classBases[type] = resolved;
		}

		// Each unit's surface builder that resolving class bases made, whose binding part its surface then completes.
		private readonly Dictionary<ModuleInfo[], SurfaceBuilder> _surfaceBuilders = new(ReferenceEqualityComparer.Instance);

		private Dictionary<string, (ModuleInfo, ClassDecl, TypeDeclarationSyntax)> DeclaredClasses(List<ModuleInfo> modules)
		{
			var classes = new Dictionary<string, (ModuleInfo, ClassDecl, TypeDeclarationSyntax)>(StringComparer.Ordinal);
			foreach (var module in modules)
			{
				foreach (var type in module.Body.OfType<ClassDecl>())
					AddScript(module, type, ModuleOwner(module) + "." + NameMangler.ClassType(type.Name));
				foreach (var binding in module.OwnBindings.Values)
					if (binding.InlineDeclaration is TypeDeclarationSyntax inline)
						AddInline(module, inline, binding.Owner);
			}
			return classes;

			void AddScript(ModuleInfo module, ClassDecl type, string path)
			{
				classes.TryAdd(path, (module, type, null));
				foreach (var nested in type.Nested) AddScript(module, nested, path + "." + NameMangler.ClassType(nested.Name));
				foreach (var block in type.CSharpBlocks ?? [])
					foreach (var inline in Parsed(block).Members.OfType<TypeDeclarationSyntax>())
						AddInline(module, inline, path + "." + inline.Identifier.Text);
			}

			void AddInline(ModuleInfo module, TypeDeclarationSyntax type, string path)
			{
				classes.TryAdd(path, (module, null, type));
				foreach (var nested in type.Members.OfType<TypeDeclarationSyntax>())
					AddInline(module, nested, path + "." + nested.Identifier.Text);
			}
		}

	}
}
