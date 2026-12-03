using System.Collections.Generic;

namespace Keysharp.Parsing.Syntax
{
	// Strongly-typed AST for the hand-written parser. One sealed node per construct; the lowering
	// pass (AST -> Roslyn) switches over these types.

	internal abstract class Node
	{
		public int Line;
		public int Column;
		public int Site;
		// Source paths and coordinates belong to the site map, rather than emitted code.
		public string File;
		// Assigned once when parsing finishes; coordinates and orders remain local to this program.
		public ProgramNode Program;
	}

	internal abstract class Expr : Node { }
	internal abstract class Stmt : Node
	{
		// Order in the expanded source, including directives in nested bodies.
		public long SourceOrder;
		// The #Include splice a top-level statement came from (see Token.Inclusion).
		public int Inclusion;
		// The number of the top-level statement of the source that yielded this one.
		public int Span;
		// The site after this statement's last node: the parse numbers a statement's nodes from its own site up to it.
		public int SiteEnd;
	}

	internal enum LiteralKind { Number, String }

	internal readonly record struct ParsedSourceSite(string File, int Line, int Column);

	/// <summary>A known callable mode, or the include splice whose mode binding supplies for this occurrence.</summary>
	internal sealed class SourceMode
	{
		private static readonly SourceMode knownTrue = new(true, 0), knownFalse = new(false, 0);
		public readonly bool? Known;
		public readonly int Splice;

		private SourceMode(bool? known, int splice) => (Known, Splice) = (known, splice);
		public static SourceMode FromKnown(bool value) => value ? knownTrue : knownFalse;
		public static SourceMode Deferred(int splice) => new(null, splice);
	}

	/// <summary>The tokens one top-level statement of a parsed file was parsed from.</summary>
	/// <param name="Modes">
	/// Deferred callable modes in parse encounter order; binding supplies each from its include splice at statement entry.
	/// </param>
	/// <param name="Pack">The struct packing at statement entry, after any change of module resets it.</param>
	internal readonly record struct SourceStatement(int Start, int End, IReadOnlyList<SourceMode> Modes, long Pack);

	internal sealed class ProgramNode : Node
	{
		public readonly List<Stmt> Body;

		/// <summary>The final preprocessor symbol set.</summary>
		public IReadOnlyCollection<string> Defines = [];
		/// <summary>Whether an active #ErrorStdOut was encountered before parsing stopped.</summary>
		public bool ErrorStdOut;
		/// <summary>The text of each #included file as it was lexed, by full path.</summary>
		public IReadOnlyDictionary<string, string> IncludedSources = new Dictionary<string, string>();
		/// <summary>For each #Include splice, in splice order, the splice holding its #Include (0 for the file parsed).</summary>
		public IReadOnlyList<int> IncludeParents = [];
		/// <summary>The location of each local site: entry i is site i, and entry 0 is none.</summary>
		public IReadOnlyList<ParsedSourceSite> SourceSites = [];
		/// <summary>The node of each site, numbered as <see cref="SourceSites"/> is.</summary>
		public IReadOnlyList<Node> SiteNodes = [];
		/// <summary>The preprocessed tokens the parse read.</summary>
		public IReadOnlyList<Keysharp.Parsing.Lexing.Token> Tokens = [];
		/// <summary>Each top-level statement's tokens: entry i is the statement numbered i + 1 (see Stmt.Span).</summary>
		public IReadOnlyList<SourceStatement> Statements = [];
		// Context that can change how a #Module __Main hotstring body parses.
		public bool NamesMain, InMainScript;
		/// <summary>The last local source order, whose range a compilation's placement reserves.</summary>
		public long LastSourceOrder;
		public ProgramNode(List<Stmt> body) => Body = body;
	}

	// ---- Expressions ----------------------------------------------------------

	internal sealed class LiteralExpr : Expr
	{
		public readonly LiteralKind Kind;
		public readonly string Raw;   // raw source text (quotes/escapes kept for strings)
		public LiteralExpr(LiteralKind kind, string raw) { Kind = kind; Raw = raw; }
	}

	internal sealed class NameExpr : Expr
	{
		public readonly string Name;
		// The reference's line is resolved through its source site at runtime.
		public NameExpr(string name, int line = 0) { Name = name; Line = line; }
	}

	internal sealed class UnaryExpr : Expr
	{
		public readonly string Op;
		public readonly Expr Operand;
		public readonly bool Postfix;   // true for x++, x--, and the maybe-operator x?
		public UnaryExpr(string op, Expr operand, bool postfix) { Op = op; Operand = operand; Postfix = postfix; }
	}

	internal sealed class BinaryExpr : Expr
	{
		public readonly string Op;
		public readonly Expr Left, Right;
		public BinaryExpr(string op, Expr left, Expr right) { Op = op; Left = left; Right = right; }
	}

	internal sealed class AssignExpr : Expr
	{
		public readonly string Op;      // :=, +=, .=, ...
		public readonly Expr Target, Value;
		public AssignExpr(string op, Expr target, Expr value) { Op = op; Target = target; Value = value; }
	}

	internal sealed class TernaryExpr : Expr
	{
		public readonly Expr Cond, Then, Else;
		public TernaryExpr(Expr cond, Expr then, Expr els) { Cond = cond; Then = then; Else = els; }
	}

	internal sealed class Argument
	{
		public readonly Expr Value;     // null => omitted (e.g. f(a,,b))
		public readonly bool Spread;    // trailing * (variadic spread)
		// `name: value` — a NAMED argument, bound to the callee's parameter of that name rather than by position.
		// Null for a positional argument. Named arguments always trail the positional ones (the parser enforces it),
		// which is what lets the runtime detect them with a single test on the last element of the argument array.
		public readonly string Name;
		// `%x%: value` / `a%b%c: value` — the name is computed at run time, exactly as an object literal's key is.
		// Set INSTEAD of Name (never both), so `Name != null` still means "a name known at build time" and only
		// that form can be checked against the callee's signature.
		public readonly Expr NameExpr;
		public bool IsNamed => Name != null || NameExpr != null;
		public Argument(Expr value, bool spread, string name = null, Expr nameExpr = null)
		{ Value = value; Spread = spread; Name = name; NameExpr = nameExpr; }
	}

	internal sealed class CallExpr : Expr
	{
		public readonly Expr Callee;
		public readonly List<Argument> Args;
		public readonly bool NullConditional;   // `obj?.()` — short-circuit to unset if callee target is unset
		public CallExpr(Expr callee, List<Argument> args, bool nullConditional = false) { Callee = callee; Args = args; NullConditional = nullConditional; }
	}

	internal sealed class MemberExpr : Expr
	{
		public readonly Expr Target;
		public readonly string Name;
		public readonly bool NullConditional;   // ?.
		public MemberExpr(Expr target, string name, bool nullConditional) { Target = target; Name = name; NullConditional = nullConditional; }
	}

	// Dynamic member access: `obj.%nameExpr%` — the member name is computed at runtime (ToText'd).
	internal sealed class DynMemberExpr : Expr
	{
		public readonly Expr Target;
		public readonly Expr NameExpr;
		public readonly bool NullConditional;
		public DynMemberExpr(Expr target, Expr nameExpr, bool nullConditional) { Target = target; NameExpr = nameExpr; NullConditional = nullConditional; }
	}

	internal sealed class IndexExpr : Expr
	{
		public readonly Expr Target;
		public readonly List<Argument> Args;
		public readonly bool NullConditional;   // `obj?.[i]` — short-circuit to unset if target is unset
		public IndexExpr(Expr target, List<Argument> args, bool nullConditional = false) { Target = target; Args = args; NullConditional = nullConditional; }
	}

	internal sealed class GroupExpr : Expr
	{
		public readonly Expr Inner;
		public GroupExpr(Expr inner) => Inner = inner;
	}

	// Comma expression sequence: `a, b, c` (statement level) or `(a, b, c)`. Evaluates all, yields the last.
	internal sealed class SequenceExpr : Expr
	{
		public readonly List<Expr> Items;
		public SequenceExpr(List<Expr> items) => Items = items;
	}

	// Dynamic variable dereference: `%nameExpr%` — reads/writes the variable named by nameExpr.
	internal sealed class DerefExpr : Expr
	{
		public readonly Expr Name;
		public DerefExpr(Expr name) => Name = name;
	}

	internal sealed class ArrayExpr : Expr
	{
		public readonly List<Argument> Elements;
		public ArrayExpr(List<Argument> elements) => Elements = elements;
	}

	// Map-creation literal `[k1: v1, k2: v2]` (keys are arbitrary expressions). Lowers to `new Map(k1, v1, k2, v2)`.
	internal sealed class MapExpr : Expr
	{
		public readonly List<(Expr Key, Expr Value)> Entries;
		public MapExpr(List<(Expr, Expr)> entries) => Entries = entries;
	}

	internal sealed class ObjectEntry
	{
		public readonly Expr Key;     // NameExpr (property name) or string literal; dynamic keys deferred
		public readonly Expr Value;
		public ObjectEntry(Expr key, Expr value) { Key = key; Value = value; }
	}

	internal sealed class ObjectExpr : Expr
	{
		public readonly List<ObjectEntry> Entries;
		public ObjectExpr(List<ObjectEntry> entries) => Entries = entries;
	}

	internal sealed class Param
	{
		public readonly string Name;
		public readonly Expr Default;
		public readonly bool ByRef;
		public readonly bool Variadic;
		public readonly bool Optional;
		// A bare `*`, which accepts surplus arguments without keeping them in any variable.
		public readonly bool Anonymous;
		public Param(string name, Expr def, bool byRef, bool variadic, bool optional, bool anonymous = false)
		{ Name = name; Default = def; ByRef = byRef; Variadic = variadic; Optional = optional; Anonymous = anonymous; }
	}

	internal sealed class FatArrowExpr : Expr
	{
		public readonly List<Param> Params;
		public readonly Expr Body;        // `=> expr` body (null when a block body is used)
		public readonly Block BlockBody;  // `{ … }` body for anonymous block functions (null for arrow body)
		public string Name;               // optional name of a `name(params) => …` expression — lets the body recurse by name
		public SourceMode BackCompat;          // see FunctionDecl.BackCompat
		public FatArrowExpr(List<Param> ps, Expr body) { Params = ps; Body = body; }
		public FatArrowExpr(List<Param> ps, Block block) { Params = ps; BlockBody = block; }
	}

	// ---- Statements -----------------------------------------------------------

	internal sealed class ExpressionStmt : Stmt
	{
		public readonly Expr Expr;
		public ExpressionStmt(Expr e) => Expr = e;
	}

	internal sealed class Block : Stmt
	{
		public readonly List<Stmt> Body;
		public Block(List<Stmt> body) => Body = body;
	}

	internal sealed class IfStmt : Stmt
	{
		public readonly Expr Cond;
		public readonly Stmt Then, Else;
		public IfStmt(Expr cond, Stmt then, Stmt els) { Cond = cond; Then = then; Else = els; }
	}

	internal sealed class WhileStmt : Stmt
	{
		public readonly Expr Cond;
		public readonly Stmt Body;
		public readonly Expr Until;   // trailing `Until cond`; null if absent
		public Stmt Else;             // trailing `else` block (runs iff the loop body never executed); null if absent
		public WhileStmt(Expr cond, Stmt body, Expr until = null) { Cond = cond; Body = body; Until = until; }
	}

	internal sealed class ReturnStmt : Stmt
	{
		public readonly Expr Value;   // null => bare return
		public ReturnStmt(Expr value) => Value = value;
	}

	internal sealed class LoopStmt : Stmt
	{
		public readonly Expr Count;   // null => infinite loop
		public readonly Stmt Body;
		public readonly Expr Until;   // trailing `Until cond` (do-until); null if absent
		public Stmt Else;             // trailing `else` block (runs iff the loop body never executed); null if absent
		public LoopStmt(Expr count, Stmt body, Expr until = null) { Count = count; Body = body; Until = until; }
	}

	// Specialized loops: Loop Parse/Files/Read/Reg <args...>. Kind is the lowercase sub-keyword.
	internal sealed class SpecialLoopStmt : Stmt
	{
		public readonly string Kind;          // "parse" | "files" | "read" | "reg"
		public readonly List<Expr> Args;      // the comma-separated argument expressions (omitted => null)
		public readonly Stmt Body;
		public Expr Until;                    // trailing `Until cond`; null if absent
		public Stmt Else;                     // trailing `else` block (runs iff the loop body never executed); null if absent
		public SpecialLoopStmt(string kind, List<Expr> args, Stmt body) { Kind = kind; Args = args; Body = body; }
	}

	internal sealed class ForStmt : Stmt
	{
		public readonly List<string> Vars;
		public readonly Expr Enumerable;
		public readonly Stmt Body;
		public Expr Until;   // trailing `Until cond`; null if absent
		public Stmt Else;    // trailing `else` block (runs iff the loop body never executed); null if absent
		public ForStmt(List<string> vars, Expr enumerable, Stmt body) { Vars = vars; Enumerable = enumerable; Body = body; }
	}

	internal sealed class SwitchCase
	{
		public readonly List<Expr> Values;
		public readonly List<Stmt> Body;
		public SwitchCase(List<Expr> values, List<Stmt> body) { Values = values; Body = body; }
	}

	internal sealed class SwitchStmt : Stmt
	{
		public readonly Expr Value;
		public readonly Expr CaseSense;       // optional 2nd arg `switch v, caseSense`; null => default (sensitive)
		public readonly List<SwitchCase> Cases;
		public readonly List<Stmt> Default;   // null => no default
		public SwitchStmt(Expr value, Expr caseSense, List<SwitchCase> cases, List<Stmt> def) { Value = value; CaseSense = caseSense; Cases = cases; Default = def; }
	}

	internal sealed class CatchBlock
	{
		public readonly List<string> Types;   // empty => catch-all
		public readonly string Var;           // null => no bound variable
		public readonly Stmt Body;
		public CatchBlock(List<string> types, string var, Stmt body) { Types = types; Var = var; Body = body; }
	}

	internal sealed class TryStmt : Stmt
	{
		public readonly Stmt Body;
		public readonly List<CatchBlock> Catches;   // zero or more catch clauses
		public readonly Stmt Else;                  // try/catch/else: runs when no exception; null if absent
		public readonly Stmt Finally;               // null => no finally
		public TryStmt(Stmt body, List<CatchBlock> catches, Stmt elseBody, Stmt finallyBody)
		{ Body = body; Catches = catches; Else = elseBody; Finally = finallyBody; }
	}

	internal sealed class ThrowStmt : Stmt
	{
		public readonly Expr Value;   // null => bare throw
		public ThrowStmt(Expr value) => Value = value;
	}

	internal sealed class UsingStmt : Stmt
	{
		public readonly List<Expr> Resources;
		public readonly Stmt Body;
		public UsingStmt(List<Expr> resources, Stmt body) { Resources = resources; Body = body; }
	}

	// A jump's target as written: Target is the raw text after the keyword (a label name, or a loop level for break and
	// continue; null when there is none), and Expression is the expression of the `keyword(...)` form instead.
	internal abstract class JumpStmt(string target, Expr expression) : Stmt
	{
		public readonly string Target = target;
		public readonly Expr Expression = expression;
	}
	internal sealed class BreakStmt(string target = null, Expr expression = null) : JumpStmt(target, expression);
	internal sealed class ContinueStmt(string target = null, Expr expression = null) : JumpStmt(target, expression);
	internal sealed class GotoStmt(string target, Expr expression = null) : JumpStmt(target, expression);
	internal sealed class LabelStmt : Stmt { public readonly string Name; public LabelStmt(string name) => Name = name; }

	// A #directive line. Most are compile-time/no-op for the runtime; Args holds the raw trailing text.
	internal class DirectiveStmt : Stmt
	{
		public readonly string Name;
		public readonly string Args;
		public Expr Condition;
		public SourceMode BackCompat;   // the mode of a #HotIf's function, see FunctionDecl.BackCompat
		// Whether a #Requires changes the running mode after its top-level statement, which one in a function does not.
		public bool SetsModuleMode;
		// The #Include splice the directive is written in, which needn't be that of the statement holding it.
		public int Splice;
		public DirectiveStmt(string name, string args) { Name = name; Args = args; }
	}

	// A `#import <module> [as <alias>] [{ names }]` directive, parsed into its parts by the parser (the single
	// authority on import syntax) so the lowerer can consume the fields directly instead of re-parsing Args.
	// `Module` is the name without quotes; `Named` is the raw text inside `{ … }` (null when no list, "*" for
	// wildcard) — split into individual names by the lowerer where the binding semantics live.
	internal sealed class ImportDirective : DirectiveStmt
	{
		public readonly string Module;
		public readonly string BindingName;   // what the module object is bound to, or null
		public readonly string Named;
		public readonly bool IsNameless;   // a bare `#Import`, which does nothing
		public readonly bool ReExport;
		public ImportDirective(string args, string module, string alias, string named, bool quoted, bool reExport)
			: base("import", args)
		{
			Module = module; Named = named; ReExport = reExport;
			IsNameless = module.Length == 0 && !quoted;
			// A path import such as `#Import Lib/OCR` binds its leaf, as a nested one such as `#Import Other:Nested` does. A name
			// starting with a digit binds nothing, as in AutoHotkey no script could name such a variable.
			var bound = alias ?? (quoted ? null : module[(module.AsSpan().LastIndexOfAny('/', '\\', ':') + 1)..]);
			BindingName = string.IsNullOrEmpty(bound) || char.IsAsciiDigit(bound[0]) ? null : bound;
		}
	}

	internal sealed class CSharpDirective : DirectiveStmt
	{
		public string Code;
		public int CodeLine;
		public IReadOnlyCollection<string> Defines = [];
		public string FilePath;
		public bool LibraryForm;
		public CSharpDirective(string options, string code, int codeLine)
			: base("CSharp", options ?? "") { Code = code; CodeLine = codeLine; }

		public bool IsFileForm => FilePath != null;
	}

	// `#App { key: value, … }` — the application descriptor block. The parser only captures the object literal;
	// the lowerer constant-evaluates and validates it (keys, value types, placement).
	internal sealed class AppDirective : DirectiveStmt
	{
		public readonly ObjectExpr Value;
		public AppDirective(ObjectExpr value) : base("App", "") => Value = value;
	}

	internal sealed class StartupDirective : DirectiveStmt
	{
		public readonly Expr Value;
		public StartupDirective(Expr value) : base("Startup", "") => Value = value;
	}

	internal sealed class DeclStmt : Stmt
	{
		public readonly string Keyword;   // local / global / static
		public readonly List<Expr> Items;
		public DeclStmt(string keyword, List<Expr> items) { Keyword = keyword; Items = items; }
	}

	// One or more stacked hotkey triggers sharing one body: a block, a single statement (the action), or a named
	// function declaration.
	internal sealed class HotkeyDef : Stmt
	{
		public readonly List<string> Triggers;   // raw trigger text, without the `::` separator
		public readonly Stmt Body;               // block/statement action (null if Func)
		public readonly FunctionDecl Func;       // named-function body form (null otherwise)
		public SourceMode BackCompat;                 // see FunctionDecl.BackCompat
		public HotkeyDef(List<string> triggers, Stmt body, FunctionDecl func) { Triggers = triggers; Body = body; Func = func; }
	}

	// A remap line `source::target` (e.g. `a::b`, `^x::^c`). The lexer already split the source and target key text.
	internal sealed class RemapDef : Stmt
	{
		public readonly string Source;
		public readonly string Target;
		public RemapDef(string source, string target) { Source = source; Target = target; }
	}

	// One or more stacked hotstring triggers (raw `:opts:trigger::`) sharing a body: an inline/continuation
	// expansion string, a block/statement, or a named function.
	internal sealed class HotstringDef : Stmt
	{
		public readonly List<string> Triggers;   // raw `:opts:trigger::`
		public readonly string Expansion;        // replacement text (null if a code body is used)
		public readonly Stmt Body;               // code body (null if Expansion)
		public readonly FunctionDecl Func;       // named-function body form
		public SourceMode BackCompat;                 // see FunctionDecl.BackCompat
		public HotstringDef(List<string> triggers, string expansion, Stmt body, FunctionDecl func)
		{ Triggers = triggers; Expansion = expansion; Body = body; Func = func; }
	}

	internal sealed class ClassField
	{
		public readonly string Name;
		public readonly Expr Init;     // null => no initializer
		public readonly bool Static;
		public readonly Expr TypeExpr;     // for a typed struct field `name : TypeExpression`; null otherwise
		public readonly long Pack;         // #StructPack alignment in effect for this typed field (0 = default)
		public readonly string OffsetOf;   // the field whose offset this one shares, for each but the first in a union block
		public ClassField(string name, Expr init, bool isStatic, Expr typeExpr = null, long pack = 0, string offsetOf = null)
		{ Name = name; Init = init; Static = isStatic; TypeExpr = typeExpr; Pack = pack; OffsetOf = offsetOf; }
	}

	internal sealed class ClassMethod
	{
		public readonly string Name;
		public readonly List<Param> Params;
		public readonly Block Body;
		public readonly Expr ArrowBody;
		public readonly bool Static;
		public readonly bool IsOperator;
		public SourceMode BackCompat;   // see FunctionDecl.BackCompat
		public ClassMethod(string name, List<Param> ps, Block body, Expr arrowBody, bool isStatic, bool isOperator = false)
		{ Name = name; Params = ps; Body = body; ArrowBody = arrowBody; Static = isStatic; IsOperator = isOperator; }
	}

	internal sealed class ClassProperty
	{
		public readonly string Name;
		public readonly List<Param> Params;   // index params for `Prop[i] { ... }`; empty for a plain property
		public readonly Block GetBody;     // get { ... }
		public readonly Expr GetArrow;     // get => expr  (or shorthand `Name => expr`)
		public readonly Block SetBody;     // set { ... }
		public readonly Expr SetArrow;     // set => expr
		public readonly bool Static;
		public SourceMode GetBackCompat, SetBackCompat;   // see FunctionDecl.BackCompat
		public ClassProperty(string name, List<Param> ps, Block getBody, Expr getArrow, Block setBody, Expr setArrow, bool isStatic)
		{ Name = name; Params = ps; GetBody = getBody; GetArrow = getArrow; SetBody = setBody; SetArrow = setArrow; Static = isStatic; }
		public bool HasGet => GetBody != null || GetArrow != null;
		public bool HasSet => SetBody != null || SetArrow != null;
	}

	internal sealed class ClassDecl : Stmt
	{
		public readonly string Name;
		public readonly string Base;   // null => implicitly KeysharpObject (or Struct when IsStruct)
		public readonly List<ClassField> Fields;
		public readonly List<ClassMethod> Methods;
		public readonly List<ClassProperty> Properties;
		public readonly List<ClassDecl> Nested;   // nested class declarations
		public readonly bool IsStruct;   // `struct Name { … }` — base is Struct; instance fields are typed
		public SourceMode StaticBackCompat, InstanceBackCompat;   // the modes of the two __Init, see FunctionDecl.BackCompat
		public List<ImportDirective> Imports = new();   // `#import` directives in the class body → class-scoped bindings
		public List<CSharpDirective> CSharpBlocks;
		public List<Stmt> StaticInit = new();     // `static x.y := z` member/index-target static initializers (run in static __Init)
		public List<Stmt> InstanceInit = new();   // `x.y := z` member/index-target instance initializers (run in __Init)
		public bool InitializesAtSite;            // declared in a block, so its DeclarationSite initializes it
		public ClassDecl(string name, string baseName, List<ClassField> fields, List<ClassMethod> methods, List<ClassProperty> properties, List<ClassDecl> nested = null, bool isStruct = false)
		{ Name = name; Base = baseName; Fields = fields; Methods = methods; Properties = properties; Nested = nested ?? new List<ClassDecl>(); IsStruct = isStruct; }
	}

	internal sealed class FunctionDecl : Stmt
	{
		public readonly string Name;
		public readonly List<Param> Params;
		public readonly Block Body;        // block form
		public readonly Expr ArrowBody;    // => expr form
		public readonly bool Static;       // `static name(){…}` — a non-capturing (module-level) nested function
		// The callable's compatibility mode; a deferred descriptor is resolved per request from SourceStatement.Modes.
		public SourceMode BackCompat;
		public FunctionDecl(string name, List<Param> ps, Block body, Expr arrowBody, bool isStatic = false)
		{ Name = name; Params = ps; Body = body; ArrowBody = arrowBody; Static = isStatic; }
	}

	// Where a function or class declared in a block outside any function was written. The declaration itself moves to
	// program scope, since it is global; a class still initializes here, when execution reaches it, as in AHK.
	internal sealed class DeclarationSite : Stmt
	{
		public readonly Stmt Declaration;
		public DeclarationSite(Stmt declaration) => Declaration = declaration;
	}

}
