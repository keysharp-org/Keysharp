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
	/// <summary>
	/// Code generation for one module, from its statements and its unit's surface and nothing else: it has no way to
	/// another module's syntax, to the binder or to the request, and one instance lowers one module once.
	///
	/// It builds Roslyn syntax directly with SyntaxFactory (no text
	/// round-trips), matching the conventions the Keysharp runtime expects (Script.Invoke /
	/// Script.&lt;Operator&gt; / Script.IfTest, FN_ methods, Func-bound fields). Reuses shared
	/// infrastructure (the builtin registry, runtime operator methods, CompilerHelper.Compile).
	///
	/// Everything is emitted fully-qualified, so no `using` directives are produced and the compiler
	/// binds the structural tree directly.
	///
	/// Identifier model: a name is one case-insensitive slot, and a function name is a
	/// variable holding the KeysharpFunc — so every global reference lowers to a single static field named
	/// by the resolved declaration's identifier. Locals (params + names assigned in a function) become hoisted
	/// method locals; names go through <see cref="NameMangler"/>.
	/// </summary>
	internal sealed partial class ModuleLowerer : LoweringSyntax
	{

		// Global slot table: script name -> emitted C# field identifier (keyword-escaped).
		private readonly Dictionary<string, string> _fields = new(StringComparer.OrdinalIgnoreCase);
		// A named fat arrow's self-reference resolves to its own function object.
		private readonly Dictionary<string, System.Func<ExpressionSyntax>> _inlineAliases = new(StringComparer.OrdinalIgnoreCase);
		private readonly List<MemberDeclarationSyntax> _fieldDecls = new();
		// The references NativeStringArguments makes for naked variables (see VariableRef).
		private readonly HashSet<Expr> _implicitRefs = new(ReferenceEqualityComparer.Instance);
		// Function statics are emitted beside their callable: module fields by default, class fields inside LowerClass.
		private List<MemberDeclarationSyntax> _staticFieldSink;
		private readonly Dictionary<string, string> _userFuncByLower = new(StringComparer.OrdinalIgnoreCase);
		// The same top-level functions, keeping their declarations so #Warn NamedArg can check a named argument
		// against the callee's parameter list.
		private readonly Dictionary<string, FunctionDecl> _userFuncDeclByLower = new(StringComparer.OrdinalIgnoreCase);
		// The same for classes, so a constructor call `MyClass(x: 1)` can be checked against __New's parameters.
		private readonly Dictionary<string, ClassDecl> _userClassDeclByLower = new(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, string> _userClassByLower = new(StringComparer.OrdinalIgnoreCase);
		private bool _inMethod;
		private string _currentClassBase;   // base type name of the class being lowered (for `super`)
		// Dotted C# path of the class currently being lowered (e.g. "Outer.Inner"), or null at module scope, which names
		// the type a static-local's field is declared in (see CurrentTypePath), as the field can repeat across classes.
		private string _currentClassPath;
		private string _currentClassUserPath;
		// The member names of the class being lowered, its enclosing classes and their bases that could hide a module
		// field's simple name (see ModuleField); null keeps every module field qualified. _classChainNames holds each
		// lowered class's own and inherited ones for the classes of its module that extend it.
		private HashSet<string> _classMemberNames;
		private readonly Dictionary<ClassDecl, HashSet<string>> _classChainNames = new(ReferenceEqualityComparer.Instance);
		private string _structTypeName;     // C# type name of the struct being lowered (for typed-field DefineProp)
		private string _currentThisFuncName;
		private bool _loweringParamDefault;
		private int _flowCounter;
		private int _staticInitCounter;

		// Enclosing-loop stack for break/continue with a level/label. Each loop gets an id (its KS_e<id> base) and the
		// labels naming it. NeedsNext/NeedsEnd record whether a targeted continue/break referenced this loop so we only
		// emit the (otherwise-unused) `_next`/`_end` labels when needed.
		private sealed class LoopFrame { public int Id; public List<string> Labels; public bool NeedsNext; public bool NeedsEnd; }
		private readonly List<LoopFrame> _loopFrames = new();
		// Functions and finally bodies can target only loops introduced within them.
		private int _loopBase;
		private List<string> _pendingLoopLabels;   // the labels naming the next loop (see LoopLabels)
		// The statements of the callable being lowered and its labels (see CallableLabels).
		private IReadOnlyList<Stmt> _callableStmts;
		private LabelTable _callableLabels;
		// The blocks open around the statement being lowered: a statement list, or a switch, whose case bodies share their
		// labels. A jump reaches the labels of the blocks from _blockBase, where the callable being lowered begins, and from
		// _finallyBlock, where the finally body it is in begins (-1 outside one).
		private readonly List<object> _openBlocks = new();
		private int _blockBase, _finallyBlock = -1;

		// A label of a callable, under the spelling it was declared with, and the block holding it.
		private sealed class ScriptLabel(string name, object block)
		{
			public readonly string Name = name;
			public readonly object Block = block;
			public bool Jumped;   // a goto names it, so it needs a C# label
		}

		private sealed class LabelTable
		{
			public readonly Dictionary<string, ScriptLabel> ByName = new(StringComparer.OrdinalIgnoreCase);
			public bool ComputedGoto;   // a goto whose label is computed can reach any label, so every one needs a C# label
		}
		// Null outside a scope whose body uses %name%, else whether its FuncScope (KS_scope) has a writer.
		private bool? _derefScope;
		private bool _derefReferences;
		private int _lambdaCounter;
		private readonly List<MemberDeclarationSyntax> _pendingLambdas = new();   // anonymous fat-arrow functions
		// The local functions of the current callable's fat arrows and nested functions, emitted at the end of its body.
		private List<StatementSyntax> _pendingScopeFuncs = new();
		// Local KeysharpFunc/Closure var declarations for NAMED nested functions, prepended to the scope body so the name is
		// bound before any (possibly forward-referenced) call — AHK hoists nested functions.
		private List<StatementSyntax> _pendingScopeClosureInits = new();
		private readonly HashSet<string> _functionFields = new(StringComparer.Ordinal);
		private readonly TypeSyntax[] _funcTypes = new TypeSyntax[17];
		// A parameter's default that LowerCallableBody lowered to a literal, which its declaration carries.
		private readonly Dictionary<Param, LiteralExpressionSyntax> _literalDefaults = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<FatArrowExpr, FunctionDecl> _arrowDecls = new(ReferenceEqualityComparer.Instance);   // see ArrowDecl
		private readonly HashSet<string> _emittedFuncImpls = new();   // guards against duplicate hoisted nested functions
		private readonly List<ImportWildcard> _moduleWildcards = new();
		private readonly HashSet<string> _moduleExplicitImports = new(StringComparer.OrdinalIgnoreCase);
		// The variables the module being lowered declares or assigns at its top level, and those a function in it declares
		// global. They are its own, so no wildcard import supplies them.
		private HashSet<string> _moduleOwnVars = new(StringComparer.OrdinalIgnoreCase);
		// Module-scope import aliases -> what each binds, for #Warn NamedArg, `extends` and writes to an import.
		private readonly Dictionary<string, ImportRef> _importMembers = new(StringComparer.OrdinalIgnoreCase);

		private readonly List<string> _classFieldIds = new();   // class slot fields — referenced at auto-exec start to force static init
		private HashSet<string> _inlineFuncNames;
		private Semver.SemVersion _moduleCompat = DefaultCompatibilityVersion;   // current module's mode
		private Semver.SemVersion _currentCompat = DefaultCompatibilityVersion;  // current scope's mode
		private readonly string _currentModuleClass;   // the path of the module class being lowered, as the surface names it, to qualify module-level
														 // field references from inside a (nested) class method (`Program.<Mod>.field`)
		// Hotkey/hotstring/remap support: callbacks in their declaring module and the DHHR list
		// (Directives/Hotkeys/Hotstrings/Remaps registration calls) emitted into that module's RegisterDeclarations.
		private readonly List<MemberDeclarationSyntax> _hotMembers = new();
		// The registrations of the module LowerProgramBody is lowering, which it returns in source order, as AutoHotkey's
		// directives and definitions take effect.
		private readonly List<(long SourceOrder, StatementSyntax Statement)> _dhhr = new();
		private void AddDhhr(Stmt source, StatementSyntax statement)
		{
			if (statement != null)
				_dhhr.Add((source.SourceOrder, statement));
		}
		private readonly HashSet<Type> _experimentalTypes = new();

		// Names provided at the module top-level. Keysharp resolves any bare name that isn't a local to a module-level
		// global field (see LowerName's EnsureGlobalField fallback), so a top-level-assigned name is readable from EVERY
		// nested scope — including class methods/properties, which do NOT inherit `outerProvided`. CheckReads consults
		// it for every scope so a read of such a global isn't a false "never assigned" positive (null when VarUnset off).
		private HashSet<string> _warnGlobalReadable;
		// The globals the module assigns, and the unset reads found, which are warned about once every assignment is known
		// (see AnalyzeWarnings). Unheld is a read of a name the reading function holds no variable of, and Global one worded
		// as a global's.
		private HashSet<string> _warnAssignedGlobals = new(StringComparer.OrdinalIgnoreCase);
		private List<(NameExpr Read, bool Unheld, bool Global)> _warnUnsetReads = new();
		// The function scope enclosing the one analyzed, for its assume-global mode and declared globals.
		private FunctionScope _warnScope;
		private int _hotCount;
		// The variables of the callable being lowered; null at module scope and in a class body.
		private FunctionScope _scope;
		// Lexical import frames, innermost last. A nested callable lowers while its enclosing frames remain on the
		// stack, so it sees their imports without capturing them. Module names use EnsureGlobalField instead.
		private readonly List<ImportScope> _importScopes = new();
		// All discovered modules, shared by module binding and lexical import scopes.
		// Whether a fat arrow or nested function is a closure is known only once the outermost callable is lowered, as a
		// function it refers to may be lowered later. Refs are the references to functions of enclosing callables, and Sites
		// the nodes emitted for the closures known at the time, by their annotations, rewritten then if those changed.
		private sealed class Settlement
		{
			public readonly List<FunctionRef> Refs = new();
			public readonly Dictionary<SyntaxAnnotation, SettleSite> Sites = new();
		}
		// A reference from From to Target, a function declared in Owner, which reads Owner's frame if Target is a closure.
		private readonly record struct FunctionRef(FunctionScope From, FunctionScope Owner, Func<FunctionScope> Target);
		// Changed tells whether the closures a node was emitted for differ once settled: Settle then rewrites it, and
		// otherwise Stands declares what the node as emitted relies on.
		private readonly record struct SettleSite(Func<bool> Changed, Func<SyntaxNode, SyntaxNode> Settle, Action Stands = null);
		private Settlement _settlement;
		private int _tempCounter;
		private List<string> _scopeTemps = new();   // object temps the current scope needs (declared at its top)
		private List<string> _scopeKeptTemps = new();   // those of them its keep-alive epilogue reads (see KeptStrPtrArgument)
		private List<(string Temp, bool Free)> _receiverTemps;   // the temporary receivers the full expression being lowered ends (see FullExpression)
		private readonly List<ParameterSyntax> _scratchPropertyAll = new ();
		private readonly List<ParameterSyntax> _scratchParameterList = new();
		private readonly ObjectStackPool<List<MemberDeclarationSyntax>> _scratchListMembers = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<MemberDeclarationSyntax>> _scratchListMembersDangerous = new(() => []);
		private readonly HashSet<SyntaxAnnotation> _scratchSettleStale = new();
		private readonly ObjectStackPool<HashSet<string>> _scratchCaseSensitiveHashStrings = new(() => new(StringComparer.OrdinalIgnoreCase), item => item.Clear());
		private readonly ObjectStackPool<HashSet<string>> _scratchCaseInsensitiveHashStrings = new(() => new(StringComparer.OrdinalIgnoreCase), item => item.Clear());
		private readonly ObjectStackPool<List<string>> _scratchListStrings = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<(string Temp, bool Free)>> _scratchReceiverTemps = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<Settlement> _scratchLowerCallableBodySettlements = new(() => new(), item =>
		{
			item.Refs.Clear();
			item.Sites.Clear();
		});
		private readonly ObjectStackPool<List<StatementSyntax>> _scratchLowerStmtListStatementsDangerous = new(() => []);
		private readonly ObjectStackPool<List<ExpressionSyntax>> _scratchLowerArgsExpressionsDangerous = new(() => []);
		private readonly ObjectStackPool<List<StatementSyntax>> _scratchListStatements = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<SwitchSectionSyntax>> _scratchListSwitchSections = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<SwitchLabelSyntax>> _scratchListSwitchLabels = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<ScopeVar>> _scratchLowerCallableBodyDeclared = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<ImportDirective>> _scratchListImports = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<ExpressionSyntax>> _scratchListExpressions = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<CatchClauseSyntax>> _scratchListCatchClauses = new(() => [], item => item.Clear());
		private readonly ObjectStackPool<List<Stmt>> _scratchListStmts = new(() => [], item => item.Clear());

		private string NewTemp(bool hoist = true) { var n = "KS_temp" + (++_tempCounter); if (hoist) _scopeTemps.Add(n); return n; }

		// Evaluate the target once. An explicit ? permits its final access to be unset;
		// a propagated unset only skips the remaining access and its arguments.
		private ExpressionSyntax NullCondWrap(Expr target, System.Func<ExpressionSyntax, ExpressionSyntax> access, bool maybe = false, bool retain = false, bool free = false)
		{
			var t = NewTemp(!(retain || free));
			var value = LowerExpr(target);
			var result = Op("MultiStatement",
				Assign(Id(t), maybe ? RewriteToOrNull(value, throughChain: target is MemberExpr or DynMemberExpr or IndexExpr or CallExpr) : value),
				SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(
					SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, Id(t), Null),
					Null,
					access(Id(t)))));
			if (retain || free) _receiverTemps.Add((t, free));
			return result;
		}

		// `obj.%name%` in a chain that may yield unset. Either the target or the name can short-circuit the access, the
		// way `%name?%` does, and the target is still evaluated before the name. [v2.1-alpha.34+]
		private ExpressionSyntax DynMemberWrap(DynMemberExpr member, System.Func<ExpressionSyntax, ExpressionSyntax, ExpressionSyntax> access)
		{
			ExpressionSyntax WithName(ExpressionSyntax target) => MayYieldUnset(member.NameExpr)
				? NullCondWrap(member.NameExpr, name => access(target, name))
				: access(target, LowerExpr(member.NameExpr));

			if (member.NullConditional || MayYieldUnset(member.Target))
				return NullCondWrap(member.Target, WithName, member.NullConditional);

			var t = NewTemp();
			return Op("MultiStatement", Assign(Id(t), LowerExpr(member.Target)), WithName(Id(t)));
		}

		private ExpressionSyntax PropagateBinary(BinaryExpr binary, string method)
		{
			var left = NewTemp();
			var right = NewTemp();
			var operation = Op(method, Id(left), Id(right));
			var rightPart = Op("MultiStatement",
				Assign(Id(right), LowerExpr(binary.Right)),
				SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(
					SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, Id(right), Null),
					Null, operation)));
			return Op("MultiStatement",
				Assign(Id(left), LowerExpr(binary.Left)),
				SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(
					SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, Id(left), Null),
					Null, rightPart)));
		}

		private ExpressionSyntax PropagateUnary(Expr operand, System.Func<ExpressionSyntax, ExpressionSyntax> operation) =>
			NullCondWrap(operand, operation);

		// The value of a whole-module import, which is the module's one object: the built-in AHK module's is the Ahk
		// meta-object. All derive from Module and implement IMetaObject, so member access and method calls dispatch through
		// Get/Call, which a Statics class singleton would not.
		private ExpressionSyntax ModuleObjectExpr(ModuleSource source) => BuiltinModuleType(source) is { } type ? BindMember(type)
			: Inv(Access("Keysharp.Builtins.Misc.ModuleObject"), SyntaxFactory.TypeOfExpression(Ty(ModuleOwner(source.Script))));

		// The run-time type answering for a built-in module, or null for a script's. A script's own #Module AHK adds to the
		// built-in one, whose object stays the Ahk meta-object.

		// A built-in member as an expression: a method as a Func, a class as its singleton, a nested module as the module
		// object, a property as an access. A function or module object read from a function body goes through BuiltinFieldRef.
		private ExpressionSyntax BindMember(System.Reflection.MemberInfo member)
		{
			switch (member)
			{
				case System.Reflection.MethodInfo method:
					TrackRuntimeComponent(method);
					return FuncBind(method.DeclaringType.FullName.Replace('+', '.') + "." + method.Name);
				case Type type:
					// The AHK object of code with a custom #Module AHK names that module, so it keeps answering for it after
					// it leaves the unit.
					if (type == typeof(Keysharp.Runtime.Ahk) && _ahkModule != null)
						return Inv(Access("Keysharp.Builtins.Misc.AhkModuleObject"), SyntaxFactory.TypeOfExpression(Ty(ModuleOwner(_ahkModule))));
					if (Script.IsModule(type))
						return Inv(Access("Keysharp.Builtins.Misc.ModuleObject"), SyntaxFactory.TypeOfExpression(Ty(type.FullName.Replace('+', '.'))));
					if (type.IsDefined(typeof(ExperimentalAttribute), false))
						_ = _experimentalTypes.Add(type);
					return TypeSingleton(type.FullName.Replace('+', '.'));
				case System.Reflection.PropertyInfo prop:
					return Access(prop.DeclaringType.FullName.Replace('+', '.') + "." + prop.Name);
				default:
					return null;
			}
		}

		private static NameTarget BuiltinTarget(System.Reflection.MemberInfo member) => member == null ? null
			: new(Builtin: member, Type: member is Type type && !Script.IsModule(type) ? type.FullName.Replace('+', '.') : null);

		private NameTarget OwnClass(string lower) =>
			_userClassDeclByLower.TryGetValue(lower, out var cd) ? new(Decl: cd, Type: _userClassByLower[lower]) : null;

		// The declaration or built-in a bare name binds to where it is referenced, as Bind and ResolveModuleName resolve it.
		private NameTarget ResolveTarget(string lower)
		{
			var binding = Bind(lower);

			if (binding.Kind == NameKind.ScopedImport)
				return binding.Import.Target != null ? BindingTarget(binding.Import.Target) : ModuleTarget(binding.Import.Bound.Source, binding.Import.Bound.Member);

			if (binding.Kind == NameKind.RenamedClass)
				return BuiltinTarget(binding.Builtin);

			if (binding.Kind != NameKind.ModuleField)
				return null;
			if (ImportedTarget(lower) is { Inline: true } inline) return BindingTarget(inline);

			var name = ResolveModuleName(lower);
			return name.Function != null ? _userFuncDeclByLower.TryGetValue(lower, out var fd) ? new(Decl: fd) : null
				: name.Class != null ? OwnClass(lower)
				: name.Import is { } ? BindingTarget(ImportedTarget(lower))
				: BuiltinTarget(name.Builtin);
		}

		// What `member` of a module names, or the module object when member is null. A custom `#Module AHK` export,
		// a variable included, wins over the built-in of the same name, as it does when imported.
		private NameTarget ModuleTarget(ModuleSource source, string member) => member != null ? BindingTarget(ResolveMemberBinding(source, member))
			: BuiltinModuleType(source) is { } type ? BuiltinTarget(type) : new(source.Script);

		private NameTarget BindingTarget(MemberBinding target) => target == null ? null
			: target.Builtin != null ? BuiltinTarget(target.Builtin)
			: target.Kind == ExportK.Module ? ModuleTarget(target.ImportedModule, null)
			: target.Class is { } shape ? new(target.Module, OwnClassDeclaration(target), Type: shape.Type, Class: shape)
			: target.Function is { } function ? new(target.Module, Function: function) : null;
		// The declaration a target of this module's own is, as through an import of itself.
		private ClassDecl OwnClassDeclaration(MemberBinding target) => target.Module == _module && !target.Inline
			? _userClassDeclByLower.GetValueOrDefault(target.Name) : null;

		// A member of what a name resolves to: a nested class of a class, or a member of a module object.
		private NameTarget MemberTarget(NameTarget target, string name) => target switch
		{
			{ Decl: ClassDecl cd } => cd.Nested.FirstOrDefault(n => StringComparer.OrdinalIgnoreCase.Equals(n.Name, name)) is { } nested
				? target with { Decl = nested, Type = target.Type + "." + NameMangler.ClassType(nested.Name) }
				// A class its inline C# adds, as a compiled import finds it in the image.
				: InlineNestedClass((cd.CSharpBlocks ?? []).SelectMany(block => Parsed(block).Members), name) is { } inline
				? target with { Decl = null, InlineDeclaration = inline, Type = target.Type + "." + inline.Identifier.Text } : null,
			{ InlineDeclaration: TypeDeclarationSyntax inline } => InlineNestedClass(inline.Members, name) is { } nested
				? target with { InlineDeclaration = nested, Type = target.Type + "." + nested.Identifier.Text } : null,
			{ Class: { } shape } => NestedShape(shape, name) is { } nested
				? new NameTarget(target.Module, Type: nested.Type, Class: nested) : null,
			{ Module: { } m, Decl: null, InlineDeclaration: null, Function: null or { IsCompiled: true } } => BindingTarget(ResolveMemberBinding(new(m), name)),
			{ Builtin: Type type } when type == typeof(Keysharp.Runtime.Ahk) => BindingTarget(ResolveMemberBinding(AhkSource, name)),
			{ Builtin: Type type } when Script.IsModule(type) => BuiltinTarget(FindModuleMember(type, name)),
			{ Builtin: Type type } => BuiltinTarget(type.GetNestedTypes(System.Reflection.BindingFlags.Public).FirstOrDefault(n =>
				typeof(Keysharp.Builtins.Any).IsAssignableFrom(n) && !n.IsDefined(typeof(PublicHiddenFromUser), false) && NamedAs(n, name))),
			_ => null
		};

		private SurfaceClass NestedShape(SurfaceClass shape, string name)
		{
			foreach (var nested in shape.Nested)
				if (StringComparer.OrdinalIgnoreCase.Equals(nested.Name, name)) return nested;
			_view.RequireMentioned(name);
			return null;
		}

		private TypeDeclarationSyntax InlineNestedClass(IEnumerable<MemberDeclarationSyntax> members, string name) =>
			members.OfType<TypeDeclarationSyntax>().FirstOrDefault(n => IsScriptVisible(n) && InlineFacts(n) is { ScriptClass: true, Hidden: false }
				&& StringComparer.OrdinalIgnoreCase.Equals(InlineDeclaredName(n, n.Identifier.ValueText), name));

		// Registers declarations and lowers a module's members, auto-execute statements and declarations (its directives
		// and definitions in source order) after imports are bound.
		private (List<MemberDeclarationSyntax> members, List<StatementSyntax> auto, List<StatementSyntax> declarations) LowerProgramBody()
		{
			// A definition anywhere in the body, nested in a block too, adds its registration through AddDhhr.
			_dhhr.Clear();
			// Declaration settings are a file's own. Only the main script's modules can be opened from another file and it is
			// parsed first, so the owning file's declarations precede these calls and each other file's follow its call.
			foreach (var opening in _fileOpenings)
				AddDhhr(opening, CallStmt("Keysharp.Runtime.Keyboard.HotkeyDefinition.BeginFileDeclarations"));
			var body = _body;
			var moduleArrows = RegisterDeclarations(body);
			foreach (var lower in _userFuncByLower.Keys)
				EnsureGlobalField(lower);
			// A variable the module declares is its own even where nothing assigns it, so a dynamic reference finds it.
			foreach (var name in _moduleOwnVars)
				EnsureGlobalField(name);

			// #Warn: run the analysis over the whole module, every category, as the program's policy selects from what it finds
			// and never changes the code. The user funcs/classes are registered by now.
			AnalyzeWarnings(body);

			var members = new List<MemberDeclarationSyntax>();
			var auto = new List<StatementSyntax>();
			// Each module needs its own auto-execute local functions and closures.
			_pendingScopeFuncs = new();
			_pendingScopeClosureInits = new();
			(_blockBase, _finallyBlock) = (_openBlocks.Count, -1);
			_openBlocks.Add(body);
			(_callableStmts, _callableLabels) = (body, null);
			foreach (var fd in moduleArrows)
				if (_userFuncDeclByLower.GetValueOrDefault(fd.Name) == fd && _emittedFuncImpls.Add(NameMangler.FunctionMethod(fd.Name)))
					members.Add(LowerFunction(fd));
			var startup = new List<StatementSyntax>();
			foreach (var directive in body.OfType<StartupDirective>())
				AddStmt(startup, new ExpressionStmt(directive.Value) { Line = directive.Line, Column = directive.Column, File = directive.File, Site = directive.Site });
			if (startup.Count > 0)
			{
				CompleteModuleBody(startup);
				members.Add(ObjMethod(NameMangler.StartupMethod, EmptyParams(), ModuleBody(startup)));
				_result.HasStartup = true;
				_scopeTemps.Clear();
				_scopeKeptTemps.Clear();
				_pendingScopeFuncs.Clear();
			}
			var registrationDirectives = _bodyDirectives;
			var activeErrorStdOut = _errorStdOutActive;
			var errorStdOutBeforeDirective = activeErrorStdOut;
			foreach (var directive in registrationDirectives.OrderBy(directive => directive.SourceOrder))
			{
				var directiveName = System.Text.Ascii.IsValid(directive.Name) ? directive.Name.ToLowerInvariant() : directive.Name;
				if (directiveName == "errorstdout")
				{
					errorStdOutBeforeDirective = true;
					AddDhhr(directive, ExprStmt(Assign(Access("MainScript.ErrorStdOut"), BoolLit(true))));
					continue;
				}
				if (!IsLoadTimeDirective(directiveName))
					continue;
				_errorStdOutActive = errorStdOutBeforeDirective;
				switch (directiveName)
				{
					case "hotstring": LowerHotstringDirective(directive); break;
					case "hotif": LowerHotIf(directive); break;
					default: AddDhhr(directive, LowerDirective(directive)); break;
				}
			}
			_errorStdOutActive = activeErrorStdOut;
			for (int i = 0; i < body.Count; i++)
			{
				var s = body[i];
				if (s is FunctionDecl fd) { _emittedFuncImpls.Add(NameMangler.FunctionMethod(fd.Name)); members.Add(LowerFunction(fd)); }
				else if (s is ClassDecl cd)
				{
					members.Add(LowerClass(cd));
					// AHK initializes a class when execution reaches its declaration — model that by referencing the
					// class slot at that point in the auto-exec, which triggers the lazy Statics[typeof(Class)] init.
					// Where execution cannot reach the declaration, the class initializes on first use, as in AHK.
					if (!cd.InitializesAtSite && !EndPointUnreachable(auto))
					{
						auto.Add(Stamp(cd));
						auto.Add(ExprStmt(Op("MultiStatement", Id(_fields[cd.Name]))));
					}
				}
				else if (s is HotkeyDef hk) LowerHotkey(hk);
				else if (s is HotstringDef hs) LowerHotstring(hs);
				else if (s is RemapDef rm) LowerRemap(rm);
				else
				{
					_pendingLoopLabels = LoopLabels(body, i);
					AddStmt(auto, s);
				}
			}
			_currentCompat = _moduleCompat;
			_openBlocks.RemoveAt(_openBlocks.Count - 1);
			CompleteModuleBody(auto);
			// A directive retains its position before a definition sharing its source position.
			var declarations = _dhhr.OrderBy(item => item.SourceOrder).Select(item => item.Statement).ToList();
			_dhhr.Clear();
			return (members, auto, declarations);
		}

		// Gives each function and class of the module its name, and returns the named arrows at its top level.
		private List<FunctionDecl> RegisterDeclarations(List<Stmt> body)
		{
			foreach (var s in body)
			{
				// Named hotkey and hotstring callbacks are module functions too.
				var fd = s as FunctionDecl ?? (s as HotkeyDef)?.Func ?? (s as HotstringDef)?.Func;
				if (fd != null)
				{
					// Inline exports were registered first, so report this collision from the script side.
					if (_inlineFuncNames?.Contains(fd.Name) == true)
						Diag($"'{fd.Name}' is declared both as a script function and as a public method in a #CSharp block; rename one of them");

					var lower = fd.Name;
					if (!_userFuncByLower.TryAdd(lower, fd.Name) || _userClassDeclByLower.ContainsKey(lower))
						Diag($"{NodeAnchor(fd)}This function declaration conflicts with an existing declaration: {fd.Name}");
					else _userFuncDeclByLower[lower] = fd;
				}
				else if (s is ClassDecl cd) { RegisterClass(cd); }
			}
			var moduleArrows = NamedArrows(body, null);
			foreach (var fd in moduleArrows)
			{
				var lower = fd.Name;

				if (_userFuncByLower.ContainsKey(lower) || _userClassDeclByLower.ContainsKey(lower))
					Diag($"{NodeAnchor(fd)}This function declaration conflicts with an existing {(_userFuncByLower.ContainsKey(lower) ? "Func" : "Class")}: {fd.Name}");
				else
					(_userFuncByLower[lower], _userFuncDeclByLower[lower]) = (fd.Name, fd);
			}
			return moduleArrows;
		}

		private void CompleteModuleBody(List<StatementSyntax> body)
		{
			WrapBodyWithKeepAlive(body, [], _scopeKeptTemps, 0, body.Count);
			for (int i = _scopeTemps.Count - 1; i >= 0; i--) body.Insert(0, DeclLocal(ObjType, _scopeTemps[i], Null));
			body.AddRange(_pendingScopeFuncs);
		}

		// AutoHotkey refuses to load a script whose version requirement the running version does not meet.
		private void ReportUnmetRequirement(string requirement, Node at)
		{
			var words = (requirement ?? "").Split([' ', '\t'], System.StringSplitOptions.RemoveEmptyEntries);
			var product = words.Length > 0 ? words[0] : "";
			if (product.Equals("capability", System.StringComparison.OrdinalIgnoreCase) || product.Equals("capabilities", System.StringComparison.OrdinalIgnoreCase))
				return;
			var version = product.Equals("AutoHotkey", System.StringComparison.OrdinalIgnoreCase) ? Keysharp.Builtins.Accessors.A_AhkVersion
				: product.Equals("Keysharp", System.StringComparison.OrdinalIgnoreCase) ? Keysharp.Builtins.Ks.A_KsVersion
				: null;
			if (version == null || !Keysharp.Runtime.CompatibilityVersions.MeetsRequirement(version, words.AsSpan(1)))
				Diag($"{NodeAnchor(at)}This script requires {requirement?.Trim()}. Current interpreter: Keysharp v{Keysharp.Builtins.Ks.A_KsVersion} "
					+ $"(AutoHotkey v{Keysharp.Builtins.Accessors.A_AhkVersion}) {Keysharp.Runtime.CompatibilityVersions.ProcessBitness}.");
		}

		// The default/implicit return value for the current scope: unset (null) under v2.1+, "" under v2.0.
		private ExpressionSyntax DefaultReturnExpr() =>
			Keysharp.Runtime.Script.ReturnsUnsetByDefault(_currentCompat) ? Null : Str("");

		// A [CompatibilityMode] attribute list, emitted on a member only when its mode differs from the module's.
		private AttributeListSyntax[] CompatAttr() =>
			_currentCompat.CompareSortOrderTo(_moduleCompat) != 0
				? new[] { Attr("Keysharp.Runtime.CompatibilityMode", Str(_currentCompat.ToString())) }
				: System.Array.Empty<AttributeListSyntax>();

		// ---- scoped (function/class) import frames ----

		// One resolved import name: a lazily materialised inline expression, so a name referenced N times reuses the same
		// inline shape without a declaration, which a write assigns unless what it binds is a constant, a load-time
		// diagnostic.
		private sealed class ImportBinding
		{
			public System.Func<ExpressionSyntax> Read;
			public System.Func<ExpressionSyntax, ExpressionSyntax> Write;
			public MemberBinding Target;
			public ImportRef Bound;   // what the name binds, for #Warn NamedArg, `extends` and writes
			public ImportDirective Directive;
			public bool Writable => Bound.Constant == null;
		}

		// A `{ * }` wildcard source in a scope, resolved per referenced name in NameRef (last-added wins).
		private sealed class ImportWildcard
		{
			public long SourceOrder;
			public ModuleSource Source;
			public Dictionary<string, ImportBinding> Hits = new(StringComparer.OrdinalIgnoreCase);
		}

		// A lexical import scope (one class body or one callable body): explicit alias bindings plus wildcard sources.
		private sealed class ImportScope
		{
			public FunctionScope Owner;
			public Dictionary<string, ImportBinding> Named = new(StringComparer.OrdinalIgnoreCase);
			public List<ImportWildcard> Wildcards = new();
		}

		private ImportWildcard MakeWildcard(ImportDirective directive) =>
			new() { SourceOrder = directive.SourceOrder, Source = ImportSource(directive) };

		private void RecordModuleImport(ImportDirective directive)
		{
			if (directive.BindingName != null) _moduleExplicitImports.Add(directive.BindingName);
			foreach (var (name, alias) in NamedImports(directive.Named))
				if (name == "*") _moduleWildcards.Add(MakeWildcard(directive));
				else _moduleExplicitImports.Add(alias);
		}

		// Where a variable a function scope holds lives: a C# local, a by-ref parameter's VarRef, a static's SL_ field, a
		// module field, or the local a nested function is bound to.
		private enum VarStorage : byte { None, Local, ByRef, Static, Global, Closure }

		// Field is the SL_ field of a Static.
		private readonly record struct ScopeVar(string Key, VarStorage Storage, FunctionScope Owner, string Field = null);

		// The variables of one callable, searched outward through the callables enclosing a closure as FindUpVar does.
		private sealed class FunctionScope(FunctionScope parent, bool isStatic = false)
		{
			public readonly Dictionary<string, LocalStorage> Variables = new(StringComparer.OrdinalIgnoreCase);
			public readonly FunctionScope Parent = parent;   // the enclosing callable of a fat arrow or nested function
			public FunctionScope Root => Parent?.Root ?? this;
			public readonly bool IsStatic = isStatic;        // a `static` nested function
			public bool AssumeGlobal;
			// Inner marks a fat arrow or nested function, lowered to the C# local function Impl. It Captures when it or a
			// callable within it reads an enclosing callable's frame, which makes it a closure; otherwise its function
			// object is kept in the static Field.
			public bool Inner, Captures;
			public string Impl, Field;
			// The scopes of the nested functions it declares, by name.
			public Dictionary<string, FunctionScope> Functions;
			// The enclosing callables' locals and nested functions it or a callable within it names, which are all of theirs
			// a dynamic reference reaches, as in AutoHotkey.
			public HashSet<string> UpVars;

			public bool Reaches(ScopeVar v) => v.Owner == this || v.Storage is VarStorage.Static or VarStorage.Global || UpVars?.Contains(v.Key) == true;
			// Locals holds the parameters and every other local; ByRef is the by-ref parameters.
			public readonly HashSet<string> ByRef = new(StringComparer.OrdinalIgnoreCase), ExplicitLocals = new(StringComparer.OrdinalIgnoreCase),
				Locals = new(StringComparer.OrdinalIgnoreCase), Globals = new(StringComparer.OrdinalIgnoreCase), Closures = new(StringComparer.OrdinalIgnoreCase);
			public readonly Dictionary<string, string> Statics = new(StringComparer.OrdinalIgnoreCase);   // name -> SL_ field
			// How each variable the callable holds is declared, which an error about it says.
			public readonly Dictionary<string, VarKind> Kinds = new(StringComparer.OrdinalIgnoreCase);
			// A bare `global` of the callable's own, which hides the enclosing callables' variables, as FindUpVar does.
			public bool DeclaresGlobal;
			// The source a variable's declared spelling is read from: the parameters, the nested functions and the body.
			public List<Param> Params;
			// The callable's [Labels] attribute, for its declaration (see LabelsAttribute).
			public AttributeListSyntax[] Labels = [];
			public readonly List<FunctionDecl> Nested = new();
			public List<Stmt> Body;
			public Expr Arrow;
			public bool HasDeref, HasDerefWrite, HasDerefReference, HasListVars, HasRegex;
			private HashSet<string> spellings;

			// The nearest variable of that name. A static nested function sees no enclosing local, which still hides the name
			// further out.
			public ScopeVar Find(string lower)
			{
				var crossedStatic = false;

				for (var s = this; s != null; s = s.Parent)
				{
					if (crossedStatic && s.Locals.Contains(lower))
						return default;

					if (s.Own(lower) is { Storage: not VarStorage.None } v)
						return v;

					if (s.DeclaresGlobal)
						break;

					crossedStatic |= s.IsStatic;
				}

				return default;
			}

			// Every variable Find reaches, once each, nearest scope first.
			public IEnumerable<ScopeVar> Visible()
			{
				var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				var crossedStatic = false;

				for (var s = this; s != null; s = s.Parent)
				{
					foreach (var key in s.Locals)
						if (seen.Add(key) && !crossedStatic)
							yield return s.Own(key);

					foreach (var key in s.Statics.Keys.Concat(s.Globals).Concat(s.Closures))
						if (seen.Add(key))
							yield return s.Own(key);

					if (s.DeclaresGlobal)
						yield break;

					crossedStatic |= s.IsStatic;
				}
			}

			public ScopeVar Own(string name) =>
				ByRef.TryGetValue(name, out var key) ? new(key, VarStorage.ByRef, this)
				: Statics.TryGetValue(name, out var field) ? new(name, VarStorage.Static, this, field)
				: Globals.TryGetValue(name, out key) ? new(key, VarStorage.Global, this)
				: Locals.TryGetValue(name, out key) ? new(key, VarStorage.Local, this)
				: Closures.TryGetValue(name, out key) ? new(key, VarStorage.Closure, this)
				: default;

			// Whether this or an enclosing callable has a C# local of that name, which a module field must be qualified past.
			public bool DeclaresCsLocal(string lower)
			{
				for (var s = this; s != null; s = s.Parent)
					if (s.Locals.Contains(lower) || s.Closures.Contains(lower))
						return true;

				return false;
			}

			// The spelling a variable is declared by, as AutoHotkey names it: a parameter's or nested function's, else its
			// first in the body.
			public string Spelling(string lower)
			{
				if (spellings == null)
				{
					spellings = new(StringComparer.OrdinalIgnoreCase);

					foreach (var name in (Params ?? []).Select(p => p.Name).Concat(Nested.Select(fd => fd.Name)))
						spellings.Add(name);

					CollectSpellings(Body, Arrow, spellings);
				}

				return spellings.TryGetValue(lower, out var spelling) ? spelling : lower;
			}
		}

		// Builds a scope frame from the `#import` directives written directly in a class or callable body. Explicit
		// names bind eagerly (no declarations — just inline-expression factories); wildcards are recorded for on-demand
		// resolution in NameRef. Module-not-found / no-such-member are diagnosed here with the directive's position,
		// keeping validation eager even though binding is lazy. Returns null when the frame would be empty.
		private ImportScope BuildImportScope(IEnumerable<ImportDirective> imports)
		{
			ImportScope scope = null;
			ImportScope Frame() => scope ??= new ImportScope();
			void Add(string name, ImportBinding binding, ImportDirective directive)
			{
				var frame = Frame();
				binding.Directive = directive;
				if (frame.Named.TryGetValue(name, out var existing))
				{
					if (!SameImport(existing.Bound, binding.Bound))
						Diag($"{NodeAnchor(directive)}This import declaration conflicts with an existing import: {name}");
					return;
				}
				frame.Named.Add(name, binding);
			}
			foreach (var im in imports)
			{
				if (im.IsNameless) continue;
				var (modName, source) = (im.Module, ImportSource(im));
				if (source == null)
				{
					Diag($"{NodeAnchor(im)}#Import: module not found: {modName}");
					continue;
				}
				// A built-in module's object is cached in a field.
				ExpressionSyntax ModuleObj() => BuiltinModuleType(source) is { } type ? BuiltinFieldRef(type) : ModuleObjectExpr(source);

				// Each name keeps the spelling it is imported by.
				if (im.BindingName is { } bound)
					Add(bound, ModuleObjectBinding(source, bound, ModuleObj), im);
				// Named `{ a, b as c, * }`.
				if (im.Named != null)
				{
					foreach (var (impName, impAlias) in NamedImports(im.Named))
					{
						if (impName == "*") { Frame().Wildcards.Add(MakeWildcard(im)); continue; }
						var b = ScopedMemberBinding(modName, impName, im);
						if (b != null)
						{
							b.Bound = b.Bound with { Name = impAlias };
							Add(impAlias, b, im);
						}
					}
				}
			}
			return scope;
		}

		private static ImportBinding ModuleObjectBinding(ModuleSource module, string alias, System.Func<ExpressionSyntax> read) =>
			new() { Read = read, Bound = new(module, null, "Module", alias) };

		// The binding for one explicit member of a module in a scope, or null (with a diagnostic) when the module has no
		// such member. Script variable exports and built-in properties with public setters are writable (write-through
		// to the source field/property); functions, types, read-only properties and module objects remain read-only, with
		// assignment diagnosed later in LowerAssign.
		private ImportBinding ScopedMemberBinding(string modName, string member, ImportDirective im)
		{
			var binding = ResolvedImportBinding(ImportSource(im), member, member, im);
			if (binding == null && !ModuleNames.IsAhk(modName))
				Diag($"{NodeAnchor(im)}#Import: module '{modName}' has no exported member named '{member}'");
			return binding;
		}

		// Resolves `lower` against the scope frames' EXPLICIT bindings, innermost-first. Explicit imports shadow module
		// globals and built-in class-name aliases (but not locals/params/statics, checked earlier in NameRef).
		private bool TryScopedExplicit(string lower, out ImportBinding binding)
		{
			for (int i = _importScopes.Count - 1; i >= 0; i--)
				if (_importScopes[i].Named.TryGetValue(lower, out binding)) return true;
			binding = null;
			return false;
		}

		// As AutoHotkey searches them, the innermost scope's wildcard imports come first and the module's last, each scope's
		// newest first, so an inner import has precedence wherever an outer one is written.
		private IEnumerable<ImportWildcard> ScopedWildcards()
		{
			for (var i = _importScopes.Count - 1; i >= 0; i--)
				foreach (var wildcard in _importScopes[i].Wildcards.OrderByDescending(w => w.SourceOrder)) yield return wildcard;
			foreach (var wildcard in _moduleWildcards.OrderByDescending(w => w.SourceOrder)) yield return wildcard;
		}

		private bool CanWildcardImport(string lower) => !lower.StartsWith('_') && !_moduleOwnVars.Contains(lower)
			&& !_moduleExplicitImports.Contains(lower) && !_userFuncByLower.ContainsKey(lower) && !_userClassByLower.ContainsKey(lower)
			&& !OwnsBinding(lower);

		private bool TryScopedWildcard(string lower, out ImportBinding binding)
		{
			binding = null;
			if (!CanWildcardImport(lower)) return false;
			foreach (var wc in ScopedWildcards())
			{
				if (wc.Hits.TryGetValue(lower, out binding)) return true;
				var b = WildcardSupplies(wc.Source, lower) ? ResolvedImportBinding(wc.Source, lower, lower) : null;
				if (b != null) { wc.Hits[lower] = b; binding = b; return true; }
			}
			return false;
		}

		// The names a set of `#import` directives makes visible in a scope, added to the #Warn VarUnset "readable" set so
		// a reference to an imported function/type/variable is not flagged "never assigned". Deliberately generous (a
		// wildcard contributes every exportable member name) — over-providing only suppresses a warning, never adds one.
		// Emits NO diagnostics (unlike BuildImportScope), so the warn pre-pass doesn't double-report module errors.
		private void AddImportProvidedNames(IEnumerable<ImportDirective> imports, HashSet<string> into)
		{
			foreach (var im in imports)
			{
				if (im.IsNameless) continue;
				if (im.BindingName != null) into.Add(im.BindingName);
				var source = ImportSource(im);
				foreach (var (name, importAlias) in NamedImports(im.Named))
				{
					if (name != "*") into.Add(importAlias);
					else if (source?.Script != null) { foreach (var k in MentionedExports(source)) if (!k.StartsWith('_')) into.Add(k); }
					// An AHK `{ * }` provides every global, which never warn already.
					else if (source?.IsAhk == false && source.BuiltinType != null) foreach (var nm in BuiltinMemberNames(source.BuiltinType)) into.Add(nm);
				}
			}
		}

		private bool IsScopeVariable(string lower) => _scope != null && _scope.Find(lower).Storage != VarStorage.None;

		// What a module name resolves to: the first of a function, class or import the module binds, a variable it
		// declares, a global built-in function or class, and a member a `{ * }` import of a built-in module supplies.
		private readonly record struct ModuleName(string Function = null, ClassDecl Class = null, ImportRef? Import = null, string Variable = null,
			System.Reflection.MemberInfo Global = null)
		{
			public System.Reflection.MemberInfo Builtin => Global;
		}

		private ModuleName ResolveModuleName(string lower) =>
			_userFuncByLower.TryGetValue(lower, out var func) ? new(Function: func)
			: _userClassDeclByLower.TryGetValue(lower, out var cls) ? new(Class: cls)
			: _importMembers.TryGetValue(lower, out var import) ? new(Import: import)
			: _moduleOwnVars.TryGetValue(lower, out var declared) ? new(Variable: declared)
			: ImportedTarget(lower) is { } target ? new(Import: new(target.Module == null ? AhkSource : new(target.Module), target.Name, target.Constant,
				target.Name, target.Module is { } owner && target.Builtin == null && owner.Number >= _view.Surface.Own.Length ? owner.Number : -1))
			: GlobalBuiltin(lower) is { } global ? new(Global: global)
			: new();

		private string EnsureGlobalField(string lower)
		{
			if (_fields.TryGetValue(lower, out var existing)) return existing;
			if (ImportedTarget(lower) is { Inline: true } inline) return _fields[lower] = inline.Member ?? NameMangler.Global(lower);

			var id = ImportedTarget(lower)?.Member ?? NameMangler.Global(lower);
			var resolved = ResolveModuleName(lower);
			if (resolved.Global is System.Reflection.MethodInfo function)
				return _fields[lower] = BuiltinField(function, id);
			_fields[lower] = id;
			// A variable the module declares shadows a built-in of its name and starts unset, and one the module only reads is
			// spelled as it is first referenced, where AutoHotkey creates it.
			_fieldDecls.Add(resolved switch
			{
				{ Function: { } func } => Declared(ConstantField(id, FuncBind(NameMangler.FunctionMethod(func),
					_userFuncDeclByLower.GetValueOrDefault(lower)?.Params)), func),
				{ Variable: { } declared } => Declared(ObjField(id, Null), declared),
				{ Global: { } global } => AmbientField(id, BindMember(global)),
				_ => Declared(ObjField(id, Null), lower)
			});
			return id;
		}

		// One field per built-in function or module object, declared on first reference so an import nothing names costs nothing
		// and no function body builds one. A module-level import or global name names it (see EmitBoundImports); anything else goes
		// by its target, under a name no module variable has, since those are lowercase.
		private string BuiltinField(System.Reflection.MemberInfo member, string name = null)
		{
			var key = BuiltinFieldKey(member);
			if (!_fields.TryGetValue(key, out var id))
				_fields[key] = id = name ?? "KS_" + key[1..].Replace("Keysharp.Builtins.", "").Replace('.', '_');
			// First, as reading an import of a script module can start its initializer, whose inline C# can call back into this one.
			if (_functionFields.Add(id))
				_fieldDecls.Insert(0, AmbientField(id, BindMember(member)));
			return id;
		}

		private ExpressionSyntax BuiltinFieldRef(System.Reflection.MemberInfo member) => ModuleField(BuiltinField(member));

		// What a write to a bare name reaches: Read reads the name and Write stores a value in it.
		private readonly record struct WriteTarget(ExpressionSyntax Read, Func<ExpressionSyntax, ExpressionSyntax> Write);

		// The target a write to a bare name reaches, as Bind resolves the name. A constant (a function or class, a read-only
		// import or built-in variable) is a load-time error naming it as declared, and null, except that `??=` (`maybe`)
		// yields one, which always has a value, with no Write, as AutoHotkey checks only an assignment it makes.
		private WriteTarget? ResolveWrite(Node at, string name, VarUsage use, bool maybe = false, bool writing = true)
		{
			var lower = name;
			var binding = Bind(lower, writing);
			var v = binding.Variable;
			string constant, declared = name;

			switch (binding.Kind)
			{
				// A by-ref parameter's value lives in its VarRef, which is not a C# lvalue.
				case NameKind.ScopeVariable when v.Storage == VarStorage.ByRef:
					MarkCapture(v);
					var reference = LocalValue(v);
					return new(Op("GetPropertyValue", reference, Str("__Value")),
						value => RefSet(reference, value, v.Owner.Spelling(v.Key)));
				// A nested function is a constant of the function it is declared in.
				case NameKind.ScopeVariable when v.Storage == VarStorage.Closure:
					(constant, declared) = ("Func", v.Owner.Spelling(lower));
					break;
				case NameKind.ScopeVariable when v.Storage != VarStorage.Global:
					constant = null;
					break;
				case NameKind.ScopedImport:
					var import = binding.Import;
					if (import.Writable)
						return new(import.Read(), value => import.Write != null ? import.Write(value) : Assign(import.Read(), value));

					(constant, declared) = (import.Bound.Constant, import.Bound.Name != null ? Declared(import.Bound) : name);
					break;
				// AutoHotkey names a built-in variable as written and a function or class by its declaration.
				case NameKind.BuiltinProperty:
					constant = ConstantOf(binding.Builtin);
					break;
				case NameKind.RenamedClass:
					(constant, declared) = ("Class", Script.GetUserDeclaredName(binding.Builtin));
					break;
				case NameKind.InlineAlias:
					constant = "Func";
					break;
				// A declared global and a module name write the module's field, unless it binds a constant.
				default:
					(constant, declared) = ResolveModuleName(lower) switch
					{
						{ Function: { } func } => ("Func", func),
						{ Class: { } cls } => ("Class", cls.Name),
						{ Import: { } bound } => (bound.Constant, Declared(bound)),
						{ Builtin: { } builtin } => (ConstantOf(builtin), Script.GetUserDeclaredName(builtin) ?? builtin.Name),
						_ => (null, name)
					};
					break;
			}

			if (constant == null)
			{
				// A write takes the form a read of the name has.
				var target = NameRef(lower, writing);
				var member = ResolvedReferenceTarget(lower, binding) is { } bound && ReadsThroughMember(bound, lower) ? bound : null;
				return new(target, value => member != null ? MemberWrite(member, value) : Assign(target, value));
			}

			if (maybe)
				return new(NameRef(lower, writing), null);

			Diag($"{NodeAnchor(at)}{Keysharp.Builtins.Errors.ReadOnlyMessage(constant, use)}: {declared}");
			return null;
		}

		// A reference to a bare name's variable, or "" (with the error reported) when it cannot be written.
		private ExpressionSyntax VariableRef(Node at, string name, VarUsage use, bool naked = false) =>
			ResolveWrite(at, name, use, writing: !naked) is { } target ? VariableRef(name, target, naked) : Str("");

		// A reference to the variable ResolveWrite found. A by-ref parameter already holds a reference to the caller's
		// variable, which is forwarded rather than wrapped. A local whose reference is taken lives in that reference (see
		// LocalBox), and a variable in a static field has one the runtime keeps (see StaticField). A naked variable
		// NativeStringArguments passes on goes through Misc.RefIfSet.
		private ExpressionSyntax VariableRef(string name, WriteTarget target, bool naked = false)
		{
			var binding = Bind(name, writing: !naked);
			var variable = _inMethod && StringComparer.OrdinalIgnoreCase.Equals(name, "this") ? Receiver() : binding.Variable;
			var refIfSet = Access("Keysharp.Builtins.Misc.RefIfSet");
			if (variable.Storage == VarStorage.ByRef) return naked ? Inv(refIfSet, LocalValue(variable)) : LocalValue(variable);
			var canonical = variable.Storage is VarStorage.Local or VarStorage.Static || StringComparer.OrdinalIgnoreCase.Equals(name, "this") ? null : ResolvedReferenceTarget(name, binding);
			if (canonical != null)
			{
				var reference = MemberReference(canonical);
				return naked ? canonical.Storage == ModuleBindingKind.Field ? Inv(refIfSet, reference) : target.Read : reference;
			}
			var field = variable.Storage == VarStorage.Local || StringComparer.OrdinalIgnoreCase.Equals(name, "this") ? null : StaticField(name, variable, writing: !naked);
			var own = variable.Storage == VarStorage.Local ? LocalBox(variable)
				: field is { } f ? FieldRefGS(f.Type, f.Field, target.Read, target.Write(Id("KS_value"))) : null;
			var declaredName = field?.Name ?? (StringComparer.OrdinalIgnoreCase.Equals(name, "this") ? "this" : variable.Owner?.Spelling(name) ?? name);
			//IsNativeStringVariable passes on only a variable with a reference of its own.
			if (naked) return own != null ? Inv(refIfSet, own) : target.Read;
			return own != null ? Inv(Access("Keysharp.Builtins.Misc.MakeVarRef"), own, Str(declaredName))
				: MakeVarRefGS(target.Read, target.Write(Id("KS_value")), declaredName);
		}

		// The C# static field holding a global, a static or the variable a script module declares and an import binds, as
		// the type declaring it, the field's name and the variable's declared name. It keys the variable's one reference
		// (see Misc.FieldRef), which, like a local's, keeps memory for native code, so only such a variable is passed naked.
		private (string Type, string Field, string Name)? StaticField(string lower, ScopeVar variable, bool writing = true)
		{
			if (variable.Storage == VarStorage.Static)
				return variable.Field == null ? null : (CurrentTypePath, variable.Field, variable.Owner.Spelling(lower));
			var binding = Bind(lower, writing);
			if (variable.Storage is not (VarStorage.Global or VarStorage.None)
				|| binding.Kind is not (NameKind.ScopeVariable or NameKind.ModuleField or NameKind.ScopedImport)) return null;
			if (ResolvedReferenceTarget(lower, binding) is { } target)
				return target.Storage == ModuleBindingKind.Field ? (target.Owner, target.Member, target.Name) : null;
			return (CurrentModuleOwner, EnsureGlobalField(lower), _moduleOwnVars.TryGetValue(lower, out var name) ? name : null);
		}

		// Naming an enclosing callable's local, by-ref parameter or nested function reaches into its frame from every
		// callable between the two, and a local or parameter is captured there. An enclosing static is shared state rather
		// than a capture, as FindUpVar returns it directly.
		private void MarkCapture(ScopeVar v)
		{
			if (v.Storage is VarStorage.Local or VarStorage.ByRef or VarStorage.Closure)
				for (var s = _scope; s != v.Owner; s = s.Parent)
				{
					(s.UpVars ??= new(StringComparer.OrdinalIgnoreCase)).Add(v.Key);
					s.Captures |= v.Storage != VarStorage.Closure;
				}
		}

		// `this` is the receiver of the method the callable is nested in, which every callable between them captures.
		private void CaptureThis()
		{
			for (var s = _scope; s is { Inner: true }; s = s.Parent)
				s.Captures = true;
		}

		// A function an enclosing callable declares is read from that callable's frame only if it is a closure; otherwise it
		// is named itself, which captures nothing.
		private ExpressionSyntax NestedFunctionRef(ScopeVar v)
		{
			var local = LocalValue(v);

			if (v.Owner == _scope)
				return local;

			FunctionScope Target() => v.Owner.Functions?.GetValueOrDefault(v.Key);
			ExpressionSyntax Ref(bool declare) => Target() is { Captures: false } f ? FunctionObject(f, declare) : local;
			_settlement.Refs.Add(new(_scope, v.Owner, Target));
			var direct = Target() is { Captures: false };
			return Unsettled(Ref(false), () => (Target() is { Captures: false }) != direct, _ => Ref(true),
				direct ? () => DeclareFunctionField(Target()) : null);
		}

		// Marks a node emitted for the closures known now, rewritten if the outermost callable settles them differently.
		private T Unsettled<T>(T node, Func<bool> changed, Func<SyntaxNode, SyntaxNode> settle, Action stands = null) where T : SyntaxNode
		{
			var annotation = new SyntaxAnnotation(SettleAnnotation);
			_settlement.Sites.Add(annotation, new(changed, settle, stands));
			return node.WithAdditionalAnnotations(annotation);
		}

		// A callable which refers to a closure reads its frame, which makes it and every callable between them closures too,
		// as AutoHotkey counts upvars; repeated until nothing changes, and a function that was never lowered counts as one.
		// A node emitted for other closures than those is then rewritten.
		private BlockSyntax Settle(BlockSyntax block)
		{
			var settlement = _settlement;

			for (var changed = true; changed;)
			{
				changed = false;

				foreach (var r in settlement.Refs)
					if (r.Target() is not { Captures: false })
						for (var s = r.From; s != null && s != r.Owner; s = s.Parent)
							if (!s.Captures)
								s.Captures = changed = true;
			}

			// Most sites stand as emitted, and the body is only walked when one does not.
			_scratchSettleStale.Clear();

			foreach (var (annotation, site) in settlement.Sites)
				if (site.Changed())
					_scratchSettleStale.Add(annotation);
				else
					site.Stands?.Invoke();

			if (_scratchSettleStale.Count == 0)
				return block;

			var nodes = block.GetAnnotatedNodes(SettleAnnotation)
				.Where(n => n.GetAnnotations(SettleAnnotation).Any(_scratchSettleStale.Contains))
				.ToList();

			return block.ReplaceNodes(nodes, (_, node) =>
			{
				var current = node;
				while (current.GetAnnotations(SettleAnnotation).LastOrDefault(_scratchSettleStale.Contains) is { } annotation)
				{
					current = settlement.Sites[annotation].Settle(current).WithoutAnnotations(annotation);
				}
				return current;
			});
		}

		// A fat arrow's or nested function's local function, emitted static unless it is a closure, and its function object.
		// Captures only ever becomes true, so one nothing encloses or which is a closure already is settled at once.
		private ExpressionSyntax EmitClosure(FunctionScope scope, LocalFunctionStatementSyntax fn)
		{
			if (scope.Parent == null || scope.Captures)
			{
				_pendingScopeFuncs.Add(scope.Captures ? fn : fn.AddModifiers(StaticTok));
				return FunctionObject(scope);
			}

			bool Changed() => scope.Captures;
			_pendingScopeFuncs.Add(Unsettled(fn.AddModifiers(StaticTok), Changed, node => WithoutStatic((LocalFunctionStatementSyntax)node)));
			return Unsettled(FunctionObject(scope, declare: false), Changed, _ => FunctionObject(scope), () => DeclareFunctionField(scope));
		}

		// Each evaluation creates a closure anew. A function which captures nothing is one object for the life of the
		// script, kept in a static variable so that reaching it neither allocates nor looks it up; a site emitted before
		// that is settled declares the variable only once it stands.
		private ExpressionSyntax FunctionObject(FunctionScope scope, bool declare = true)
		{
			if (scope.Captures)
				return ClosureBind(scope.Impl, scope.Params);

			if (declare)
				DeclareFunctionField(scope);

			return SyntaxFactory.AssignmentExpression(SyntaxKind.CoalesceAssignmentExpression, Id(scope.Field), FuncBind(scope.Impl, scope.Params));
		}

		private void DeclareFunctionField(FunctionScope scope)
		{
			if (_functionFields.Add(scope.Field))
				_staticFieldSink.Add(ObjField(scope.Field, Null));
		}

		private enum NameKind : byte { ScopeVariable, ScopedImport, InlineAlias, BuiltinProperty, RenamedClass, ModuleField }

		private readonly record struct NameBinding(NameKind Kind, ScopeVar Variable = default, ImportBinding Import = null, System.Reflection.MemberInfo Builtin = null);

		// What a bare name denotes where it is referenced. Scoped imports shadow module names, no wildcard shadows a built-in
		// variable, and a built-in class renamed for scripts (Object, Func, ...) and a wildcard property are read inline, the
		// one to keep Func's init order and the other because it reflects run-time state.
		private NameBinding Bind(string lower, bool writing = false)
		{
			var rd = Script.TheScript.ReflectionsData;

			var crossedStatic = false;
			for (var scope = _scope; scope != null; scope = scope.Parent)
			{
				if (crossedStatic && scope.Locals.Contains(lower)) break;
				if (scope.Own(lower) is { Storage: not VarStorage.None } v)
					return new(NameKind.ScopeVariable, Variable: v);
				foreach (var frame in _importScopes)
					if (frame.Owner == scope && frame.Named.TryGetValue(lower, out var ownImport))
						return new(NameKind.ScopedImport, Import: ownImport);
				if (scope.DeclaresGlobal) break;
				crossedStatic |= scope.IsStatic;
			}
			if (TryScopedExplicit(lower, out var import))
				return new(NameKind.ScopedImport, Import: import);
			if (_inlineAliases.ContainsKey(lower))
				return new(NameKind.InlineAlias);
			// A default callable's write lookup omits AHK's fallback to imported module globals.
			if (_namedImports.ContainsKey(lower) && (!writing || _scope == null || _scope.AssumeGlobal))
				return new(NameKind.ModuleField);
			if (rd.flatPublicStaticProperties.TryGetValue(lower, out var prop))
				return new(NameKind.BuiltinProperty, Builtin: prop);
			if (rd.TryGetGlobalClass(lower, out var renamed) && Script.GetUserDeclaredName(renamed) != null
				&& ResolveModuleName(lower) is { Function: null, Class: null, Import: null, Variable: null })
				return new(NameKind.RenamedClass, Builtin: renamed);
			if (TryScopedWildcard(lower, out import))
				return new(NameKind.ScopedImport, Import: import);
			return new(NameKind.ModuleField);
		}

		private ExpressionSyntax NameRef(string lower, bool writing = false)
		{
			if (_inMethod && StringComparer.OrdinalIgnoreCase.Equals(lower, "this") && _scope.Find(lower).Storage == VarStorage.None) { CaptureThis(); return LocalValue(Receiver()); }

			var binding = Bind(lower, writing);

			switch (binding.Kind)
			{
				case NameKind.ScopeVariable:
					var v = binding.Variable;
					MarkCapture(v);
					return v.Storage switch
					{
						VarStorage.ByRef => Op("GetPropertyValue", LocalValue(v), Str("__Value")),
						VarStorage.Static => Id(v.Field),
						VarStorage.Global => ModuleFieldRef(lower),
						VarStorage.Closure => NestedFunctionRef(v),
						VarStorage.Local => LocalValue(v),
						_ => Id(NameMangler.Local(lower)),
					};
				case NameKind.ScopedImport:
					return binding.Import.Read();
				case NameKind.InlineAlias:
					return _inlineAliases[lower]();
				case NameKind.BuiltinProperty:
					return BindMember(binding.Builtin);
				case NameKind.RenamedClass:
					return TypeSingleton(((Type)binding.Builtin).FullName.Replace('+', '.'));
				default:
					if (!_userFuncByLower.ContainsKey(lower)
							&& Script.TheScript.ReflectionsData.flatPublicStaticMethods.TryGetValue(lower, out var builtinMethod))
						TrackRuntimeComponent(builtinMethod);
					return ModuleFieldRef(lower);
			}
		}

		private ExpressionSyntax ModuleFieldRef(string lower)
		{
			if (ImportedTarget(lower) is { } target && ReadsThroughMember(target, lower))
				return MemberRead(target);
			return ModuleField(EnsureGlobalField(lower));
		}

		// Whether a name is reached through what it binds rather than as the module's own field.
		private bool ReadsThroughMember(MemberBinding target, string lower) => target.Inline || !OwnsBinding(lower);

		// A module field's simple name binds through the module class every class is nested in, unless a local of this or an
		// enclosing function or a member of an enclosing class or its bases has the same C# name: then it is qualified as
		// `Program.<Module>.<field>`.
		private ExpressionSyntax ModuleField(string field) =>
			_scope?.DeclaresCsLocal(field[0] == '@' ? field[1..] : field) == true || _currentClassPath != null && ClassMemberHides(field)
				? Access(CurrentModuleOwner + "." + field) : Id(field);

		private bool ClassMemberHides(string field) =>
			_classMemberNames == null || _classMemberNames.Contains(field[0] == '@' ? field[1..] : field);

		// ---- statements ----

		private StatementSyntax LowerStmt(Stmt s)
		{
			switch (s)
			{
				case ExpressionStmt es:
					if (es.Expr is GroupExpr group) return LowerStmt(new ExpressionStmt(group.Inner));
					var le = FullExpression(lower: () => es.Expr switch
					{
						CallExpr call => LowerCall(call, statement: true),
						// A comma list as a statement (`a(), b()`) discards every item's value, the last one included.
						SequenceExpr stmtSeq => Op("MultiStatement", stmtSeq.Items.Select(LowerAllowingUnset).ToArray()),
						// A `:=` statement on its own fills its target as an output variable, as AutoHotkey words writing a constant.
						AssignExpr { Op: ":=" } statement => LowerAssign(statement, VarUsage.OutputVar),
						_ => LowerExpr(es.Expr)
					});
					// C# only allows call/assignment/new as a statement; wrap anything else (bare value, ternary, …).
					return ExprStmt(le is InvocationExpressionSyntax or AssignmentExpressionSyntax ? le : Op("MultiStatement", le));
				case ReturnStmt r:
					if (_finallyBlock >= 0)
					{
						Diag($"{NodeAnchor(r)}Jumps cannot exit a FINALLY block.");
						return null;
					}
					return SyntaxFactory.ReturnStatement(r.Value != null ? LowerExpr(r.Value) : DefaultReturnExpr());
				case Block b:
					return SyntaxFactory.Block(LowerStmtList(b.Body));
				case IfStmt iff:
					var elseClause = iff.Else != null ? SyntaxFactory.ElseClause(LowerBody(iff.Else)) : null;
					return SyntaxFactory.IfStatement(IfTest(LowerExpr(iff.Cond)), LowerBody(iff.Then), elseClause);
				case WhileStmt w: return LowerWhile(w);
				case DeclStmt d: return LowerDecl(d);
				case LoopStmt lp: return LowerLoop(lp);
				case SpecialLoopStmt sl: return LowerSpecialLoop(sl);
				case ForStmt fr: return LowerFor(fr);
				case SwitchStmt sw: return LowerSwitch(sw);
				case TryStmt tr: return LowerTry(tr);
				case ThrowStmt th: return LowerThrow(th);
				case UsingStmt us: return LowerUsing(us);
				case BreakStmt bs: return LowerBreakContinue(bs, isBreak: true);
				case ContinueStmt cs: return LowerBreakContinue(cs, isBreak: false);
				case GotoStmt g: return LowerGoto(g);
				// A label only a break or continue names marks its loop, which needs no C# label, and Roslyn reports one
				// that no goto references.
				case LabelStmt l:
					var labels = CallableLabels();
					return labels.ByName[l.Name] is var label && (labels.ComputedGoto || label.Jumped) ? Label(LabelId(label)) : null;
				case FunctionDecl fd:
					// A function nested inside another is uniquely named and bound to a local var, so same-named nested functions
					// in sibling scopes don't collide (see LowerNestedFunction). One outside any function is a DeclarationSite.
					_ = LowerNestedFunction(fd);
					return null;
				// The declaration was moved to program scope; a class initializes where it was written, as at top level.
				case DeclarationSite { Declaration: ClassDecl cd }:
					return ExprStmt(Op("MultiStatement", Id(_fields[cd.Name])));
				case DeclarationSite:
					return null;
				case StartupDirective:
				case DirectiveStmt dir when IsLoadTimeDirective(System.Text.Ascii.IsValid(dir.Name) ? dir.Name.ToLowerInvariant() : dir.Name):
					return null;
				case DirectiveStmt dir: return LowerDirective(dir);   // value-setting directives; rest are no-ops here
				// A hotkey/hotstring/remap inside a plain block — the `{ … }` commonly used to group a `#HotIf`
				// section — still registers globally at load; only a function or class body forbids one.
				case HotkeyDef or HotstringDef or RemapDef when _scope != null:
					Diag("Hotkeys/hotstrings are not allowed inside functions or classes.");
					return null;
				case HotkeyDef nhk: LowerHotkey(nhk); return null;
				case HotstringDef nhs: LowerHotstring(nhs); return null;
				case RemapDef nrm: LowerRemap(nrm); return null;
				default: Diag($"statement not yet lowerable: {s.GetType().Name}"); return null;
			}
		}

		private StatementSyntax LowerDirective(DirectiveStmt d)
		{
			var args = (d.Args ?? "").Trim();
			// A numeric/true/false directive argument as a numeric literal (default when omitted).
			ExpressionSyntax NumArg(long deflt) =>
				args.Length == 0 ? Num(deflt.ToString())
				: args.Equals("true", System.StringComparison.OrdinalIgnoreCase) ? Num("1")
				: args.Equals("false", System.StringComparison.OrdinalIgnoreCase) ? Num("0")
				: Num(args);
			bool BoolArg()
			{
				if (args.Length == 0 || args.Equals("true", System.StringComparison.OrdinalIgnoreCase) || args == "1") return true;
				if (args.Equals("false", System.StringComparison.OrdinalIgnoreCase) || args == "0") return false;
				Diag($"{NodeAnchor(d)}#{d.Name}: parameter must be true or false");
				return true;
			}
			StatementSyntax Set(string target, ExpressionSyntax val) => ExprStmt(Assign(Access(target), val));
			var True = SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression);

			switch (System.Text.Ascii.IsValid(d.Name) ? d.Name.ToLowerInvariant() : d.Name)
			{
				case "clipboardtimeout": return Set("Keysharp.Builtins.Ks.A_ClipboardTimeout", NumArg(1000));
				case "hotiftimeout": return Set("Keysharp.Builtins.Ks.A_HotIfTimeout",
						NumArg(Keysharp.Builtins.Accessors.DefaultHotIfTimeout));
				case "inputlevel": return ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.SetInputLevel"), NumArg(0)));
				case "suspendexempt": return ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.SetSuspendExempt"), BoolArg() ? True : False));
				case "maxthreadsbuffer":
					return ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.SetMaxThreadsBuffer"), BoolArg() ? True : False));
				case "maxthreadsperhotkey":
					long.TryParse(args, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mtph);
					return ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.SetMaxThreadsPerHotkey"),
						Num(System.Math.Clamp(mtph, 1, 255).ToString(System.Globalization.CultureInfo.InvariantCulture))));
				case "usehook": return ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.SetUseHook"), BoolArg() ? True : False));
				// #NoTrayIcon is applied through the manifest before any tray chrome is created.
				case "notrayicon": case "trayicon": case "singleinstance":
					return null;
				// The parser uses the same directive as load-error routing; successful scripts retain Keysharp's runtime
				// behavior by assigning the flag at the directive's source position.
				case "errorstdout":
					_errorStdOutActive = true;
					_result.SetsErrorStdOut = true;
					return Set("MainScript.ErrorStdOut", True);
				// `#App { key: value, … }`: accepted only at the top level of the main module, where the prescan
				// (PrescanAppDirectives) evaluated it into the manifest. One anywhere else is
				// misplaced — nested in a scope, in a `#Module`, or in an imported module file.
				case "app":
					if (!_own.AppAllowed || !_topLevel.Contains(d))
						Diag($"{NodeAnchor(d)}#App must appear at the top level of the main module");

					return null;
				case "nomainwindow": return Set("MainScript.NoMainWindow", True);
				case "winactivateforce": return Set("MainScript.WinActivateForce", True);
				// #MaxThreads N: global concurrent-thread cap (AHK clamps 1..255). MaxThreadsTotal is a uint field.
				case "maxthreads":
					long.TryParse(args, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mt);
					return Set("MainScript.MaxThreadsTotal", SyntaxFactory.CastExpression(
						SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.UIntKeyword)),
						Num(System.Math.Clamp(mt, 1, 255).ToString(System.Globalization.CultureInfo.InvariantCulture))));
				// #MenuMaskKey <key>: the key A_MenuMaskKey sends to mask Win/Alt; settable accessor takes the raw key text.
				case "menumaskkey": return Set("Keysharp.Builtins.Accessors.A_MenuMaskKey", Str(args.Trim('"', '\'')));
				// #DllLoad [*i] file: load a DLL at startup so later DllCalls resolve it. The `*i` prefix ignores a
				// missing file (LoadDll's throwOnFailure=false). Runtime method pins the module (see Script.LoadDll).
				case "dllload":
				{
					var lib = args.Trim('"', '\'');
					bool ignoreMissing = false;
					if (lib.StartsWith("*i", System.StringComparison.OrdinalIgnoreCase)) { ignoreMissing = true; lib = lib.AsSpan(2).Trim().Trim("\"'").ToString(); }
					// The runtime finds the load by the directive's location. The link step gives it the directory of the file
					// containing the directive, as AutoHotkey loads each file with that directory current.
					_result.DllLoads.Add(new(lib, ignoreMissing, SiteOf(d)));
					return ExprStmt(Inv(Access("Keysharp.Runtime.Script.LoadUnitDll"), SiteLocation(d)));
				}
				// Prescanned blocks are emitted separately; unseen ones are nested in an unsupported scope.
				case "csharp":
					if (!_topLevel.Contains(d))
						Diag($"{NodeAnchor(d)}#CSharp must appear at the top level of a script or module, or in a class body, not inside a function or block");

					return null;
				// A valid terminator is consumed with its block.
				case "endcsharp":
					Diag($"{NodeAnchor(d)}#EndCSharp without a matching #CSharp");
					return null;
				// #Package [*i] <id> [version]: make a package's assemblies available to `Clr` before the script uses
				// them. The program's whole package set was gathered by PrescanPackageDirectives, so the first
				// directive emits one call covering all of them and the rest emit nothing (see the _packages field).
				case "package": return LowerPackageDirective(d);
				// #Persistent [false|0]: keep the script running with no hotkeys/timers. Marks the module as hotkeys do, so the
				// schedule calls Flow.Persistent() before auto-execution; a `false`/`0` argument leaves it off.
				case "persistent":
					if (BoolArg()) _result.IsPersistent = true;
					return null;
				// Top-level capability requirements are checked together before hook setup, from the units' descriptors. Preserve
				// the existing source-position behavior for one nested in control flow or another unsupported scope.
				// A version requirement sets the mode through PartitionModules and the parser.
				case "requires":
				{
					ReportUnmetRequirement(d.Args, d);

					if (TryGetCapabilityRequirement(d, out var caps)
						&& !_topLevel.Contains(d))
						// RequireCapabilities (not RequestCapabilities): a #Requires directive is a hard
						// requirement, so a denied prompt exits the app. The runtime builtin does not exit.
						return ExprStmt(Inv(Access("Keysharp.Runtime.Script.RequireCapabilities"), Str(caps)));
					return null;
				}
				// #Warn is applied as the file loads (PartitionModules) so it is location-independent (per the
				// docs); here it is a no-op. #Nullable / #NoDynamicVars are recognized compile-time hints with no effect.
				case "warn":
				case "nullable":
				case "nodynamicvars":
				// Source-folding region markers and diagnostic-pragma directives have no runtime semantics.
				case "region":
				case "endregion":
				case "line":
				case "pragma":
				// The parser gives each typed field the #StructPack in effect.
				case "structpack":
					return null;
				// #Error emits a user-specified compile-time diagnostic, positioned like #Warning below.
				case "error":
					Diag(DirectiveMessage(d, args, "#Error directive"));
					return null;
				// #Warning is the non-fatal sibling of #Error: reported at compile time like one, but it does not stop
				// the compile. Deliberately NOT routed through #Warn's load-time output — that would bake the message
				// into a compiled exe and re-show it to the script's users on every run, and this is a message for
				// whoever builds the script. #Warn's Off/StdOut/MsgBox config does not apply for the same reason.
				case "warning":
					_result.DirectiveWarnings.Add(DirectiveMessage(d, args, "#Warning directive"));
					return null;
				// These application facts are accepted only as #App keys. A targeted error names the valid syntax;
				// the generic unknown-directive error would send the user hunting for a typo that is not there.
				case "assemblytitle": case "assemblydescription": case "assemblyconfiguration": case "assemblycompany":
				case "assemblyproduct": case "assemblycopyright": case "assemblytrademark": case "assemblyversion":
				case "assemblyname": case "consoleapp": case "hookmutexname":
				{
					var key = d.Name.ToLowerInvariant() switch
					{
						"assemblytitle" => "Title", "assemblydescription" => "Description",
						"assemblyconfiguration" => "Configuration", "assemblycompany" => "Company",
						"assemblyproduct" => "Product", "assemblycopyright" => "Copyright",
						"assemblytrademark" => "Trademark", "assemblyversion" => "Version",
						"assemblyname" => "Name", "consoleapp" => "ConsoleApp", _ => "HookMutexName",
					};
					Diag($"{NodeAnchor(d)}#{d.Name} is not a supported directive; use #App {{ {key}: ... }}");
					return null;
				}
				default:
					// A directive nobody handles is a typo, a v1 leftover, or an unsupported feature. Letting it vanish
					// means the script runs with the setting silently absent and fails somewhere unrelated later, so it
					// is rejected here. Deprecated AutoHotkey v1 directives (#InstallMouseHook, #NoEnv, #LTrim, …) are
					// deliberately in that set: Keysharp targets v2, and silently ignoring them hides a porting bug.
					// The allow-list below is only for directives that ARE handled, just earlier in the pipeline.
					if (!DirectivesHandledElsewhere.Contains(d.Name))
						Diag($"{Keywords.ExUnknownDirv}: #{d.Name}");

					return null;
			}
		}

		// ONE signature rule for every script-callable method, whichever scope declares it. Class members are as
		// reachable as module functions (Script.InitClass registers them), and a shape the dispatcher cannot marshal
		// fails there at CALL time while the delegate is being compiled -- outside the [InlineCSharp] boundary, as a
		// raw CLR error. The receiver slot of a class-static member is checked like any other parameter: object and
		// named types pass, and an unmarshallable receiver (`Span<T> @this`) is as broken as an unmarshallable
		// argument.
		private bool CheckInlineBoundarySignature(MethodDeclarationSyntax meth, string at)
		{
			var bad = meth.ParameterList.Parameters.FirstOrDefault(p =>
						  IsUnsupportedBoundaryType(p.Type) && !IsByteSpanBoundaryType(p.Type)
						  || p.Modifiers.Any(t => t.IsKind(SyntaxKind.RefKeyword) || t.IsKind(SyntaxKind.OutKeyword) || t.IsKind(SyntaxKind.InKeyword))
						  || p.Modifiers.Any(t => t.IsKind(SyntaxKind.ParamsKeyword)) && !IsObjectParams(p));

			if (bad != null)
			{
				Diag($"{at}#CSharp: public method '{meth.Identifier.Text}' has a parameter ('{bad.Identifier.Text}') that cannot be passed from a script. "
					 + "Use a supported scalar/reference type or params object[], or make the method non-public.");
				return false;
			}

			// Only Task crosses as a script Task; a ValueTask would arrive as an opaque Clr object with no
			// Status, Wait or Then, which reads as the feature silently not working. Ahead of the general
			// return-type check so the message names the actual problem.
			if (TypeNameOf(meth.ReturnType) is "ValueTask")
			{
				Diag($"{at}#CSharp: public method '{meth.Identifier.Text}' returns ValueTask, which a script cannot wait "
					 + "for. Return 'Task' or 'Task<T>', or make the method non-public.");
				return false;
			}

			if (IsUnsupportedBoundaryReturn(meth.ReturnType))
			{
				Diag($"{at}#CSharp: public method '{meth.Identifier.Text}' has a return type that cannot be handed to a script. "
					 + "Use a supported scalar/reference type or make the method non-public.");
				return false;
			}

			if (meth.TypeParameterList != null)
			{
				Diag($"{at}#CSharp: public method '{meth.Identifier.Text}' is generic, and a script cannot supply a type argument. "
					 + "Make it non-generic, or non-public if no script was meant to call it.");
				return false;
			}

			// `async void` has nowhere to put a failure: the exception is raised on whatever context the method
			// captured rather than travelling back with a task, so the script can neither await it nor catch it,
			// and on the scheduler path it is swallowed outright. `async Task` carries both the completion and
			// the failure, which is what Await() and Task.Error read.
			if (meth.Modifiers.Any(t => t.IsKind(SyntaxKind.AsyncKeyword))
					&& meth.ReturnType is PredefinedTypeSyntax { Keyword: var kw } && kw.IsKind(SyntaxKind.VoidKeyword))
			{
				Diag($"{at}#CSharp: public method '{meth.Identifier.Text}' is 'async void', so a script cannot wait for it "
					 + "or see it fail. Return 'async Task' or 'async Task<T>', or make the method non-public.");
				return false;
			}

			return true;
		}

		private void CheckInlineClassMemberReceiver(MemberDeclarationSyntax m, string at)
		{
			if (!IsScriptVisible(m) || !m.Modifiers.Any(t => t.IsKind(SyntaxKind.StaticKeyword)))
				return;

			if (m is MethodDeclarationSyntax me)
			{
				if (me.ParameterList.Parameters.FirstOrDefault() is ParameterSyntax first && CanHoldReceiver(first))
					return;

				Diag($"{at}#CSharp: public static method '{me.Identifier.Text}' in a class body must take the receiver as its first "
					 + "parameter, conventionally 'object @this' -- the object for an instance member, the class for a [Static] one. "
					 + "Drop 'static' to let C# bind the receiver instead, or make the method non-public if no script was meant to call it.");
			}
			else if (m is PropertyDeclarationSyntax pd)
			{
				Diag($"{at}#CSharp: public property '{pd.Identifier.Text}' in a class body cannot be static: a property has no parameter "
					 + $"to receive the class. Drop 'static' for an instance property, or write a class-static one as the accessor "
					 + $"method 'staticget_{pd.Identifier.Text}(object @this)'.");
			}
		}

		// A script that calls one of these at run time needs the component shipped beside it, so a compiled program
		// carries it without the author listing it.
		private void TrackRuntimeComponent(System.Reflection.MethodInfo method)
		{
			if (method?.DeclaringType == typeof(Module) && method.Name == nameof(Module.Import))
			{
				_result.Components.Add(ScriptingComponentIds.Compiler);
				return;
			}
			if (method?.DeclaringType != typeof(Keysharp.Builtins.Ks))
				return;

			if (method.Name is nameof(Keysharp.Builtins.Ks.RunScript) or nameof(Keysharp.Builtins.Ks.CompileScript))
				_result.Components.Add(ScriptingComponentIds.Compiler);
			else if (method.Name is nameof(Keysharp.Builtins.Ks.ValidateScript))
				_result.Components.Add(ScriptingComponentIds.Parser);
		}

		/// <summary>
		/// Lowers a `#Package` directive. The prescan gathered and validated the program's whole package set and
		/// the application loads it before auto-execution, so a directive in its own right emits nothing. All this does
		/// is report one the prescan never visited: such a directive sits below the top level of a script or module,
		/// and a package declaration buried in a function body would otherwise vanish.
		/// </summary>
		private StatementSyntax LowerPackageDirective(DirectiveStmt d)
		{
			if (!_topLevel.Contains(d))
				Diag($"{NodeAnchor(d)}#Package must appear at the top level of a script or module, not inside a function, class or block");

			return null;
		}

		/// <summary>
		/// The one call that loads every `#Package` the program declared, or null when it declared none (or when all
		/// of them were malformed and already reported).
		/// <para>It takes NO arguments. The packages were resolved at compile time and the exact resolution is
		/// embedded in this assembly, so passing the requested ids and versions here would only invite the runtime to
		/// re-decide — which is how a floating version came to mean one thing on the build machine and another on the
		/// machine that runs the script.</para>
		/// </summary>

		// Runs the enabled warning checks over a module body (the top-level scope) and all nested function/method/
		// property/lambda scopes. Must run AFTER the user-func/class prescan (so names resolve) and BEFORE lowering.
		private void AnalyzeWarnings(List<Stmt> body)
		{
			_warnGlobalReadable = null;
			// What the top level assigns in any form is a global, as is what a function assigns while it is global.
			var assigned = _scratchListStrings.Get();
			foreach (var s in body)
			{
				var temp = _scratchCaseInsensitiveHashStrings.Get();
				CollectAssigned(s, assigned, temp);
				_scratchCaseInsensitiveHashStrings.Return(temp);
			}
			_warnAssignedGlobals.Clear();
			_warnAssignedGlobals.AddRange(assigned);
			_warnUnsetReads.Clear();
			var globals = _scratchCaseInsensitiveHashStrings.Get();
			globals.AddRange(assigned);

			AnalyzeScope(body, null, System.Array.Empty<string>(), globals, topLevel: true);
			// A read of a global the module assigns is no unset read, which is known once every function is analyzed.
			foreach (var (read, unheld, global) in _warnUnsetReads)
				if (!unheld || !_warnAssignedGlobals.Contains(read.Name))
					Warn(WarningKind.VarUnset, read, $"This {(global ? "global" : "local")} variable appears to never be assigned a value: {read.Name}.");

			_scratchCaseInsensitiveHashStrings.Return(globals);

			_scratchListStrings.Return(assigned);
		}

		// Analyzes one scope (a statement list and/or an arrow expression) plus recurses into the scopes nested in it.
		// `outerProvided` is the union of names provided by all ENCLOSING function/lambda scopes (params, locals, nested
		// functions): a nested function or fat-arrow closes over them, so reading one is not "unset" (null at top level).
		private void AnalyzeScope(List<Stmt> body, Expr arrow, System.Collections.Generic.IEnumerable<string> paramNames, HashSet<string> globals, bool topLevel, HashSet<string> outerProvided = null, bool isStatic = false)
		{
			if (body != null) CheckUnreachable(body);
			var savedScope = _warnScope;
			// Names visible to scopes NESTED in this one (this scope's provided plus everything inherited).
			var visible = outerProvided;
			FunctionScope scope = null;
			// A function's variables are classified as the lowering classifies them, within the function enclosing it. No
			// import frame is pushed here, so a name a function both imports and assigns counts as its variable, which at
			// most keeps back a VarUnset warning for a global of that name.
			var paramLowers = paramNames.ToList();
			var assigned = _scratchListStrings.Get();
			scope = topLevel ? new FunctionScope(null) : ClassifyScope(_warnScope, isStatic, paramLowers, null, body, arrow, null, ref assigned);
			_warnScope = topLevel ? null : scope;
			// In an assume-global scope every bare name is a GLOBAL, which may be assigned in another scope we can't
			// see here. We can't locally prove such a global is never assigned, so skip both VarUnset and
			// LocalSameAsGlobal for this scope's own reads/locals (params still resolve normally).
			var provided = new HashSet<string>(paramLowers, StringComparer.OrdinalIgnoreCase);
			if (body != null) foreach (var s in body) CollectProvided(s, provided);
			if (arrow != null) CollectProvided(arrow, provided);
			foreach (var fd in scope.Nested) provided.Add(fd.Name);   // named fat arrows among them
			// What this function assigns while it is global lets a read of a global a function declares stand.
			foreach (var n in assigned ?? [])
				if (scope.Find(n).Storage == VarStorage.Global)
					_warnAssignedGlobals.Add(n);
			// The top-level scope's names are the module globals, which every nested scope can read (Keysharp resolves
			// any non-local bare name to a global field, so such a read is never "unset"). CheckReads consults them
			// directly: copying them into each scope's set was quadratic in the number of callables.
			if (topLevel) _warnGlobalReadable = provided;
			// Names readable here = this scope's provided + everything from enclosing scopes (closure capture).
			var readable = provided;
			// This scope's own `#import` names (control-flow-nested and direct) are readable here — a reference to an
			// imported function/type/variable is not "never assigned". Class-body imports arrive via outerProvided.
			var ownImports = _scratchListImports.Get();
			if (body != null) foreach (var s in body) { if (s is ImportDirective id) ownImports.Add(id); else CollectNestedImports(s, ownImports); }
			HashSet<string> imported = null;
			if (ownImports.Count > 0) AddImportProvidedNames(ownImports, imported = new(StringComparer.OrdinalIgnoreCase));
			if (outerProvided != null || imported != null)
			{
				readable = new HashSet<string>(provided, StringComparer.OrdinalIgnoreCase);
				if (outerProvided != null) readable.UnionWith(outerProvided);
				if (imported != null) readable.UnionWith(imported);
			}
			if (!scope.AssumeGlobal)
			{
				var warned = _scratchCaseInsensitiveHashStrings.Get();
				if (body != null) foreach (var s in body) CheckReads(s, readable, warned);
				if (arrow != null) CheckReads(arrow, readable, warned);
				_scratchCaseInsensitiveHashStrings.Return(warned);
			}
			// LocalSameAsGlobal compares only THIS scope's own undeclared locals against the globals: as in AHK, a
			// parameter or a local or static declaration already says the name is meant to be local. A global is any
			// name FindGlobalVar finds: one the module assigns or declares, its function, class or import, or a built-in
			// function or class.
			if (!topLevel)
				foreach (var (n, kind) in scope.Kinds)
					if (kind is VarKind.ImplicitLocal or VarKind.ImplicitStatic
						&& (globals.Contains(n) || ResolveModuleName(n) is not { Function: null, Class: null, Import: null, Variable: null, Builtin: null }))
						Warn(WarningKind.LocalSameAsGlobal, null, $"This local variable has the same name as a global variable: {n}.");
			// The module globals reach nested scopes through _warnGlobalReadable, so the top level hands down its imports only.
			visible = topLevel ? imported : readable;
			_scratchListImports.Return(ownImports);
			_scratchListStrings.Return(assigned);
			// Recurse into nested scopes (their bodies are separate scopes), passing this scope's visible names down so
			// closures over our locals aren't flagged.
			_warnScope = topLevel ? null : scope;
			if (body != null) foreach (var s in body) RecurseScopes(s, globals, visible);
			if (arrow != null) RecurseScopes(arrow, globals, visible);
			_warnScope = savedScope;
		}

		// Unreachable: an executable statement following a Return/Break/Continue/Throw/Goto at the same level. Hoisted
		// definitions/directives are skipped (never unreachable); a label is a goto target, so it makes flow reachable
		// again. Only the first statement of each unreachable run is reported (matching AHK).
		private void CheckUnreachable(IReadOnlyList<Stmt> list)
		{
			bool unreachable = false;
			foreach (var s in list)
			{
				if (IsHoistedOrDirective(s)) continue;
				if (s is LabelStmt) { unreachable = false; continue; }
				if (unreachable) { var at = StmtAnchor(s); Warn(WarningKind.Unreachable, at, "This line will never be executed."); unreachable = false; }
				if (IsFlowTerminator(s)) unreachable = true;
			}
		}

		// Collects names "provided" (so a read of them is not unset) in THIS scope only (not descending into nested
		// function/lambda bodies): params, direct `:=` targets, `&var`, `IsSet(var)`, for/catch vars, and declarations.
		private void CollectProvided(Node node, HashSet<string> provided)
		{
			switch (node)
			{
				case FunctionDecl function: provided.Add(function.Name); return;
				case ClassDecl type: provided.Add(type.Name); return;
				case DeclStmt declaration:
					foreach (var item in declaration.Items)
						if (DeclItemName(item) is { } name) provided.Add(name);
					break;
				case ForStmt loop:
					foreach (var name in loop.Vars) if (name != null) provided.Add(name);
					break;
				case TryStmt attempt:
					foreach (var catcher in attempt.Catches)
						if (catcher.Var != null) provided.Add(catcher.Var);
					break;
				// Numeric compound assignments read the target before assigning; concat assignment accepts an unset target.
				case AssignExpr assignment when assignment.Op is ":=" or ".=" && assignment.Target is NameExpr target:
					provided.Add(target.Name);
					break;
				case UnaryExpr { Op: "&", Operand: NameExpr reference }:
					provided.Add(reference.Name);
					break;
				case CallExpr call when call.Callee is NameExpr callee && StringComparer.OrdinalIgnoreCase.Equals(callee.Name, "IsSet")
					&& call.Args.Count == 1 && call.Args[0].Value is NameExpr argument:
					provided.Add(argument.Name);
					break;
				case BinaryExpr binary when UnsetTestOperand(binary) is NameExpr name:
					provided.Add(name.Name);
					break;
			}

			foreach (var child in ScopeChildren(node)) CollectProvided(child, provided);
		}

		// Walks reads; warns at the first read of a name that is not provided/param/builtin/user-func/class/keyword.
		// Does NOT descend into nested function/lambda bodies (separate scopes) or into the OK positions themselves.
		private void CheckReads(Node node, HashSet<string> provided, HashSet<string> warned)
		{
			switch (node)
			{
				case NameExpr n:
					var lo = n.Name;
					if (!provided.Contains(lo) && _warnGlobalReadable?.Contains(lo) != true && !warned.Contains(lo) && IsUnsetCandidate(lo, out var moduleVariable))
					{
						warned.Add(lo);
						// A function's read of a name it holds no variable of reaches a global, which is worded as one when the
						// module declares it, as AutoHotkey otherwise creates a local.
						var unheld = _warnScope == null || _warnScope.Find(lo).Storage is VarStorage.None or VarStorage.Global;
						_warnUnsetReads.Add((n, unheld, _warnScope == null || unheld && moduleVariable));
					}
					return;
				case AssignExpr assignment:
					if (!(assignment.Op == ":=" && assignment.Target is NameExpr)) CheckReads(assignment.Target, provided, warned);
					CheckReads(assignment.Value, provided, warned);
					return;
				case UnaryExpr unary when unary.Op == "&" || unary.Op == "?" && unary.Operand is NameExpr:
					return;
				case CallExpr call when call.Callee is NameExpr callee && StringComparer.OrdinalIgnoreCase.Equals(callee.Name, "IsSet")
					&& call.Args.Count == 1 && call.Args[0].Value is NameExpr:
					CheckReads(call.Callee, provided, warned);
					return;
				case BinaryExpr binary:
					if (UnsetTestOperand(binary) != null) return;
					if (!(binary.Op == "??" && binary.Left is NameExpr)) CheckReads(binary.Left, provided, warned);
					CheckReads(binary.Right, provided, warned);
					return;
				case ObjectExpr obj:
					foreach (var entry in obj.Entries)
					{
						if (entry.Key is not NameExpr) CheckReads(entry.Key, provided, warned);
						CheckReads(entry.Value, provided, warned);
					}
					return;
			}

			foreach (var child in ScopeChildren(node)) CheckReads(child, provided, warned);
		}

		// True when a bare name has no binding (so a read of it is statically unset): not a builtin var/func/type, a
		// user func/class, a value keyword, or a wildcard/inline alias. `moduleVariable` is a variable the module declares or
		// assigns, whose read is settled once every assignment is known.
		private bool IsUnsetCandidate(string lower, out bool moduleVariable)
		{
			moduleVariable = false;
			if (IsValueKeyword(lower)) return false;
			if (lower.StartsWith("a_", System.StringComparison.OrdinalIgnoreCase)) return false;   // built-in vars (A_*) — be conservative
			if (_userFuncByLower.ContainsKey(lower) || _userClassByLower.ContainsKey(lower)) return false;
			if (_inlineAliases.ContainsKey(lower)) return false;
			// Registered fields include effective imports; only owned module variables need assignment analysis.
			if (_fields.ContainsKey(lower))
				return moduleVariable = _moduleOwnVars.Contains(lower);
			return AhkMember(lower) == null && ImportedTarget(lower) == null;
		}

		// Recurses into nested scopes; function, method, property and lambda bodies own their scopes.
		// `outerProvided` flows the enclosing scope's visible names into nested closures; same-scope blocks pass it
		// through unchanged. Class methods/properties do NOT close over enclosing function locals, so they reset it.
		private void RecurseScopes(Node node, HashSet<string> globals, HashSet<string> outerProvided = null)
		{
			switch (node)
			{
				case FunctionDecl fd: AnalyzeScope(fd.Body?.Body, fd.ArrowBody, fd.Params.Select(p => p.Name), globals, topLevel: false, outerProvided, fd.Static); break;
				case FatArrowExpr function: AnalyzeScope(function.BlockBody?.Body, function.Body, function.Params.Select(p => p.Name), globals, topLevel: false, outerProvided); break;
				case HotkeyDef hk: AnalyzeHotCallback(hk.Body, hk.Func, globals, outerProvided); break;
				case HotstringDef hs: AnalyzeHotCallback(hs.Body, hs.Func, globals, outerProvided); break;
				case ClassDecl cd:
					// Class-body `#import` names are visible to every method/property/nested class of the class — pass them
					// down as the "outer provided" set (combined with any enclosing class's imports) so VarUnset doesn't
					// flag a class-imported name. Methods do NOT capture outer locals, so this carries only imports.
					var classProvided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					if (outerProvided != null) classProvided.UnionWith(outerProvided);
					AddImportProvidedNames(cd.Imports, classProvided);
					var classArg = classProvided.Count > 0 ? classProvided : null;
					foreach (var m in cd.Methods) AnalyzeScope(m.Body?.Body, m.ArrowBody, m.Params.Select(p => p.Name), globals, topLevel: false, classArg);
					foreach (var pr in cd.Properties)
					{
						if (pr.HasGet) AnalyzeScope(pr.GetBody?.Body, pr.GetArrow, pr.Params.Select(p => p.Name), globals, topLevel: false, classArg);
						if (pr.HasSet) AnalyzeScope(pr.SetBody?.Body, pr.SetArrow, pr.Params.Select(p => p.Name).Append("value"), globals, topLevel: false, classArg);
					}
					foreach (var nc in cd.Nested) RecurseScopes(nc, globals, classArg);
					break;
				default:
					foreach (var child in ScopeChildren(node)) RecurseScopes(child, globals, outerProvided);
					break;
			}
		}

		private void AnalyzeHotCallback(Stmt body, FunctionDecl function, HashSet<string> globals, HashSet<string> outerProvided)
		{
			if (function != null)
				RecurseScopes(function, globals, outerProvided);
			else if (body != null)
				// Anonymous callbacks receive ThisHotkey, just as EmitHotCallback declares it.
				AnalyzeScope(body is Block block ? block.Body : [body], null, ["ThisHotkey"], globals, topLevel: false, outerProvided);
		}

		// ---- expressions ----

		private ExpressionSyntax LowerName(NameExpr n, string lower)
		{
			// AHK reserves true/false/unset as value keywords (booleans, and the no-value sentinel null).
			// The booleans lower to real C# booleans rather than 1/0: everything downstream reads one as the
			// Integer 1 or 0 anyway (MatchTypes folds it, Type() names it "Integer"), so nothing changes for
			// the script, but the value keeps the type Ks.Boolean names and Json.Encode can write true/false.
			switch (System.Text.Ascii.IsValid(lower) ? lower.ToLowerInvariant() : lower)
			{
				case "true": return BoolLit(true);
				case "false": return BoolLit(false);
				case "unset": return Null;
				case "super": return SuperTuple();
				case "a_linenumber" when !IsScopeVariable("a_linenumber"):
					return Inv(Access("Keysharp.Runtime.Script.GetSourceLine"), SiteLocation(n));
				case "a_linefile" when !IsScopeVariable("a_linefile"):
					return Inv(Access("Keysharp.Runtime.Script.GetSourceFile"), SiteLocation(n));
				// AutoHotkey evaluates a parameter default in the CALLER's frame, so A_ThisFunc there names
				// the caller -- a name this lowering cannot know, since the default runs in the callee's
				// prologue. Fold it to "", AutoHotkey's own answer for a top-level call, rather than leave
				// it to a stack walk that reports whichever ancestor the JIT happened to leave standing.
				case "a_thisfunc" when !IsScopeVariable("a_thisfunc"):
					return Str(_loweringParamDefault ? "" : _currentThisFuncName ?? "");
			}

			return NameRef(lower);
		}

		private ExpressionSyntax LowerExpr(Expr e) => _receiverTemps == null ? FullExpression(e) : LowerExprCore(e);

		private ExpressionSyntax LowerExprCore(Expr e)
		{
			switch (e)
			{
				case LiteralExpr l: return l.Kind == LiteralKind.Number ? Num(l.Raw) : Str(DecodeString(l.Raw));
				case NameExpr n: return LowerName(n, n.Name);
				case GroupExpr g: return SyntaxFactory.ParenthesizedExpression(LowerExpr(g.Inner));
				// Only the last item is the sequence's value; the rest are evaluated for their side effects alone,
				// so they are lowered as statements — a discarded unset return must not raise.
				case SequenceExpr seq:
					return Op("MultiStatement", seq.Items.Select((item, i) =>
						i == seq.Items.Count - 1 ? LowerExpr(item) : LowerAllowingUnset(item)).ToArray());
				case AssignExpr a: return LowerAssign(a);
				case BinaryExpr b:
					// && / and and || / or short-circuit and yield an operand (not a bool), so they can't be plain calls.
					if (b.Op == "&&" || StringComparer.OrdinalIgnoreCase.Equals(b.Op, "and")) return LowerShortCircuit(b, andOp: true);
					if (b.Op == "||" || StringComparer.OrdinalIgnoreCase.Equals(b.Op, "or")) return LowerShortCircuit(b, andOp: false);
					// `a ?? b` (maybe): the left's unset must yield null (not throw) so the default applies — rewrite its
					// outer GetPropertyValue/GetIndex/Invoke to the *OrNull form (as for IsSet). Lowered to C#'s `??` so b is
					// only evaluated when a is unset (short-circuit) — `b ?? MsgBox()` must not call MsgBox() when b is set.
					if (b.Op == "??") return Coalesce(RewriteToOrNull(LowerExpr(b.Left)), LowerExpr(b.Right));
					// `X is unset` tests whether X is unset, so X itself must NOT raise when unset — make its
					// outer GetIndex/GetPropertyValue/Invoke lenient (`*OrNull`); `Is(null, null)` is then true.
					if (StringComparer.OrdinalIgnoreCase.Equals(b.Op, "is")
						&& b.Right is NameExpr { Name: "unset" })
						return Op("Is", RewriteToOrNull(LowerExpr(b.Left)), Null);
					if (BinOps.TryGetValue(b.Op, out var m))
					{
						if (MayYieldUnset(b.Left) || MayYieldUnset(b.Right))
							return PropagateBinary(b, m);
						var le = LowerExpr(b.Left); var re = LowerExpr(b.Right);
						return TryFoldBinary(b.Op, le, re) ?? Op(m, le, re);   // constant-fold literal operands (1+2 -> 3L)
					}
					Diag($"operator not yet lowerable: '{b.Op}'"); return Str("");
				case UnaryExpr u: return LowerUnary(u);
				case TernaryExpr t:
					return MayYieldUnset(t.Cond)
						? NullCondWrap(t.Cond, cond => SyntaxFactory.ParenthesizedExpression(
							SyntaxFactory.ConditionalExpression(IfTest(cond), LowerExpr(t.Then), LowerExpr(t.Else))))
						: SyntaxFactory.ParenthesizedExpression(
							SyntaxFactory.ConditionalExpression(IfTest(LowerExpr(t.Cond)), LowerExpr(t.Then), LowerExpr(t.Else)));
				// A chain permits only operands followed by ? to be unset.
				case MemberExpr mem:
					TrackRuntimeMember(mem);
					if (ConstantMember(mem) is { } constant) return constant;
					var opens = OpensFile(mem.Target);
					var retain = opens || ReadsAddress(mem);
					return mem.NullConditional || MayYieldUnset(mem.Target)
						? NullCondWrap(mem.Target, tt => Op("GetPropertyValue", tt, Str(mem.Name)), mem.NullConditional, retain, opens)
						: retain
						? TemporaryReceiver(mem.Target, tt => Op("GetPropertyValue", tt, Str(mem.Name)), free: opens)
						: Op("GetPropertyValue", LowerExpr(mem.Target), Str(mem.Name));
				case DynMemberExpr dmem:
					return MayYieldUnset(dmem)
						? DynMemberWrap(dmem, (tt, name) => Op("GetPropertyValue", tt, name))
						: Op("GetPropertyValue", LowerExpr(dmem.Target), LowerExpr(dmem.NameExpr));
				case IndexExpr ix:
					// `obj.member[args]` folds the index into the member access (`GetPropertyValue(obj, "member", args)`)
					// so the runtime routes the args to an index-property getter (`Prop[i] { get }`) — or indexes the
					// member's value when it is a plain field. A bare `name[args]` / `expr[args]` stays a GetIndex.
					// A spread index (`x[idx*]`, AHK's Alpha[Params*]) flattens into the params array like a call's
					// arguments do. `[]` takes no named arguments of its own (the parser rejects them); a container
					// a spread source carries simply rides through as a value, like any other element.
					List<ExpressionSyntax> IdxArgs() =>
						ix.Args.Any(ia => ia.Spread) ? [SpreadParams(ix.Args)] : LowerArgs(ix.Args);

					// Literal `obj.member[]` indexes the member's value; even an empty spread still addresses the property.
					if (ix.Args.Count > 0 && !ix.NullConditional && ix.Target is MemberExpr im)
						return im.NullConditional || MayYieldUnset(im.Target)
							? NullCondWrap(im.Target, tt => Op("GetPropertyValue", [ tt, Str(im.Name), ..IdxArgs() ]), im.NullConditional)
							: Op("GetPropertyValue", [ LowerExpr(im.Target), Str(im.Name), ..IdxArgs() ]);
					if (ix.Args.Count > 0 && !ix.NullConditional && ix.Target is DynMemberExpr idm)
						return MayYieldUnset(idm)
							? DynMemberWrap(idm, (tt, name) => Op("GetPropertyValue", [ tt, name, ..IdxArgs()]))
							: Op("GetPropertyValue", [ LowerExpr(idm.Target), LowerExpr(idm.NameExpr), ..IdxArgs()]);
					return ix.NullConditional || MayYieldUnset(ix.Target)
						? NullCondWrap(ix.Target, tt => Op("GetIndex", Cons(tt, IdxArgs())), ix.NullConditional)
						: Op("GetIndex", Cons(LowerExpr(ix.Target), IdxArgs()));
				case ArrayExpr ar:
					var arArgs = ar.Elements.Any(el => el.Spread)
						? SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(SpreadParams(ar.Elements))))
						: ArgList(LowerArgs(ar.Elements));
					return SyntaxFactory.InvocationExpression(Access("Keysharp.Builtins.Array.Literal"), arArgs);
				case MapExpr mp:   // [k1: v1, k2: v2] -> Map.Literal(k1, v1, k2, v2)
					var mapArgs = new List<ExpressionSyntax>(mp.Entries.Count * 2);
					foreach (var (k, v) in mp.Entries) { mapArgs.Add(LowerExpr(k)); mapArgs.Add(LowerExpr(v)); }
					return Inv(Access("Keysharp.Builtins.Map.Literal"), [.. mapArgs]);
				case ObjectExpr o: return LowerObject(o);
				case FatArrowExpr fa: return LowerFatArrow(fa);
				case DerefExpr dr:   // %name% read -> DerefGet(name); the maybe forms rewrite it to DerefGetOrNull
					return MayYieldUnset(dr.Name)
						? NullCondWrap(dr.Name, name => Op("DerefGetOrNull", DerefScope, name))
						: DerefGet(dr.Name);
				case CallExpr c: return LowerCall(c, statement: false);
				default: Diag($"expression not yet lowerable: {e.GetType().Name}"); return Str("");
			}
		}

		private ExpressionSyntax LowerAssign(AssignExpr a, VarUsage use = VarUsage.Assign)
		{
			RejectMaybeTarget(a.Target, true);
			if (a.Target is UnaryExpr amp && amp.Op == "&")   // &x := v  ->  assign, then pass a ref to x
				return MakeRefFor(new AssignExpr(a.Op, amp.Operand, a.Value));
			if (a.Target is DerefExpr dt)
			{
				if (a.Op == ":=")
					return Op("DerefSetFound", DerefScope, DerefTarget(dt.Name), LowerExpr(a.Value));
				// `%name% ??= v` finds its target once, into temps, and evaluates v and assigns only when it has no value.
				if (a.Op == "??=")
				{
					var (current, found) = (NewTemp(false), NewTemp(false));
					return SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(DerefGetForWrite(dt.Name, current, found),
						Op("DerefSetFound", DerefScope, Id(found), LowerExpr(a.Value)), Id(current)));
				}
				if (!BinOps.TryGetValue(a.Op[..^1], out var opMethod)) { Diag($"compound assignment to a dereference ('{a.Op}') not yet lowerable"); return Str(""); }
				return DerefUpdate(dt.Name, opMethod, LowerExpr(a.Value), postfix: false);
			}
			if (a.Target is MemberExpr me)
			{
				if (a.Op == ":=")   // target evaluated once — no temp needed
					return me.NullConditional || MayYieldUnset(me.Target)
						? NullCondWrap(me.Target, target => Op("SetPropertyValue", target, Str(me.Name), LowerExpr(a.Value)), me.NullConditional)
						: Op("SetPropertyValue", LowerExpr(me.Target), Str(me.Name), LowerExpr(a.Value));
				if (me.NullConditional || MayYieldUnset(me.Target))
					return NullCondWrap(me.Target, target =>
					{
						var value = CompoundValue(a.Op[..^1], Op("GetPropertyValue", target, Str(me.Name)), LowerExpr(a.Value));
						return value == null ? Str("") : Op("SetPropertyValue", target, Str(me.Name), value);
					}, me.NullConditional);
				// Compound: capture the target once so a side-effecting target expression runs a single time.
				var t = NewTemp();
				var mval = CompoundValue(a.Op[..^1], Op("GetPropertyValue", Id(t), Str(me.Name)), LowerExpr(a.Value));
				if (mval == null) { Diag($"compound assignment to a member ('{a.Op}') not yet lowerable"); return Str(""); }
				return Op("MultiStatement", Assign(Id(t), LowerExpr(me.Target)),
					Op("SetPropertyValue", Id(t), Str(me.Name), mval));
			}
			if (a.Target is DynMemberExpr dme)   // obj.%x% := v / obj.%x% op= v — capture target and the computed name once
			{
				if (a.Op == ":=")
					return dme.NullConditional || MayYieldUnset(dme.Target)
						? NullCondWrap(dme.Target, target => Op("SetPropertyValue", target, LowerExpr(dme.NameExpr), LowerExpr(a.Value)), dme.NullConditional)
						: Op("SetPropertyValue", LowerExpr(dme.Target), LowerExpr(dme.NameExpr), LowerExpr(a.Value));
				if (dme.NullConditional || MayYieldUnset(dme.Target))
					return NullCondWrap(dme.Target, target =>
					{
						var name = NewTemp();
						var value = CompoundValue(a.Op[..^1], Op("GetPropertyValue", target, Id(name)), LowerExpr(a.Value));
						return value == null ? Str("") : Op("MultiStatement",
							Assign(Id(name), LowerExpr(dme.NameExpr)),
							Op("SetPropertyValue", target, Id(name), value));
					}, dme.NullConditional);
				var dmt = NewTemp(); var dmn = NewTemp();
				var dmval = CompoundValue(a.Op[..^1], Op("GetPropertyValue", Id(dmt), Id(dmn)), LowerExpr(a.Value));
				if (dmval == null) { Diag($"compound assignment to a member ('{a.Op}') not yet lowerable"); return Str(""); }
				return Op("MultiStatement", Assign(Id(dmt), LowerExpr(dme.Target)), Assign(Id(dmn), LowerExpr(dme.NameExpr)),
					Op("SetPropertyValue", Id(dmt), Id(dmn), dmval));
			}
			if (a.Target is IndexExpr mie && IsMemberIndex(mie, out var owner, out var dynamicName, out var propName, allowOptional: true))
			{
				var spread = mie.Args.Any(x => x.Spread);
				var maybeOwner = mie.Target is MemberExpr { NullConditional: true } or DynMemberExpr { NullConditional: true };

				if (a.Op == ":=")
				{
					ExpressionSyntax SetMember(ExpressionSyntax target)
					{
						var name = dynamicName != null ? LowerExpr(dynamicName) : Str(propName);
						if (spread)
							return Op("SetPropertyValue", target, name, SpreadParams(mie.Args, trailing: LowerExpr(a.Value)));
						return Op("SetPropertyValue", [ target, name, ..LowerArgs(mie.Args), LowerExpr(a.Value) ]);
					}
					return maybeOwner || MayYieldUnset(owner) ? NullCondWrap(owner, SetMember, maybeOwner) : SetMember(LowerExpr(owner));
				}

				if (spread)
				{ Diag($"compound assignment ('{a.Op}') with a spread index is not yet supported"); return Str(""); }

				// Compound: capture the target, a dynamic name and each index once.
				ExpressionSyntax UpdateMember(ExpressionSyntax target)
				{
					var ops = new List<ExpressionSyntax>();
					ExpressionSyntax name = dynamicName == null ? Str(propName) : null;
					if (dynamicName != null)
					{
						var nameTemp = NewTemp();
						ops.Add(Assign(Id(nameTemp), LowerExpr(dynamicName)));
						name = Id(nameTemp);
					}
					var ids = new List<ExpressionSyntax>();
					foreach (var index in LowerArgs(mie.Args))
					{
						var indexTemp = NewTemp();
						ops.Add(Assign(Id(indexTemp), index));
						ids.Add(Id(indexTemp));
					}
					var updated = CompoundValue(a.Op[..^1], Op("GetPropertyValue", [ target, name, ..ids ]), LowerExpr(a.Value));
					if (updated == null) { Diag($"compound assignment to a member index ('{a.Op}') not yet lowerable"); return Str(""); }
					ops.Add(Op("SetPropertyValue", [ target, name, ..ids, updated ]));
					return Op("MultiStatement", CollectionsMarshal.AsSpan(ops));
				}
				if (maybeOwner || MayYieldUnset(owner))
					return NullCondWrap(owner, UpdateMember, maybeOwner);
				var ownerTemp = NewTemp();
				return Op("MultiStatement", Assign(Id(ownerTemp), LowerExpr(owner)), UpdateMember(Id(ownerTemp)));
			}
			if (a.Target is IndexExpr ie)
			{
				if (a.Op == ":=")
				{
					ExpressionSyntax SetIndex(ExpressionSyntax target)
					{
						// `x[idx*] := v`: the flattened index and the value share SetObject's params array, value last.
						if (ie.Args.Any(x => x.Spread))
							return Op("SetObject", target, SpreadParams(ie.Args, trailing: LowerExpr(a.Value)));
						ExpressionSyntax[] argv = [ target, ..LowerArgs(ie.Args), LowerExpr(a.Value) ];
						return Op("SetObject", argv);
					}
					return ie.NullConditional || MayYieldUnset(ie.Target)
						? NullCondWrap(ie.Target, SetIndex, ie.NullConditional)
						: SetIndex(LowerExpr(ie.Target));
				}
				// The compound forms capture each index into its own temp for the read-then-write; a spread would need
				// its flattened array captured instead. Rare enough that an honest diagnostic beats silently indexing
				// with the un-flattened array.
				if (ie.Args.Any(x => x.Spread))
				{ Diag($"compound assignment ('{a.Op}') with a spread index is not yet supported"); return Str(""); }

				if (ie.NullConditional || MayYieldUnset(ie.Target))
					return NullCondWrap(ie.Target, target =>
					{
						var lowered = LowerArgs(ie.Args);
						var temps = lowered.Select(_ => NewTemp()).ToArray();
						var ops = new ExpressionSyntax[temps.Length + 1];
						for (var k = 0; k < temps.Length; ++k)
							ops[k] = Assign(Id(temps[k]), lowered[k]);
						var ids = temps.Select(name => (ExpressionSyntax)Id(name)).ToList();
						var newValue = CompoundValue(a.Op[..^1], Op("GetIndex", Cons(target, ids)), LowerExpr(a.Value));
						if (newValue == null)
							return Str("");
						ExpressionSyntax[] set = [ target, ..ids, newValue ];
						ops[temps.Length] = Op("SetObject", set);
						return Op("MultiStatement", ops);
					}, ie.NullConditional);
				// Compound: capture the target and each index once.
				var tt = NewTemp();
				// Lower the target before borrowing the pooled index list; its arguments may reuse that list.
				var loweredTarget = LowerExpr(ie.Target);
				var loweredArgs = LowerArgs(ie.Args);
				var argTemps = loweredArgs.Select(_ => NewTemp()).ToArray();
				var ops = new ExpressionSyntax[argTemps.Length + 2];
				ops[0] = Assign(Id(tt), loweredTarget);
				for (int k = 0; k < argTemps.Length; k++) ops[k + 1] = Assign(Id(argTemps[k]), loweredArgs[k]);
				var idxIds = argTemps.Select(n => (ExpressionSyntax)Id(n)).ToList();
				var newVal = CompoundValue(a.Op[..^1], Op("GetIndex", Cons(Id(tt), idxIds)), LowerExpr(a.Value));
				if (newVal == null) { Diag($"compound assignment to an index ('{a.Op}') not yet lowerable"); return Str(""); }
				ExpressionSyntax[] setArgs = [Id(tt), ..idxIds, newVal];
				ops[^1] = Op("SetObject", setArgs);
				return Op("MultiStatement", ops);
			}
			if (a.Target is not NameExpr tn)
			{
				Diag($"{NodeAnchor(a)}unsupported assignment target: {a.Target.GetType().Name}" + (a.Target is BinaryExpr be ? $" op={be.Op}" : a.Target is UnaryExpr ue ? $" op={ue.Op}" : ""));
				return Str("");
			}
			if (ResolveWrite(tn, tn.Name, use, a.Op == "??=") is not { } target)
				return Str("");
			if (target.Write == null)
				return target.Read;

			var value = a.Op == ":=" ? LowerExpr(a.Value) : CompoundValue(a.Op[..^1], target.Read, LowerExpr(a.Value));
			if (value == null) { Diag($"compound assignment '{a.Op}' not yet lowerable"); return Str(""); }
			return target.Write(value);
		}

		private StatementSyntax LowerDecl(DeclStmt d)
		{
			var stmts = _scratchListStatements.Get();
			var keyword = _scope != null ? d.Keyword : "global";
			foreach (var item in d.Items)
			{
				var name = DeclItemName(item);
				if (name == null) { Diag($"unsupported declaration item: {item.GetType().Name}"); continue; }
				var lower = name;

				if (keyword == "static")
				{
					if (_scope?.Statics.TryGetValue(lower, out var field) != true) { Diag($"static '{name}' not registered"); continue; }
					var value = item is AssignExpr sa && sa.Op == ":=" ? sa.Value : null;
					// A static without an initializer stays unset.
					if (value != null)
						stmts.Add(ExprStmt(Assign(Id(field), LowerExpr(value))));
				}
				// A declaration item may also be an executable operation (`global x := 1`, `global x += 1`,
				// `global log .= "x"`, `global x++`): the name is declared and the operation runs.
				else if (item is AssignExpr a)
				{
					var assigned = FullExpression(lower: () => LowerAssign(a));
					stmts.Add(ExprStmt(assigned is InvocationExpressionSyntax or AssignmentExpressionSyntax ? assigned : Op("MultiStatement", assigned)));
				}
				else if (item is UnaryExpr)
					stmts.Add(LowerStmt(new ExpressionStmt(item)));
			}

			var result = stmts.Count == 0 ? null : keyword == "static" ? InitStatics(stmts) : stmts.Count == 1 ? stmts[0] : SyntaxFactory.Block(stmts);
			_scratchListStatements.Return(stmts);
			return result;
		}

		// Complete the declaration before publishing its flag, so a failed initializer retries the whole declaration.
		private StatementSyntax InitStatics(List<StatementSyntax> assignments)
		{
			var flag = NameMangler.StaticInitFlag(_scope.Impl, ++_staticInitCounter);
			_staticFieldSink.Add(SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(SyntaxFactory.PredefinedType(
				SyntaxFactory.Token(SyntaxKind.BoolKeyword))).AddVariables(SyntaxFactory.VariableDeclarator(Tok(flag))))
				.AddModifiers(PrivateTok, StaticTok, SyntaxFactory.Token(SyntaxKind.VolatileKeyword)));
			assignments.Add(ExprStmt(Assign(Id(flag), BoolLit(true))));
			return SyntaxFactory.IfStatement(SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, Id(flag)),
				SyntaxFactory.Block(assignments));
		}

		// a && b -> (KS_temp = a, IfTest(KS_temp) ? b : KS_temp);  a || b -> (KS_temp = a, IfTest(KS_temp) ? KS_temp : b).
		// The temp captures the left operand once; the right is only evaluated when needed (true short-circuit),
		// and the result is the operand value (matching Script.BooleanAnd/Or) rather than a bool.
		private ExpressionSyntax LowerShortCircuit(BinaryExpr b, bool andOp)
		{
			var tmp = NewTemp();
			var assign = Assign(Id(tmp), LowerExpr(b.Left));
			var cond = IfTest(Id(tmp));
			ExpressionSyntax ternary = SyntaxFactory.ParenthesizedExpression(andOp
				? SyntaxFactory.ConditionalExpression(cond, LowerExpr(b.Right), Id(tmp))
				: SyntaxFactory.ConditionalExpression(cond, Id(tmp), LowerExpr(b.Right)));
			if (MayYieldUnset(b.Left))
				ternary = SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(
					SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, Id(tmp), Null),
					Null, ternary));
			return Op("MultiStatement", assign, ternary);
		}

		private ExpressionSyntax LowerUnary(UnaryExpr u)
		{
			if (u.Op == "++" || u.Op == "--") return LowerIncDec(u);
			if (u.Postfix)
			{
				// Maybe / unset-permissive `expr?`: the inner call/member/index must not raise on an unset result, so
				// rewrite it to its *OrNull variant (`f()?` -> InvokeOrNull, `obj.p?` -> GetPropertyValueOrNull).
				if (u.Op == "?") return RewriteToOrNull(LowerExpr(u.Operand), throughChain: u.Operand is MemberExpr or DynMemberExpr or IndexExpr or CallExpr);
				Diag($"postfix '{u.Op}' not yet lowerable"); return Str("");
			}
			var propagate = MayYieldUnset(u.Operand);
			switch (u.Op)
			{
				case "!": case "not": return propagate ? PropagateUnary(u.Operand, value => Op("LogicalNot", value)) : Op("LogicalNot", LowerExpr(u.Operand));
				case "-":
					if (propagate) return PropagateUnary(u.Operand, value => Op("Minus", value));
					// A negative number is a constant, which static initializers and default parameters can then see.
					return LowerExpr(u.Operand) switch
					{
						LiteralExpressionSyntax { Token.Value: long l } => NumLit(unchecked(-l)),
						LiteralExpressionSyntax { Token.Value: double d } => NumLit(-d),
						var operand => Op("Minus", operand)
					};
				case "+": return propagate ? PropagateUnary(u.Operand, value => Op("Plus", value)) : Op("Plus", LowerExpr(u.Operand));
				case "&":
					RejectMaybeTarget(u.Operand, false);
					return MakeRefFor(u.Operand, _implicitRefs.Contains(u));
				case "~": return propagate ? PropagateUnary(u.Operand, value => Op("BitwiseNot", value)) : Op("BitwiseNot", LowerExpr(u.Operand));
				default: Diag($"unary '{u.Op}' not yet lowerable"); return Str("");
			}
		}

		// Postfix saves the value before applying the operator; receivers, indices and getters run once.
		private ExpressionSyntax LowerIncDec(UnaryExpr u)
		{
			RejectMaybeTarget(u.Operand, u.Postfix);
			var op = u.Op == "++" ? "Increment" : "Decrement";
			var setup = new List<ExpressionSyntax>();   // temp captures so a member/index target runs exactly once
			ExpressionSyntax read;
			Func<ExpressionSyntax, ExpressionSyntax> write;
			switch (u.Operand)
			{
				case NameExpr name:
					if (ResolveWrite(name, name.Name, VarUsage.Assign) is not { } target)
						return Str("");

					read = target.Read;
					write = value => target.Write(value);
					break;
				case MemberExpr me:
					var mt = NewTemp();
					setup.Add(Assign(Id(mt), LowerExpr(me.Target)));
					read = Op("GetPropertyValue", Id(mt), Str(me.Name));
					write = value => Op("SetPropertyValue", Id(mt), Str(me.Name), value);
					break;
				case IndexExpr mie when IsMemberIndex(mie, out var owner, out var dynamicName, out var propName):
					if (mie.Args.Any(x => x.Spread))
					{ Diag($"'{u.Op}' with a spread index is not yet supported"); return Str(""); }

					var ownerTemp = NewTemp();
					setup.Add(Assign(Id(ownerTemp), LowerExpr(owner)));
					ExpressionSyntax memberName = Str(propName);
					if (dynamicName != null)
					{
						var nameTemp = NewTemp();
						setup.Add(Assign(Id(nameTemp), LowerExpr(dynamicName)));
						memberName = Id(nameTemp);
					}
					var memberIds = new List<ExpressionSyntax>();
					foreach (var index in LowerArgs(mie.Args))
					{
						var indexTemp = NewTemp();
						setup.Add(Assign(Id(indexTemp), index));
						memberIds.Add(Id(indexTemp));
					}
					read = Op("GetPropertyValue", [ Id(ownerTemp), memberName, ..memberIds ]);
					write = value => Op("SetPropertyValue", [ Id(ownerTemp), memberName, ..memberIds, value ]);
					break;
				case IndexExpr ie:
					if (ie.Args.Any(x => x.Spread))
					{ Diag($"'{u.Op}' with a spread index is not yet supported"); return Str(""); }

					var it = NewTemp();
					setup.Add(Assign(Id(it), LowerExpr(ie.Target)));
					var idx = LowerArgs(ie.Args);
					var argTemps = idx.Select(_ => NewTemp()).ToArray();
					for (int k = 0; k < argTemps.Length; k++) setup.Add(Assign(Id(argTemps[k]), idx[k]));
					var idxIds = argTemps.Select(n => (ExpressionSyntax)Id(n)).ToList();
					read = Op("GetIndex", Cons(Id(it), idxIds));
					write = value => Op("SetObject", [Id(it), .. idxIds, value]);
					break;
				case DerefExpr dr:
					var operation = SyntaxFactory.ParenthesizedLambdaExpression()
						.WithParameterList(SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(new[]
						{ SyntaxFactory.Parameter(Tok("KS_operand")), SyntaxFactory.Parameter(Tok("KS_unused")) })))
						.WithExpressionBody(Op(op, Id("KS_operand")));
					return Op("DerefUpdate", DerefScope, DerefTarget(dr.Name), operation, Null, BoolLit(u.Postfix));
				default:
					Diag($"'{u.Op}' on {u.Operand.GetType().Name} not yet lowerable"); return Str("");
			}
			var old = u.Postfix ? NewTemp() : null;
			var updated = write(Op(op, u.Postfix ? Id(old) : read));
			if (updated is AssignmentExpressionSyntax)
				updated = SyntaxFactory.ParenthesizedExpression(updated);
			if (u.Postfix)
			{
				ExpressionSyntax[] seq = [..setup, Assign(Id(old), read), updated, Id(old)];
				return Op("MultiStatement", seq);
			}
			if (setup.Count == 0) return updated;
			ExpressionSyntax[] pre = [..setup, updated];
			return Op("MultiStatement", pre);
		}

		// An expression whose unset result must not raise, either because the value is discarded (a statement, or a
		// non-final item of a sequence) or because it becomes this function's own no-value return (a tail call, which
		// propagates an implicit blank-unset return). Lowering a call the way a call-as-statement is lowered yields
		// null rather than raising. [v2.1-alpha.29+]
		private ExpressionSyntax LowerAllowingUnset(Expr e) =>
			e is GroupExpr group ? LowerAllowingUnset(group.Inner)
			: e is SequenceExpr sequence ? Op("MultiStatement", sequence.Items.Select(LowerAllowingUnset).ToArray())
			: e is CallExpr call ? LowerCall(call, statement: true) : LowerExpr(e);

		// #Warn NamedArg: check `f(Name: v)` against the callee's signature when the callee is a BARE NAME whose
		// signature is knowable here -- a function declared in this compilation, or a built-in. Dispatch is by value at
		// run time (a function name is an ordinary variable that could hold something else by the time the call runs),
		// so this is a warning rather than an error; the binder re-checks and throws. It still catches a misspelling at
		// build time across the whole built-in surface, which is where named arguments are most used.
		private void CheckNamedArgs(CallExpr c)
		{
			if (c.Callee is not NameExpr ne) return;

			// Nothing to check unless the call actually names something. This runs for every bare-name call in the
			// program, and resolving the callee below forces the callee's parameter map to be built -- so the test
			// has to come before that work, not after it.
			var named = false;

			foreach (var a in c.Args)
				if (a.Name != null) { named = true; break; }

			// Only a name written literally is checkable. A call whose names are ALL dynamic (`f(%x%: 1)`) has
			// nothing to compare against a signature, so it must not force the callee's parameter map to be built.
			if (!named) return;

			var lower = ne.Name;

			// The names the callee accepts, in parameter order -- the ordering matters, because a name resolving to
			// a position the positional arguments already covered is the "supplied twice" case. A VARIADIC callee absorbs
			// any name it does not declare and hands it on (see NamedArgBinder.Bind), so it leaves nothing to warn about.
			var names = ParamNames(ResolveTarget(lower));

			if (names == null) return;

			var at = ExprAnchor(c);   // carries the file too, so an #included call site reports its own path
			// Positional arguments cover the leading parameters one for one -- but an OMITTED slot (`f(, x: 1)`)
			// supplied nothing, so a name is entitled to fill it; only a slot holding a real value collides. A
			// spread's length is unknowable here, so the collision half of the check is skipped when one appears.
			// `!IsNamed`, not `Name == null`: a dynamically named slot supplies a parameter by name, so counting it as
			// positional here would have it collide with a literal name that legitimately fills a later parameter.
			var positional = c.Args.Any(a => a.Spread) ? 0 : c.Args.Count(a => !a.IsNamed);

			foreach (var a in c.Args)
			{
				// Dynamic names carry no literal to match; the runtime binder is what checks those.
				if (a.Name == null)
					continue;

				var at1 = names.FindIndex(n => string.Equals(n, a.Name, System.StringComparison.OrdinalIgnoreCase));

				// The same two messages the runtime binder raises, from the same builders -- the warning and the
				// error a script hits for one mistake must not read differently.
				if (at1 < 0)
					Warn(WarningKind.NamedArg, at,
						 Keysharp.Internals.Invoke.NamedArgBinder.UnknownNameMessage(a.Name, ne.Name, names));
				else if (at1 < positional && c.Args[at1].Value != null)
					Warn(WarningKind.NamedArg, at,
						 Keysharp.Internals.Invoke.NamedArgBinder.SuppliedTwiceMessage(a.Name, ne.Name));
			}
		}

		// The names a function binds by name, or a class's __New when `MyClass(x: 1)` constructs one. A script declaration
		// carries no receiver, so these line up with the call's arguments as written. Null for a variadic callee, a module
		// object, and a script class without an instance __New of its own, which takes an inherited one this cannot see.
		private List<string> ParamNames(NameTarget target)
		{
			var ps = target?.Decl switch
			{
				FunctionDecl fd => fd.Params,
				ClassDecl cd => cd.Methods.FirstOrDefault(m => !m.Static && StringComparer.OrdinalIgnoreCase.Equals(m.Name, "__New"))?.Params,
				_ => null
			};

			if (ps != null)
				return ps.Any(p => p.Variadic) ? null : ps.Select(p => p.Name).ToList();
			var inline = target?.InlineDeclaration switch
			{
				TypeDeclarationSyntax inlineType => inlineType.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(method =>
					IsScriptVisible(method) && !InlineFacts(method).Hidden && !method.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword))
					&& method.Identifier.ValueText == "__New"),
				_ => null
			};
			if (inline != null)
				return inline.ParameterList.Parameters.Any(IsObjectParams) ? null
					: inline.ParameterList.Parameters.Select(parameter => InlineDeclaredName(parameter, parameter.Identifier.ValueText)).ToList();

			// Another module's function or class, as the surface has its shape. An anonymous parameter has no name a call
			// can give.
			if (target?.Function != null || target?.Class != null)
			{
				var names = target.Function != null ? target.Function.Parameters : target.Class.Constructor;
				return names.IsDefault ? null : [.. names];
			}

			return target?.Builtin is { } builtin && !(builtin is Type type && Script.IsModule(type))
				? BuiltinParamNames(builtin) : null;
		}

		private ExpressionSyntax LowerCall(CallExpr c, bool statement)
		{
			// Declarative #Package is resolved while compiling and needs no provider in the produced artifact.
			// A statically visible imperative call does: a literal provider prefix is precise, while computed package
			// names conservatively carry NuGet and let an unanticipated provider report its normal runtime error.
			if (c.Callee is MemberExpr member && IsLoadPackageMember(member))
				_result.Providers.Add(LoadPackageProvider(c));
			else if (c.Callee is MemberExpr runtimeMember)
				TrackRuntimeMember(runtimeMember);

			if (c.Args.Count != 0) CheckNamedArgs(c);

			// IsSet(member/index/call) must not throw on an unset target — rewrite the arg to its *OrNull form.
			bool isSet = c.Callee is NameExpr ne && StringComparer.OrdinalIgnoreCase.Equals(ne.Name, "IsSet")
				&& c.Args.Count == 1 && c.Args[0].Value != null && !c.Args[0].Spread;
			var callArguments = NativeStringArguments(c);
			var keptArgument = KeptStrPtrArgument(c, callArguments);

			// The call arguments (shared by both the normal and the null-conditional path).
			List<ExpressionSyntax> CallArgs() =>
				callArguments.Any(a => a.Spread) ? new() { SpreadParams(callArguments) }
				: isSet ? new() { RewriteToOrNull(LowerExpr(c.Args[0].Value)) }
				: keptArgument != null ? new() { SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, Id(keptArgument), LowerExpr(callArguments[0].Value)) }
				: LowerArgs(callArguments);

			// `obj?.M(args)` (null-conditional method) / `obj?.()` (null-conditional call): evaluate the target once;
			// if unset, short-circuit to null without evaluating the call (or its args). Matches the canonical chain.
			// A chain of constant module names cannot be unset, so what it names needs no lookup or check.
			var constant = c.Callee is MemberExpr && HasImports ? NativeCallTarget(c.Callee) : null;
			var field = FunctionField(constant);
			if (c.Callee is MemberExpr mc && field == null && (mc.NullConditional || MayYieldUnset(mc.Target)))
				return NullCondWrap(mc.Target, tt => Op(statement ? "InvokeOrNull" : "Invoke", Cons2(tt, Str(mc.Name), CallArgs())), mc.NullConditional, free: OpensFile(mc.Target));
			if (c.Callee is DynMemberExpr dmc && MayYieldUnset(dmc))
				return DynMemberWrap(dmc, (tt, name) => Op(statement ? "InvokeOrNull" : "Invoke", Cons2(tt, name, CallArgs())));
			if (c.NullConditional || MayYieldUnset(c.Callee))
				return NullCondWrap(c.Callee, tt => Op(statement ? "InvokeOrNull" : "Invoke", Cons2(tt, Null, CallArgs())), c.NullConditional);

			// A member callee names the member to resolve; a bare callee is the call form `f(args)`, which the
			// runtime distinguishes by a null name (see Script.InvokeOrNull).
			ExpressionSyntax[] args;
			if (c.Callee is MemberExpr fm && OpensFile(fm.Target))
				return TemporaryReceiver(fm.Target, tt => Op(statement ? "InvokeOrNull" : "Invoke", Cons2(tt, Str(fm.Name), CallArgs())), free: true);
			// A no-value error names the callee as written, so a spelling other than the function's goes along, unless a statement
			// discards the value.
			if (c.Callee is MemberExpr m)
			{
				if (field != null && !statement && m.Name != FunctionName(constant)) return Op("InvokeAs", Cons2(field, Str(m.Name), CallArgs()));
				args = field != null ? Cons2(field, Null, CallArgs()) : Cons2(LowerExpr(m.Target), Str(m.Name), CallArgs());
			}
			else if (c.Callee is DynMemberExpr dm) args = Cons2(LowerExpr(dm.Target), LowerExpr(dm.NameExpr), CallArgs());
			else if (c.Callee is NameExpr bare && !statement && WrittenOtherwise(bare)) return Op("InvokeAs", Cons2(LowerExpr(bare), Str(bare.Name), CallArgs()));
			else args = Cons2(LowerExpr(c.Callee), Null, CallArgs());
			return Op(statement ? "InvokeOrNull" : "Invoke", args);
		}

		// A variable's function is known only at run time, so its name goes along too.
		private bool WrittenOtherwise(NameExpr callee) => !IsValueKeyword(callee.Name) && ResolveTarget(callee.Name) switch
		{
			null => true,
			// The code holds no other file's spelling, so such a call always passes the name as it is written (D16).
			{ Function: { IsCompiled: false, Field: not null, Spelling: null } } => true,
			var target => FunctionName(target) is { } name && name != callee.Name
		};

		private static string FunctionName(NameTarget target) => target switch
		{
			{ Decl: FunctionDecl function } => function.Name,
			{ Function.Spelling: { } spelling } => spelling,
			{ Builtin: System.Reflection.MethodInfo method } => Script.GetUserDeclaredName(method) ?? method.Name,
			_ => null
		};

		// Only an import makes a name constant, and most scripts have none, which spares them resolving every receiver twice.
		private bool HasImports => _importMembers.Count != 0 || _importScopes.Count != 0 || _ahkModule != null;

		// The field holding the function a chain of constants reaches, which a read-only module name cannot change, so a call
		// need not look it up. Null for what only the receiver can answer: a variable, a class, a property, a #CSharp member, a
		// name the module does not declare and a hidden built-in, which a dynamic lookup does not find.
		private ExpressionSyntax FunctionField(NameTarget target) => target switch
		{
			{ Module: { } module, Function.Field: { } field } => Access(ModuleOwner(module) + "." + field),
			{ Builtin: System.Reflection.MethodInfo method } when !method.IsDefined(typeof(PublicHiddenFromUser), false) => BuiltinFieldRef(method),
			_ => null
		};

		// `Ks.DotNet` or `Ks.Cosh`: a built-in nested module or a function is as constant as the chain reaching it.
		private ExpressionSyntax ConstantMember(MemberExpr member) => !HasImports ? null : NativeCallTarget(member) switch
		{
			{ Builtin: Type type } when Script.IsModule(type) => BuiltinFieldRef(type),
			var target => FunctionField(target)
		};

		// AutoHotkey hands DllCall and ComCall a naked variable itself where a Str or WStr type precedes it, and StrPtr
		// likewise, so native code can write to the variable: those arguments are passed by reference. The type is known
		// here only where it is written as a literal.
		private List<Argument> NativeStringArguments(CallExpr call)
		{
			if (!call.Args.Where((a, i) => (NakedVariable(a.Value) != null || Unparen(a.Value) is DerefExpr) && AtNativeStringPosition(call, i)).Any())
				return call.Args;

			var method = NativeCallTarget(call.Callee)?.Builtin;
			// Where the type/value pairs begin, or 0 for StrPtr's one argument.
			var pairs = method?.Name switch
			{
				"DllCall" when method.DeclaringType == typeof(Keysharp.Builtins.Dll) => 1,
				"ComCall" when method.DeclaringType == typeof(Keysharp.Builtins.COM.Com) => 2,
				"StrPtr" when method.DeclaringType == typeof(Keysharp.Builtins.Strings) && call.Args.Count == 1 => 0,
				_ => -1
			};
			if (pairs < 0) return call.Args;

			List<Argument> result = null;
			for (var i = 0; i < call.Args.Count; i++)
			{
				var arg = call.Args[i];
				// A spread makes subsequent type/value positions unknowable until runtime.
				if (arg.Spread || (arg.IsNamed && !(pairs == 0 && string.Equals(arg.Name, "Value", System.StringComparison.OrdinalIgnoreCase)))) break;
				if (pairs != 0 && (i <= pairs || ((i - pairs) & 1) == 0 || !IsLiteralStringType(call.Args[i - 1].Value))) continue;
				// `%name%` is the variable it finds, as AutoHotkey resolves it before the call, unless the function's scope
				// was built only to read, which IsDerefWrite settles by the callee's spelling.
				if (Unparen(arg.Value) is DerefExpr deref ? _derefScope == false || MayYieldUnset(deref.Name) : !IsNativeStringVariable(arg.Value)) continue;

				var reference = new UnaryExpr("&", arg.Value, false) { Line = arg.Value.Line, Column = arg.Value.Column, File = arg.Value.File, Site = arg.Value.Site };
				_ = _implicitRefs.Add(reference);
				result ??= new(call.Args);
				result[i] = new(reference, false, arg.Name, arg.NameExpr);
			}
			return result ?? call.Args;
		}

		// StrPtr pins a value's copy for as long as the string lives, and a temporary must outlive the statement using
		// its address, as in AutoHotkey, so the scope keeps each call site's latest argument alive. A variable passes
		// its own memory instead, and a literal lives forever.
		private string KeptStrPtrArgument(CallExpr call, List<Argument> args)
		{
			if (args.Count != 1 || args[0].Spread || args[0].IsNamed
					|| args[0].Value is null or LiteralExpr or UnaryExpr { Op: "&" }
					|| !StringComparer.OrdinalIgnoreCase.Equals((call.Callee as NameExpr)?.Name, "StrPtr")
					|| NativeCallTarget(call.Callee)?.Builtin is not { Name: "StrPtr" } method || method.DeclaringType != typeof(Keysharp.Builtins.Strings))
				return null;

			var temp = NewTemp();
			_scopeKeptTemps.Add(temp);
			return temp;
		}

		// A File FileOpen returns straight into a member access is closed where AutoHotkey frees it, at the end of the full
		// expression, so `FileOpen(p).Handle` stays open for the rest of it.
		private bool OpensFile(Expr target) => target switch
		{
			GroupExpr group => OpensFile(group.Inner),
			CallExpr { NullConditional: false } call => NativeCallTarget(call.Callee)?.Builtin is System.Reflection.MethodInfo { Name: "FileOpen" } method
				&& method.DeclaringType == typeof(Keysharp.Builtins.Files),
			_ => false
		};

		// Keeps a temporary receiver until its full expression ends (see FullExpression), then frees it if it is unreachable.
		private ExpressionSyntax TemporaryReceiver(Expr target, System.Func<ExpressionSyntax, ExpressionSyntax> access, bool free)
		{
			var t = NewTemp(false);
			var accessed = access(SyntaxFactory.ParenthesizedExpression(Assign(Id(t), LowerExpr(target))));

			_receiverTemps.Add((t, free));
			return accessed;
		}

		// A directly called local function keeps receivers through evaluation and releases them even if it throws.
		private ExpressionSyntax FullExpression(Expr expression = null, System.Func<ExpressionSyntax> lower = null)
		{
			var saved = _receiverTemps;
			_receiverTemps = _scratchReceiverTemps.Get();

			try
			{
				var value = lower != null ? lower() : LowerExprCore(expression);
				if (_receiverTemps.Count == 0)
					return value;

				var result = NewTemp(false);
				var name = NewTemp(false);
				var body = new List<StatementSyntax> { DeclLocal(ObjType, result, Null) };
				StatementSyntax cleanup = null;
				foreach (var (temp, free) in _receiverTemps)
				{
					body.Add(DeclLocal(ObjType, temp, Null));
					var release = free ? ExprStmt(Op("ReleaseTemporary", Id(result), Id(temp))) : CallStmt("System.GC.KeepAlive", Id(temp));
					cleanup = cleanup == null ? release : TryFinally(SyntaxFactory.Block(cleanup), SyntaxFactory.Block(release));
				}

				body.Add(TryFinally(SyntaxFactory.Block(SyntaxFactory.ReturnStatement(Assign(Id(result), value))), SyntaxFactory.Block(cleanup)));
				_pendingScopeFuncs.Add(SyntaxFactory.LocalFunctionStatement(ObjType, Tok(name))
					.WithParameterList(EmptyParams()).WithBody(SyntaxFactory.Block(body)));
				return Inv(Id(name));
			}
			finally
			{
				_scratchReceiverTemps.Return(_receiverTemps);
				_receiverTemps = saved;
			}
		}

		// Resolve the built-in itself so shadowing names or methods retain their parameter contracts. A value keyword is
		// never what an import of that name binds: `this` in a method is the receiver.
		private NameTarget NativeCallTarget(Expr callee) => callee switch
		{
			NameExpr name => IsValueKeyword(name.Name) ? null : ResolveTarget(name.Name),
			MemberExpr member => MemberTarget(NativeCallTarget(member.Target), member.Name),
			GroupExpr group => NativeCallTarget(group.Inner),
			_ => null
		};

		private bool IsNativeStringVariable(Expr value)
		{
			if (NakedVariable(value) is not { } name) return false;
			var lower = name.Name;
			if (IsValueKeyword(lower) || ResolveWrite(name, name.Name, VarUsage.Reference, maybe: true, writing: false) is not { Write: not null }) return false;
			var variable = _scope?.Find(lower) ?? default;
			return variable.Storage is VarStorage.Local or VarStorage.ByRef || StaticField(lower, variable, writing: false) != null;
		}

		private void TrackRuntimeMember(MemberExpr member)
		{
			if (IsLoadPackageMember(member))
				_result.Providers.Add("nuget");
			else if (StringComparer.OrdinalIgnoreCase.Equals(member.Name, nameof(Module.Import))
				&& NativeCallTarget(member.Target)?.Builtin is Type type && type == typeof(Module))
				TrackRuntimeComponent(FindModuleMember(type, member.Name) as System.Reflection.MethodInfo);
		}

		private string LoadPackageProvider(CallExpr call)
		{
			if (call.Args.Count != 0 && call.Args[0].Value is LiteralExpr { Kind: LiteralKind.String } literal)
			{
				var id = DecodeString(literal.Raw);
				var colon = id.IndexOf(':');

				if (colon > 0)
				{
					var provider = id[..colon];

					if (Keysharp.Internals.Os.PackageProviderRegistry.IsValidProviderName(provider))
						return provider.ToLowerInvariant();
				}
			}

			return "nuget";
		}

		private ExpressionSyntax LowerObject(ObjectExpr o)
		{
			var i = 0;
			var args = new ExpressionSyntax[o.Entries.Count * 2];
			foreach (var en in o.Entries) { args[i++] = LiteralKey(en.Key); args[i++] = LowerExpr(en.Value); }
			return Inv(Access("Keysharp.Builtins.KeysharpObject.Literal"), args);
		}

		// An object-literal key or argument name. A bare identifier and a string literal are literal names; everything else
		// (`%x%` deref, `(expr)`, numbers) is a DYNAMIC key, evaluated here and converted to a string by the object or
		// NamedArgs it names.
		private ExpressionSyntax LiteralKey(Expr key) => key switch
		{
			NameExpr n => Str(n.Name),
			LiteralExpr l when l.Kind == LiteralKind.String => Str(DecodeString(l.Raw)),
			// `{ %x% : v }`: the key is the VALUE of x (a dynamic property name), not a variable deref of x's value.
			DerefExpr d => LowerExpr(d.Name),
			_ => LowerExpr(key)
		};

		// Builds a collection expression for an argument list containing a spread.
		// Targets a params object[]: normal args are expression elements, `arr*` becomes a spread element.
		//
		// A spread re-emits whatever its source carries, named arguments included -- that is the whole forwarding
		// story, and it is why no shape here needs a repair pass or an order check. The parser keeps a spread from
		// following a named argument, so the container NamedArgs() builds still lands last.
		//
		// `trailing` appends one extra expression after everything (SetObject wants the assigned value after the
		// flattened index).
		private ExpressionSyntax SpreadParams(List<Argument> args, ExpressionSyntax trailing = null)
		{
			if (trailing == null && args.Count == 1 && args[0].Spread)
				return Op("FlattenValues", args[0].Value == null ? Null : LowerExpr(args[0].Value));

			var elems = new List<CollectionElementSyntax>(args.Count + 2);
			var positional = SplitNamed(args, out var named);

			foreach (var a in positional)
				elems.Add(a.Spread
						  ? SyntaxFactory.SpreadElement(Op("FlattenValues", a.Value == null ? Null : LowerExpr(a.Value)))
						  : SyntaxFactory.ExpressionElement(a.Value == null ? Null : LowerExpr(a.Value)));

			if (named != null)
				elems.Add(SyntaxFactory.ExpressionElement(NamedArgsOf(named)));

			if (trailing != null)
				elems.Add(SyntaxFactory.ExpressionElement(trailing));

			return SyntaxFactory.CollectionExpression(SyntaxFactory.SeparatedList(elems));
		}

		private List<ExpressionSyntax> LowerArgs(List<Argument> args)
		{
			var list = _scratchLowerArgsExpressionsDangerous.Get();
			list.Clear();//Special case where we clear on Get() instead of Return();
			var positional = SplitNamed(args, out var named);

			foreach (var a in positional)
				list.Add(a.Value == null ? Null : LowerExpr(a.Value));   // omitted argument -> null (runtime treats as unset)

			if (named != null)
				list.Add(NamedArgsOf(named));

			// `f(unset)` lowers to a bare null, which a `params object[]` takes as the array itself -- no
			// arguments at all, where AutoHotkey passes one unset element. The cast forces the packing.
			// Keyed on the source keyword, since an omitted argument lowers to the same null and stays omitted.
			if (list.Count == 1 && named == null && positional.Count == 1
					&& positional[0].Value is NameExpr un && StringComparer.OrdinalIgnoreCase.Equals(un.Name, "unset"))
				list[0] = SyntaxFactory.CastExpression(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword)), list[0]);

			_scratchLowerArgsExpressionsDangerous.Return(list);//Note this return doesn't clear because it will be used very briefly and modified by the caller.
			return list;//This is somewhat dangerous, but provides a large reduction in allocations. Revert back to a normal allocation if this ever causes errors.
		}

		// One `Script.NamedArgs("n1", v1, "n2", v2)` carrying every name of a call, which the callers above append
		// LAST. That is what lets the runtime find a call's names with a single test on the last element, and every
		// forwarding hop -- a spread, a variadic collection, Func.Bind -- pass them along without knowing they are
		// there. Lowered after the positional arguments so the call still evaluates left to right.
		private ExpressionSyntax NamedArgsOf(List<Argument> named)
		{
			var i = 0;
			var nameValues = new ExpressionSyntax[named.Count * 2];

			foreach (var a in named)
			{
				// A dynamic name (`%x%: v`) is lowered exactly as the same text lowers as an object-literal key, so
				// the two forms cannot drift apart in what they compute or in how a non-string result is coerced.
				nameValues[i++] = a.Name != null ? Str(a.Name) : LiteralKey(a.NameExpr);
				nameValues[i++] = LowerExpr(a.Value);
			}

			return Op("NamedArgs", nameValues);
		}

		// ---- control flow ----

		// while cond { body } -> Push; try { while(true) { Inc(); if (!IsTrueAndRunning(cond)) break; body [; if(until) break] } } finally { Pop }
		// A_Index is advanced before the condition, as AHK does, so the condition sees the iteration it decides on. A
		// loop with an Else takes the count back when the condition ends it, so the Else test still sees 0 iterations.
		// IsTrueAndRunning rather than a bare IfTest, as every other loop form uses: it carries the per-iteration
		// message check, and without it a `while` whose body calls nothing never polls and never sees the exit.
		private StatementSyntax LowerWhile(WhileStmt w)
		{
			var id = ++_flowCounter;
			var frame = PushLoop(id);
			var body = WrapLoopBody(LowerBody(w.Body), w.Until, frame, w);
			PopLoop();
			var exit = new List<StatementSyntax>();
			if (w.Else != null)
				exit.Add(ExprStmt(SyntaxFactory.PostfixUnaryExpression(SyntaxKind.PostDecrementExpression, Member(Id("KS_loop" + id), "index"))));
			exit.Add(SyntaxFactory.BreakStatement());
			var test = SyntaxFactory.IfStatement(
				SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, Inv(Access("Keysharp.Runtime.Flow.IsTrueAndRunning"), LowerExpr(w.Cond))),
				SyntaxFactory.Block(exit));
			body = body.WithStatements(body.Statements.InsertRange(0, [CallStmt("Keysharp.Runtime.Loops.Inc"), test]));
			var loop = SyntaxFactory.WhileStatement(SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression), body);
			return LoopBlock(id, frame, "Normal", SyntaxFactory.Block(loop), w.Else);
		}

		private StatementSyntax LowerLoop(LoopStmt lp)
		{
			// Loops.Loop(count), or Loops.Loop() for the infinite form; its enumerator advances A_Index on MoveNext and
			// IsTrueAndRunning runs the per-iteration message check.
			var id = ++_flowCounter;
			var ev = "KS_e" + id;
			var header = _scratchListStatements.Get();
			var countArgs = lp.Count == null ? [] : new[] { LoopHeader(header, id, LowerExpr(lp.Count)) };
			var enumInit = Inv(Member(Inv(Access("Keysharp.Runtime.Loops.Loop"), countArgs), "GetEnumerator"));
			var cond = Inv(Access("Keysharp.Runtime.Flow.IsTrueAndRunning"), Inv(Member(Id(ev), "MoveNext")));
			var frame = PushLoop(id);
			var body = WrapLoopBody(LowerBody(lp.Body), lp.Until, frame, lp);
			PopLoop();
			var loop = SyntaxFactory.WhileStatement(cond, body);
			var block = LoopBlock(id, frame, "Normal", SyntaxFactory.Block(LocalDeclVar(ev, enumInit), loop), lp.Else, header);
			_scratchListStatements.Return(header);
			return block;
		}

		// Loop Parse/Files/Read/Reg <args>: same Push/while(MoveNext)/Pop shape as LowerLoop, but the enumerator is
		// the matching Loops.LoopXxx(args) and the pushed LoopType drives A_LoopField/A_LoopFile* accessors. The
		// enumerator is disposed when the loop ends, so leaving it early closes its file, directory or registry handle.
		// Loop Read also learns whether an Else follows, which takes over from the error for a file that is not found.
		private StatementSyntax LowerSpecialLoop(SpecialLoopStmt sl)
		{
			var (method, loopType) = SpecialLoops[sl.Kind];
			var id = ++_flowCounter;
			var ev = "KS_e" + id;
			var header = new List<StatementSyntax>();
			var argExprs = sl.Args.Select(a => a == null ? Null : LoopHeader(header, id, LowerExpr(a))).ToList();
			if (sl.Kind == "read" && sl.Else != null)
			{
				while (argExprs.Count < 2)
					argExprs.Add(Null);
				argExprs.Add(SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression));
			}
			var enumInit = Inv(Member(Inv(Access("Keysharp.Runtime.Loops." + method), CollectionsMarshal.AsSpan(argExprs)), "GetEnumerator"));
			var cond = Inv(Access("Keysharp.Runtime.Flow.IsTrueAndRunning"), Inv(Member(Id(ev), "MoveNext")));
			var frame = PushLoop(id);
			var body = WrapLoopBody(LowerBody(sl.Body), sl.Until, frame, sl);
			PopLoop();
			var loop = SyntaxFactory.WhileStatement(cond, body);
			return LoopBlock(id, frame, loopType, SyntaxFactory.Block(ExprStmt(Assign(Id(ev), enumInit)), loop), sl.Else, header, ev);
		}

		// Pushes a loop frame (consuming the labels naming this loop) and returns it.
		private LoopFrame PushLoop(int id)
		{
			var f = new LoopFrame { Id = id, Labels = _pendingLoopLabels };
			_pendingLoopLabels = null;
			_loopFrames.Add(f);
			return f;
		}
		private void PopLoop() => _loopFrames.RemoveAt(_loopFrames.Count - 1);
		// A label's C# identifier. A callable declares each name once, and no generated label starts with KS_lbl_.
		private static string LabelId(ScriptLabel label) => "KS_lbl_" + label.Name;

		// Appends the `_next:` label a continue of this loop targets, then the trailing `Until` break, which AHK also
		// evaluates after a continue. Every iteration then records the loop's own location, as its condition or
		// enumerator runs next. A body which cannot complete gets neither, as neither could run, but its Until is lowered
		// all the same: that binds the named functions it declares, marks the variables it captures and reports its errors.
		private BlockSyntax WrapLoopBody(BlockSyntax body, Expr until, LoopFrame frame, Stmt loop)
		{
			if (frame.NeedsNext)
				body = body.WithStatements(body.Statements.Add(NextLabel(frame.Id)));

			if (EndPointUnreachable(body))
			{
				if (until != null)
					LowerUnreachable(until);
				return body;
			}

			if (until != null)
				body = body.AddStatements(Stamp(until), SyntaxFactory.IfStatement(IfTest(LowerExpr(until)), SyntaxFactory.BreakStatement()));
			return body.AddStatements(Stamp(loop));
		}

		// Lowers an expression which never runs and drops the result, then the temporaries and anonymous local functions
		// only it used, as C# reports each as unused. A named fat arrow in it stays, bound by its closure initializer.
		private void LowerUnreachable(Expr expression)
		{
			var (temps, keptTemps, functions, inits) = (_scopeTemps.Count, _scopeKeptTemps.Count, _pendingScopeFuncs.Count, _pendingScopeClosureInits.Count);
			_ = LowerExpr(expression);
			_scopeTemps.RemoveRange(temps, _scopeTemps.Count - temps);
			_scopeKeptTemps.RemoveRange(keptTemps, _scopeKeptTemps.Count - keptTemps);

			if (_pendingScopeFuncs.Count == functions)
				return;

			var bound = _pendingScopeClosureInits.Skip(inits).SelectMany(init => init.DescendantNodes().OfType<IdentifierNameSyntax>())
				.Select(name => name.Identifier.Text).ToHashSet();

			for (var i = _pendingScopeFuncs.Count - 1; i >= functions; i--)
				if (_pendingScopeFuncs[i] is LocalFunctionStatementSyntax function && !bound.Contains(function.Identifier.Text))
					_pendingScopeFuncs.RemoveAt(i);
		}

		// break/continue always `goto` the target loop's `_end`/`_next` label: a C# continue would skip the Until test that
		// `_next` precedes, and neither C# statement reaches past the innermost loop, while AHK names any enclosing one by
		// level or label. Resolves an optional level-N or source-label target. Matches canonical.
		private StatementSyntax LowerBreakContinue(JumpStmt statement, bool isBreak)
		{
			// As in AutoHotkey, the target is checked when the script loads, so it cannot be computed; a named one must be a
			// label of this function, there must be a loop to leave (a switch is none, and none outside the function or an
			// enclosing finally body is reachable), and a level or label must pick one of those loops.
			if (!ConstantJumpTarget(statement, out var target))
			{
				Diag($"{NodeAnchor(statement)}Parameter #1 invalid.");
				return null;
			}

			var level = 0;
			var numeric = target != null && LoopLevel(target, out level);

			if (target != null && !numeric && !CallableLabels().ByName.ContainsKey(target))
			{
				Diag($"{NodeAnchor(statement)}Label not found in current scope: {target}");
				return null;
			}

			var count = _loopFrames.Count - _loopBase;
			if (count == 0)
			{
				Diag($"{NodeAnchor(statement)}Break/Continue must be enclosed by a Loop.");
				return null;
			}

			LoopFrame frame = null;
			if (target == null)
				frame = _loopFrames[^1];
			else if (numeric)
			{
				if (level >= 1 && level <= count)
					frame = _loopFrames[^level];
			}
			else
				for (var i = _loopFrames.Count - 1; i >= _loopBase; i--)
					if (_loopFrames[i].Labels?.Contains(target, StringComparer.OrdinalIgnoreCase) == true)
					{
						frame = _loopFrames[i];
						break;
					}

			if (frame == null)
			{
				Diag($"{NodeAnchor(statement)}Parameter #1 invalid.");
				return null;
			}

			if (isBreak) { frame.NeedsEnd = true; return Goto("KS_e" + frame.Id + "_end"); }
			frame.NeedsNext = true; return Goto("KS_e" + frame.Id + "_next");
		}

		// As in AutoHotkey, a goto is checked when the script loads: its label must be one this function declares, and the jump
		// must reach it (see UnreachableBecause).
		private StatementSyntax LowerGoto(GotoStmt g)
		{
			if (!ConstantJumpTarget(g, out var target))
				return LowerComputedGoto(g);

			if (target == null || !CallableLabels().ByName.TryGetValue(target, out var label))
			{
				Diag($"{NodeAnchor(g)}Label not found in current scope: {target}");
				return null;
			}

			if (UnreachableBecause(label) is { } reason)
			{
				Diag($"{NodeAnchor(g)}{reason}");
				return null;
			}

			return Goto(LabelId(label));
		}

		// The error AutoHotkey reports for a jump from the statement being lowered to a label of its function, or null when the
		// jump reaches the label: a jump reaches only a label in a block enclosing it, and never leaves a finally body.
		private string UnreachableBecause(ScriptLabel label)
		{
			var block = _openBlocks.LastIndexOf(label.Block);
			return _finallyBlock >= 0 && block < _finallyBlock ? "Jumps cannot exit a FINALLY block."
				: block < _blockBase ? "A Goto must not jump into a block that doesn't enclose it."
				: null;
		}

		// Reachable labels emit real C# jumps; GotoFailed distinguishes inaccessible labels from missing ones.
		private StatementSyntax LowerComputedGoto(GotoStmt g)
		{
			var name = "KS_goto" + ++_flowCounter;
			var statements = new List<StatementSyntax> { LocalDeclVar(name, Inv(Access("Keysharp.Runtime.Flow.GotoLabel"), LowerExpr(g.Expression))) };
			foreach (var label in CallableLabels().ByName.Values)
				if (UnreachableBecause(label) == null)
					statements.Add(SyntaxFactory.IfStatement(Inv(Access("System.String.Equals"), Id(name), Str(label.Name),
						Access("System.StringComparison.OrdinalIgnoreCase")), Goto(LabelId(label))));

			statements.Add(CallStmt("Keysharp.Runtime.Flow.GotoFailed", Id(name), BoolLit(_finallyBlock >= 0)));
			return SyntaxFactory.Block(statements);
		}

		// The labels of the callable being lowered, collected when a label or a jump first needs them, and also read by IsLabel
		// (see LabelsAttribute). Its nested functions are left out, as no jump leaves a function. The same pass reports a
		// label declared twice, which AutoHotkey rejects anywhere in one function.
		private LabelTable CallableLabels()
		{
			if (_callableLabels != null)
				return _callableLabels;

			_callableLabels = new();
			var targets = new List<string>();

			if (_callableStmts != null)
				foreach (var statement in _callableStmts)
					CollectLabels(statement, _callableStmts, targets);

			foreach (var target in targets)
				if (_callableLabels.ByName.TryGetValue(target, out var label))
					label.Jumped = true;

			return _callableLabels;
		}

		// Records the labels in a statement with the blocks holding them, as the lowering opens those blocks: a statement list,
		// a switch for its case bodies, and a body which is a single statement for itself.
		private void CollectLabels(Stmt s, object block, List<string> targets)
		{
			switch (s)
			{
				case LabelStmt l:
					if (!_callableLabels.ByName.TryAdd(l.Name, new(l.Name, block)))
						Diag($"{NodeAnchor(l)}Duplicate label: {l.Name}");
					return;
				case GotoStmt g:
					if (!ConstantJumpTarget(g, out var target))
						_callableLabels.ComputedGoto = true;
					else if (target != null)
						targets.Add(target);
					return;
				case FunctionDecl or ClassDecl or HotkeyDef or HotstringDef:
					return;
				case Block b:
					foreach (var child in b.Body)
						CollectLabels(child, b.Body, targets);
					return;
				case SwitchStmt sw:
					foreach (var child in sw.Cases.SelectMany(c => c.Body).Concat(sw.Default ?? []))
						CollectLabels(child, sw, targets);
					return;
			}

			foreach (var child in AstChildren.Of(s))
				if (child is Stmt body)
					CollectLabels(body, body, targets);
		}

		// `[Labels("a", "b")]` naming the labels of the callable being lowered, which IsLabel reads, or nothing when it has none.
		private AttributeListSyntax[] LabelsAttribute() =>
			_callableLabels is { ByName.Count: > 0 } table ? [Attr("Keysharp.Runtime.Labels", [.. table.ByName.Values.Select(label => Str(label.Name))])] : [];

		// Lowers a statement sequence as an open block (by default the list itself; see CollectLabels), associating a `name:`
		// label that immediately precedes a loop with that loop (so `break name`/`continue name` can target it).
		private List<StatementSyntax> LowerStmtList(List<Stmt> stmts, object block = null)
		{
			_openBlocks.Add(block ?? stmts);
			var result = _scratchLowerStmtListStatementsDangerous.Get();
			result.Clear();
			for (int i = 0; i < stmts.Count; i++)
			{
				_pendingLoopLabels = LoopLabels(stmts, i);
				AddStmt(result, stmts[i]);
			}
			_openBlocks.RemoveAt(_openBlocks.Count - 1);
			_scratchLowerStmtListStatementsDangerous.Return(result);//Note this return doesn't clear because it will be used very briefly and modified by the caller.
			return result;//This is somewhat dangerous, but provides a large reduction in allocations. Revert back to a normal allocation if this ever causes errors.
		}

		// { [headers] [IEnumerator KS_eN = null;] [var KS_loopN =] Push(type); [backups] try { loop } finally { [restores]
		// Pop([KS_eN]); } [if (KS_loopN.index == 0) else] [_end:] }
		// The else follows the try, so it runs only when the loop completed without an iteration, never while an
		// exception unwinds, and it may return or break. Lowered after PopLoop, so its break targets the outer loop.
		private BlockSyntax LoopBlock(int id, LoopFrame frame, string loopType, BlockSyntax loop, Stmt elseStmt,
			List<StatementSyntax> header = null, string disposedEnumerator = null,
			List<StatementSyntax> backups = null, List<StatementSyntax> restores = null)
		{
			var info = "KS_loop" + id;
			var push = Inv(Access("Keysharp.Runtime.Loops.Push"), Access("Keysharp.Runtime.LoopType." + loopType));
			var block = _scratchListStatements.Get();
			if (header != null) block.AddRange(header);
			if (disposedEnumerator != null) block.Add(DeclLocal(Ty("System.Collections.IEnumerator"), disposedEnumerator, Null));
			block.Add(elseStmt != null ? LocalDeclVar(info, push) : ExprStmt(push));
			if (backups != null) block.AddRange(backups);
			var finallyStmts = _scratchListStatements.Get();
			if (restores != null) finallyStmts.AddRange(restores);
			finallyStmts.Add(disposedEnumerator != null ? CallStmt("Keysharp.Runtime.Loops.Pop", Id(disposedEnumerator)) : CallStmt("Keysharp.Runtime.Loops.Pop"));
			block.Add(TryFinally(loop, SyntaxFactory.Block(finallyStmts)));
			if (elseStmt != null)
				block.Add(SyntaxFactory.IfStatement(
					SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, Member(Id(info), "index"), Num("0")),
					LowerBody(elseStmt)));
			if (frame.NeedsEnd) block.Add(EndLabel(id));
			var result = SyntaxFactory.Block(block);
			_scratchListStatements.Return(finallyStmts);
			_scratchListStatements.Return(block);
			return result;
		}

		private StatementSyntax LowerFor(ForStmt fr)
		{
			var id = ++_flowCounter;
			var ev = "KS_e" + id;
			var header = _scratchListStatements.Get();
			var meArgs = _scratchListExpressions.Get();
			meArgs.Add(LoopHeader(header, id, LowerExpr(fr.Enumerable)));
			// AHK scopes for-loop variables: they're restored to their pre-loop values after the loop. Back each one
			// up into a temp before the loop and restore it in the finally (matches the canonical backup/restore).
			// The backup also clears the variable, as AHK's does, so the loop gets the variable's own reference even
			// when it held one to another variable.
			var saves = _scratchListStatements.Get();
			var restores = _scratchListStatements.Get();

			foreach (var v in fr.Vars)
			{
				// An omitted loop variable (`for (, v in arr)`) still consumes a slot: pass a discarding VarRef.
				if (v == null)
					meArgs.Add(DiscardVarRef());
				else if (ResolveWrite(fr, v, VarUsage.OutputVar) is { } target)
				{
					var backup = NewTemp();
					meArgs.Add(VariableRef(v, target));
					saves.Add(ExprStmt(Assign(Id(backup), target.Read)));
					saves.Add(ExprStmt(target.Write(Null)));
					restores.Add(ExprStmt(target.Write(Id(backup))));
				}
				else
					meArgs.Add(Str(""));
			}

			var enumInit = Inv(Member(Inv(Access("Keysharp.Runtime.Loops.MakeEnumerable"), CollectionsMarshal.AsSpan(meArgs)), "GetEnumerator"));
			var frame = PushLoop(id);
			var body = LowerBody(fr.Body);
			PopLoop();
			body = body.WithStatements(body.Statements.Insert(0, CallStmt("Keysharp.Runtime.Loops.Inc")));
			var cond = Inv(Access("Keysharp.Runtime.Flow.IsTrueAndRunning"), Inv(Member(Id(ev), "MoveNext")));
			var loop = SyntaxFactory.WhileStatement(cond, WrapLoopBody(body, fr.Until, frame, fr));
			var block = LoopBlock(id, frame, "Normal", SyntaxFactory.Block(LocalDeclVar(ev, enumInit), loop), fr.Else, header, null, saves, restores);
			_scratchListStatements.Return(restores);
			_scratchListStatements.Return(saves);
			_scratchListExpressions.Return(meArgs);
			_scratchListStatements.Return(header);
			return block;
		}

		// Lowered as a real C# `switch` (not an if-chain) so that all case bodies share one label scope — a `goto`
		// in one case can target a `name:` label in another (mirrors the canonical visitor). Both forms govern on
		// `true` and test each case in order in a `when` clause, as AHK evaluates a case only until one matches: a
		// value-less switch with `IfTest(cond)`, a value switch with `Script.SwitchCase`, against the value and CaseSense
		// that `Script.Switch` evaluates once beforehand. A section which can complete ends with a (switch-)break; AHK user
		// break/continue inside a case go to the enclosing loop via goto (see LowerBreakContinue).
		private StatementSyntax LowerSwitch(SwitchStmt s)
		{
			var switchValue = s.Value == null ? null : "KS_swv" + (++_flowCounter);

			_openBlocks.Add(s);

			SwitchLabelSyntax CaseLabel(Expr v)
			{
				var test = switchValue == null ? IfTest(LowerExpr(v)) : Op("SwitchCase", Id(switchValue), LowerExpr(v));
				return SyntaxFactory.CasePatternSwitchLabel(
					SyntaxFactory.ConstantPattern(SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression)),
					SyntaxFactory.WhenClause(CaseGuard(v, test)), SyntaxFactory.Token(SyntaxKind.ColonToken));
			}

			SwitchSectionSyntax Section(IEnumerable<SwitchLabelSyntax> labels, List<StatementSyntax> body)
			{
				if (!EndPointUnreachable(body))
					body.Add(SyntaxFactory.BreakStatement());
				return SyntaxFactory.SwitchSection(SyntaxFactory.List(labels), SyntaxFactory.List(body));
			}

			var sections = _scratchListSwitchSections.Get();
			foreach (var c in s.Cases)
				sections.Add(Section(c.Values.Select(CaseLabel), LowerStmtList(c.Body, s)));
			if (s.Default != null)
			{
				var def = _scratchListSwitchLabels.Get();
				def.Add(SyntaxFactory.DefaultSwitchLabel());
				sections.Add(Section(def, LowerStmtList(s.Default, s)));
				_scratchListSwitchLabels.Return(def);
			}

			_openBlocks.RemoveAt(_openBlocks.Count - 1);
			var sw = SyntaxFactory.SwitchStatement(SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression), SyntaxFactory.List(sections));
			_scratchListSwitchSections.Return(sections);

			if (switchValue == null)
				return sw;

			if (s.CaseSense == null)
				return SyntaxFactory.Block(LocalDeclVar(switchValue, Op("Switch", LowerExpr(s.Value))), sw);

			// A continued CaseSense error skips the switch body.
			var run = SyntaxFactory.IfStatement(
				SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, Member(Id(switchValue), "Failed")), sw);
			return SyntaxFactory.Block(LocalDeclVar(switchValue, Op("Switch", LowerExpr(s.Value), LowerExpr(s.CaseSense))), run);
		}

		private StatementSyntax LowerTry(TryStmt tr)
		{
			var body = LowerBody(tr.Body);
			// As in AutoHotkey, no jump leaves a finally body: a break or continue in one reaches no loop outside it.
			var (savedLoopBase, savedLoopLabels, savedFinallyBlock) = (_loopBase, _pendingLoopLabels, _finallyBlock);
			(_loopBase, _pendingLoopLabels, _finallyBlock) = (_loopFrames.Count, null, _openBlocks.Count);
			var finallyBlock = tr.Finally != null ? LowerBody(tr.Finally) : null;
			(_loopBase, _pendingLoopLabels, _finallyBlock) = (savedLoopBase, savedLoopLabels, savedFinallyBlock);
			StatementSyntax stmt;

			// try/catch/else: the else body runs only if the try completed without an exception — guard with a flag.
			if (tr.Else != null)
			{
				var ok = "KS_ok" + (++_flowCounter);
				// A body which cannot complete leaves the flag unset, as nothing after it could set it.
				if (!EndPointUnreachable(body))
					body = body.WithStatements(body.Statements.Add(ExprStmt(Assign(Id(ok), SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression)))));
				var inner = BuildTry(body, tr.Catches, null);
				var elseBlock = SyntaxFactory.Block(
					LocalDecl(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.BoolKeyword)), ok, SyntaxFactory.LiteralExpression(SyntaxKind.FalseLiteralExpression)),
					inner, SyntaxFactory.IfStatement(Id(ok), LowerBody(tr.Else)));
				stmt = finallyBlock == null ? elseBlock : SyntaxFactory.TryStatement().WithBlock(elseBlock).WithFinally(SyntaxFactory.FinallyClause(finallyBlock));
			}
			else
				stmt = BuildTry(body, tr.Catches, finallyBlock);

			return tr.Catches.Count > 0 ? ReportPassed(stmt) : stmt;
		}

		// An error which passes a try with catches, a catch of another class or a bare rethrow in its catch, is reported once
		// the try statement has run its finally block, unless an enclosing try may still catch it. Only an error path pays.
		private StatementSyntax ReportPassed(StatementSyntax tryStmt)
		{
			var ex = "KS_ex" + (++_flowCounter);
			var report = SyntaxFactory.CatchClause()
				.WithDeclaration(SyntaxFactory.CatchDeclaration(Ty("Keysharp.Builtins.KeysharpException"), Tok(ex)))
				.WithBlock(SyntaxFactory.Block(CallStmt("Keysharp.Runtime.Flow.ReportPassed", Id(ex)), SyntaxFactory.ThrowStatement()));
			// Nested, as an exception thrown by a catch block skips the other catches of its own try statement.
			return SyntaxFactory.TryStatement().WithBlock(AsBlock(tryStmt)).AddCatches(report);
		}

		private StatementSyntax BuildTry(BlockSyntax body, List<CatchBlock> catchBlocks, BlockSyntax finallyBlock)
		{
			var catches = _scratchListCatchClauses.Get();
			foreach (var cb in catchBlocks)
				catches.Add(LowerCatch(cb));
			// Bare `try` has an implicit catch for Error values.
			if (catches.Count == 0 && finallyBlock == null)
			{
				var ex = "KS_ex" + (++_flowCounter);
				catches.Add(SyntaxFactory.CatchClause()
					.WithDeclaration(SyntaxFactory.CatchDeclaration(Ty("Keysharp.Builtins.KeysharpException"), Tok(ex)))
					.WithFilter(SyntaxFactory.CatchFilterClause(IsError(Member(Id(ex), "ThrownValue"))))
					.WithBlock(SyntaxFactory.Block()));
			}

			// Errors raised in this body are caught here, so built-ins throw them instead of reporting them (AHK's EXCPTMODE_CATCH).
			if (catches.Count > 0)
				body = SyntaxFactory.Block(SyntaxFactory.UsingStatement(null,
					Inv(Access("Keysharp.Runtime.Flow.EnterTry")), body));

			var stmt = SyntaxFactory.TryStatement().WithBlock(body).WithCatches(SyntaxFactory.List(catches));
			if (finallyBlock != null) stmt = stmt.WithFinally(SyntaxFactory.FinallyClause(finallyBlock));
			_scratchListCatchClauses.Return(catches);
			return stmt;
		}

		// Catch filters match the original value and bind it to the optional output variable.
		private CatchClauseSyntax LowerCatch(CatchBlock cb)
		{
			var ex = "KS_ex" + (++_flowCounter);
			var thrownValue = Member(Id(ex), "ThrownValue");
			var block = LowerBody(cb.Body);
			if (cb.Var != null && ResolveWrite(StmtAnchor(cb.Body), cb.Var, VarUsage.OutputVar) is { } target)
				block = block.WithStatements(block.Statements.Insert(0, ExprStmt(target.Write(thrownValue))));

			ExpressionSyntax cond;
			if (cb.Types.Count == 0)
				cond = IsError(thrownValue);
			else
			{
				cond = null;
				foreach (var t in cb.Types)
				{
					var type = ResolveBaseClass(t, out _)?.Type;
					if (type == null) Diag($"{StmtAnchor(cb.Body)}Invalid catch class: {t}");
					var test = Inv(Access("Keysharp.Runtime.Flow.MatchesCatch"), thrownValue,
						SyntaxFactory.TypeOfExpression(Ty(type ?? "Keysharp.Builtins.Any")));
					cond = cond == null ? test : SyntaxFactory.BinaryExpression(SyntaxKind.LogicalOrExpression, cond, test);
				}
			}

			block = SyntaxFactory.Block(SyntaxFactory.UsingStatement(null,
				Inv(Access("Keysharp.Runtime.Flow.EnterCatch"), Id(ex)), block));

			return SyntaxFactory.CatchClause()
				.WithDeclaration(SyntaxFactory.CatchDeclaration(Ty("Keysharp.Builtins.KeysharpException"), Tok(ex)))
				.WithFilter(SyntaxFactory.CatchFilterClause(cond))
				.WithBlock(block);
		}

		// A value is a new throw site. A bare throw re-raises the active catch value and therefore lets finally blocks
		// unwind before OnError; outside a catch it is a continuable Error in Return mode.
		private StatementSyntax LowerThrow(ThrowStmt th) => th.Value == null
			? ExprStmt(Inv(Access("Keysharp.Runtime.Flow.Rethrow")))
			: SyntaxFactory.ThrowStatement(Inv(Access("Keysharp.Runtime.Flow.Throw"), LowerExpr(th.Value)));

		// using (Flow.Using(a)) using (Flow.Using(b)) { body }: each scope is disposed however the body is left, the last first.
		private StatementSyntax LowerUsing(UsingStmt us)
		{
			var resources = us.Resources.ConvertAll(resource => Inv(Access("Keysharp.Runtime.Flow.Using"), LowerExpr(resource)));
			StatementSyntax stmt = LowerBody(us.Body);

			for (var i = resources.Count - 1; i >= 0; i--)
				stmt = SyntaxFactory.UsingStatement(null, resources[i], stmt);

			return stmt;
		}

		// ---- classes ----

		// The class `extends` names, whose Type is its C# type, or null. The first part resolves as any name does at the
		// declaration, so a global built-in class and the module's own classes need no import while any other class is
		// reached through one; the rest are members (Gui.Control, Other.Outer.Inner). isStruct reports whether it is a
		// struct class, which only a struct may extend.
		private NameTarget ResolveBaseClass(string name, out bool isStruct)
		{
			var parts = name.Split('.');
			var root = parts[0];
			var target = ResolveTarget(root);

			for (var i = 1; target != null && i < parts.Length; i++)
				target = MemberTarget(target, parts[i]);

			isStruct = target is { Decl: ClassDecl { IsStruct: true } }
				|| target?.InlineDeclaration is TypeDeclarationSyntax inline && InlineFacts(inline).StructClass
				|| target?.Class is { IsStruct: true }
				|| target is { Builtin: Type builtin } && typeof(Keysharp.Builtins.Struct).IsAssignableFrom(builtin);
			return target?.Type == null ? null : target;
		}

		private void RegisterClass(ClassDecl c, string outerLower = null, string outerType = null)
		{
			var lower = outerLower == null ? c.Name : outerLower + "." + c.Name;
			var typeName = outerType == null ? NameMangler.ClassType(c.Name) : outerType + "." + NameMangler.ClassType(c.Name);
			// Rooted, as an `extends` or `catch` inside a class with a nested class of the same name still names this one,
			// which AutoHotkey resolves globally.
			if (!_userClassByLower.TryAdd(lower, CurrentModuleOwner + "." + typeName) || _userFuncByLower.ContainsKey(lower))
			{
				Diag($"{NodeAnchor(c)}This class declaration conflicts with an existing declaration: {c.Name}");
				return;
			}
			_userClassDeclByLower[lower] = c;
			if (outerLower == null)   // only top-level classes get a global slot field; nested ones are static props of the parent
			{
				var id = NameMangler.Global(c.Name);
				_fields[lower] = id;
				_classFieldIds.Add(id);
				_fieldDecls.Add(Declared(ObjArrowProp(id, TypeSingleton(typeName)), c.Name));
			}
			// Register nested classes under their dotted path (`Outer.Inner` -> `OuterType.InnerType`) so a sibling can
			// extend them by qualified name (e.g. `class B extends Outer.A`, common in UIA.ahk).
			foreach (var nc in c.Nested) RegisterClass(nc, lower, typeName);
		}

		// The names a module field's simple name could bind to inside the class instead: its methods' and property
		// accessors', and those its bases declare, a built-in's read by reflection. Null when C# the lowering cannot see,
		// such as an inline block or a base in another module or not lowered yet, may declare one. The sets are shared and never changed.
		private HashSet<string> ClassChainNames(ClassDecl c, NameTarget baseTarget)
		{
			if (HasInlineCSharp(c))
				return null;

			var inherited = c.Base == null ? HidingNames(c.IsStruct ? typeof(Keysharp.Builtins.Struct) : typeof(Keysharp.Builtins.KeysharpObject))
				: baseTarget?.Builtin is Type builtin ? HidingNames(builtin)
				: baseTarget?.Decl is ClassDecl based ? _classChainNames.GetValueOrDefault(based)
				: null;

			if (inherited == null)
				return null;

			HashSet<string> names = null;

			foreach (var method in c.Methods.Where(method => !method.IsOperator))
				Add(method.Static ? NameMangler.StaticMethod(method.Name) : NameMangler.Method(method.Name));

			foreach (var property in c.Properties)
			{
				Add(property.Static ? NameMangler.StaticGetter(property.Name) : NameMangler.Getter(property.Name));
				Add(property.Static ? NameMangler.StaticSetter(property.Name) : NameMangler.Setter(property.Name));
			}

			return names ?? inherited;

			void Add(string name)
			{
				if (CanHideModuleField(name) && !inherited.Contains(name))
					(names ??= new(inherited)).Add(name);
			}
		}

		private MemberDeclarationSyntax LowerClass(ClassDecl c)
		{
			var baseType = c.IsStruct ? "Keysharp.Builtins.Struct" : "Keysharp.Builtins.KeysharpObject";
			NameTarget baseTarget = null;
			if (c.Base != null)
			{
				// A struct extends only a struct class and a class only a class which is not one.
				if (ResolveBaseClass(c.Base, out var baseIsStruct) is { } resolved && baseIsStruct == c.IsStruct)
				{
					baseTarget = resolved;
					baseType = resolved.Type;
				}
				else Diag($"{NodeAnchor(c)}Invalid base class: {c.Base}");
			}

			var typeName = NameMangler.ClassType(c.Name);
			var savedBase = _currentClassBase; _currentClassBase = baseType;
			// Static-locals of this class's methods/properties belong to THIS type, not the module class — redirect the
			// sink so their backing fields are emitted as members of this class (a nested LowerClass redirects again to
			// its own list and restores to ours). This both scopes them correctly and avoids cross-class name collisions.
			var savedSink = _staticFieldSink;
			var classStaticFields = _scratchListMembers.Get();
			_staticFieldSink = classStaticFields;
			var savedPath = _currentClassPath;
			var savedUserPath = _currentClassUserPath;
			var savedMemberNames = _classMemberNames;
			var chainNames = _classChainNames[c] = ClassChainNames(c, baseTarget);
			_classMemberNames = chainNames == null || savedPath != null && savedMemberNames == null ? null
				: savedPath == null ? chainNames : [.. savedMemberNames, .. chainNames];
			_currentClassPath = _currentClassPath == null ? typeName : _currentClassPath + "." + typeName;
			_currentClassUserPath = _currentClassUserPath == null ? c.Name : _currentClassUserPath + "." + c.Name;
			// Class-body `#import` frame: visible to every member lowered below — methods, property accessors, field and
			// static initializers, and (via the still-pushed stack) lexically nested classes. Pushed AFTER the `extends`
			// clause is resolved above, so a base-class name is never shadowed by a class import.
			var classFrame = c.Imports.Count > 0 ? BuildImportScope(c.Imports) : null;
			if (classFrame != null) _importScopes.Add(classFrame);

			var members = _scratchListMembers.Get();
			var memberNames = _scratchCaseInsensitiveHashStrings.Get();

			foreach (var method in c.Methods.Where(method => !method.IsOperator))
				if (!memberNames.Add((method.Static ? "static " : "") + method.Name))
					Diag($"{NodeAnchor(c)}This method declaration conflicts with an existing method: {method.Name}");
			memberNames.Clear();
			foreach (var property in c.Properties)
				if (!memberNames.Add((property.Static ? "static " : "") + property.Name))
					Diag($"{NodeAnchor(c)}This property declaration conflicts with an existing property: {property.Name}");
			_scratchCaseInsensitiveHashStrings.Return(memberNames);
			// An instance method named like a nested class would collide with that nested C# type, as with the class's own.
			var memberTypeNames = _scratchCaseSensitiveHashStrings.Get();
			memberTypeNames.AddRange(c.Nested.Select(nc => NameMangler.ClassType(nc.Name)));
			_ = memberTypeNames.Add(typeName);
			foreach (var m in c.Methods) members.Add(LowerMethod(m, memberTypeNames));
			_scratchCaseSensitiveHashStrings.Return(memberTypeNames);
			var operatorType = CurrentTypePath;
			var instanceOperators = _scratchListExpressions.Get();
			var staticOperators = _scratchListExpressions.Get();
			foreach (var method in c.Methods.Where(m => m.IsOperator))
			{
				var kind = ResolveOperator(method);
				(method.Static ? staticOperators : instanceOperators).Add(
					New("Keysharp.Runtime.OperatorDefinition", Access("Keysharp.Runtime.OperatorKind." + kind),
						Access(operatorType + "." + OperatorMethodName(method.Static, kind))));
			}
			_result.Operators.Add(new(SiteOf(c), New("Keysharp.Runtime.OperatorDeclaration", SyntaxFactory.TypeOfExpression(Ty(operatorType)),
				OperatorDefinitions(instanceOperators), OperatorDefinitions(staticOperators)), c.Methods.Any(m => m.IsOperator)));
			_scratchListExpressions.Return(staticOperators);
			_scratchListExpressions.Return(instanceOperators);
			foreach (var pr in c.Properties) members.AddRange(LowerProperty(pr));
			// Nested classes become nested C# types; the runtime registers them as static properties on the parent.
			foreach (var nc in c.Nested) members.Add(LowerClass(nc));

			var instFields = c.Fields.Where(f => !f.Static && f.Init != null);
			if (instFields.Any() || c.InstanceInit.Count > 0)
				members.Add(InitMethod(NameMangler.InstanceInit, baseType, c.InstanceBackCompat, instFields, null, c.InstanceInit, staticCtx: false));
			var statFields = c.Fields.Where(f => f.Static && f.Init != null);
			// A class's typed fields are registered on the prototype (DefineStructFieldOnPrototype with the field's class) in the
			// static initializer, so the runtime knows the struct layout.
			var typedFields = c.Fields.Where(f => f.TypeExpr != null);
			_structTypeName = typeName;
			// Lowered by InitMethod as the static __Init's prologue, once, inside its scope and static-method context.
			var staticPre = typedFields.Any() ? StructFieldDefinitions(typedFields) : null;
			if (statFields.Any() || typedFields.Any() || c.StaticInit.Count > 0)
				members.Add(InitMethod(NameMangler.StaticInit(), null, c.StaticBackCompat, statFields, staticPre, c.StaticInit, staticCtx: true));

			// Emit this class's collected static-local backing fields as its own members, then restore the sink/path/frame.
			members.AddRange(classStaticFields);
			_scratchListMembers.Return(classStaticFields);
			_staticFieldSink = savedSink;
			_currentClassPath = savedPath;
			_currentClassUserPath = savedUserPath;
			_classMemberNames = savedMemberNames;
			if (classFrame != null) _importScopes.RemoveAt(_importScopes.Count - 1);

			var decl = SyntaxFactory.ClassDeclaration(Tok(typeName))
				.AddModifiers(PublicTok)
				.WithBaseList(BaseList(baseType))
				.WithMembers(SyntaxFactory.List(members));

			if (HasInlineCSharp(c))
				decl = decl.AddModifiers(PartialTok);
			// Preserve the user's original spelling so the runtime can resolve the class by name (and display it).
			if (!string.Equals(typeName, c.Name, System.StringComparison.Ordinal))
				decl = decl.AddAttributeLists(Attr("Keysharp.Runtime.UserDeclaredName", Str(c.Name)));
			_currentClassBase = savedBase;
			_scratchListMembers.Return(members);
			return decl;
		}

		// Registers each typed struct field on the prototype, which the static initializer looks up once.
		private IEnumerable<StatementSyntax> StructFieldDefinitions(IEnumerable<ClassField> fields)
		{
			yield return LocalDecl(ObjType, StructPrototypeLocal, SyntaxFactory.ElementAccessExpression(Access("MainScript.Vars.Prototypes"))
				.WithArgumentList(SyntaxFactory.BracketedArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(SyntaxFactory.TypeOfExpression(Ty(_structTypeName)))))));
			foreach (var field in fields)
				yield return StructFieldDefineProp(field);
		}

		// Registers a typed struct field on the prototype. The type expression is evaluated at runtime in the
		// class's static initializer, as required by v2.1-alpha.30.
		private StatementSyntax StructFieldDefineProp(ClassField f)
		{
			var proto = Id(StructPrototypeLocal);
			var typeValue = LowerExpr(f.TypeExpr);

			// Pass the #StructPack alignment as a 4th argument when one is in effect (0 = default packing), and a union
			// member's shared offset as a 5th.
			var pack = f.Pack.ToString(System.Globalization.CultureInfo.InvariantCulture);
			ExpressionSyntax[] args = f.OffsetOf != null ? [proto, Str(f.Name), typeValue, Num(pack), Str(f.OffsetOf)]
				: f.Pack != 0 ? [proto, Str(f.Name), typeValue, Num(pack)]
				: [proto, Str(f.Name), typeValue];
			return ExprStmt(Inv(Access("Keysharp.Builtins.Objects.DefineStructFieldOnPrototype"), args));
		}

		// __Init / static__Init: optionally chain the base prototype's __Init, then run extra prologue statements
		// (typed struct-field registrations) and set each field.
		private MemberDeclarationSyntax InitMethod(string name, string baseProtoType, bool? backCompat, IEnumerable<ClassField> fields,
			IEnumerable<StatementSyntax> prologue = null, List<Stmt> extra = null, bool staticCtx = false)
		{
			var savedStamped = _stamped; _stamped = false;
			var savedCompat = _currentCompat;
			_currentCompat = ModeVersion(backCompat);
			var fieldList = fields as IList<ClassField> ?? fields.ToList();
			var extraList = extra;
			var savedThisFuncName = _currentThisFuncName;
			_currentThisFuncName = ClassMemberFuncName("__Init", staticCtx);
			var savedScopeFuncs = _pendingScopeFuncs; _pendingScopeFuncs = new();   // field-init fat-arrow local funcs
			var savedClosureInits = _pendingScopeClosureInits; _pendingScopeClosureInits = new();
			var savedTemps = _scopeTemps; _scopeTemps = new();
			var savedKept = _scopeKeptTemps; _scopeKeptTemps = new();
			var savedReceivers = _receiverTemps; _receiverTemps = null;
			var savedScope = _scope; var savedDeref = _derefScope; var savedDerefReferences = _derefReferences;
			// AutoHotkey parses each field initializer as an expression statement inside __Init, so only the field's
			// own name becomes a property on `this`; every other name assigned there is a local of this __Init, and a
			// name that is merely read still reaches the module variable. `static __Init` is its own scope, which
			// falls out of the two InitMethod calls each computing this from their own field list.
			var assignedOrdered = new List<string>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var f in fieldList) if (f.Init != null) CollectAssigned(f.Init, assignedOrdered, seen);
			if (extraList != null) foreach (var st in extraList) CollectAssigned(st, assignedOrdered, seen);
			var scope = _scope = new FunctionScope(null);
			var savedSettlement = _settlement; _settlement = new();
			foreach (var n in assignedOrdered)
				if (!TryScopedExplicit(n, out _))
					scope.Locals.Add(n);
			scope.Locals.Remove("this");
			// A named fat arrow in an initializer is a function of __Init.
			foreach (var fd in fieldList.SelectMany(f => NamedArrows(null, f.Init)).Concat(NamedArrows(extraList, null)))
			{
				scope.Nested.Add(fd);
				_ = scope.Closures.Add(fd.Name);
			}
			bool InitHas(Func<Expr, bool> pred) =>
				fieldList.Any(f => AnyNode(f.Init, pred)) || (extraList != null && extraList.Any(s => AnyNode(s, pred)));
			// A `%name%` in an initializer must resolve against those locals, as in a function body.
			_derefScope = InitHas(IsDeref) ? InitHas(IsDerefWrite) : null;
			_derefReferences = InitHas(IsDerefReference);
			var stmts = new List<StatementSyntax>();
			if (prologue != null)
			{
				var savedM = _inMethod; var savedS = _currentMethodStatic; _inMethod = true; _currentMethodStatic = staticCtx;
				stmts.AddRange(prologue);
				_inMethod = savedM; _currentMethodStatic = savedS;
			}
			if (baseProtoType != null)
			{
				var proto = SyntaxFactory.ElementAccessExpression(Access("MainScript.Vars.Prototypes"))
					.WithArgumentList(SyntaxFactory.BracketedArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(SyntaxFactory.TypeOfExpression(Ty(baseProtoType))))));
				stmts.Add(ExprStmt(Op("Invoke", Op("Super", proto, Id("@this")), Str("__Init"))));
			}
			var declared = new List<ScopeVar>();
			foreach (var n in assignedOrdered.Where(scope.Locals.Contains).Concat(scope.Closures))
			{
				declared.Add(scope.Find(n));
				stmts.Add(DeclareVariable(scope, n, Null));
			}
			if (_derefScope != null)
				stmts.Add(LocalDecl(Ty("Keysharp.Runtime.FuncScope"), "KS_scope", NewScope(_currentThisFuncName, _derefScope == true)));
			var setupEnd = stmts.Count;
			foreach (var f in fieldList)
			{
				if (f.Init != null) stmts.Add(Stamp(f.Init));
				stmts.Add(FieldSet(f));
			}
			// Member/index-target initializers (`static x.y := z`) run after the plain field sets, with `this` bound to
			// the class object (static) or instance.
			if (extraList != null && extraList.Count > 0)
			{
				var savedM = _inMethod; var savedS = _currentMethodStatic; _inMethod = true; _currentMethodStatic = staticCtx;
				foreach (var st in extraList) AddStmt(stmts, st);
				_inMethod = savedM; _currentMethodStatic = savedS;
			}
			stmts.Add(SyntaxFactory.ReturnStatement(Str("")));
			int execStart = setupEnd, execEnd = stmts.Count;
			// Temps an initializer needed (postfix ++/--, compound member assignment) belong to THIS scope.
			for (int i = _scopeTemps.Count - 1; i >= 0; i--) stmts.Insert(0, DeclLocal(ObjType, _scopeTemps[i], Null));
			execStart += _scopeTemps.Count; execEnd += _scopeTemps.Count;
			stmts.AddRange(_pendingScopeFuncs);   // fat-arrow field values become local funcs that capture @this
			stmts.InsertRange(setupEnd + _scopeTemps.Count, _pendingScopeClosureInits);
			execStart += _pendingScopeClosureInits.Count; execEnd += _pendingScopeClosureInits.Count;
			// A static initializer's receiver is the class object, which the statics table keeps for the whole run. An
			// instance initializer's can be its last reference, as when a script calls __Init itself.
			if (!staticCtx) declared.Add(Receiver());
			WrapBodyWithKeepAlive(stmts, declared, _scopeKeptTemps, execStart, execEnd);
			InitializeParameters(stmts, [Receiver()]);
			if (_stamped) stmts.Insert(0, LocationDecl);
			var block = Settle(SyntaxFactory.Block(stmts));
			_settlement = savedSettlement;
			_derefScope = savedDeref;
			_derefReferences = savedDerefReferences;
			_scope = savedScope;
			_scopeTemps = savedTemps;
			_scopeKeptTemps = savedKept;
			_receiverTemps = savedReceivers;
			_pendingScopeFuncs = savedScopeFuncs;
			_pendingScopeClosureInits = savedClosureInits;
			_currentThisFuncName = savedThisFuncName;
			_stamped = savedStamped;
			var method = ObjMethod(name, ParamThis(), block, CompatAttr());
			_currentCompat = savedCompat;
			return method;
		}

		// Share tuple construction so Roslyn need not bind a tuple expression at each super access.
		private ExpressionSyntax SuperTuple()
		{
			var baseType = _currentClassBase ?? "Keysharp.Builtins.KeysharpObject";
			var table = _currentMethodStatic ? "MainScript.Vars.Statics" : "MainScript.Vars.Prototypes";
			var proto = SyntaxFactory.ElementAccessExpression(Access(table))
				.WithArgumentList(SyntaxFactory.BracketedArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(SyntaxFactory.TypeOfExpression(Ty(baseType))))));
			return Op("Super", proto, NameRef("this"));
		}

		private StatementSyntax FieldSet(ClassField f)
		{
			var saved = _inMethod; _inMethod = true;
			var v = LowerExpr(f.Init);
			_inMethod = saved;
			return ExprStmt(Op("SetPropertyValue", LocalValue(Receiver()), Str(f.Name), v));
		}

		private MemberDeclarationSyntax LowerMethod(ClassMethod m, HashSet<string> typeNames)
		{
			var (paramLowers, byRefParams) = ParamSets(m.Params, hasReceiver: true);
			var implName = m.IsOperator ? OperatorMethodName(m.Static, ResolveOperator(m)) : m.Static ? NameMangler.StaticMethod(m.Name) : NameMangler.Method(m.Name);
			var thisFuncName = ClassMemberFuncName(m.Name, m.Static);
			// A method whose impl name collides with the enclosing type (or its constructor) or a nested type must be
			// renamed; the runtime still resolves it via the UserDeclaredName attribute.
			bool renamed = !m.Static && typeNames.Contains(implName);
			if (renamed) implName += "_KSm";
			var saved = _inMethod; _inMethod = true;
			var savedStatic = _currentMethodStatic; _currentMethodStatic = m.Static;
			var savedCompat = _currentCompat;
			_currentCompat = ModeVersion(m.BackCompat);
			var body = LowerCallableBody(paramLowers, m.Body, m.ArrowBody, implName,
				thisFuncName, out var scope, byRefParams, m.Params);
			_inMethod = saved; _currentMethodStatic = savedStatic;
			// Ordinary methods retain their source spelling; operator implementations are hidden from property lookup.
			AttributeListSyntax[] attrs = [m.IsOperator ? Attr("Keysharp.Runtime.PublicHiddenFromUser") : Attr("Keysharp.Runtime.UserDeclaredName", Str(m.Name)), .. CompatAttr(), .. scope.Labels];
			_currentCompat = savedCompat;
			var parameters = ParamDecls(m.Params, includeThis: true);
			if (m.IsOperator && m.Params.Count == 0)
				parameters = parameters.AddParameters(SyntaxFactory.Parameter(Tok("KS_operatorRight")).WithType(ObjType));
			return ObjMethod(implName, parameters, body, attrs);
		}

		private List<MemberDeclarationSyntax> LowerProperty(ClassProperty pr)
		{
			var result = _scratchListMembersDangerous.Get();
			result.Clear();
			var (idxLowers, byRefParams) = ParamSets(pr.Params, hasReceiver: true);
			if (pr.HasSet && idxLowers.Contains("value"))
				Diag($"This property parameter declaration conflicts with the setter's value parameter: {pr.Name}");
			ParameterSyntax[] IdxParams() => ParamDecls(pr.Params, includeThis: false).Parameters.ToArray();
			// A static property's accessors get the ClassStaticPrefix (registered on the class's static object); `this`
			// inside them is the static class object. Otherwise identical to instance-property accessors.
			var getterName = pr.Static ? NameMangler.StaticGetter(pr.Name) : NameMangler.Getter(pr.Name);
			var setterName = pr.Static ? NameMangler.StaticSetter(pr.Name) : NameMangler.Setter(pr.Name);

			if (pr.HasGet)
			{
				var thisFuncName = ClassMemberFuncName(pr.Name, pr.Static) + ".Get";
				var savedCompat = _currentCompat;
				_currentCompat = ModeVersion(pr.GetBackCompat);
				var savedM = _inMethod; var savedS = _currentMethodStatic; _inMethod = true; _currentMethodStatic = pr.Static;
				var body = LowerCallableBody(new HashSet<string>(idxLowers, StringComparer.OrdinalIgnoreCase), pr.GetBody, pr.GetArrow, getterName,
					thisFuncName, out var scope, byRefParams, pr.Params);
				_inMethod = savedM; _currentMethodStatic = savedS;
				var ps = SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(Prepend(ThisParam(), IdxParams())));
				result.Add(ObjMethod(getterName, ps, body, [Attr("Keysharp.Runtime.UserDeclaredName", Str(pr.Name)), .. CompatAttr(), .. scope.Labels]));
				_currentCompat = savedCompat;
			}
			if (pr.HasSet)
			{
				var thisFuncName = ClassMemberFuncName(pr.Name, pr.Static) + ".Set";
				var savedCompat = _currentCompat;
				_currentCompat = ModeVersion(pr.SetBackCompat);
				var setParams = new HashSet<string>(idxLowers, StringComparer.OrdinalIgnoreCase) { "value" };
				var savedM = _inMethod; var savedS = _currentMethodStatic; _inMethod = true; _currentMethodStatic = pr.Static;
				var body = LowerCallableBody(setParams, pr.SetBody, pr.SetArrow, setterName,
					thisFuncName, out var scope, byRefParams, pr.Params);
				_inMethod = savedM; _currentMethodStatic = savedS;
				var idx = IdxParams();
				_scratchPropertyAll.Clear();
				_scratchPropertyAll.Add(ThisParam());
				_scratchPropertyAll.AddRange(idx);
				_scratchPropertyAll.Add(SyntaxFactory.Parameter(Tok(NameMangler.Escape("value"))).WithType(ObjType));
				result.Add(ObjMethod(setterName, SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(_scratchPropertyAll)),
					body, [Attr("Keysharp.Runtime.UserDeclaredName", Str(pr.Name)), .. CompatAttr(), .. scope.Labels]));
				_currentCompat = savedCompat;
			}
			_scratchListMembersDangerous.Return(result);//Dangerous: the caller must immediately use the returned list and not hold it across another LowerProperty call.
			return result;
		}

		// ---- functions ----

		// A fat arrow is a C# local function of the enclosing callable, bound as its function object (see EmitClosure).
		private ExpressionSyntax LowerFatArrow(FatArrowExpr fa)
		{
			// A named one is a function of the callable holding it or of the module (see NamedArrows).
			if (fa.Name != null)
			{
				var decl = ArrowDecl(fa);

				if (_scope?.Nested.Contains(decl) == true)
					return LowerNestedFunction(decl);

				if (_scope == null && _userFuncDeclByLower.GetValueOrDefault(fa.Name) == decl)
					return NameRef(fa.Name);
			}

			var n = ++_lambdaCounter;
			var implName = "FN_KS_AnonLambda_" + n;
			var thisFuncName = fa.Name ?? "";
			var (paramLowers, byRefParams) = ParamSets(fa.Params);
			// A named fn-expression `name(params) => …` can call itself: resolve `name` inside the body to a Func over
			// this lambda's impl (the local function is hoisted, so a forward self-reference is fine). Save/restore any
			// outer alias of the same name. Skip when the name is a real local/param (it shadows the self-reference).
			string selfName = fa.Name;
			bool aliasInBody = selfName != null && !paramLowers.Contains(selfName)
				&& _scope?.Locals.Contains(selfName) != true;
			System.Func<ExpressionSyntax> savedAlias = null;
			bool hadAlias = aliasInBody && _inlineAliases.TryGetValue(selfName, out savedAlias);
			if (aliasInBody) _inlineAliases[selfName] = () => ArrowSelfRef(implName);
			var savedCompat = _currentCompat;
			_currentCompat = ModeVersion(fa.BackCompat);
			var body = LowerCallableBody(paramLowers, fa.BlockBody, fa.BlockBody == null ? fa.Body : null, implName,
				thisFuncName, out var scope, byRefParams, fa.Params, capturing: true);
			if (aliasInBody) { if (hadAlias) _inlineAliases[selfName] = savedAlias; else _inlineAliases.Remove(selfName); }
			var localFunction = SyntaxFactory.LocalFunctionStatement(ObjType, Tok(implName))
				.WithParameterList(ParamDecls(fa.Params, includeThis: false))
				.WithBody(body);
			// Always stamped, "" for an anonymous lambda: Roslyn renames a local function to `<Outer>g__name|n_m`,
			// and the attribute is what spares the runtime having to read that scheme back.
			localFunction = localFunction.AddAttributeLists([Attr("Keysharp.Runtime.UserDeclaredName", Str(fa.Name ?? "")),
				Attr("Keysharp.Runtime.CompatibilityMode", Str(_currentCompat.ToString())), .. scope.Labels]);
			_currentCompat = savedCompat;
			return EmitClosure(scope, localFunction);
		}

		// A named fat arrow's own name reads nothing, but a callable within the arrow which reaches it captures whatever
		// the arrow captures.
		private ExpressionSyntax ArrowSelfRef(string implName)
		{
			var arrow = _scope;

			while (arrow.Impl != implName)
				arrow = arrow.Parent;

			if (arrow != _scope)
				_settlement.Refs.Add(new(_scope, arrow.Parent, () => arrow));

			if (arrow.Captures)
				return FunctionObject(arrow);

			return Unsettled(FunctionObject(arrow, declare: false), () => arrow.Captures, _ => FunctionObject(arrow), () => DeclareFunctionField(arrow));
		}

		// A nested function, or a named fat arrow, is a C# local function whose object a local of the enclosing callable holds,
		// which this returns.
		private ExpressionSyntax LowerNestedFunction(FunctionDecl fd)
		{
			var nameLower = fd.Name;

			// A nested function is a variable of the function declaring it, which no declaration may already name.
			var existing = _scope.Functions?.ContainsKey(nameLower) == true ? "Func"
				: _scope.Globals.Contains(nameLower) ? "global variable"
				: _scope.Kinds.TryGetValue(nameLower, out var kind) && kind is VarKind.Parameter or VarKind.Local or VarKind.Static ? Keysharp.Builtins.Errors.DeclarationKind(kind)
				: null;

			if (existing != null)
			{
				Diag($"{NodeAnchor(fd)}This function declaration conflicts with an existing {existing}: {fd.Name}");
				return Str("");
			}

			var implName = "FN_" + nameLower + "_" + (++_lambdaCounter);
			var (paramLowers, byRefParams) = ParamSets(fd.Params);
			var savedCompat = _currentCompat;
			_currentCompat = ModeVersion(fd.BackCompat);
			var body = LowerCallableBody(paramLowers, fd.Body, fd.ArrowBody, implName, fd.Name,
				out var scope, byRefParams, fd.Params, capturing: true, staticNested: fd.Static);
			(_scope.Functions ??= new(StringComparer.OrdinalIgnoreCase))[nameLower] = scope;
			var fn = SyntaxFactory.LocalFunctionStatement(ObjType, Tok(implName))
				.WithParameterList(ParamDecls(fd.Params, includeThis: false))
				.WithBody(body)
				.AddAttributeLists([Attr("Keysharp.Runtime.UserDeclaredName", Str(fd.Name)),
					Attr("Keysharp.Runtime.CompatibilityMode", Str(_currentCompat.ToString())), .. scope.Labels]);
			_currentCompat = savedCompat;
			// Assign (not declare — the var is hoisted) at the scope TOP so forward-referenced calls work and a
			// self-recursive binding doesn't trip definite assignment; the delegate's captures read lazily.
			var local = LocalValue(_scope.Find(nameLower));
			_pendingScopeClosureInits.Add(ExprStmt(Assign(local, EmitClosure(scope, fn))));
			return local;
		}

		// Emits a callback method (`public static object <name>(object thishotkey) { … }`) in the declaring module.
		private string EmitHotCallback(Block body, string name, bool? backCompat)
		{
			// AutoHotkey builds every hotkey, hotstring and #HotIf body from one `<Hotkey>(ThisHotkey)` template
			// (Script::CreateHotFunc), so that is the name A_ThisFunc reports inside all three.
			var savedCompat = _currentCompat;
			_currentCompat = ModeVersion(backCompat);
			var lowered = LowerCallableBody(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "thishotkey" }, body, null, name, "<Hotkey>", out var scope);
			_hotMembers.Add(ObjMethod(name, ParamDecls(HotCallbackParams, includeThis: false), lowered, [.. CompatAttr(), .. scope.Labels]));
			_currentCompat = savedCompat;
			return name;
		}

		private void LowerHotkey(HotkeyDef hk)
		{
			_result.IsPersistent = true;
			string fnName;
			if (hk.Func != null)
			{
				if (_emittedFuncImpls.Add(NameMangler.FunctionMethod(hk.Func.Name))) _hotMembers.Add(LowerFunction(hk.Func));
				fnName = NameMangler.FunctionMethod(hk.Func.Name);
			}
			else
			{
				var block = hk.Body as Block ?? new Block(new List<Stmt> { hk.Body });
				fnName = EmitHotCallback(block, "__Hotkey_" + (++_hotCount), hk.BackCompat);
			}
			foreach (var trig in hk.Triggers)
			{
				var text = ExpandCopilotDeclarationAlias(ProcessTriggerText(trig), out _);
				AddDhhr(hk, ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.AddHotkey"),
					FuncBind(CurrentModuleOwner + "." + fnName, hk.Func?.Params), UintZero, Str(text))));
			}
		}

		private void LowerHotstring(HotstringDef hs)
		{
			_result.IsPersistent = true;
			bool hasExpansion = hs.Expansion != null;
			string expansionText = hasExpansion ? Keysharp.Parsing.Parser.EscapedString(hs.Expansion) : "";
			ExpressionSyntax funcArg = Null;
			if (!hasExpansion)
			{
				string fnName;
				if (hs.Func != null)
				{
					if (_emittedFuncImpls.Add(NameMangler.FunctionMethod(hs.Func.Name))) _hotMembers.Add(LowerFunction(hs.Func));
					fnName = NameMangler.FunctionMethod(hs.Func.Name);
				}
				else
				{
					var block = hs.Body as Block ?? new Block(new List<Stmt> { hs.Body ?? new Block(new List<Stmt>()) });
					fnName = EmitHotCallback(block, "__Hotstring_" + (++_hotCount), hs.BackCompat);
				}
				funcArg = FuncBind(CurrentModuleOwner + "." + fnName, hs.Func?.Params);
			}
			foreach (var trig in hs.Triggers)
			{
				var name = ProcessTriggerText(trig);   // `:opts:key` (escapes resolved)
				var colon = name.IndexOf(':', 1);
				var options = colon > 0 ? name.Substring(1, colon - 1) : "";
				var key = colon > 0 ? name.Substring(colon + 1) : name;
				AddDhhr(hs, ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotstringManager.AddHotstring"),
					Str(name), funcArg, Str($"{options}:{key}"), Str(key), Str(expansionText), False)));
			}
		}

		// Turns `source::target` into a call that adds its hotkeys when the script starts. Resolving the keys
		// is left to that call: a key named by a single character resolves through the keyboard layout, and AutoHotkey
		// resolves a remap with the layout in effect when the script loads, not the one it happened to be compiled under.
		private void LowerRemap(RemapDef rm)
		{
			_result.IsPersistent = true;
			// The lexer already split the remap into its source/target key text; just decode the backtick escapes.
			var sourceKey = ExpandCopilotDeclarationAlias(Keysharp.Parsing.Parser.EscapedString(rm.Source), out var sourceUsesCopilotAlias);
			var targetKey = ExpandCopilotDeclarationAlias(Keysharp.Parsing.Parser.EscapedString(rm.Target), out _);
			var altTabAction = HotkeyDefinition.ConvertAltTab(targetKey, false);

			if (altTabAction != 0)
			{
				AddDhhr(rm, ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.AddHotkey"),
					Null, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(altTabAction)), Str(sourceKey))));
				return;
			}

			// A physical Copilot key's firmware releases its synthetic LWin+LShift itself, right after F23 comes up, so a remap
			// from it must not press them again afterward. The literal `<#<+F23` spelling keeps the generic chord behavior, which does.
			var firmwareSourceModifiersLR = sourceUsesCopilotAlias ? CopilotFirmwareModifiersLR : 0u;
			AddDhhr(rm, ExprStmt(Inv(Access("Keysharp.Runtime.Keyboard.HotkeyDefinition.AddRemap"),
				Str(sourceKey), Str(targetKey), SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(firmwareSourceModifiersLR)))));
		}

		// `#Hotstring` directive: sets default options (`#Hotstring X`) for subsequent hotstrings, or the end chars or
		// mouse reset of the recognizer, which only typing reads. Emitted into the DHHR so it precedes later
		// registrations. The parser classifies the argument with the same rule for the static X/T/R state.
		private void LowerHotstringDirective(DirectiveStmt d)
		{
			switch (HotstringDeclarationOptions.Classify(d.Args, out var value))
			{
				case HotstringDirectiveKind.NoMouse:
					AddDhhr(d, CallStmt("Keysharp.Runtime.Keyboard.HotstringManager.SetMouseReset", False));
					break;
				case HotstringDirectiveKind.EndChars:
					if (value != null)
						AddDhhr(d, CallStmt("Keysharp.Builtins.Keyboard.Hotstring", Str("EndChars"), Str(Keysharp.Parsing.Parser.EscapedString(value))));
					break;
				default:
					AddDhhr(d, CallStmt("Keysharp.Builtins.Keyboard.Hotstring", Str(value)));
					break;
			}
		}

		// `#HotIf <expr>` registers a hot-criterion: the condition becomes a callback (called with the hotkey name,
		// like a hotkey body) whose return value gates the following hotkeys/hotstrings; a bare `#HotIf` clears it
		// with `HotIf("")`. Emitted into the DHHR at this source position so it brackets the AddHotkey calls.
		private void LowerHotIf(DirectiveStmt d)
		{
			var cond = d.Condition;
			if (cond == null)
			{
				AddDhhr(d, ExprStmt(Inv(Access("Keysharp.Builtins.Keyboard.HotIf"), Str(""))));
				return;
			}
			var fnName = EmitHotCallback(new Block(new List<Stmt>
			{
				new ReturnStmt(cond) { Line = d.Line, Column = d.Column, File = d.File, Site = d.Site }
			}), "__HotIf_" + (++_hotCount), d.BackCompat);
			AddDhhr(d, ExprStmt(Inv(Access("Keysharp.Builtins.Keyboard.HotIf"), FuncBind(CurrentModuleOwner + "." + fnName))));
		}

		private MemberDeclarationSyntax LowerFunction(FunctionDecl f)
		{
			var savedCompat = _currentCompat;
			_currentCompat = ModeVersion(f.BackCompat);
			var (paramLowers, byRefParams) = ParamSets(f.Params);
			var implName = NameMangler.FunctionMethod(f.Name);
			var body = LowerCallableBody(paramLowers, f.Body, f.ArrowBody, implName, f.Name, out var scope, byRefParams, f.Params);
			AttributeListSyntax[] attrs = [Attr("Keysharp.Runtime.UserDeclaredName", Str(f.Name)), .. CompatAttr(), .. scope.Labels];
			var method = ObjMethod(implName, ParamDecls(f.Params, includeThis: false), body, attrs);
			_currentCompat = savedCompat;
			return method;
		}

		// Emits a C# parameter list. name:=literal -> [Optional, DefaultParameterValue]; name? -> [Optional];
		// name* -> [Variadic] object. The forwarder supplies its Keysharp Array; '&name' receives a VarRef.
		private ParameterListSyntax ParamDecls(List<Param> ps, bool includeThis)
		{
			_scratchParameterList.Clear();

			if (includeThis)
				_scratchParameterList.Add(ThisParam());
			foreach (var p in ps)
			{
				var csName = NameMangler.Local(p.Name);
				var param = SyntaxFactory.Parameter(Tok(csName)).WithType(ObjType);
				// A name the compiler's own prefix had to be doubled on keeps its own for named arguments.
				if (NameMangler.MetadataName(csName) != p.Name)
					param = param.AddAttributeLists(Attr("Keysharp.Runtime.UserDeclaredName", Str(p.Name)));
				if (p.Variadic)
					param = param.AddAttributeLists(Attr("Keysharp.Runtime.Variadic"));
				else
				{
					if (p.ByRef) param = param.AddAttributeLists(Attr("Keysharp.Runtime.ByRef"));   // &name: receives a VarRef
					// Optionality is independent of by-ref: `&name?` / `&name:=v` are optional by-ref params, so the
					// [Optional]/[DefaultParameterValue] attributes must still be applied (else the runtime counts them
					// as required and rejects calls that omit them).
					if (p.Default != null)
					{
						// A constant default goes straight into the attribute; a non-constant one defaults to null and gets a
						// `param ??= <expr>` prologue. A by-ref default is ALWAYS declared null so an omitted `&p` arrives null
						// (its default is substituted into the VarRef in LowerCallableBody, never via the attribute).
						param = param.AddAttributeLists(Attr("System.Runtime.InteropServices.Optional"),
													   Attr("System.Runtime.InteropServices.DefaultParameterValue", _literalDefaults.GetValueOrDefault(p) ?? Null));
					}
					else if (p.Optional) param = param.AddAttributeLists(Attr("System.Runtime.InteropServices.Optional"));
				}
				_scratchParameterList.Add(param);
			}
			return SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(_scratchParameterList));
		}

		private ExpressionSyntax LowerParamDefault(Expr expr)
		{
			var saved = _loweringParamDefault;
			_loweringParamDefault = true;
			var result = LowerExpr(expr);
			_loweringParamDefault = saved;
			return result;
		}

		// funcName is the mangled C# method name used for static-local field mangling. thisFuncName is the exact
		// AHK-visible name used by A_ThisFunc and by an externally visible function scope. callableScope is the scope built
		// for the callable's variables.
		private BlockSyntax LowerCallableBody(HashSet<string> paramLowers, Block bodyBlock, Expr arrowBody, string funcName,
			string thisFuncName, out FunctionScope callableScope, HashSet<string> byRefParams = null, List<Param> paramDefaults = null,
			bool capturing = false, bool staticNested = false)
		{
			CheckDeclarations(paramLowers, _inMethod && !capturing, bodyBlock?.Body);
			var savedStamped = _stamped; _stamped = false;
			var savedThisFuncName = _currentThisFuncName;
			var savedLoweringParamDefault = _loweringParamDefault;
			_currentThisFuncName = thisFuncName;
			_loweringParamDefault = false;
			var savedKept = _scopeKeptTemps; _scopeKeptTemps = _scratchListStrings.Get();
			var savedReceivers = _receiverTemps; _receiverTemps = null;
			var savedTemps = _scopeTemps; _scopeTemps = _scratchListStrings.Get();
			var savedScopeFuncs = _pendingScopeFuncs; _pendingScopeFuncs = _scratchListStatements.Get();   // fat-arrow local funcs for this scope
			var savedClosureInits = _pendingScopeClosureInits; _pendingScopeClosureInits = _scratchListStatements.Get();
			var (savedCallableStmts, savedCallableLabels) = (_callableStmts, _callableLabels);
			(_callableStmts, _callableLabels) = (bodyBlock?.Body, null);
			// As in AutoHotkey, no jump leaves its function, so a nested one sees no enclosing loop, label or finally body.
			var (savedLoopBase, savedLoopLabels) = (_loopBase, _pendingLoopLabels);
			(_loopBase, _pendingLoopLabels) = (_loopFrames.Count, null);
			var (savedBlockBase, savedFinallyBlock) = (_blockBase, _finallyBlock);
			(_blockBase, _finallyBlock) = (_openBlocks.Count, -1);
			// This callable's own `#import` frame (control-flow-nested imports included) is pushed before its variables are
			// classified, so a name it explicitly binds is written through rather than made a local.
			var bodyImports = _scratchListImports.Get();
			if (bodyBlock != null) foreach (var st in bodyBlock.Body) CollectNestedImports(st, bodyImports);
			var importFrame = bodyImports.Count > 0 ? BuildImportScope(bodyImports) : null;
			if (importFrame != null) _importScopes.Add(importFrame);
			var assignedOrdered = _scratchListStrings.Get();
			// Only a closure (fat arrow or nested function) sees the enclosing callable's variables.
			var scope = ClassifyScope(capturing ? _scope : null, staticNested, paramLowers, byRefParams, bodyBlock?.Body, arrowBody, funcName, ref assignedOrdered, prepareStorage: true);
			if (importFrame != null)
			{
				importFrame.Owner = scope;
				foreach (var (name, binding) in importFrame.Named)
					if (scope.Own(name).Storage != VarStorage.None)
					{
						var kind = scope.Closures.Contains(name) ? "Func"
							: Keysharp.Builtins.Errors.DeclarationKind(scope.Kinds.GetValueOrDefault(name, VarKind.Global));
						Diag($"{NodeAnchor(binding.Directive)}This import declaration conflicts with an existing {kind}: {name}");
					}
			}
			scope.Params = paramDefaults;
			(scope.Inner, scope.Impl) = (capturing, funcName);
			// The object of a fat arrow or nested function which captures nothing is a static of its own, under a name no
			// variable can have.
			if (capturing) scope.Field = NameMangler.StaticLocalField(funcName, "");
			callableScope = scope;
			var savedScope = _scope;
			_scope = scope;
			var savedSettlement = _settlement;
			if (scope.Parent == null) _settlement = _scratchLowerCallableBodySettlements.Get();

			var body = _scratchListStatements.Get();
			var hoisted = _scratchCaseInsensitiveHashStrings.Get();
			hoisted.UnionWith(paramLowers);

			// Variables whose managed lifetime must span the scope.
			var declared = _scratchLowerCallableBodyDeclared.Get();
			if (_inMethod && !capturing) declared.Add(Receiver());
			void Hoist(string n) { if (scope.Locals.Contains(n) && hoisted.Add(n)) { declared.Add(scope.Find(n)); body.Add(DeclareVariable(scope, n, Null)); } }
			foreach (var n in assignedOrdered) Hoist(n);
			foreach (var n in scope.ExplicitLocals) Hoist(n);
			// Declare this scope's nested-closure vars up front (`object f = null;`) so a self-/mutually-recursive binding
			// `f = Closure(FN_f)` (where FN_f captures f) satisfies C# definite assignment.
			foreach (var n in scope.Closures) if (hoisted.Add(n)) { declared.Add(scope.Find(n)); body.Add(DeclareVariable(scope, n, Null)); }

			// A body using %name% routes it through this scope's FuncScope (KS_scope), which also backs callouts and ListVars.
			var savedDeref = _derefScope;
			var savedDerefReferences = _derefReferences;
			// A writer is needed only when the body assigns a dynamic name (`%n% := v`, `%n%++`, `&%n%`). INVARIANT: IsDerefWrite
			// must match every form the lowering emits a write or DerefRef for; RequireWriter reports a missed one.
			_derefScope = scope.HasDeref ? scope.HasDerefWrite : null;
			_derefReferences = scope.HasDerefReference;
			// Where parameter setup begins. KS_scope goes in front of it once the body is lowered, which shows the enclosing
			// variables the scope reaches.
			var scopeAt = body.Count;

			// An omitted optional by-ref parameter acts as a normal local. Its CLR default is null, so give it a private
			// reference initialized to the declared default, or leave its value unset when the declaration used `?`.
			if (paramDefaults != null)
				foreach (var p in paramDefaults)
					if (p.ByRef && !p.Variadic && (p.Optional || p.Default != null))
					{
						var rid = LocalValue(scope.Find(p.Name));
						var deflt = p.Default != null ? LowerParamDefault(p.Default) : Null;
						if (p.Default != null) body.Add(Stamp(p.Default));
						body.Add(ExprStmt(SyntaxFactory.AssignmentExpression(SyntaxKind.CoalesceAssignmentExpression, rid,
							SyntaxFactory.ObjectCreationExpression(Ty("Keysharp.Builtins.VarRef"))
								.WithArgumentList(SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(deflt)))))));
					}

			// Non-literal parameter defaults: the param is declared [Optional, DefaultParameterValue(null)],
			// so assign the real default when the caller omitted it (`param ??= <expr>`).
			if (paramDefaults != null)
				foreach (var p in paramDefaults)
					if (!p.ByRef && !p.Variadic && p.Default != null)
					{
						var defaultExpr = LowerParamDefault(p.Default);
						if (defaultExpr is LiteralExpressionSyntax literal)
							_literalDefaults[p] = literal;
						else
						{
							body.Add(Stamp(p.Default));
							body.Add(ExprStmt(SyntaxFactory.AssignmentExpression(SyntaxKind.CoalesceAssignmentExpression,
								LocalValue(scope.Find(p.Name)), defaultExpr)));
						}
					}

			// A fat-arrow `=> expr` propagates the unset result of a call rather than raising (unlike an explicit
			// `return f()`), so its outermost call uses the non-raising *OrNull form - see ArrowOrNull.
			var setupEnd = body.Count;   // boundary after local hoists + param setup, before the executable body
			if (arrowBody != null) body.AddRange([Stamp(arrowBody), SyntaxFactory.ReturnStatement(FullExpression(lower: () => RewriteToOrNull(LowerExpr(arrowBody), ArrowOrNull)))]);
			else if (bodyBlock != null) body.AddRange(LowerStmtList(bodyBlock.Body));

			// Roslyn reports a default return after a body which cannot complete as unreachable.
			if (!EndPointUnreachable(body))
				body.Add(SyntaxFactory.ReturnStatement(DefaultReturnExpr()));

			// A function calling ListVars publishes its scope too, and so does one calling RegExMatch/RegExReplace when it
			// reaches closures a callout could resolve by name.
			if (_derefScope != null || scope.HasListVars
				|| (scope.HasRegex && scope.Visible().Any(v => v.Storage == VarStorage.Closure && scope.Reaches(v))))
			{
				body.Insert(scopeAt++, LocalDecl(Ty("Keysharp.Runtime.FuncScope"), "KS_scope", Op("EnterScope", NewScope(thisFuncName ?? "", _derefScope == true))));
				setupEnd++;
			}

			int execStart = setupEnd, execEnd = body.Count;
			// Declare any temps introduced by postfix ++/-- at the top of the scope.
			for (int i = _scopeTemps.Count - 1; i >= 0; i--) body.Insert(0, DeclLocal(ObjType, _scopeTemps[i], Null));
			execStart += _scopeTemps.Count; execEnd += _scopeTemps.Count;
			// Emit fat-arrow local functions for this scope (C# hoists them, so position doesn't matter).
			body.AddRange(_pendingScopeFuncs);
			// Bind named nested functions just below the local hoists (so captured locals are definitely-assigned before
			// a closure is converted to a delegate — C# CS0165) but above the parameter defaults and the body, which may
			// name them, as in AutoHotkey.
			body.InsertRange(scopeAt + _scopeTemps.Count, _pendingScopeClosureInits);
			execStart += _pendingScopeClosureInits.Count; execEnd += _pendingScopeClosureInits.Count;
			declared.AddRange(paramLowers.Select(scope.Find));
			WrapBodyWithKeepAlive(body, declared, _scopeKeptTemps, execStart, execEnd);
			InitializeParameters(body, paramLowers.Select(scope.Find));
			if (_inMethod && !capturing) InitializeParameters(body, [Receiver()]);
			if (_stamped) body.Insert(0, LocationDecl);
			var block = SyntaxFactory.Block(body);
			if (scope.Parent == null) block = Settle(block);

			if (_settlement != savedSettlement)
			{
				_scratchLowerCallableBodySettlements.Return(_settlement);
				_settlement = savedSettlement;
			}
			_derefScope = savedDeref;
			_derefReferences = savedDerefReferences;
			_scope = savedScope;
			_scratchListStatements.Return(_pendingScopeClosureInits);
			_scratchListStatements.Return(_pendingScopeFuncs);
			_scratchListStrings.Return(_scopeKeptTemps);
			_scratchListStrings.Return(_scopeTemps);
			_scopeTemps = savedTemps; _pendingScopeFuncs = savedScopeFuncs; _pendingScopeClosureInits = savedClosureInits; _scopeKeptTemps = savedKept;
			_receiverTemps = savedReceivers;
			scope.Labels = LabelsAttribute();
			(_callableStmts, _callableLabels) = (savedCallableStmts, savedCallableLabels);
			(_loopBase, _pendingLoopLabels) = (savedLoopBase, savedLoopLabels);
			(_blockBase, _finallyBlock) = (savedBlockBase, savedFinallyBlock);
			_currentThisFuncName = savedThisFuncName;
			_loweringParamDefault = savedLoweringParamDefault;
			_stamped = savedStamped;
			if (importFrame != null) _importScopes.RemoveAt(_importScopes.Count - 1);
			_scratchLowerCallableBodyDeclared.Return(declared);
			_scratchCaseInsensitiveHashStrings.Return(hoisted);
			_scratchListStatements.Return(body);
			_scratchListStrings.Return(assignedOrdered);
			_scratchListImports.Return(bodyImports);
			return block;
		}

		private string ClassMemberFuncName(string memberName, bool isStatic) =>
			$"{_currentClassUserPath}.{(isStatic ? "" : "Prototype.")}{memberName}";

		// `new FuncScope(name, reader, writer, declarations, assumeGlobal)`. The reader and writer match script names;
		// a name the function does not hold yields FuncScope.Undeclared, or FuncScope.Global in an assume-global function.
		// The writer is null when the body writes no dynamic name.
		private ExpressionSyntax NewScope(string name, bool withWriter)
		{
			var arms = DerefArms();
			var reader = SyntaxFactory.SimpleLambdaExpression(SyntaxFactory.Parameter(Tok("KS_name")), BuildScopeLookup(arms, isWriter: false));
			var writer = withWriter
				? SyntaxFactory.ParenthesizedLambdaExpression(
					SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(new[] { SyntaxFactory.Parameter(Tok("KS_name")), SyntaxFactory.Parameter(Tok("KS_val")) })),
					BuildScopeLookup(arms, isWriter: true))
				: Null;
			var arguments = new List<ExpressionSyntax> { Str(name), reader, writer, ScopeDeclarationsLambda(arms), BoolLit(_scope.AssumeGlobal) };
			if (_derefReferences)
				arguments.Add(SyntaxFactory.SimpleLambdaExpression(SyntaxFactory.Parameter(Tok("KS_name")),
					ScopeLookup(arms.Where(arm => arm.Reference != null).Select(arm => (arm.Key, arm.Reference)), Access("Keysharp.Runtime.FuncScope.Undeclared"))));
			return New("Keysharp.Runtime.FuncScope", CollectionsMarshal.AsSpan(arguments));
		}

		private BlockSyntax BuildScopeLookup(List<DerefArm> arms, bool isWriter) =>
			ScopeLookup(arms.Where(arm => (isWriter ? arm.Write : arm.Read) != null).Select(arm => (arm.Key, isWriter ? arm.Write : arm.Read)),
				Access(_scope.AssumeGlobal ? "Keysharp.Runtime.FuncScope.Global" : "Keysharp.Runtime.FuncScope.Undeclared"));

		// `%name%` reads and writes, routed through the runtime with this scope's KS_scope, or null outside a function whose
		// body has one.
		private ExpressionSyntax DerefGet(Expr name) => Op("DerefGet", DerefScope, LowerExpr(name));
		// `current` and `target` name the temps the call's out arguments fill.
		private ExpressionSyntax DerefGetForWrite(Expr name, string current, string target) =>
			SyntaxFactory.InvocationExpression(Access("Keysharp.Runtime.Script.DerefGetForWrite"), SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(new[]
			{
				Arg(DerefScope), Arg(LowerExpr(RequireWriter(name))),
				Arg(SyntaxFactory.DeclarationExpression(Ty("var"), SyntaxFactory.SingleVariableDesignation(Tok(current)))).WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.OutKeyword)),
				Arg(SyntaxFactory.DeclarationExpression(Ty("var"), SyntaxFactory.SingleVariableDesignation(Tok(target)))).WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.OutKeyword))
			})));
		// The target of a dynamic write, found before its value is evaluated.
		private ExpressionSyntax DerefTarget(Expr name) => Op("DerefTarget", DerefScope, LowerExpr(RequireWriter(name)));
		private ExpressionSyntax DerefRef(Expr name) => Op("DerefRef", DerefScope, LowerExpr(RequireWriter(name)));
		// `method` is the Script operator applied to the target's value and `value`.
		private ExpressionSyntax DerefUpdate(Expr name, string method, ExpressionSyntax value, bool postfix) =>
			Op("DerefUpdate", DerefScope, DerefTarget(name), Access("Keysharp.Runtime.Script." + method), value, BoolLit(postfix));
		private ExpressionSyntax DerefScope => _derefScope != null ? Id("KS_scope") : Null;

		// A dynamic write in a scope built without a writer means IsDerefWrite missed a write form.
		private Expr RequireWriter(Expr name)
		{
			if (_derefScope == false)
				Diag($"{NodeAnchor(name)}internal lowering error: a dynamic write in a scope built without a writer");
			return name;
		}

		// One name a scope's switches hold: its read arm, its write arm (null when no write reaches the name), and, for a name
		// the function holds, the spelling and kind its declaration gives it.
		private readonly record struct DerefArm(string Key, ExpressionSyntax Read, ExpressionSyntax Write, string Name, VarKind Kind, ExpressionSyntax Reference = null);

		// The scope's variables nearest first, then the scoped imports, deduplicated so the switches have no duplicate label.
		private List<DerefArm> DerefArms()
		{
			var arms = new List<DerefArm>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			void Arm(string key, ExpressionSyntax read, ExpressionSyntax write, string name = null, VarKind kind = default, ExpressionSyntax reference = null)
			{
				if (seen.Add(key)) arms.Add(new(key, read, write, name, kind, reference));
			}
			ExpressionSyntax LocalReference(ScopeVar variable) => !_derefReferences ? null
				: Inv(Access("Keysharp.Builtins.Misc.MakeVarRef"), LocalBox(variable), Str(variable.Owner.Spelling(variable.Key)));
			void Var(ScopeVar variable, ExpressionSyntax value, VarKind kind, ExpressionSyntax reference) =>
				Arm(variable.Key, value, Assign(value, Id("KS_val")), variable.Owner.Spelling(variable.Key), kind, reference);
			foreach (var variable in _scope.Visible())
			{
				if (!_scope.Reaches(variable) || Bind(variable.Key) is not { Kind: NameKind.ScopeVariable, Variable: var bound } || bound != variable) continue;
				var own = variable.Owner == _scope;
				var name = variable.Owner.Spelling(variable.Key);
				switch (variable.Storage)
				{
					case VarStorage.ByRef:
						var reference = LocalValue(variable);
						Arm(variable.Key, Op("GetPropertyValueOrNull", reference, Str("__Value")),
							RefSet(reference, Id("KS_val"), name), name, VarKind.Parameter, _derefReferences ? reference : null);
						break;
					case VarStorage.Static:
						var value = Id(variable.Field);
						var staticReference = !_derefReferences ? null : Inv(Access("Keysharp.Builtins.Misc.MakeVarRef"),
							FieldRefGS(CurrentTypePath, variable.Field, value, Assign(value, Id("KS_value"))), Str(name));
						Var(variable, value, own ? variable.Owner.Kinds[variable.Key] : VarKind.Static, staticReference);
						break;
					case VarStorage.Global:
						var global = Access("Keysharp.Runtime.FuncScope.Global");
						Arm(variable.Key, global, global, name, VarKind.Global);
						break;
					case VarStorage.Closure:
						Arm(variable.Key, NestedFunctionRef(variable), null, name, VarKind.Constant);
						break;
					default:
						Var(variable, LocalValue(variable), own ? variable.Owner.Kinds.GetValueOrDefault(variable.Key, VarKind.ImplicitLocal) : VarKind.Local, LocalReference(variable));
						break;
				}
			}
			void ImportArm(string key, ImportBinding binding, bool wildcard)
			{
				var writable = binding.Writable && (!wildcard || binding.Bound.Source?.Script != null);
				Arm(key, wildcard && binding.Target is { } target ? FieldlessMemberRead(target) : binding.Read(), writable ? binding.Write(Id("KS_val")) : null,
					!wildcard || writable ? binding.Bound.Name ?? key : null, writable ? VarKind.Global : VarKind.Constant,
					_derefReferences && writable && binding.Target != null ? MemberReference(binding.Target) : null);
			}
			for (var i = _importScopes.Count - 1; i >= 0; i--)
				foreach (var (name, binding) in _importScopes[i].Named)
					if (Bind(name) is { Kind: NameKind.ScopedImport, Import: var selected } && selected == binding)
						ImportArm(name, binding, false);
			foreach (var wildcard in ScopedWildcards())
			{
				var names = ExportNames(wildcard.Source);
				foreach (var name in names)
				{
					var key = name;
					if (!CanWildcardImport(key) || IsBuiltinVariable(key)) continue;
					if (Bind(key) is { Kind: NameKind.ScopedImport, Import: var binding }) ImportArm(key, binding, true);
				}
			}
			return arms;
		}

		// `() => new FuncScope.Declaration[] { ... }` over the names the function holds, for errors, write checks and ListVars.
		// Non-capturing, so the C# compiler caches the delegate.
		private static ExpressionSyntax ScopeDeclarationsLambda(List<DerefArm> arms) =>
			SyntaxFactory.ParenthesizedLambdaExpression().WithExpressionBody(
				SyntaxFactory.ArrayCreationExpression(ArrayOf(Ty("Keysharp.Runtime.FuncScope.Declaration")),
					SyntaxFactory.InitializerExpression(SyntaxKind.ArrayInitializerExpression, SyntaxFactory.SeparatedList(
						arms.Where(a => a.Name != null).Select(a => New("Keysharp.Runtime.FuncScope.Declaration", Str(a.Name), Access("Keysharp.Runtime.VarKind." + a.Kind)))))));

		// As AutoHotkey's ParseAndAddLine does, a declaration may not name a parameter, nor give a variable a second scope;
		// an exact duplicate stands, as for two code paths. receiver says the callable's `this` is a parameter.
		private void CheckDeclarations(HashSet<string> paramLowers, bool receiver, List<Stmt> body)
		{
			if (body == null)
				return;

			List<DeclStmt> declarations = null;

			foreach (var st in body)
				VisitScope(st, statement =>
				{
					if (statement is DeclStmt d)
						(declarations ??= []).Add(d);
				});

			if (declarations == null)
				return;

			// AutoHotkey checks each line as it reads it, while a switch keeps its default section after its cases.
			declarations.Sort((left, right) => left.SourceOrder.CompareTo(right.SourceOrder));
			Dictionary<string, VarKind> kinds = null;

			foreach (var d in declarations)
			{
				var kind = d.Keyword switch { "local" => VarKind.Local, "static" => VarKind.Static, _ => VarKind.Global };

				foreach (var item in d.Items)
				{
					if (DeclItemName(item) is not { } name)
						continue;

					VarKind? existing = paramLowers.Contains(name)
						|| receiver && StringComparer.OrdinalIgnoreCase.Equals(name, "this") ? VarKind.Parameter
						: kinds != null && kinds.TryGetValue(name, out var declared) ? declared : null;

					if (existing == null)
						(kinds ??= new(StringComparer.OrdinalIgnoreCase))[name] = kind;
					else if (existing != kind)
						Diag($"{NodeAnchor(d)}This {Keysharp.Builtins.Errors.DeclarationKind(kind)} declaration conflicts with an existing {Keysharp.Builtins.Errors.DeclarationKind(existing.Value)}: {name}");
				}
			}
		}

		// A callable's variables, as the lowering and the #Warn pass both classify them. A name it assigns which nothing holds
		// is an implicit static, global or local by its assume mode. `assigned` is every name it assigns, in order, and a null
		// funcName backs no static with a field.
		private FunctionScope ClassifyScope(FunctionScope parent, bool isStatic, IEnumerable<string> paramLowers, HashSet<string> byRef,
			List<Stmt> body, Expr arrow, string funcName, ref List<string> assigned, bool prepareStorage = false)
		{
			var scope = new FunctionScope(parent, isStatic) { Body = body, Arrow = arrow };
			List<string> references = null;
			void Reference(string name)
			{
				if (prepareStorage && name != null)
					(references ??= _scratchListStrings.Get()).Add(name);
			}

			foreach (var p in paramLowers)
			{
				_ = scope.Locals.Add(p);
				scope.Kinds[p] = VarKind.Parameter;
			}

			if (byRef != null)
				scope.ByRef.UnionWith(byRef);

			if (body == null)
				body = emptyStmts;

			foreach (var st in body)
				VisitScope(st, statement =>
				{
					if (statement is ForStmt loop)
						foreach (var name in loop.Vars) Reference(name);
					if (statement is FunctionDecl fd)
						scope.Nested.Add(fd);
					else if (statement is DeclStmt d)
						foreach (var item in d.Items)
							if (DeclItemName(item) is { } lower)
								switch (d.Keyword)
								{
									case "global" when !IsBuiltinVariable(lower): _ = scope.Globals.Add(lower); break;
									case "local": _ = scope.ExplicitLocals.Add(lower); _ = scope.Kinds.TryAdd(lower, VarKind.Local); break;
									case "static": DeclareStatic(scope, lower, funcName, VarKind.Static); break;
								}
				});

			// Collect body features during the named-arrow scan; nested callables have their own scopes.
			Func<Expr, bool> collect = expression =>
			{
				if (expression is UnaryExpr { Op: "&" } reference)
					Reference(NakedVariable(reference.Operand)?.Name);
				if (expression is FatArrowExpr { Name: not null } fa)
					scope.Nested.Add(ArrowDecl(fa));

				scope.HasDeref = scope.HasDeref || IsDeref(expression);
				scope.HasDerefWrite = scope.HasDerefWrite || IsDerefWrite(expression);
				scope.HasDerefReference = scope.HasDerefReference || IsDerefReference(expression);
				scope.HasListVars = scope.HasListVars || IsListVarsTrigger(expression);
				scope.HasRegex = scope.HasRegex || IsRegexTrigger(expression);
				return false;
			};

			foreach (var st in body) _ = AnyNode(st, collect);
			_ = AnyNode(arrow, collect);

			foreach (var fd in scope.Nested)
			{
				var lower = fd.Name;
				_ = scope.Closures.Add(lower);
				_ = scope.Kinds.TryAdd(lower, VarKind.Constant);
			}

			assigned ??= [];

			var seen = _scratchCaseInsensitiveHashStrings.Get();
			if (arrow != null) CollectAssigned(arrow, assigned, seen);
			else foreach (var st in body) CollectAssigned(st, assigned, seen);

			// A bare `global` makes it assume-global and a bare `static` assume-static; otherwise it inherits assume-global.
			bool Bare(string keyword) => body.Any(st => st is DeclStmt { Items.Count: 0 } d && d.Keyword == keyword) == true;
			scope.DeclaresGlobal = Bare("global");
			var assumeStatic = !scope.DeclaresGlobal && Bare("static");
			scope.AssumeGlobal = scope.DeclaresGlobal || !assumeStatic && parent?.AssumeGlobal == true;
			// A local the callable declares is its own before an assigned name is classified.
			scope.Locals.UnionWith(scope.ExplicitLocals);

			foreach (var n in assigned)
			{
				if (scope.Find(n).Storage != VarStorage.None || TryScopedExplicit(n, out _))
					continue;

				if (assumeStatic)
					DeclareStatic(scope, n, funcName, VarKind.ImplicitStatic);
				else if (scope.AssumeGlobal)
					_ = scope.Globals.Add(n);
				else if (scope.Locals.Add(n))
					_ = scope.Kinds.TryAdd(n, VarKind.ImplicitLocal);
			}

			// A callback's explicit `this` parameter shadows the enclosing method's receiver.
			// Other assignments to `this` reassign that receiver rather than declaring a local.
			if (_inMethod && !paramLowers.Contains("this", StringComparer.OrdinalIgnoreCase))
			{
				_ = scope.Locals.Remove("this");
				_ = scope.Globals.Remove("this");
			}
			// Known references choose storage before declarations and reads are emitted; nested or implicit references
			// can still discover a box later and use the settlement fallback.
			if (prepareStorage)
			{
				if (scope.HasDerefReference)
					foreach (var name in scope.Locals)
						if (scope.Own(name) is { Storage: VarStorage.Local } variable) _ = LocalBox(variable);
				if (references != null)
				{
					foreach (var name in references)
						if (scope.Own(name) is { Storage: VarStorage.Local } variable) _ = LocalBox(variable);
					_scratchListStrings.Return(references);
				}
			}

			_scratchCaseInsensitiveHashStrings.Return(seen);
			return scope;
		}

		// A named fat arrow is a function definition in expression form, which AutoHotkey declares as a function of the
		// callable holding it, or of the module outside any function: bound on entry, whether or not the expression runs.
		private List<FunctionDecl> NamedArrows(List<Stmt> body, Expr arrow)
		{
			var named = new List<FunctionDecl>();

			bool Collect(Expr e)
			{
				if (e is FatArrowExpr { Name: not null } fa)
					named.Add(ArrowDecl(fa));

				return false;
			}

			foreach (var st in body ?? emptyStmts)
				_ = AnyNode(st, Collect);

			_ = AnyNode(arrow, Collect);
			return named;
		}

		// The one declaration a named fat arrow stands for, however often it is collected.
		private FunctionDecl ArrowDecl(FatArrowExpr fa)
		{
			if (!_arrowDecls.TryGetValue(fa, out var fd))
				_arrowDecls[fa] = fd = new(fa.Name, fa.Params, fa.BlockBody, fa.BlockBody == null ? fa.Body : null) { BackCompat = fa.BackCompat, Line = fa.Line, Column = fa.Column, File = fa.File, Site = fa.Site };

			return fd;
		}

		// A static variable is backed by an SL_ field of the type holding the function, which a null funcName declares none of.
		private void DeclareStatic(FunctionScope scope, string lower, string funcName, VarKind kind)
		{
			if (scope.Statics.ContainsKey(lower)) return;
			_ = scope.Kinds.TryAdd(lower, kind);
			var field = scope.Statics[lower] = funcName == null ? null : NameMangler.StaticLocalField(funcName, lower);
			if (field == null) return;
			_staticFieldSink.Add(ObjField(field, Null));
		}

		// ---- scaffold ----

		// Builds a `className : Keysharp.Runtime.Module` class: import bindings, fields, member functions, lambdas,
		// hotkey callbacks, then its AutoExecSection and constructor.
		// Whether this module or one nested in it has inline C#, which the unit's surface has for each of its modules.
		private bool HasInlineCSharpWithin() => _view.Surface.Own.Any(own => own.BlockSymbols.Length != 0
			&& (own.Module == _number || _modules[own.Module].CodeName.StartsWith(_module.CodeName + ".", StringComparison.Ordinal)));

		// What the module declares is its fields and properties, and what it imports is in its import table, so only inline
		// C#'s functions and classes need naming.
		private ClassDeclarationSyntax AddBindingMetadata(ClassDeclarationSyntax declaration)
		{
			var groups = _own.Bindings
				.Where(binding => binding.IsOwn && binding.Target is { IsInline: true, Storage: ModuleBindingKind.Function or ModuleBindingKind.Class })
				.GroupBy(binding => (binding.Target.Owner, binding.Target.Storage));
			return declaration.AddAttributeLists([.. groups.Select(group => Attr("Keysharp.Runtime.ModuleBindings",
				[BindingOwner(Bound(group.First().Target)), BindingKind(group.Key.Storage),
				.. group.SelectMany(binding => new[] { Str(binding.Name), binding.Target.Member == null ? Null : MemberLit(binding.Target.Member) })]))]);
		}

		private ClassDeclarationSyntax BuildModuleClass(List<MemberDeclarationSyntax> fieldDecls,
			List<MemberDeclarationSyntax> members, List<MemberDeclarationSyntax> lambdas,
			List<MemberDeclarationSyntax> hotMembers, List<StatementSyntax> autoStmts, List<StatementSyntax> declarations,
			List<MemberDeclarationSyntax> importMembers, Semver.SemVersion compat = null, AttributeListSyntax[] labels = null)
		{
			var className = _module.CodeName[(_module.CodeName.LastIndexOf('.') + 1)..];
			var mm = new List<MemberDeclarationSyntax>();
			var hasTypeInitializer = _inlineBlocks.Any(block => block.ClassPath == null
				&& Parsed(block.Dir).Members.OfType<ConstructorDeclarationSyntax>()
				.Any(ctor => ctor.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword))));
			if (!hasTypeInitializer) mm.Add(TypeInitializer(className));
			if (importMembers != null) mm.AddRange(importMembers);
			mm.AddRange(fieldDecls);
			// Avoid building the collision index for scripts without inline C#.
			if (_inlineBlocks.Count != 0)
			{
				// Runtime variable lookup is case-insensitive even though C# member lookup is not.
				var globals = new HashSet<string>(fieldDecls.OfType<FieldDeclarationSyntax>()
											 .SelectMany(f => f.Declaration.Variables).Select(v => v.Identifier.Text),
											 StringComparer.OrdinalIgnoreCase);
				foreach (var statement in _body)
					VisitScope(statement, node =>
					{
						if (node is DeclStmt { Keyword: "global" } declaration)
							foreach (var item in declaration.Items)
								if (DeclItemName(item) is { } declared) globals.Add(declared);
					});
				_moduleGlobals = globals;
			}
			mm.AddRange(members);
			if (lambdas != null) mm.AddRange(lambdas);
			if (hotMembers != null) mm.AddRange(hotMembers);
			mm.Add(ObjMethod(NameMangler.DeclarationsMethod, EmptyParams(), ModuleBody(declarations)));
			mm.Add(ObjMethod(NameMangler.AutoExecMethod, EmptyParams(), ModuleBody(autoStmts), labels ?? []));
			var decl = SyntaxFactory.ClassDeclaration(Tok(className))
				.AddModifiers(PublicTok).WithBaseList(BaseList("Keysharp.Runtime.Module"))
				.AddAttributeLists(Attr("Keysharp.Runtime.CompatibilityMode", Str((compat ?? DefaultCompatibilityVersion).ToString())))
				.WithMembers(SyntaxFactory.List(mm));
			// The inline tree adds to a module class, and to its enclosing ones, as it does to Program. Only those are
			// partial, so inline C# elsewhere in the program leaves this module's code unchanged.
			if (HasInlineCSharpWithin())
				decl = decl.AddModifiers(PartialTok);
			if (_own.DeclaredName is { } declaredName)
				decl = decl.AddAttributeLists(Attr("Keysharp.Runtime.UserDeclaredName", Str(declaredName)));
			return AddBindingMetadata(decl);
		}

		// The new value for a compound assignment `target op= rhs`, where `read` is the lowered current value of the target.
		// `??=` short-circuits via Coalesce (skipping rhs when the target is already set) and reads the target leniently so
		// an unset target yields null instead of raising; every other op is a plain Script.<Op>(read, rhs). Null = not lowerable.
		private ExpressionSyntax CompoundValue(string baseOp, ExpressionSyntax read, ExpressionSyntax rhs) =>
			baseOp == "??" ? Coalesce(RewriteToOrNull(read), rhs)
			: BinOps.TryGetValue(baseOp, out var m) ? Op(m, read, rhs)
			: null;

		// Keysharp.Builtins.Functions.Func((<delegateType>)<methodPath>)
		private ExpressionSyntax FuncBind(string methodPath, List<Param> parameters = null) =>
			Inv(Access("Keysharp.Builtins.Functions.Func"), SyntaxFactory.CastExpression(FuncType(parameters), Access(methodPath)));

		// Functions.Closure((<delegateType>)<localFn>) — wraps a capturing C# local function as a Closure-typed KeysharpFunc
		// (the captures live in the delegate; the runtime type is Closure so `x is Closure` holds).
		private ExpressionSyntax ClosureBind(string methodPath, List<Param> parameters) =>
			Inv(Access("Keysharp.Builtins.Functions.Closure"), SyntaxFactory.CastExpression(FuncType(parameters), Access(methodPath)));

		// Default-bearing method groups make Roslyn synthesize delegates; use Func instead.
		// The runtime reads parameter metadata from the original method, preserving its defaults.
		private TypeSyntax FuncType(List<Param> parameters) =>
			parameters is { Count: <= 16 } && parameters.Exists(static p => !p.Variadic && (p.Optional || p.Default != null))
				? _funcTypes[parameters.Count] ??= SyntaxFactory.QualifiedName(Root(Id("System")),
					SyntaxFactory.GenericName(Tok("Func"), SyntaxFactory.TypeArgumentList(
						SyntaxFactory.SeparatedList(Enumerable.Repeat(ObjType, parameters.Count + 1))))) : Ty("System.Delegate");

		// A maybe-named target, `obj.%name?%` or `%name?%`, has nothing to write to when the name is unset, which
		// AutoHotkey rejects at load time.
		private void RejectMaybeTarget(Expr target, bool leftOperand)
		{
			while (target is GroupExpr g)
				target = g.Inner;

			if (target is IndexExpr { Target: DynMemberExpr indexed })
				target = indexed;

			if (MayYieldUnset(target switch { DynMemberExpr d => d.NameExpr, DerefExpr d => d.Name, _ => null }))
				Diag($"{NodeAnchor(target)}This operator's {(leftOperand ? "left" : "right")} operand must not be unset.");
		}

		// &lvalue : a VarRef whose getter reads and whose setter writes the lvalue (variable, member or index). A naked
		// variable is one NativeStringArguments passes by reference (see VariableRef).
		private ExpressionSyntax MakeRefFor(Expr lvalue, bool naked = false)
		{
			switch (lvalue)
			{
				case NameExpr n:
					return VariableRef(n, n.Name, VarUsage.Reference, naked);
				// `&obj.prop` / `&obj[i]` produce a v2.1 PropRef bound to the property slot, via obj.__Ref(name[, args]).
				case MemberExpr me:
					return Op("Invoke", LowerExpr(me.Target), Str("__Ref"), Str(me.Name));
				case DynMemberExpr dme:
					return Op("Invoke", LowerExpr(dme.Target), Str("__Ref"), LowerExpr(dme.NameExpr));
				// `&obj.prop[i,j]` binds to the parameterized PROPERTY slot (obj.__Ref("prop", i, j)), re-reading the
				// property each access — not to whatever array `obj.prop` currently resolves to.
				case IndexExpr ie when ie.Args.Count > 0 && ie.Target is MemberExpr ipm:
					ExpressionSyntax[] pmArgs = [LowerExpr(ipm.Target), Str("__Ref"), Str(ipm.Name), ..LowerArgs(ie.Args)];
					return Op("Invoke", pmArgs);
				case IndexExpr ie when ie.Args.Count > 0 && ie.Target is DynMemberExpr ipd:
					ExpressionSyntax[] pdArgs = [LowerExpr(ipd.Target), Str("__Ref"), LowerExpr(ipd.NameExpr), ..LowerArgs(ie.Args)];
					return Op("Invoke", pdArgs);
				case IndexExpr ie:   // &obj[i] (obj a plain value/var) -> obj.__Ref("__Item", i)
					ExpressionSyntax[] refArgs = [LowerExpr(ie.Target), Str("__Ref"), Str("__Item"), ..LowerArgs(ie.Args)];
					return Op("Invoke", refArgs);
				case DerefExpr dr:   // &%name% : ref bound to the variable the name finds when it is taken
					return DerefRef(dr.Name);
				case GroupExpr g:
					return MakeRefFor(g.Inner, naked);
				case AssignExpr a:   // &(x := v): perform the assignment, then yield a ref to its target.
					return Op("MultiStatement", LowerAssign(a), MakeRefFor(a.Target, naked));
				default:
					Diag($"'&' on {lvalue.GetType().Name} is not yet lowerable"); return Str("");
			}
		}

		// The module class being lowered and the C# type within it, rooted at Program so no enclosing class can hide them.
		private string CurrentModuleOwner => "Program." + _currentModuleClass;
		private string CurrentTypePath => _currentClassPath == null ? CurrentModuleOwner : CurrentModuleOwner + "." + _currentClassPath;

		private (HashSet<string> All, HashSet<string> ByRef) ParamSets(List<Param> ps, bool hasReceiver = false)
		{
			var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			HashSet<string> byRef = null;

			foreach (var p in ps)
			{
				// A bare `*` gives the callable no variable, as in AutoHotkey.
				if (p.Anonymous)
					continue;

				var lower = p.Name;
				if (hasReceiver && StringComparer.OrdinalIgnoreCase.Equals(lower, "this"))
					Diag($"This parameter declaration conflicts with the method's receiver: {p.Name}");
				if (!all.Add(lower))
					Diag($"This parameter declaration conflicts with an existing parameter: {p.Name}");

				if (p.ByRef)
					(byRef ??= new(StringComparer.OrdinalIgnoreCase)).Add(lower);
			}

			return (all, byRef);
		}

		// AHK keeps locals alive to scope exit; the JIT may otherwise collect a Buffer after its last managed
		// read while native code still uses its Ptr. KeepAlive restores that lifetime on every exit path.
		private static void WrapBodyWithKeepAlive(List<StatementSyntax> body, IEnumerable<ScopeVar> declared, List<string> keptTemps, int execStart, int execEnd)
		{
			var roots = declared.Select(LifetimeRoot).Concat(keptTemps.Select(Id));

			if (!roots.Any() || execEnd <= execStart)
				return;

			var keep = roots.Chunk(8).Select(chunk =>
				ExprStmt(Inv(Access(chunk.Length == 1 ? "System.GC.KeepAlive" : "Keysharp.Runtime.Lifetime.KeepAlive"), chunk)));

			var inner = body.GetRange(execStart, execEnd - execStart);
			body.RemoveRange(execStart, execEnd - execStart);
			body.Insert(execStart, SyntaxFactory.TryStatement(
										SyntaxFactory.Block(inner),
										default,
										SyntaxFactory.FinallyClause(SyntaxFactory.Block(keep))));
		}

		private static BlockSyntax ModuleBody(List<StatementSyntax> body) => SyntaxFactory.Block(
			(StatementSyntax[])(EndPointUnreachable(body) ? [LocationDecl, .. body] : [LocationDecl, .. body, SyntaxFactory.ReturnStatement(Str(""))]));

		// A user-authored #Error/#Warning message, positioned like every other diagnostic ("[file:]line:col: text") so
		// it points at the directive rather than the top of the main script. Positioning is also what makes it SAFE:
		// the reader that splits a diagnostic apart takes the leading line:col, so an unpositioned message that itself
		// began "10:30:" would be reported as coming from line 10 of the script.
		private string DirectiveMessage(DirectiveStmt d, string args, string whenEmpty) =>
			NodeAnchor(d) + (string.IsNullOrWhiteSpace(args) ? whenEmpty : args.Trim());
	}
}
