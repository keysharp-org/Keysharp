using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Keysharp.Internals.Input.Keyboard;
using Keysharp.Internals.Input.Mouse;
using Keysharp.Internals.Interop;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer : LoweringSyntax
	{
		public readonly List<string> Diagnostics = new();
		// Non-fatal compiler messages (#Warning and #Warn Experimental). Entries in Diagnostics abort
		// the build; these are surfaced alongside it and compilation continues. Named for the compile phase to keep it
		// distinct from `_warnings` below, the #Warn findings that the program shows when it starts.
		public readonly List<string> CompileWarnings = new();
		// The application startup handoff: #App { … } data plus resolved standalone controls
		// (#SingleInstance and #NoTrayIcon/#TrayIcon). Sharing transport does not make those controls
		// #App keys. CompilerHelper applies the artifact fields and Script reads the startup state before chrome exists.
		private readonly Keysharp.Internals.Scripting.AppManifest _manifest = new();
		private bool _manifestTouched;
		// Applied once by a lexical-order prescan; ordinary lowering may visit nested branches and class-member buckets
		// in a different order and must not mutate final manifest state again.
		private readonly HashSet<DirectiveStmt> _manifestDirectivesSeen = new(ReferenceEqualityComparer.Instance);
		/// <summary>The script's app manifest, or null when it sets nothing. Read by CompilerHelper after Build.</summary>
		internal Keysharp.Internals.Scripting.AppManifest Manifest => _projectSnapshot != null ? _projectSnapshot.Manifest : _manifestTouched ? _manifest : null;
		private bool _errorStdOutActive;
		private bool? _errorStdOutAtDiagnostic;
		internal bool ErrorStdOut => _errorStdOutAtDiagnostic ?? _errorStdOutActive;
		// Package resolution is program-wide; identity tracking catches declarations below module scope.
		private readonly List<Keysharp.Internals.Os.PackageResolver.PackageRef> _packages = [];
		private readonly HashSet<Stmt> _packagesSeen = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<DirectiveStmt> _capabilityRequirementsSeen = new(ReferenceEqualityComparer.Instance);
		private bool _capabilityErrorStdOut;
		private readonly HashSet<string> _requiredProviders = new(System.StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> _requiredComponents = new(System.StringComparer.OrdinalIgnoreCase);
		public IReadOnlyCollection<string> RequiredProviders => _requiredProviders;
		public IReadOnlyCollection<string> RequiredComponents => _requiredComponents;
		// The same requirements by the module whose code has them, which its unit's descriptor carries to every importer.
		private readonly Dictionary<string, SortedSet<string>> _moduleComponents = new(System.StringComparer.Ordinal);
		private readonly Dictionary<string, SortedSet<string>> _moduleProviders = new(System.StringComparer.Ordinal);

		// Inline C# is emitted as one additional tree per script module; identity tracking catches unsupported nesting.
		private List<(string Module, string ClassPath, CSharpDirective Dir)> _inlineBlocks;
		private HashSet<Stmt> _csharpSeen;
		public IReadOnlyList<InlineCSharpSource> InlineSources = [];
		private string[] _declarationModules = [];
		private readonly HashSet<string> _startupModules = new(System.StringComparer.Ordinal);
		// Every class's operator declaration, which goes into the manifest of the unit holding its module when one is needed.
		private readonly List<(ClassDecl Class, string Module, ExpressionSyntax Declaration, bool Declares)> _operatorClasses = new();
		// The modules whose code makes the script persistent: a hotkey, a hotstring or #Persistent.
		private readonly HashSet<string> _persistentModules = new(System.StringComparer.Ordinal);
		// Each module's top-level capability requirements, in source order.
		private readonly Dictionary<string, List<string>> _moduleCapabilities = new(System.StringComparer.Ordinal);
		private readonly HashSet<Type> _experimentalWarned = new();
		// `line` is relative to `file` — the #included file the warned-about node came from, or null for the main
		// script. The two must travel together: an included file has its own line numbering, so rendering its line
		// number against the main script's text quotes an unrelated line (and blames the wrong file).
		private readonly List<SourceWarning> _warnings = new();
		private readonly List<SourceWarningSettings> _warningSettings = [];

		//Scratch lists are declared here and reused to avoid allocating a new list for every call that uses them.
		private readonly List<DirectiveStmt> _scratchManifestDirectives = new();

		// The compiled script's full path ("*" for a from-string compile) and the caller-supplied startup name; used to
		// emit `MainScript.SetName(...)` so A_ScriptName/A_ScriptFullPath are correct.
		private string _scriptPath = "*";
		private string MainScriptPath => _scriptPath == "*" ? null : _scriptPath;
		private string _startupName;
		private string _includeDir;   // directory for resolving file-based `#import "name"` module imports
		// This compilation's caller-supplied preprocessor symbols (null when there are none), forwarded to the separate
		// parse that each imported module file gets so its #if branches resolve as they do in the main script.
		private IEnumerable<string> _defines;
		private ScriptCompilationOutput _output;
		private string _outputDirectory;

		/// <summary>Lowers the program to its top-level module classes, or returns null when it has errors; <see cref="InlineSources"/>
		/// holds its inline C#.</summary>
		public IReadOnlyDictionary<string, ClassDeclarationSyntax> Build(ProgramNode prog, string name, string scriptPath = "*", string startupName = null, string includeDir = null, string source = null, ScriptCompilationOutput output = ScriptCompilationOutput.InMemory, IEnumerable<string> defines = null, string outputDirectory = null)
		{
			_scriptPath = scriptPath ?? "*";
			_sourceFiles.Add(_scriptPath, source);
			AddSourceTexts(_scriptPath, source, prog);
			_output = output;
			_outputDirectory = outputDirectory;
			_defines = defines;
			// Include predefined, command-line and script symbols.
			_inlineDefines = prog.Defines;
			_startupName = startupName ?? (_scriptPath == "*" ? name : null);
			_includeDir = includeDir;
			// Requirements in imported files are gathered after module discovery.
			PrescanPackageDirectives(prog.Body);
			PrescanCapabilityRequirements(prog.Body);
			var firstErrorStdOut = PrescanManifestDirectives(prog.Body);
			// Application metadata and attributes need the final merged #App values.
			PrescanAppDirectives(prog.Body, firstErrorStdOut);
			return BuildMultiModule(prog, name);
		}

		// ---- multi-module (`#Module` / cross-module `#import`) ----

		private sealed class ModuleInfo
		{
			public string Name;   // the qualified name of a nested module, Other:Nested
			// The module whose class declares this one's: its parent, or an imported file's initial module for the file's others.
			public ModuleInfo Enclosing;
			public string ClassName;
			public string CodeName => Enclosing == null ? ClassName : Enclosing.CodeName + "." + ClassName;   // the class's path from Program
			public string DeclaredName => Enclosing == null ? Name : Name[(Name.LastIndexOf(':') + 1)..];
			public ModuleGroup Group;
			// The file whose unit holds the module where that is not Group: a custom AHK module is the main script's, and its
			// code is the first file's to declare it, so editing that file compiles no other unit.
			public ModuleGroup Home;
			public ModuleGroup UnitGroup => Home ?? Group;
			public Dictionary<string, ModuleInfo> Nested = new(StringComparer.OrdinalIgnoreCase);   // keyed by leaf name
			public bool IsAhk;
			public string Dir;   // directory of the source file this module came from (for "importing file dir first")
			public int MainInclusion = -1;   // the #Include splice holding the module's first own #Module directive, or a root's file
			public Semver.SemVersion Compat;   // the mode of its startup code, null until its first own #Module directive
			public WarnSettings? Warn;   // null until its own first #Module directive, as Compat is
			public bool CompatSet;   // a #Requires set Compat, so a later one does not
			public readonly HashSet<string> GlobalDeclarations = new(StringComparer.OrdinalIgnoreCase);   // named by a global declaration at any depth
			public List<Stmt> Body = new();
			public readonly List<FunctionDecl> NamedArrowFunctions = [];
			public readonly List<ModuleStatement> Statements = [];   // each statement of it, and where other files' sections begin
			public readonly List<DirectiveStmt> BodyDirectives = new();
			// Each file other than the owning one with sections of the module, by the #Module that first opened it there.
			public readonly Dictionary<ModuleGroup, DirectiveStmt> OtherFiles = new();
			public readonly List<DeclStmt> GlobalDeclarationStatements = new();
			// Top-level and control-flow imports bind in the module; callable/class imports retain their lexical scope.
			public List<ImportDirective> ModuleBindings = new();
			// Latest first, retaining discovery order for equal source orders.
			public ImportDirective[] WildcardBindings = [];
			// Imports in every scope drive eager file loading and execution order.
			public List<ImportDirective> AllImports = new();
			public long FirstErrorStdOutSourceOrder = long.MaxValue;
			public Dictionary<string, ExportKind> Exports = new(StringComparer.OrdinalIgnoreCase);
			public HashSet<string> DirectVariables = new(StringComparer.OrdinalIgnoreCase);
			// Public inline names also reserve their CLR declarations against named imports; only callable/static members bind.
			public Dictionary<string, MemberBinding> InlineMembers;
			public Dictionary<string, MemberBinding> OwnBindings = new(StringComparer.OrdinalIgnoreCase);
			public Dictionary<string, ModuleImport> NamedBindings = new(StringComparer.OrdinalIgnoreCase);
			public Dictionary<string, MemberBinding> Bindings = new(StringComparer.OrdinalIgnoreCase);
			public HashSet<string> ExportNames = new(StringComparer.OrdinalIgnoreCase);
			// The compiled interface of a loaded host or cached source module, which is bound but never lowered.
			public CompiledModuleInterface Sealed;
			// The compiled module whose reopened sections this module holds, which it adds its declarations to.
			public ModuleInfo Extends;
		}

		// Resolves an `#import <name>` to a module file, mirroring AutoHotkey's FindModuleFileIndex: the importing file's
		// own directory is searched first, then each directory of the module search path in order. Within a directory the
		// candidates are tried as: <name> (an exact existing file), then <name>\__Init.ks/.ahk (when <name> is a
		// directory), then <name>.ks/.ahk. Returns the full path of the first match, or null.
		private string ResolveModuleFile(string modName, string localDir, ModuleGroup group)
		{
			if (string.IsNullOrEmpty(modName)) return null;

			// A module name may carry a subdirectory (`#import "Sub\Mod"`); both separators work on every platform.
			modName = ModulePaths.NormalizeSeparators(modName);
			if (modName.IsNamedPipe())
				return System.IO.Path.GetFullPath(modName);

			// The directory walk itself lives in SearchModulePath, shared with the `#CSharp "file.cs"` form; only
			// these candidates are specific to a module NAME.
			return SearchModulePath(localDir, group, dir => Keysharp.Internals.Scripting.ModulePaths.FileCandidates(dir, modName));
		}

		// Script declarations are implicitly exportable. Inline C# retains its explicit [Export] wildcard boundary.
		private void ScanExports(ModuleInfo m)
		{
			var assigned = new List<string>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var spellings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			// A declaration of a built-in variable names the built-in rather than declaring a variable of the module.
			void Declare(string name)
			{
				if (!IsBuiltinVariable(name))
				{
					m.Exports.TryAdd(name, ExportKind.Variable);
					m.DirectVariables.Add(name);
				}
			}
			void ScopeVariables(Stmt statement)
			{
				if (statement is ForStmt loop)
				{
					foreach (var name in loop.Vars)
						if (name != null) spellings.Add(name);
				}
				else if (statement is TryStmt attempt)
					foreach (var catcher in attempt.Catches)
						if (catcher.Var != null) spellings.Add(catcher.Var);
			}
			void Scan(Node node)
			{
				if (node == null) return;
				if (node is NameExpr { Name: not null } reference) spellings.Add(reference.Name);
				else if (node is FatArrowExpr { Name: not null } arrow)
					m.NamedArrowFunctions.Add(new FunctionDecl(arrow.Name, arrow.Params, arrow.BlockBody, arrow.BlockBody == null ? arrow.Body : null)
						{ Line = arrow.Line, Column = arrow.Column, File = arrow.File, Site = arrow.Site, Program = arrow.Program, BackCompat = arrow.BackCompat });
				foreach (var child in ScopeChildren(node)) Scan(child);
			}
			foreach (var s in m.Body)
			{
				switch (s)
				{
					case FunctionDecl f: m.Exports[f.Name] = ExportKind.Function; break;
					case ClassDecl c: m.Exports[c.Name] = ExportKind.Type; break;
					case DeclStmt d:
						foreach (var item in d.Items)
							if (DeclItemName(item) is { } declared) Declare(declared);
						CollectAssigned(d, assigned, seen);
						break;
					default: CollectAssigned(s, assigned, seen); break;
				}
				// Loop and catch declarations determine spelling before references in the same statement.
				VisitScope(s, ScopeVariables);
				Scan(s);
			}
			foreach (var function in m.NamedArrowFunctions) m.Exports[function.Name] = ExportKind.Function;
			foreach (var name in assigned) Declare(spellings.TryGetValue(name, out var spelling) ? spelling : name);
			// A global declaration in a function declares the module's variable as one at the top level does.
			foreach (var declaration in m.GlobalDeclarationStatements)
				foreach (var item in declaration.Items)
					if (DeclItemName(item) is { } name)
					{
						Declare(name);
						// As AutoHotkey's FindOrAddVar does while the script loads, before any import resolves.
						if (!IsBuiltinVariable(name)) m.GlobalDeclarations.Add(name);
					}
		}

		private IReadOnlyDictionary<string, ClassDeclarationSyntax> BuildMultiModule(ProgramNode prog, string name)
		{
			_mainGroup = new ModuleGroup { Path = MainScriptPath };
			_mainGroup.Root = new ModuleInfo { Name = "__Main", ClassName = "__Main", Group = _mainGroup, Dir = _includeDir, MainInclusion = AppendInclusions(prog) };
			if (MainScriptPath != null) _moduleFiles[System.IO.Path.GetFullPath(MainScriptPath)] = _mainGroup;
			var mods = PartitionModules(prog, _mainGroup);
			LoadProjectLibraries(prog, mods);
			LoadFileModules(mods);
			return LowerModules(mods);
		}

		/// <summary>Binds and lowers the modules a request loaded, its application's or an import's, and plans their units.</summary>
		private IReadOnlyDictionary<string, ClassDeclarationSyntax> LowerModules(List<ModuleInfo> mods)
		{
			ValidateModuleImports(mods);
			if (Diagnostics.Count > 0) return null;   // an imported module file failed to parse — surface that, not a later "module not found"
			// An enclosing module precedes the modules its class declares, so its exports and class name are known when one of
			// them is named. Modules one class declares differ in name, so their classes do.
			static bool DeclaresClass(ModuleInfo module, string type) =>
				module.Exports.Any(export => export.Value == ExportKind.Type && NameMangler.ClassType(export.Key) == type);
			foreach (var module in mods)
			{
				ScanExports(module);
				module.ClassName ??= NameMangler.ModuleClass(module.DeclaredName, type => DeclaresClass(module, type)
					|| module.Enclosing is { } enclosing && (type == enclosing.ClassName || DeclaresClass(enclosing, type)));
			}
			ImportReopenedNames(mods);
			if (Diagnostics.Count > 0) return null;
			foreach (var module in mods)
				module.WildcardBindings = [.. module.ModuleBindings.Where(import => NamedImports(import.Named).Any(item => item.Name == "*"))
					.OrderByDescending(Order)];

			// Imported files' top-level #Package directives aren't in prog.Body; the prescan deduplicates repeated nodes.
			foreach (var m in mods)
			{
				PrescanPackageDirectives(m.Body);
				PrescanCapabilityRequirements(m.Body);
				AssignCapabilityRequirements(m);
				// Attribute blocks to their declaring module.
				PrescanCSharpDirectives(m);
			}
			if (!PrepareInlineDeclarations(mods)) return null;
			foreach (var module in mods) RegisterInlineModuleMembers(module);
			BindModules(mods);
			CheckInlineClassBases(mods);
			if (Diagnostics.Count > 0) return null;
			_boundModules = mods;

			// Imported artifacts were loaded before this program, so their declarations register first.
			_declarationModules = ProjectDeclarationOrder(ApplySealedSchedules(), mods);
			// A file's initial module is named by its role: __Main for the application's file, the specifier for an import.
			foreach (var module in mods.Where(module => module == module.Group.Root))
				_moduleSourceNames.Add(new ModuleSourceName
				{ TypeName = ProgramTypePrefix + module.CodeName.Replace('.', '+'), Name = module.DeclaredName });

			PrepareUnits(mods);
			CreateSourceUnitPlan();
			if (LowerUnits(mods, ReusedUnits?.Invoke() ?? new Dictionary<int, LoweredUnit>()) is not { } moduleClasses) return null;
			ScheduleUnits();
			WarnUnusedModules(mods);
			// Inline C#'s errors follow every module's, as a program can be planned with them.
			LinkInlineSources();
			// A module taken from a compiled unit has no class: the unit holds its code.
			var enclosed = mods.ToLookup(module => module.Enclosing);
			ClassDeclarationSyntax WithNested(ModuleInfo module) => enclosed[module].Any()
				? moduleClasses[module].AddMembers([.. enclosed[module].Select(WithNested)]) : moduleClasses[module];
			return ModuleClasses = enclosed[null].Where(moduleClasses.ContainsKey)
				.ToDictionary(module => module.CodeName, module => WithOperators(module.CodeName, WithNested(module)), StringComparer.Ordinal);
		}

		/// <summary>The top-level module classes by code name, each holding its nested modules.</summary>
		internal IReadOnlyDictionary<string, ClassDeclarationSyntax> ModuleClasses { get; private set; }

		/// <summary>
		/// Adds the operator declarations of every class a top-level module class holds, in a class of their own so that
		/// reading them runs no module's type initializer. A unit's operator manifest collects them when it needs one.
		/// </summary>
		private ClassDeclarationSyntax WithOperators(string top, ClassDeclarationSyntax type)
		{
			var declarations = _operatorClasses.Where(entry => entry.Module == top || entry.Module.StartsWith(top + ".", StringComparison.Ordinal))
				.Select(entry => entry.Declaration).ToArray();
			if (declarations.Length == 0) return type;
			var array = SyntaxFactory.ArrayCreationExpression(SyntaxFactory.ArrayType(Ty("Keysharp.Runtime.OperatorDeclaration"),
					SyntaxFactory.SingletonList(SyntaxFactory.ArrayRankSpecifier(SyntaxFactory.SingletonSeparatedList<ExpressionSyntax>(SyntaxFactory.OmittedArraySizeExpression())))))
				.WithInitializer(SyntaxFactory.InitializerExpression(SyntaxKind.ArrayInitializerExpression, SyntaxFactory.SeparatedList(declarations)));
			return type.AddMembers(SyntaxFactory.ClassDeclaration(NameMangler.ScopeOperatorsClass)
				.AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword), StaticTok).AddMembers(
					SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(ArrayOf(Ty("Keysharp.Runtime.OperatorDeclaration")))
						.AddVariables(SyntaxFactory.VariableDeclarator(NameMangler.ScopeOperatorsField).WithInitializer(SyntaxFactory.EqualsValueClause(array))))
					.AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword), StaticTok, SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword))));
		}

		/// <summary>The "[file:]line:col: " prefix of a diagnostic about a node.</summary>
		private static string NodeAnchor(Node n) =>
			$"{(n.File != null ? System.IO.Path.GetFileName(n.File) + ":" : "")}{n.Line}:{n.Column}: ";

		/// <summary>
		/// The #App metadata as assembly attributes, which an artifact's bootstrap carries (A_Assembly* and file
		/// properties read them); a unit's image carries none.
		/// </summary>
		internal IEnumerable<(string Attr, string Value)> ApplicationAttributes()
		{
			if (_manifest.Title != null) yield return ("System.Reflection.AssemblyTitleAttribute", _manifest.Title);
			if (_manifest.Description != null) yield return ("System.Reflection.AssemblyDescriptionAttribute", _manifest.Description);
			if (_manifest.Configuration != null) yield return ("System.Reflection.AssemblyConfigurationAttribute", _manifest.Configuration);
			if (_manifest.Company != null) yield return ("System.Reflection.AssemblyCompanyAttribute", _manifest.Company);
			if (_manifest.Product != null) yield return ("System.Reflection.AssemblyProductAttribute", _manifest.Product);
			if (_manifest.Copyright != null) yield return ("System.Reflection.AssemblyCopyrightAttribute", _manifest.Copyright);
			if (_manifest.Trademark != null) yield return ("System.Reflection.AssemblyTrademarkAttribute", _manifest.Trademark);

			if (_manifest.Version != null)
			{
				yield return ("System.Reflection.AssemblyVersionAttribute", _manifest.Version);
				yield return ("System.Reflection.AssemblyFileVersionAttribute", _manifest.Version);   // A_AssemblyVersion reads FileVersion
			}
		}

		/// <summary>
		/// What starting this program as an application needs beyond its units: its launch data and how its startup
		/// routes errors. The compiler adds the application's name and resources.
		/// </summary>
		internal ApplicationMetadata Application => _projectSnapshot?.Libraries.Application ?? new()
		{
			IsSourceRun = _output == ScriptCompilationOutput.InMemory,
			IsStdin = _scriptPath == "*",
			ScriptPath = _output == ScriptCompilationOutput.InMemory ? _scriptPath : null,
			StartupName = _output == ScriptCompilationOutput.InMemory ? _startupName : null,
			Defines = [.. _defines ?? []],
			ErrorStdOut = _errorStdOutActive,
			CapabilityErrorStdOut = _capabilityErrorStdOut,
			LoadPackages = _packages.Count != 0,
			WarningMode = _warnDefaultMode,
		};

		private protected override void Diag(string msg)
		{
			_errorStdOutAtDiagnostic ??= _errorStdOutActive;
			Diagnostics.Add(msg);
		}

		// A diagnostic about a node of the module, which the module's first #ErrorStdOut routes when it is above the node.
		private void Diag(ModuleInfo module, Stmt at, string msg)
		{
			_errorStdOutAtDiagnostic ??= _errorStdOutActive || module.FirstErrorStdOutSourceOrder < Order(at);
			Diagnostics.Add(msg);
		}
	}
}
