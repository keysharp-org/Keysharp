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
	/// What the program and code generation share: syntax helpers, the built-in catalogue and rules over one node. Its
	/// state is an instance's own (one lowers one module) or, in the [ThreadStatic] scope, the unit being lowered, so it
	/// carries nothing from one unit to another.
	/// </summary>
	internal abstract partial class LoweringSyntax
	{
		/// <summary>Reports an error: to the program, or as the result of one module's lowering.</summary>
		private protected abstract void Diag(string message);

		private protected readonly record struct BuiltinBinding(string Owner, string Member, ModuleBindingKind Storage, ExportKind Kind,
			string Name, string Constant, Type Module);

		private protected static BuiltinBinding DescribeBuiltinBinding(System.Reflection.MemberInfo member)
		{
			var type = member as Type;
			var module = Script.IsModule(type) ? type : null;
			var storage = member switch
			{
				System.Reflection.PropertyInfo => ModuleBindingKind.BuiltinVariable,
				Type => module != null ? ModuleBindingKind.Module : ModuleBindingKind.Class,
				_ => ModuleBindingKind.Function
			};
			return new(type != null ? type.FullName.Replace('+', '.') : member.DeclaringType.FullName.Replace('+', '.'),
				type != null ? null : member.Name, storage,
				module != null ? ExportKind.Module : type != null ? ExportKind.Type : member is System.Reflection.PropertyInfo ? ExportKind.Variable : ExportKind.Function,
				Script.GetUserDeclaredName(member) ?? member.Name, ConstantOf(member), module);
		}

		private protected static Semver.SemVersion ModeVersion(bool? backCompat) => backCompat switch
		{
			true => CompatCandidates[0],
			false => CompatCandidates[^1],
			null => throw new InvalidOperationException("A callable has no compatibility mode."),
		};

		private protected static bool IsBackCompat(Semver.SemVersion mode) => mode.CompareSortOrderTo(CompatCandidates[0]) == 0;

		/// <summary>
		/// A method's C# name, which its class's lowering and its interface share: renamed where it would be the name of the
		/// class or of a nested one, as the runtime finds it by its [UserDeclaredName].
		/// </summary>
		private protected static string MethodImplementationName(ClassDecl type, ClassMethod method)
		{
			if (method.IsOperator) return OperatorMethodName(method.Static, ResolveOperator(method));
			if (method.Static) return NameMangler.StaticMethod(method.Name);
			var name = NameMangler.Method(method.Name);
			return StringComparer.OrdinalIgnoreCase.Equals(name, NameMangler.ClassType(type.Name))
				|| type.Nested.Any(nested => StringComparer.OrdinalIgnoreCase.Equals(name, NameMangler.ClassType(nested.Name)))
				? name + "_KSm" : name;
		}

		internal bool DebugInstrumentation { get; init; }
		protected bool _currentMethodStatic;   // the method being lowered is static (super -> Statics vs Prototypes)

		// Compatibility mode (`#Requires AutoHotkey v2.0`/`v2.1`): lexically scoped per module/class/function. Controls
		// the default/implicit return value (v2.0 → "", v2.1 → unset) and the per-method [CompatibilityMode] attribute.
		protected static readonly Semver.SemVersion[] CompatCandidates = { new(2, 0, 0), new(2, 1, 0) };
		// Only lowering reads it, so a launch does not load Semver to build it.
		internal static readonly Semver.SemVersion DefaultCompatibilityVersion = new(2, 0, 0);
		protected const string SettleAnnotation = "KsSettle";
		protected static readonly List<Stmt> emptyStmts = [];

		protected static bool IsUnsetKeyword(Expr expr) =>
			expr is NameExpr name && StringComparer.OrdinalIgnoreCase.Equals(name.Name, "unset");

		// The variable of an unset test written as a comparison against the `unset` keyword — `x = unset`, `x == unset`,
		// `x is unset`, their negations, and the same with the operands reversed. This is a Keysharp extension (AutoHotkey
		// rejects it) which means exactly what IsSet(x) means, so it gets IsSet's treatment in the VarUnset analysis:
		// testing a variable for unset is not a read of it, and counts as accounting for it. Null when expr is not one.
		protected static NameExpr UnsetTestOperand(BinaryExpr binary)
		{
			// `is` is a verbal operator, so it carries whatever casing the source used.
			var isTypeTest = StringComparer.OrdinalIgnoreCase.Equals(binary.Op, "is");

			if (!isTypeTest && binary.Op is not ("=" or "==" or "!=" or "!=="))
				return null;

			if (IsUnsetKeyword(binary.Right) && binary.Left is NameExpr left)
				return left;

			// `unset is x` asks about x's type, not whether it is set, so only the equality forms reverse.
			return !isTypeTest && IsUnsetKeyword(binary.Left) && binary.Right is NameExpr right ? right : null;
		}

		// Whether the maybe operator (or an optional chain) makes this expression able to yield unset, in which case
		// the operators applied to it short-circuit instead of raising. [v2.1-alpha.29+]
		// Short-circuiting is a property of `?` alone. A bare `unset` keyword operand is deliberately excluded:
		// Keysharp accepts `x = unset` as a way to test for unset (which AutoHotkey rejects), so the keyword has to
		// stay a comparable operand there rather than propagating unset out of the comparison.
		protected static bool MayYieldUnset(Expr expr) => expr switch
		{
			null => false,
			UnaryExpr { Op: "?" } => true,
			UnaryExpr unary => MayYieldUnset(unary.Operand),
			BinaryExpr binary when binary.Op == "??" => MayYieldUnset(binary.Right),
			BinaryExpr binary => MayYieldUnset(binary.Left) || MayYieldUnset(binary.Right),
			AssignExpr assign => MayYieldUnset(assign.Value),
			TernaryExpr ternary => MayYieldUnset(ternary.Cond) || MayYieldUnset(ternary.Then) || MayYieldUnset(ternary.Else),
			MemberExpr member => member.NullConditional || MayYieldUnset(member.Target),
			DynMemberExpr member => member.NullConditional || MayYieldUnset(member.Target) || MayYieldUnset(member.NameExpr),
			IndexExpr index => index.NullConditional || MayYieldUnset(index.Target),
			CallExpr call => call.NullConditional || MayYieldUnset(call.Callee),
			DerefExpr deref => MayYieldUnset(deref.Name),
			GroupExpr group => MayYieldUnset(group.Inner),
			SequenceExpr sequence => sequence.Items.Count > 0 && MayYieldUnset(sequence.Items[^1]),
			_ => false
		};

		// Case-insensitive so verbal operators carry any source casing (Is, AND, Or).
		protected static readonly Dictionary<string, string> BinOps = new(
			Keysharp.Runtime.OperatorCatalog.All.Where(op => op.Arity == 2)
				.ToDictionary(op => op.Symbol, op => op.Kind.ToString()), StringComparer.OrdinalIgnoreCase)
		{
			["&&"] = "BooleanAnd", ["||"] = "BooleanOr", ["and"] = "BooleanAnd", ["or"] = "BooleanOr",
			["is"] = "Is",   // `??` / `??=` are lowered to C#'s short-circuiting null-coalescing operator, not a helper call.
		};

		protected static IEnumerable<(string Name, string Alias)> NamedImports(string names)
		{
			foreach (var raw in names?.Split(',') ?? [])
			{
				var part = raw.Trim();
				if (part.Length == 0) continue;
				var at = part.IndexOf(" as ", System.StringComparison.Ordinal);
				yield return at < 0 ? (part, part) : (part.Substring(0, at).Trim(), part.Substring(at + 4).Trim());
			}
		}

		// AHK processes `#import` directives at load time regardless of nesting, so an import inside a block / if / loop
		// (e.g. `if true { #import "M" { X as Y } }`) still binds at module scope. Recursively lift those out. This
		// covers only CONTROL FLOW — an import inside a function/class body is lexically scoped (see CollectModuleStatements).
		protected static void CollectNestedImports(Stmt s, List<ImportDirective> into) =>
			VisitScope(s, statement =>
			{
				if (statement is ImportDirective d)
					into.Add(d);
			});

		// Calls `visit` for a statement and each one in its control flow, but none in a function or class it declares, whose
		// body is a scope of its own.
		protected static void VisitScope(Stmt s, Action<Stmt> visit)
		{
			if (s == null) return;
			visit(s);
			if (s is FunctionDecl or ClassDecl or HotkeyDef or HotstringDef) return;
			foreach (var child in AstChildren.Of(s))
				if (child is Stmt statement) VisitScope(statement, visit);
		}

		protected static bool IsBuiltinVariable(string name) => Script.TheScript.ReflectionsData.flatPublicStaticProperties.ContainsKey(name);

		protected static IEnumerable<string> AhkMemberNames() => Script.TheScript.ReflectionsData.GlobalNames;

		// Names declared locally in a module (functions/classes/hotkey-or-hotstring funcs). A local declaration takes
		// precedence over any imported name (even a later import), so these are excluded from import binding.
		protected static HashSet<string> CollectLocalDeclNames(List<Stmt> body)
		{
			var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var s in body)
			{
				switch (s)
				{
					case FunctionDecl fd: set.Add(fd.Name); break;
					case ClassDecl cd: set.Add(cd.Name); break;
					case HotkeyDef { Func: { } hkf }: set.Add(hkf.Name); break;
					case HotstringDef { Func: { } hsf }: set.Add(hsf.Name); break;
				}
			}
			return set;
		}

		// What a read-only error calls an export of this kind, or null for a variable.
		protected static string ConstantOf(ExportKind kind) => kind switch
		{
			ExportKind.Function => "Func",
			ExportKind.Type => "Class",
			ExportKind.Module => "Module",
			_ => null
		};

		// What a read-only error calls a built-in member, or null for a property a script assigns through a binding: one with
		// a public setter of type object.
		protected static string ConstantOf(System.Reflection.MemberInfo member) => member switch
		{
			System.Reflection.PropertyInfo prop => MethodPropertyHolder.HasScriptSetter(prop) && prop.PropertyType == typeof(object) ? null : "built-in variable",
			Type type => Script.IsModule(type) ? "Module" : "Class",
			_ => "Func"
		};

		// The member a built-in module binds `member` to.
		protected static System.Reflection.MemberInfo BuiltinMember(Type module, string member) =>
			module == typeof(Keysharp.Runtime.Ahk) ? AhkMember(member) : FindModuleMember(module, member);

		// The member the catch-all AHK module binds `member` to: a built-in variable, function or class.
		protected static System.Reflection.MemberInfo AhkMember(string member)
		{
			var rd = Script.TheScript.ReflectionsData;

			if (rd.flatPublicStaticProperties.TryGetValue(member, out var prop))
				return prop;

			if (rd.flatPublicStaticMethods.TryGetValue(member, out var method))
				return method;

			return rd.TryGetGlobalClass(member, out var type) ? type : null;
		}

		// Gathered once per type. Inherited statics (object's Equals, Any's HasProp, ...) are not the module's, and a method
		// comes before a nested type and a property of the same name.
		protected static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Dictionary<string, System.Reflection.MemberInfo>> ModuleMembers = new();

		protected static Dictionary<string, System.Reflection.MemberInfo> MembersOf(Type modType) => ModuleMembers.GetOrAdd(modType, static type =>
		{
			const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
			var table = new Dictionary<string, System.Reflection.MemberInfo>(StringComparer.OrdinalIgnoreCase);

			foreach (var member in type.GetMethods(flags).Where(mi => !mi.IsSpecialName)
				.Concat<System.Reflection.MemberInfo>(type.GetNestedTypes(System.Reflection.BindingFlags.Public)).Concat(type.GetProperties(flags)))
			{
				var name = Script.GetUserDeclaredName(member) ?? member.Name;
				_ = table.TryAdd(name, member);
			}

			return table;
		});

		// The member a built-in module type declares under `name`: a method, else a nested type, else a property.
		protected static System.Reflection.MemberInfo FindModuleMember(Type modType, string name) => MembersOf(modType).GetValueOrDefault(name);

		// The module a built-in module nests under `name`, which `#Import Ks { DotNet }` binds as `#Import Ks:DotNet` does.
		protected static Type NestedModule(Type module, string name) => FindModuleMember(module, name) is Type nested && Script.IsModule(nested) ? nested : null;

		// A built-in member is named by its [UserDeclaredName], else its CLR name, as every run-time table names it.
		protected static bool NamedAs(System.Reflection.MemberInfo member, string name) =>
			StringComparer.OrdinalIgnoreCase.Equals(Script.GetUserDeclaredName(member) ?? member.Name, name);

		// ---- symbol resolution ----

		// Maps a `#Requires` argument (e.g. "AutoHotkey v2.1-alpha") to its compatibility line (2.0.0 or 2.1.0), or null
		// if it names no AutoHotkey or Keysharp version. As in AutoHotkey, v2.0 mode is kept only if 2.0.x would meet the
		// requirement. A Keysharp requirement selects the newest line, since Keysharp's version numbers say nothing about
		// AutoHotkey's.
		protected static Semver.SemVersion MapRequires(string args) => Parser.RequiresBackCompat(args) switch
		{
			true => CompatCandidates[0],
			false => CompatCandidates[^1],
			_ => null
		};

		// Whether a `{ * }` import of a built-in module supplies `name`: the AHK module supplies the global built-ins, and
		// another a name it declares where no global built-in of that name takes precedence (see Bind and EnsureGlobalField).
		protected static bool BuiltinWildcardSupplies(Type module, string name) => module == typeof(Keysharp.Runtime.Ahk)
			? AhkMember(name) != null : !name.StartsWith('_') && AhkMember(name) == null && FindModuleMember(module, name) != null;

		// The AHK-visible names of a built-in module type's public static methods, nested types and
		// properties — the members a `#import "Mod" { * }` can bind.
		protected static IEnumerable<string> BuiltinMemberNames(System.Type modType) => MembersOf(modType).Keys;

		// A global built-in function or class.
		protected static System.Reflection.MemberInfo GlobalBuiltin(string lower)
		{
			var rd = Script.TheScript.ReflectionsData;
			return rd.flatPublicStaticMethods.TryGetValue(lower, out var method) ? method
				: rd.TryGetGlobalClass(lower, out var type) ? type : null;
		}

		// A module member carries the name scripts know it by, for errors and ListVars, where its C# name is not that name.
		protected static MemberDeclarationSyntax Declared(MemberDeclarationSyntax member, string name) => DeclaredNames(member) is [var own] && own == name
			? member : member.AddAttributeLists(Attr("Keysharp.Runtime.UserDeclaredName", Str(name)));

		// Where the field caching a built-in function or module object is registered in _fields, a key no script name has.
		protected static string BuiltinFieldKey(System.Reflection.MemberInfo member) =>
			"#" + (member is Type type ? type.FullName : member.DeclaringType.FullName + "." + member.Name).Replace('+', '.');

		// A function or import the module binds is readonly, which is what makes the runtime reject writing it; a class binds
		// as a property without a setter.
		protected static MemberDeclarationSyntax ConstantField(string id, ExpressionSyntax init) =>
			ObjField(id, init).AddModifiers(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword));

		// A field caching an ambient built-in is private, so reflection cannot mistake it for a module variable.
		protected static MemberDeclarationSyntax AmbientField(string id, ExpressionSyntax init) =>
			ObjField(id, init).WithModifiers(SyntaxFactory.TokenList(PrivateTok, StaticTok, SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)));

		protected static LocalFunctionStatementSyntax WithoutStatic(LocalFunctionStatementSyntax fn) =>
			fn.WithModifiers(SyntaxFactory.TokenList(fn.Modifiers.Where(m => !m.IsKind(SyntaxKind.StaticKeyword))));

		// Apply these directives with registrations so they also take effect beyond the auto-execute section.
		protected static bool IsLoadTimeDirective(string lowerName) => lowerName is "suspendexempt" or "hotstring" or "hotif" or "inputlevel"
			or "clipboardtimeout" or "hotiftimeout" or "maxthreadsbuffer" or "maxthreadsperhotkey" or "usehook" or "nomainwindow"
			or "winactivateforce" or "maxthreads" or "menumaskkey" or "dllload";

		/// <summary>
		/// Directives consumed before the lowerer's switch sees them: the parser splices the #Include/#Define/#If
		/// families, and the DHHR takes #HotIf/#Hotstring at top level (so only a nested one reaches the switch).
		/// They reach the default arm as legitimate no-ops. Anything genuinely implemented has a `case` above instead.
		/// </summary>
		protected static readonly HashSet<string> DirectivesHandledElsewhere = new(StringComparer.OrdinalIgnoreCase)
		{
			"Include", "IncludeAgain", "Import", "Module", "HotIf", "Hotstring",
			"Define", "Undef", "If", "ElIf", "Else", "EndIf",
		};

		// Every statement of type T at any depth: in control flow, and in function, method, property, hotkey and fat-arrow
		// bodies alike.
		protected static void CollectStatements<T>(Node node, List<T> into) where T : Stmt
		{
			if (node == null) return;
			if (node is T match) into.Add(match);
			foreach (var child in AstChildren.Of(node)) CollectStatements(child, into);
		}

		internal sealed record ParsedBlock(List<string> Usings, List<MemberDeclarationSyntax> Members,
										  CompilationUnitSyntax Probe, int WrapperOffset, string Body, CSharpParseOptions Options);

		// Extract leading usings without changing member line positions.
		protected static (List<string> Usings, string Body) SplitUsings(string code, CSharpParseOptions options)
		{
			var normalized = code.Replace("\r\n", "\n");
			var unit = SyntaxFactory.ParseCompilationUnit(normalized, options: options);
			var firstMember = unit.Members.FirstOrDefault()?.SpanStart ?? int.MaxValue;
			var directives = unit.Usings.Where(u => u.SpanStart < firstMember && !u.SemicolonToken.IsMissing).ToArray();//Avoid multiple enumeration.
			// One C# tree is emitted per script module. Treat `global using` as module-global by placing the
			// normalized directive inside that tree's namespace; a real C# global using would leak into every
			// imported module because Roslyn applies it compilation-wide, across syntax trees.
			var usings = directives.Select(u => u.WithGlobalKeyword(default).ToString().Trim()).ToList();
			var body = normalized.ToCharArray();

			// Keep newlines and conditional trivia intact.
			foreach (var directive in directives)
				for (var i = directive.Span.Start; i < directive.Span.End; i++)
					if (body[i] is not '\n' and not '\r')
						body[i] = ' ';

			return (usings, new string(body));
		}

		// A probe class makes bare method declarations parseable as members.
		protected static IEnumerable<MemberDeclarationSyntax> ParseInlineMembers(string body, CSharpParseOptions options,
															out int wrapperOffset, out CompilationUnitSyntax probe)
		{
			const string open = "class " + Keywords.InternalPrefix + "Probe {\n";
			wrapperOffset = 1;   // one synthesized line precedes the body
			probe = SyntaxFactory.ParseCompilationUnit(open + body + "\n}", options: options);
			return probe.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>()
				   .FirstOrDefault()?.Members ?? Enumerable.Empty<MemberDeclarationSyntax>();
		}

		// The merged inline tree has one symbol set, so preserve the branch selected when each block was parsed.
		protected sealed class InlineConditionalFreezer() : CSharpSyntaxRewriter(true)
		{
			private static ExpressionSyntax Value(bool taken) => SyntaxFactory.LiteralExpression(
				taken ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression);

			public override SyntaxNode VisitIfDirectiveTrivia(IfDirectiveTriviaSyntax node) =>
				base.VisitIfDirectiveTrivia(node.WithCondition(Value(node.BranchTaken).WithTriviaFrom(node.Condition)));

			public override SyntaxNode VisitElifDirectiveTrivia(ElifDirectiveTriviaSyntax node) =>
				base.VisitElifDirectiveTrivia(node.WithCondition(Value(node.BranchTaken).WithTriviaFrom(node.Condition)));
		}

		// Per-Lowerer, not static: CSharpSyntaxRewriter keeps an internal recursion-depth counter across Visit
		// calls, so one shared instance is mutable process-wide state that concurrent compiles would corrupt.
		protected readonly InlineConditionalFreezer inlineConditionalFreezer = new();
		protected MemberDeclarationSyntax FreezeConditionals(MemberDeclarationSyntax member) =>
			(MemberDeclarationSyntax)inlineConditionalFreezer.Visit(member);

		protected bool ReportInlineSyntaxErrors(ParsedBlock parsed, int lineOffset, string file)
		{
			var errors = parsed.Probe.GetDiagnostics()
						 .Where(x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);

			if (!errors.Any())
				return true;

			var shortFile = string.IsNullOrEmpty(file) ? "" : System.IO.Path.GetFileName(file);
			// Lines are the block's own, so a position from the member parse first sheds the probe's wrapper --
			// clamped, since a diagnostic anchored on the wrapper itself would otherwise point above the block.
			string At(Microsoft.CodeAnalysis.Text.LinePosition pos, int wrapperLines = 0) =>
				$"{(shortFile.Length != 0 ? shortFile + ":" : "")}{lineOffset + System.Math.Max(pos.Line - wrapperLines, 0) + 1}:{pos.Character + 1}: #CSharp: ";

			// A member parse can only report a bare statement as cascading token errors that never name it, so
			// ask the script-kind parse, which classifies statements and declarations exactly.
			if (FirstInlineStatement(parsed) is { } stmt)
			{
				Diag(At(stmt.GetLocation().GetLineSpan().StartLinePosition)
					 + $"`{InlineSnippet(stmt)}` is a statement, but a #CSharp block holds declarations only. "
					 + "Move it into a method the script can call, or give it a type if you meant to declare a field.");
				return false;
			}

			foreach (var e in errors.Take(5))
				Diag(At(e.Location.GetLineSpan().StartLinePosition, parsed.WrapperOffset) + e.GetMessage());

			return false;
		}

		// Only a clean script-kind parse is trustworthy: if it errors too, the block has a genuine syntax
		// problem and the compiler's own messages are the better report.
		protected static GlobalStatementSyntax FirstInlineStatement(ParsedBlock parsed)
		{
			var script = SyntaxFactory.ParseCompilationUnit(parsed.Body, options: parsed.Options.WithKind(SourceCodeKind.Script));
			return script.GetDiagnostics().Any(x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
				   ? null
				   : script.Members.OfType<GlobalStatementSyntax>().FirstOrDefault();
		}

		// Collapsed to one capped line: the message already carries the statement's position, and a wrapped
		// statement cut at its first newline would quote a fragment too short to recognise.
		protected static string InlineSnippet(SyntaxNode node)
		{
			var text = string.Join(" ", node.ToString().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
			return text.Length > 40 ? text[..40] + "..." : text;
		}

		protected static bool IsScriptVisible(MemberDeclarationSyntax m) =>
			m.Modifiers.Any(t => t.IsKind(SyntaxKind.PublicKeyword));

		protected static string[] DeclaredNames(MemberDeclarationSyntax m) => m switch
		{
			MethodDeclarationSyntax meth => [meth.Identifier.ValueText],
			FieldDeclarationSyntax fd => [.. fd.Declaration.Variables.Select(v => v.Identifier.ValueText)],
			EventFieldDeclarationSyntax events => [.. events.Declaration.Variables.Select(v => v.Identifier.ValueText)],
			EventDeclarationSyntax ev => [ev.Identifier.ValueText],
			EnumDeclarationSyntax enumeration => [enumeration.Identifier.ValueText],
			DelegateDeclarationSyntax declaration => [declaration.Identifier.ValueText],
			PropertyDeclarationSyntax pd => [pd.Identifier.ValueText],
			TypeDeclarationSyntax td => [td.Identifier.ValueText],
			_ => []
		};

		// Named types remain valid so callers may use a receiver type more precise than object.
		protected static bool CanHoldReceiver(ParameterSyntax p) =>
			!p.Modifiers.Any(t => t.IsKind(SyntaxKind.ParamsKeyword) || t.IsKind(SyntaxKind.RefKeyword)
								  || t.IsKind(SyntaxKind.OutKeyword) || t.IsKind(SyntaxKind.InKeyword))
			&& p.Type switch
			{
				PredefinedTypeSyntax pt => pt.Keyword.IsKind(SyntaxKind.ObjectKeyword),
				PointerTypeSyntax or ArrayTypeSyntax or NullableTypeSyntax or TupleTypeSyntax or FunctionPointerTypeSyntax => false,
				_ => true
			};

		// A returned Task<T> reaches the script as a Ks.Task whose Result is T, so T crosses the boundary too and
		// has to answer the same question -- otherwise every rejected return type is reachable again just by
		// wrapping it. A Task<T> parameter crosses nothing: the boundary cast hands over the task itself, so T
		// is never converted and the rule does not apply there.
		protected static bool IsUnsupportedBoundaryReturn(TypeSyntax type)
		{
			// Only Task is intercepted on the way out, so a ValueTask would reach the script as an opaque Clr
			// object with no Status, Wait or Then -- which reads as the feature silently not working.
			if (TypeNameOf(type) is "ValueTask")
				return true;

			if (AwaitedTypeArgument(type) is { } awaited)
				return IsUnsupportedBoundaryReturn(awaited);

			return IsUnsupportedBoundaryType(type);
		}

		/// <summary>The T of a <c>Task&lt;T&gt;</c> in any spelling, else null.</summary>
		protected static TypeSyntax AwaitedTypeArgument(TypeSyntax type)
		{
			var generic = GenericNameOf(type);
			return generic is { TypeArgumentList.Arguments.Count: 1 }
				   && generic.Identifier.ValueText is "Task"
				   ? generic.TypeArgumentList.Arguments[0]
				   : null;
		}

		protected static GenericNameSyntax GenericNameOf(TypeSyntax type) => type switch
		{
			GenericNameSyntax generic => generic,
			QualifiedNameSyntax { Right: GenericNameSyntax generic } => generic,
			AliasQualifiedNameSyntax { Name: GenericNameSyntax generic } => generic,
			_ => null
		};

		/// <summary>The rightmost identifier of a named type in any spelling, else null.</summary>
		protected static string TypeNameOf(TypeSyntax type) => type switch
		{
			IdentifierNameSyntax id => id.Identifier.ValueText,
			GenericNameSyntax generic => generic.Identifier.ValueText,
			QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
			AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
			_ => null
		};

		protected static bool IsByteSpanBoundaryType(TypeSyntax type)
		{
			var generic = GenericNameOf(type);
			if (generic is not { TypeArgumentList.Arguments.Count: 1 }
				|| generic.Identifier.ValueText is not ("Span" or "ReadOnlySpan"))
				return false;

			var element = generic.TypeArgumentList.Arguments[0];
			return element is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.ByteKeyword }
				|| TypeNameOf(element) is "Byte";
		}

		protected static bool IsUnsupportedBoundaryType(TypeSyntax type)
		{
			if (type is PointerTypeSyntax or FunctionPointerTypeSyntax or RefTypeSyntax or NullableTypeSyntax or TupleTypeSyntax)
				return true;

			if (type is PredefinedTypeSyntax predefined)
				return predefined.Keyword.IsKind(SyntaxKind.CharKeyword) || predefined.Keyword.IsKind(SyntaxKind.DecimalKeyword);

			var name = TypeNameOf(type);
			// Char/Decimal/Nullable: the spelled-out forms of the keyword rejections above, so `System.Char` gets
			// the same verdict as `char`. This matches on the name by design, since no binding happens during
			// lowering, so a `using` alias for one of these, or a user-defined ref struct, is not recognized here
			// — those fail at the call instead, and the docs say so.
			return name is "Span" or "ReadOnlySpan" or "TypedReference" or "ArgIterator" or "Char" or "Decimal" or "Nullable";
		}

		protected static bool IsObjectParams(ParameterSyntax parameter) =>
			parameter.Modifiers.Any(t => t.IsKind(SyntaxKind.ParamsKeyword))
			&& parameter.Type is ArrayTypeSyntax
			{
				ElementType: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.ObjectKeyword },
				RankSpecifiers.Count: 1
			};

		protected static bool TryGetCapabilityRequirement(DirectiveStmt directive, out string capabilities)
		{
			capabilities = null;

			if (!StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "Requires"))
				return false;

			var parts = (directive.Args ?? "").Trim().Split((char[])null, 2,
				System.StringSplitOptions.RemoveEmptyEntries);

			if (parts.Length != 2
				|| (!parts[0].Equals("capability", System.StringComparison.OrdinalIgnoreCase)
					&& !parts[0].Equals("capabilities", System.StringComparison.OrdinalIgnoreCase)))
				return false;

			capabilities = parts[1].Trim();
			return capabilities.Length > 0;
		}

		protected static bool IsFlowTerminator(Stmt s) => s is ReturnStmt or BreakStmt or ContinueStmt or ThrowStmt or GotoStmt;

		// Definitions (function/class/hotkey/hotstring/remap) are hoisted or registered at load regardless of textual
		// position, and a directive is processed at compile time — none execute in sequence, so they are never
		// "unreachable" and do not break an unreachable run (e.g. a nested helper `func` defined AFTER a `return`).
		protected static bool IsHoistedOrDirective(Stmt s) =>
			s is FunctionDecl or ClassDecl or DeclarationSite or HotkeyDef or HotstringDef or RemapDef or DirectiveStmt;

		protected static bool IsValueKeyword(string name) => System.Text.Ascii.IsValid(name)
			&& name.ToLowerInvariant() is "this" or "true" or "false" or "unset" or "super";

		// The node a statement-level warning is positioned at — read BOTH its Line and its File, never one from here and
		// the other from elsewhere (a line number only means anything paired with the file it was counted in). The parser
		// stamps every statement with the line of its first token (see Parser.ParseStatement), so prefer that; fall back
		// to digging for a positioned expression in any unstamped node, and to the statement itself when there is none.
		protected static Node StmtAnchor(Stmt s)
		{
			if (s.Line != 0) return s;
			var inner = s switch
			{
				ExpressionStmt es => es.Expr,
				ReturnStmt r => r.Value,
				ThrowStmt t => t.Value,
				IfStmt iff => iff.Cond,
				WhileStmt w => w.Cond,
				_ => null
			};
			return (inner != null ? ExprAnchor(inner) : null) ?? s;
		}
		// The first positioned node inside an expression, or null when nothing in it carries a line.
		protected static Node ExprAnchor(Expr e) => e switch
		{
			NameExpr n => n.Line != 0 ? n : null,
			BinaryExpr b => ExprAnchor(b.Left) ?? ExprAnchor(b.Right),
			UnaryExpr u => ExprAnchor(u.Operand),
			AssignExpr a => ExprAnchor(a.Target) ?? ExprAnchor(a.Value),
			CallExpr c => ExprAnchor(c.Callee) ?? (c.Args.Count > 0 && c.Args[0].Value != null ? ExprAnchor(c.Args[0].Value) : null),
			MemberExpr m => ExprAnchor(m.Target),
			IndexExpr ix => ExprAnchor(ix.Target),
			GroupExpr g => ExprAnchor(g.Inner),
			_ => null
		};

		protected static BlockSyntax AsBlock(StatementSyntax s) =>
			s as BlockSyntax ?? SyntaxFactory.Block(s ?? SyntaxFactory.EmptyStatement());

		// The variable name a declaration item refers to (`x`, `x := v`, `x += v`, `x++`).
		protected static string DeclItemName(Expr item) => item switch
		{
			NameExpr n => n.Name,
			AssignExpr a when a.Target is NameExpr tn => tn.Name,
			UnaryExpr u when (u.Op == "++" || u.Op == "--") && u.Operand is NameExpr un => un.Name,
			_ => null
		};

		// `obj.name[args]` and `obj.%name%[args]` address the parameterized property itself, as the read folds them into
		// GetPropertyValue(obj, name, args), so a write reaches its setter, COM propput or __Set with the index.
		protected static bool IsMemberIndex(IndexExpr ie, out Expr owner, out Expr dynamicName, out string name, bool allowOptional = false)
		{
			(owner, dynamicName, name) = ie.NullConditional || ie.Args.Count == 0 ? default : ie.Target switch
			{
				MemberExpr m when allowOptional || !m.NullConditional => (m.Target, (Expr)null, m.Name),
				DynMemberExpr d when allowOptional || !d.NullConditional => (d.Target, d.NameExpr, null),
				_ => default((Expr, Expr, string))
			};
			return owner != null;
		}

		// IsSet(expr) must not throw when expr is an unset property/index/call: rewrite the argument's
		// GetPropertyValue/GetIndex/Invoke to its *OrNull variant (which yields null instead of erroring),
		// then IsSet's plain null-check works. Mirrors the canonical RewriteIsSetArgumentList.
		protected static readonly Dictionary<string, string> IsSetOrNull = new(System.StringComparer.Ordinal)
		{ { "GetPropertyValue", "GetPropertyValueOrNull" }, { "GetIndex", "GetIndexOrNull" }, { "Invoke", "InvokeOrNull" },
		  { "DerefGet", "DerefGetOrNull" } };

		// The same rewrite for a fat-arrow body, for its outermost call alone. AutoHotkey v2.1 lets a fat arrow return
		// the no value a call gave it, and raises for an item or property read which has none, as a block body does.
		protected static readonly Dictionary<string, string> ArrowOrNull = new(System.StringComparer.Ordinal)
		{ { "Invoke", "InvokeOrNull" } };

		// Groups and sequences preserve the final result; only explicit ? crosses an optional chain's conditional.
		protected static ExpressionSyntax RewriteToOrNull(ExpressionSyntax e, Dictionary<string, string> map = null, bool throughChain = false)
		{
			if (e is ParenthesizedExpressionSyntax paren)
				return paren.WithExpression(RewriteToOrNull(paren.Expression, map, throughChain));
			if (throughChain && e is ConditionalExpressionSyntax conditional)
				return conditional.WithWhenTrue(RewriteToOrNull(conditional.WhenTrue, map, true))
					.WithWhenFalse(RewriteToOrNull(conditional.WhenFalse, map, true));
			if (e is not InvocationExpressionSyntax inv || inv.Expression is not MemberAccessExpressionSyntax ma)
				return e;
			if ((map ?? IsSetOrNull).TryGetValue(ma.Name.Identifier.Text, out var orNull))
				return inv.WithExpression(ma.WithName(SyntaxFactory.IdentifierName(orNull)));
			// The name InvokeAs carries is for the error this form does not raise.
			if (ma.Name.Identifier.Text == "InvokeAs")
				return inv.WithExpression(ma.WithName(SyntaxFactory.IdentifierName("InvokeOrNull")))
					.WithArgumentList(inv.ArgumentList.WithArguments(inv.ArgumentList.Arguments.Replace(inv.ArgumentList.Arguments[1], SyntaxFactory.Argument(Null))));
			if (ma.Name.Identifier.Text == "MultiStatement" && inv.ArgumentList.Arguments.Count > 0)
			{
				var args = inv.ArgumentList.Arguments;
				var result = args[^1];
				return inv.WithArgumentList(inv.ArgumentList.WithArguments(
					args.Replace(result, result.WithExpression(RewriteToOrNull(result.Expression, map, throughChain)))));
			}
			return e;
		}

		// The names a built-in function, or a built-in class's __New, binds by name, from the SAME MethodPropertyHolder
		// the runtime binder uses, so the two cannot disagree (the receiver and the variadic tail are excluded there,
		// once). Null when there is nothing to check: no function or class, or a variadic one.
		protected static List<string> BuiltinParamNames(System.Reflection.MemberInfo builtin)
		{
			var method = builtin switch
			{
				System.Reflection.MethodInfo function => function,
				Type cls => Keysharp.Internals.Invoke.MethodPropertyHolder.FindConstructor(cls),
				_ => null
			};

			if (method == null)
				return null;

			var mph = Keysharp.Internals.Invoke.MethodPropertyHolder.GetOrAdd(method);
			return mph.variadicParamIndex >= 0 ? null : mph.ParamScan.Where(e => !e.Variadic).Select(e => e.Name).ToList();
		}

		// Only a lone argument, as StrPtr takes, or one a literal Str or WStr type precedes can qualify, which rules out
		// most calls before their callee is resolved.
		protected static bool AtNativeStringPosition(CallExpr call, int i) =>
			call.Args.Count == 1 || i > 0 && IsLiteralStringType(call.Args[i - 1].Value);

		protected static bool IsLiteralStringType(Expr type) => type is LiteralExpr { Kind: LiteralKind.String } literal
			&& NativeType.Parse(DecodeString(literal.Raw).AsSpan().Trim()) is NativeTypeCode.Str or NativeTypeCode.WStr;

		// The name a naked variable, a parenthesized one or an assignment to one gives, before it is bound.
		protected static NameExpr NakedVariable(Expr value) => value switch
		{
			NameExpr name => name,
			GroupExpr group => NakedVariable(group.Inner),
			AssignExpr assignment => NakedVariable(assignment.Target),
			_ => null
		};

		// The Ptr or Handle of a call's result, kept valid until the full expression ends: `DllCall(f, "ptr", Buffer(16).Ptr)`.
		protected static bool ReadsAddress(MemberExpr member) => Unparen(member.Target) is CallExpr
			&& (member.Name.Equals("Ptr", System.StringComparison.OrdinalIgnoreCase) || member.Name.Equals("Handle", System.StringComparison.OrdinalIgnoreCase));

		protected static bool IsLoadPackageMember(MemberExpr callee)
		{
			if (!StringComparer.OrdinalIgnoreCase.Equals(callee.Name, "LoadPackage"))
				return false;

			var target = callee.Target;

			if (target is NameExpr direct)
				return StringComparer.OrdinalIgnoreCase.Equals(direct.Name, "Clr");

			return target is MemberExpr { Name: var clr, Target: NameExpr root }
				   && StringComparer.OrdinalIgnoreCase.Equals(clr, "Clr")
				   && StringComparer.OrdinalIgnoreCase.Equals(root.Name, "Ks");
		}

		// Splits an argument list at its first NAMED argument, which the parser has already kept trailing. Returns
		// the positional head; `named` is null when the call names nothing, which is every ordinary call.
		protected static List<Argument> SplitNamed(List<Argument> args, out List<Argument> named)
		{
			for (var i = 0; i < args.Count; i++)
				if (args[i].IsNamed)
				{
					named = args.GetRange(i, args.Count - i);
					return args.GetRange(0, i);
				}

			named = null;
			return args;
		}

		// AHK expands a loop's arguments before the loop sets A_Index, so a header reads the enclosing loop's A_Index and
		// A_Loop* variables. A header that is not a literal is therefore evaluated into a local ahead of Loops.Push.
		protected static ExpressionSyntax LoopHeader(List<StatementSyntax> header, int id, ExpressionSyntax value)
		{
			if (value is LiteralExpressionSyntax)
				return value;

			var name = "KS_h" + id + "_" + header.Count;
			header.Add(LocalDecl(ObjType, name, value));
			return Id(name);
		}

		// Maps a specialized-loop sub-keyword to its (enumerator method, LoopType) pair.
		protected static readonly Dictionary<string, (string Method, string LoopType)> SpecialLoops = new(System.StringComparer.Ordinal)
		{
			{ "parse", ("LoopParse", "Parse") },
			{ "files", ("LoopFile", "Directory") },
			{ "read",  ("LoopRead", "File") },
			{ "reg",   ("LoopRegistry", "Registry") },
		};

		protected static bool IsLoopStmt(Stmt s) => s is WhileStmt or LoopStmt or SpecialLoopStmt or ForStmt;

		// Labels separated from a loop only by non-executing declarations all name that loop.
		protected static List<string> LoopLabels(IReadOnlyList<Stmt> stmts, int index)
		{
			List<string> labels = null;

			if (IsLoopStmt(stmts[index]))
				for (var i = index - 1; i >= 0 && AddsNoLine(stmts[i]); i--)
					if (stmts[i] is LabelStmt label)
						(labels ??= []).Add(label.Name);

			return labels;

			static bool AddsNoLine(Stmt s) => s is LabelStmt or FunctionDecl or HotkeyDef or HotstringDef or RemapDef or DirectiveStmt
				|| s is DeclStmt d && d.Items.All(item => item is NameExpr);
		}

		protected static StatementSyntax NextLabel(int id) => Label("KS_e" + id + "_next");
		protected static StatementSyntax EndLabel(int id) => Label("KS_e" + id + "_end");
		protected static StatementSyntax Label(string name) => SyntaxFactory.LabeledStatement(name, SyntaxFactory.EmptyStatement());
		protected static StatementSyntax Goto(string label) => SyntaxFactory.GotoStatement(SyntaxKind.GotoStatement, Id(label));

		// Unknown shapes retain the fallback return; reporting an endpoint as unreachable must agree with C#.
		protected static bool EndPointUnreachable(StatementSyntax statement)
		{
			switch (statement)
			{
				case ReturnStatementSyntax or ThrowStatementSyntax or GotoStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax:
					return true;
				case BlockSyntax block:
					return block.Statements.Count > 0 && EndPointUnreachable(block.Statements[^1]);
				case UsingStatementSyntax resource:
					return EndPointUnreachable(resource.Statement);
				case LabeledStatementSyntax labeled:
					return EndPointUnreachable(labeled.Statement);
				case IfStatementSyntax { Else: { } otherwise } branch:
					return EndPointUnreachable(branch.Statement) && EndPointUnreachable(otherwise.Statement);
				case SwitchStatementSyntax selection:
					return selection.Sections.Any(section => section.Labels.Any(label => label is DefaultSwitchLabelSyntax))
						&& selection.Sections.All(section => section.Statements.LastOrDefault() is { } last
							&& last is not BreakStatementSyntax && EndPointUnreachable(last));
				case TryStatementSyntax attempt:
					if (!EndPointUnreachable(attempt.Block))
						return false;

					foreach (var handler in attempt.Catches)
						if (!EndPointUnreachable(handler.Block))
							return false;

					return true;
				default:
					return false;
			}
		}

		// A statement list ends where its last statement does; a local function declared after that runs nothing there.
		protected static bool EndPointUnreachable(List<StatementSyntax> statements)
		{
			for (var i = statements.Count - 1; i >= 0; i--)
				if (statements[i] is not LocalFunctionStatementSyntax)
					return EndPointUnreachable(statements[i]);

			return false;
		}

		// A jump's target when the script loads: the text written after the keyword, or the value of a lone literal in the
		// `keyword(...)` form. False for any other expression, which only a goto takes, and resolves when it runs.
		protected static bool ConstantJumpTarget(JumpStmt jump, out string target)
		{
			var expression = Unparen(jump.Expression);
			target = expression switch
			{
				null => jump.Target,
				LiteralExpr { Kind: LiteralKind.String } literal => DecodeString(literal.Raw),
				LiteralExpr literal when TryParseAhkInt(literal.Raw, out var value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture),
				LiteralExpr literal => literal.Raw,
				_ => null
			};

			if (target == "")
				target = null;

			return expression is null or LiteralExpr;
		}

		// Whether a break or continue target is a loop level, and which. AutoHotkey asks IsNumeric, which takes an optional
		// `+` and decimal or 0x hex digits, then reads the level with _ttoi, which stops at the x, so `break 0x2` names level 0.
		protected static bool LoopLevel(string target, out int level)
		{
			level = 0;
			var text = target.AsSpan().Trim(" \t");

			if (text.StartsWith("+"))
				text = text[1..];

			var hex = text.Length > 2 && text[0] == '0' && (text[1] | 0x20) == 'x' && char.IsAsciiHexDigit(text[2]);
			var digits = hex ? text[2..] : text;

			if (digits.IsEmpty)
				return false;

			foreach (var c in digits)
				if (hex ? !char.IsAsciiHexDigit(c) : !char.IsAsciiDigit(c))
					return false;

			if (!hex)
				level = int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : int.MaxValue;

			return true;
		}

		// A classic type test avoids Roslyn's pattern binding for the same isinst instruction.
		protected static ExpressionSyntax IsError(ExpressionSyntax value) =>
			SyntaxFactory.BinaryExpression(SyntaxKind.IsExpression, value, Ty("Keysharp.Builtins.Error"));

		// Members of every accessibility: more than C# lets a derived script class see, never fewer.
		protected static readonly ConcurrentDictionary<Type, HashSet<string>> BuiltinHidingNames = new();

		protected static HashSet<string> HidingNames(Type type) => BuiltinHidingNames.GetOrAdd(type, static type =>
		{
			const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
				| System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
			var names = new HashSet<string>();

			for (var t = type; t != null; t = t.BaseType)
				foreach (var member in t.GetMembers(flags))
					if (CanHideModuleField(member.Name))
						names.Add(member.Name);

			return names;
		});

		// A module field's C# name has no ASCII capital (NameMangler.Global), or a KS_ prefix no class member has (BuiltinField),
		// so a name with one cannot hide it.
		protected static bool CanHideModuleField(string name) => !name.AsSpan().ContainsAnyInRange('A', 'Z');

		protected const string StructPrototypeLocal = "KS_prototype";

		protected static bool HasInlineCSharp(ClassDecl c) =>
			c.CSharpBlocks != null || c.Nested.Any(HasInlineCSharp);

		protected static string OperatorMethodName(bool isStatic, Keysharp.Runtime.OperatorKind kind) =>
			(isStatic ? "KS_StaticOperator" : "KS_Operator") + kind;

		protected static ExpressionSyntax OperatorDefinitions(IReadOnlyList<ExpressionSyntax> definitions) =>
			definitions.Count == 0 ? Null : SyntaxFactory.ArrayCreationExpression(
				ArrayOf(Ty("Keysharp.Runtime.OperatorDefinition")),
				SyntaxFactory.InitializerExpression(SyntaxKind.ArrayInitializerExpression, SyntaxFactory.SeparatedList(definitions)));

		protected static Keysharp.Runtime.OperatorKind ResolveOperator(ClassMethod method)
		{
			if (method.IsOperator && Keysharp.Runtime.OperatorCatalog.TryResolve(method.Name, method.Params.Count + 1, out var kind))
				return kind;
			throw new InvalidOperationException($"Invalid operator AST '{method.Name}' with {method.Params.Count} explicit parameters.");
		}

		// ---- hotkeys / hotstrings / remaps ----

		protected static readonly ExpressionSyntax UintZero = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0u));
		protected const string CopilotDeclarationAlias = "Copilot";
		protected const string CopilotDeclarationChord = "<#<+F23";
		protected const uint CopilotFirmwareModifiersLR = KeyboardUtils.MOD_LWIN | KeyboardUtils.MOD_LSHIFT;

		// Restores a dangling backtick and resolves AHK escapes in a trigger (matches the canonical
		// VisitHotkey/VisitHotstring trigger handling). The `::` is its own token, so there is none to strip.
		protected static string ProcessTriggerText(string trigger)
		{
			var t = trigger;
			if (t.Length > 0 && t[^1] == '`' && (t.Length < 2 || t[^2] != '`')) t += '`';
			return Keysharp.Parsing.Parser.EscapedString(t);
		}

		// Copilot is a declaration-time convenience alias, not a key name. Expanding it here keeps runtime
		// APIs such as Send, KeyWait, GetKeyState and Hotkey() honest while still allowing the concise spelling
		// in static hotkeys, custom combinations and remaps. Match a complete identifier only, so an ordinary
		// name such as MyCopilot is left untouched.
		protected static string ExpandCopilotDeclarationAlias(string text, out bool usedAlias)
		{
			usedAlias = false;
			var searchFrom = 0;

			while (searchFrom < text.Length)
			{
				var index = text.IndexOf(CopilotDeclarationAlias, searchFrom, System.StringComparison.OrdinalIgnoreCase);

				if (index < 0)
					break;

				var after = index + CopilotDeclarationAlias.Length;
				var hasIdentifierBefore = index > 0 && (char.IsLetterOrDigit(text[index - 1]) || text[index - 1] == '_');
				var hasIdentifierAfter = after < text.Length && (char.IsLetterOrDigit(text[after]) || text[after] == '_');

				if (hasIdentifierBefore || hasIdentifierAfter)
				{
					searchFrom = after;
					continue;
				}

				text = string.Concat(text.AsSpan(0, index), CopilotDeclarationChord, text.AsSpan(after));
				searchFrom = index + CopilotDeclarationChord.Length;
				usedAlias = true;
			}

			return text;
		}

		protected static readonly List<Param> HotCallbackParams = [new Param("thishotkey", null, false, false, false)];

		// Returns the value of the first arm whose name KS_name matches, else `unmatched`. A switch expression would bind
		// Roslyn's decision DAG, which a script without patterns does not otherwise need, and nested conditionals overflow
		// Roslyn's stack in a function holding a few thousand variables, so the arms are a flat run of ifs.
		protected static BlockSyntax ScopeLookup(IEnumerable<(string Name, ExpressionSyntax Value)> arms, ExpressionSyntax unmatched) =>
			SyntaxFactory.Block(arms.Select(arm => (StatementSyntax)SyntaxFactory.IfStatement(
					Inv(Access("System.String.Equals"), Id("KS_name"), Str(arm.Name), Access("System.StringComparison.OrdinalIgnoreCase")),
					SyntaxFactory.ReturnStatement(arm.Value)))
				.Append(SyntaxFactory.ReturnStatement(unmatched)));

		protected static ParameterSyntax Param(string name, TypeSyntax type) =>
			SyntaxFactory.Parameter(Tok(name)).WithType(type);
		// Scope passes share structural children, but declarations, callbacks, and lambdas own separate bodies.
		protected static AstChildren.ChildEnumerable ScopeChildren(Node node) =>
			node is FunctionDecl or ClassDecl or HotkeyDef or HotstringDef or FatArrowExpr || node is DirectiveStmt and not StartupDirective ? default : AstChildren.Of(node);

		protected static bool AnyNode(Node node, Func<Expr, bool> pred)
		{
			if (node is Expr expression && pred(expression)) return true;
			foreach (var child in ScopeChildren(node))
				if (AnyNode(child, pred)) return true;
			return false;
		}

		// A %name% dereference — in-body reads and writes route through the function's scope (DerefGet, DerefTarget).
		protected static bool IsDeref(Expr e) => e is DerefExpr;
		protected static bool IsDerefReference(Expr e) => e is UnaryExpr { Op: "&" } reference && Unparen(reference.Operand) is DerefExpr;

		// Calls to builtins that consume the executing-function scope, even when the body never uses %name%.
		// RegExMatch/RegExReplace: a callout can resolve this function's closures by name — but only worth a scope when
		// the function actually has closures (gated at the call site). ListVars: display this function's locals.
		protected static readonly HashSet<string> RegexTriggerCallees = new(StringComparer.OrdinalIgnoreCase)
		{ "RegExMatch", "RegExReplace" };
		protected static bool IsRegexTrigger(Expr e) => e is CallExpr c && c.Callee is NameExpr ne && RegexTriggerCallees.Contains(ne.Name);
		protected static bool IsListVarsTrigger(Expr e) => e is CallExpr c && c.Callee is NameExpr ne && StringComparer.OrdinalIgnoreCase.Equals(ne.Name, "ListVars");

		// An assignment to a dynamically-named variable (`%n% := v` / `%n% op= v`, `%n%++/--`, `&%n%`) — i.e. the scope
		// needs a WRITER, not just a reader. NativeStringArguments makes `StrPtr(%n%)` and a Str argument `%n%` into `&%n%`.
		protected static bool IsDerefWrite(Expr e) =>
			(e is AssignExpr a && Unparen(a.Target) is DerefExpr)
			|| (e is UnaryExpr u && (u.Op == "++" || u.Op == "--" || u.Op == "&") && Unparen(u.Operand) is DerefExpr)
			|| (e is CallExpr { Callee: NameExpr callee } c && NativeStringCallees.Contains(callee.Name)
				&& c.Args.Where((arg, i) => Unparen(arg.Value) is DerefExpr && AtNativeStringPosition(c, i)).Any());

		protected static readonly HashSet<string> NativeStringCallees = new(StringComparer.OrdinalIgnoreCase) { "StrPtr", "DllCall", "ComCall" };

		// Parentheses change no target: `&(%n%)` writes as `&%n%` does.
		protected static Expr Unparen(Expr e)
		{
			while (e is GroupExpr g)
				e = g.Inner;
			return e;
		}

		// ---- collect assigned (local) names ----

		protected static void CollectAssigned(Node node, List<string> acc, HashSet<string> seen)
		{
			void Add(string name)
			{
				if (name != null && seen.Add(name)) acc.Add(name);
			}

			if (node is ForStmt loop)
				foreach (var name in loop.Vars) Add(name);
			else if (node is TryStmt attempt)
				foreach (var catcher in attempt.Catches) Add(catcher.Var);

			var assigned = node switch
			{
				AssignExpr { Target: NameExpr name } => name,
				UnaryExpr unary when unary.Op is "&" or "++" or "--" && unary.Operand is NameExpr name => name,
				_ => null
			};
			if (assigned != null)
			{
				var lower = assigned.Name;
				if (!IsBuiltinVariable(lower) && seen.Add(lower)) acc.Add(lower);
			}

			foreach (var child in ScopeChildren(node)) CollectAssigned(child, acc, seen);
		}

		/// <summary>A top-level module class in its own declaration of its unit's namespace <paramref name="unitNamespace"/>, with
		/// its holder bound to <see cref="HolderAlias"/> and each alias it names module classes through bound to
		/// <paramref name="targets"/> under <paramref name="aliases"/>, in alias order. No other using directive is needed:
		/// generated code qualifies framework names in full from global:: (see Access).</summary>
		internal static NamespaceDeclarationSyntax ScopeNamespace(string unitNamespace, ClassDeclarationSyntax type, IEnumerable<NameSyntax> targets,
			IReadOnlyList<string> aliases) =>
			SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(unitNamespace))
				.WithUsings(SyntaxFactory.List([HolderUsing(unitNamespace),
					.. targets.Select((target, index) => SyntaxFactory.UsingDirective(SyntaxFactory.NameEquals(aliases[index]), target))]))
				.AddMembers(SyntaxFactory.ClassDeclaration(Keywords.MainClassName).AddModifiers(PartialTok).AddMembers(type));

		/// <summary>The using directive that binds <see cref="HolderAlias"/> to the holder of <paramref name="unitNamespace"/>.</summary>
		internal static UsingDirectiveSyntax HolderUsing(string unitNamespace) => SyntaxFactory.UsingDirective(SyntaxFactory.NameEquals(HolderAlias),
			SyntaxFactory.ParseName("global::" + unitNamespace + "." + Keywords.MainClassName));

		/// <summary>The operator manifest field a unit's holder declares over the declarations of its module classes
		/// <paramref name="scopes"/>.</summary>
		internal static FieldDeclarationSyntax OperatorManifest(IEnumerable<string> scopes) =>
			SyntaxFactory.FieldDeclaration(
				SyntaxFactory.VariableDeclaration(Ty("Keysharp.Runtime.OperatorManifest")).AddVariables(
					SyntaxFactory.VariableDeclarator(NameMangler.OperatorManifestField).WithInitializer(
						SyntaxFactory.EqualsValueClause(Inv(Access("Keysharp.Runtime.OperatorManifest.Join"),
							[.. scopes.Select(scope => Access($"{Keywords.MainClassName}.{scope}.{NameMangler.ScopeOperatorsClass}.{NameMangler.ScopeOperatorsField}"))])))))
				.AddModifiers(PrivateTok, StaticTok, SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword));

		// An explicit type initializer drops beforefieldinit, which would let the runtime initialize the fields as early as
		// the first JIT of a method using them; the fields read the script and site base the loader registers for the unit.
		protected static ConstructorDeclarationSyntax TypeInitializer(string name) =>
			SyntaxFactory.ConstructorDeclaration(Tok(name)).AddModifiers(StaticTok).WithBody(SyntaxFactory.Block());
		// ---- SyntaxFactory helpers ----

		protected static readonly SyntaxToken PublicTok = SyntaxFactory.Token(SyntaxKind.PublicKeyword);
		protected static readonly SyntaxToken StaticTok = SyntaxFactory.Token(SyntaxKind.StaticKeyword);
		// The separate inline tree supplies matching partial declarations.
		protected static readonly SyntaxToken PartialTok = SyntaxFactory.Token(SyntaxKind.PartialKeyword);
		protected static readonly SyntaxToken PrivateTok = SyntaxFactory.Token(SyntaxKind.PrivateKeyword);
		protected static readonly TypeSyntax ObjType = SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword));
		protected static ArrayTypeSyntax ArrayOf(TypeSyntax elem) => SyntaxFactory.ArrayType(elem,
			SyntaxFactory.SingletonList(SyntaxFactory.ArrayRankSpecifier(SyntaxFactory.SingletonSeparatedList<ExpressionSyntax>(SyntaxFactory.OmittedArraySizeExpression()))));
		protected static ExpressionSyntax Null => SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression);
		protected static ExpressionSyntax False => SyntaxFactory.LiteralExpression(SyntaxKind.FalseLiteralExpression);

		protected static IdentifierNameSyntax Id(string n) => SyntaxFactory.IdentifierName(Tok(n));

		/// <summary>
		/// The identifier token for a generated name. A name <see cref="NameMangler.Escape"/> prefixed with @ is the name
		/// without it, as C# reads @name, so the member it declares or binds is the one descriptors and reflection know.
		/// </summary>
		internal static SyntaxToken Tok(string name) => NameMangler.MetadataName(name) is var metadata && (object)metadata != name
			? SyntaxFactory.VerbatimIdentifier(SyntaxFactory.TriviaList(SyntaxFactory.ElasticMarker), metadata, metadata, SyntaxFactory.TriviaList(SyntaxFactory.ElasticMarker))
			: SyntaxFactory.Identifier(name);

		// A generated member's name as the runtime finds it by reflection.
		protected static ExpressionSyntax MemberLit(string member) => Str(NameMangler.MetadataName(member));

		// Framework paths and those through the program class or its script field start at global::, which binds them
		// without walking every enclosing scope and keeps a script local or member of the same name from hiding their root.
		protected static ExpressionSyntax Access(string dotted) =>
			IsRuntimePath(dotted) ? QualifiedSyntaxCache<ExpressionSyntax>.Get(dotted, BuildAccess) : BuildAccess(dotted);

		protected static ExpressionSyntax BuildAccess(string dotted)
		{
			ExpressionSyntax e = null;
			dotted = Rooted(dotted);
			foreach (var part in dotted.AsSpan().Split('.'))
			{
				var id = Id(dotted.AsSpan(part).ToString());
				e = e == null ? Root(id) : SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, e, id);
			}
			return e;
		}

		protected static NameSyntax QName(string dotted) =>
			IsRuntimePath(dotted) ? QualifiedSyntaxCache<NameSyntax>.Get(dotted, BuildName) : BuildName(dotted);

		protected static NameSyntax BuildName(string dotted)
		{
			NameSyntax n = null;
			dotted = Rooted(dotted);
			foreach (var part in dotted.AsSpan().Split('.'))
			{
				var id = Id(dotted.AsSpan(part).ToString());
				n = n == null ? Root(id) : SyntaxFactory.QualifiedName(n, id);
			}
			return n;
		}

		// The one place a module class is named: a scope's code names one through its alias, and its unit's holder through
		// HolderAlias, so it holds no program-wide name and no namespace.
		protected static string Rooted(string dotted) =>
			dotted.StartsWith(Keywords.MainClassName + ".", StringComparison.Ordinal) ? ModuleAlias(dotted) ?? HolderAlias + dotted[Keywords.MainClassName.Length..]
			: dotted.StartsWith("MainScript.", StringComparison.Ordinal) ? HolderAlias + "." + dotted
			: dotted;

		/// <summary>What a unit's code calls its holder, the type <c>Program</c> of the unit's namespace, which each scope's
		/// namespace declaration binds.</summary>
		internal const string HolderAlias = Keywords.InternalPrefix + "Program";

		protected static readonly IdentifierNameSyntax GlobalAlias = SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword));

		protected static NameSyntax Root(IdentifierNameSyntax first) => first.Identifier.ValueText is "Keysharp" or "System"
			? SyntaxFactory.AliasQualifiedName(GlobalAlias, first) : first;

		protected static bool IsRuntimePath(string dotted) =>
			dotted.StartsWith("Keysharp.Runtime.", StringComparison.Ordinal) || dotted.StartsWith("Keysharp.Builtins.", StringComparison.Ordinal)
			|| dotted.StartsWith("System.", StringComparison.Ordinal) || dotted.StartsWith("MainScript.", StringComparison.Ordinal);

		// Detached syntax is immutable. Bound the shared caches because inline C# can introduce names under these roots.
		protected static class QualifiedSyntaxCache<T> where T : SyntaxNode
		{
			private const int Capacity = 512;
			private static readonly ConcurrentDictionary<string, T> nodes = new(StringComparer.Ordinal);
			private static readonly Lock gate = new();

			internal static T Get(string dotted, Func<string, T> build)
			{
				if (nodes.TryGetValue(dotted, out var node)) return node;
				if (nodes.Count >= Capacity) return build(dotted);
				lock (gate)
				{
					if (nodes.TryGetValue(dotted, out node)) return node;
					if (nodes.Count >= Capacity) return build(dotted);
					return nodes[dotted] = build(dotted);
				}
			}
		}

		protected static TypeSyntax Ty(string dotted) => QName(dotted);
		protected static ExpressionSyntax Member(ExpressionSyntax e, string name) =>
			SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, e, Id(name));
		protected static ArgumentSyntax Arg(ExpressionSyntax e) => SyntaxFactory.Argument(e);

		protected static InvocationExpressionSyntax Inv(ExpressionSyntax callee, params ReadOnlySpan<ExpressionSyntax> args) =>
			SyntaxFactory.InvocationExpression(callee, ArgList(args));

		protected static ExpressionSyntax New(string dottedType, params ReadOnlySpan<ExpressionSyntax> args) =>
			SyntaxFactory.ObjectCreationExpression(Ty(dottedType)).WithArgumentList(ArgList(args));

		protected static readonly ArgumentListSyntax EmptyArgList = SyntaxFactory.ArgumentList();
		protected static ArgumentListSyntax ArgList(List<ExpressionSyntax> args) => ArgList(CollectionsMarshal.AsSpan(args));

		protected static ArgumentListSyntax ArgList(ReadOnlySpan<ExpressionSyntax> args)
		{
			if (args.Length == 0) return EmptyArgList;
			if (args.Length == 1) return SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(args[0])));

			// A sized collection avoids Roslyn growing its list builder for a lazy sequence.
			var nodes = new ArgumentSyntax[args.Length];

			for (var i = 0; i < nodes.Length; i++)
				nodes[i] = Arg(args[i]);

			return SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(nodes));
		}

		// A Script helper is named on nearly every operation, so its access expression is built once per name; a
		// detached syntax node is immutable and may be shared between trees.
		protected static readonly ConcurrentDictionary<string, ExpressionSyntax> scriptAccess = new(StringComparer.Ordinal);

		protected static ExpressionSyntax Op(string method, params ReadOnlySpan<ExpressionSyntax> args) =>
			Inv(scriptAccess.GetOrAdd(method, static m => BuildAccess("Keysharp.Runtime.Script." + m)), args);

		protected static ExpressionSyntax RefSet(ExpressionSyntax reference, ExpressionSyntax value, string name) =>
			Inv(Access("Keysharp.Builtins.Refs.SetValue"), reference, value, Str(name));

		// AHK's `??` / `??=`: yield the left operand if it is set (non-null), otherwise the right. Lowered to C#'s native
		// null-coalescing operator so the right operand is not evaluated when the left is set (true short-circuit) — a plain
		// helper call would eagerly evaluate both, e.g. `b ?? MsgBox()` would always call MsgBox(). The left is cast to
		// object so a value-type operand (e.g. a numeric literal) is still a valid `??` left-hand side. Callers pass an
		// unset-permissive (RewriteToOrNull) left so an unset read yields null rather than raising.
		protected static ExpressionSyntax Coalesce(ExpressionSyntax left, ExpressionSyntax right) =>
			SyntaxFactory.ParenthesizedExpression(SyntaxFactory.BinaryExpression(SyntaxKind.CoalesceExpression,
				SyntaxFactory.CastExpression(ObjType, SyntaxFactory.ParenthesizedExpression(left)), right));

		protected static ExpressionSyntax IfTest(ExpressionSyntax cond) => Op("IfTest", cond);
		protected static ExpressionSyntax Assign(ExpressionSyntax target, ExpressionSyntax value) =>
			SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, target, value);

		protected static StatementSyntax ExprStmt(ExpressionSyntax e) => SyntaxFactory.ExpressionStatement(e);
		protected static StatementSyntax CallStmt(string dotted, params ReadOnlySpan<ExpressionSyntax> args) => ExprStmt(Inv(Access(dotted), args));

		protected static StatementSyntax TryFinally(BlockSyntax tryBody, BlockSyntax finallyBody) =>
			SyntaxFactory.TryStatement().WithBlock(tryBody).WithFinally(SyntaxFactory.FinallyClause(finallyBody));

		protected static StatementSyntax LocalDecl(TypeSyntax type, string name, ExpressionSyntax init) =>
			SyntaxFactory.LocalDeclarationStatement(SyntaxFactory.VariableDeclaration(type).AddVariables(
				SyntaxFactory.VariableDeclarator(Tok(name)).WithInitializer(SyntaxFactory.EqualsValueClause(init))));
		protected static StatementSyntax LocalDeclVar(string name, ExpressionSyntax init) => LocalDecl(SyntaxFactory.IdentifierName("var"), name, init);

		// MainScript.Vars.Statics[typeof(T)]
		protected static ExpressionSyntax TypeSingleton(string typeFullName) =>
			SyntaxFactory.ElementAccessExpression(Access("MainScript.Vars.Statics"))
				.WithArgumentList(SyntaxFactory.BracketedArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(SyntaxFactory.TypeOfExpression(Ty(typeFullName))))));

		// Keysharp.Builtins.Misc.MakeVarRef(() => getter, (KS_value) => setter, name)
		protected static ExpressionSyntax MakeVarRefGS(ExpressionSyntax getter, ExpressionSyntax setter, string name) =>
			Inv(Access("Keysharp.Builtins.Misc.MakeVarRef"), SyntaxFactory.ParenthesizedLambdaExpression().WithExpressionBody(getter), SetterLambda(setter), Str(name));

		// Keysharp.Builtins.Misc.FieldRef(typeof(type), "field", () => getter, (KS_value) => setter)
		protected static ExpressionSyntax FieldRefGS(string type, string field, ExpressionSyntax getter, ExpressionSyntax setter) =>
			Inv(Access("Keysharp.Builtins.Misc.FieldRef"), SyntaxFactory.TypeOfExpression(Ty(type)), MemberLit(field),
				SyntaxFactory.ParenthesizedLambdaExpression().WithExpressionBody(getter), SetterLambda(setter));

		// (KS_value) => body
		protected static ExpressionSyntax SetterLambda(ExpressionSyntax body) =>
			SyntaxFactory.ParenthesizedLambdaExpression()
				.WithParameterList(SyntaxFactory.ParameterList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Parameter(Tok("KS_value")))))
				.WithExpressionBody(body);

		// A VarRef that ignores writes — used for omitted for-loop variables (`for (, v in arr)`).
		protected static ExpressionSyntax DiscardVarRef() =>
			Inv(Access("Keysharp.Builtins.Misc.MakeVarRef"),
				SyntaxFactory.ParenthesizedLambdaExpression().WithExpressionBody(Str("")),
				SyntaxFactory.ParenthesizedLambdaExpression()
					.WithParameterList(SyntaxFactory.ParameterList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Parameter(Tok("KS_value")))))
					.WithBlock(SyntaxFactory.Block()));

		protected static FieldDeclarationSyntax ObjField(string name, ExpressionSyntax init) =>
			SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(ObjType).AddVariables(
				SyntaxFactory.VariableDeclarator(Tok(name)).WithInitializer(SyntaxFactory.EqualsValueClause(init))))
			.AddModifiers(PublicTok, StaticTok);

		protected static PropertyDeclarationSyntax ObjArrowProp(string name, ExpressionSyntax expr) =>
			SyntaxFactory.PropertyDeclaration(ObjType, Tok(name)).AddModifiers(PublicTok, StaticTok)
				.WithExpressionBody(SyntaxFactory.ArrowExpressionClause(expr)).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));

		protected static MethodDeclarationSyntax ObjMethod(string name, ParameterListSyntax pl, BlockSyntax body, params AttributeListSyntax[] attrs)
		{
			var m = SyntaxFactory.MethodDeclaration(ObjType, Tok(name)).AddModifiers(PublicTok, StaticTok).WithParameterList(pl).WithBody(body);
			return attrs.Length > 0 ? m.AddAttributeLists(attrs) : m;
		}

		protected static AttributeListSyntax Attr(string dottedName, params ExpressionSyntax[] args)
		{
			var attr = SyntaxFactory.Attribute(QName(dottedName));
			if (args.Length > 0)
				attr = attr.WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(args.Select(a => SyntaxFactory.AttributeArgument(a)))));
			return SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attr));
		}

		protected static BaseListSyntax BaseList(string typeName) =>
			SyntaxFactory.BaseList(SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(SyntaxFactory.SimpleBaseType(Ty(typeName))));

		protected static ParameterSyntax ThisParam() => SyntaxFactory.Parameter(Tok("@this")).WithType(ObjType);
		protected static ParameterListSyntax ParamThis() => SyntaxFactory.ParameterList(SyntaxFactory.SingletonSeparatedList(ThisParam()));
		protected static ParameterListSyntax EmptyParams() => SyntaxFactory.ParameterList();

		protected static ExpressionSyntax IntLit(int n) => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(n));
		protected static ExpressionSyntax Str(string value) => SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(value));

		protected static ExpressionSyntax BoolLit(bool v) => SyntaxFactory.LiteralExpression(v ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression);
		protected static ExpressionSyntax NumLit(long v) => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(v));
		protected static ExpressionSyntax NumLit(double v) => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(v));

		// True if the lowered expression is a numeric (or true/false) C# literal, returning its value.
		protected static bool TryGetNumLit(ExpressionSyntax e, out bool isDouble, out double dbl, out long lng)
		{
			isDouble = false; dbl = 0; lng = 0;
			if (e is not LiteralExpressionSyntax lit) return false;
			if (lit.IsKind(SyntaxKind.TrueLiteralExpression)) { lng = 1; return true; }
			if (lit.IsKind(SyntaxKind.FalseLiteralExpression)) { lng = 0; return true; }
			if (!lit.IsKind(SyntaxKind.NumericLiteralExpression)) return false;
			switch (lit.Token.Value) { case long l: lng = l; return true; case double d: isDouble = true; dbl = d; return true; }
			return false;
		}

		// True if the lowered expression is a literal that can be concatenated (string/number/true/false/null).
		protected static bool TryGetConcatLit(ExpressionSyntax e, out object value)
		{
			value = null;
			if (e is not LiteralExpressionSyntax lit) return false;
			if (lit.IsKind(SyntaxKind.StringLiteralExpression)) { value = lit.Token.Value as string ?? ""; return true; }
			if (lit.IsKind(SyntaxKind.NumericLiteralExpression)) { value = lit.Token.Value; return true; }
			if (lit.IsKind(SyntaxKind.TrueLiteralExpression)) { value = true; return true; }
			if (lit.IsKind(SyntaxKind.FalseLiteralExpression)) { value = false; return true; }
			if (lit.IsKind(SyntaxKind.NullLiteralExpression)) { value = null; return true; }
			return false;
		}

		// Constant-folds a binary op over already-lowered LITERAL operands (matches the canonical TryFoldBinaryExpression):
		// `1 + 2` -> `3L`, `1 . "a"` -> `"1a"`. Returns null when not foldable (non-literal operand, div-by-zero, etc.).
		protected static ExpressionSyntax TryFoldBinary(string op, ExpressionSyntax le, ExpressionSyntax re)
		{
			if (op == ".")
			{
				if (TryGetConcatLit(le, out var lv) && TryGetConcatLit(re, out var rv) && rv != null)   // Concat() raises on null right
					return Str((lv.TryCoerceString(out var ls) ? ls : "") + (rv.TryCoerceString(out var rs) ? rs : ""));
				return null;
			}
			if (!TryGetNumLit(le, out var lD, out var ld, out var ll) || !TryGetNumLit(re, out var rD, out var rd, out var rl))
				return null;
			bool useD = lD || rD;
			double L() => lD ? ld : ll;
			double R() => rD ? rd : rl;
			switch (op)
			{
				case "+": return useD ? NumLit(L() + R()) : NumLit(ll + rl);
				case "-": return useD ? NumLit(L() - R()) : NumLit(ll - rl);
				case "*": return useD ? NumLit(L() * R()) : NumLit(ll * rl);
				case "/": return R() == 0 ? null : NumLit(L() / R());
				case "//": return useD || rl == 0 ? null : NumLit(rl == -1 ? unchecked(-ll) : ll / rl);
				// Only what is always defined folds; the runtime raises for the rest.
				case "**":
					if (useD)
						return L() > 0 ? NumLit(System.Math.Pow(L(), R())) : null;
					return rl < 0 || (ll == 0 && rl == 0) ? null : NumLit((long)Keysharp.Runtime.Script.Power(ll, rl));
				case "<<": return useD || rl < 0 || rl > 63 ? null : NumLit(ll << (int)rl);
				case ">>": return useD || rl < 0 || rl > 63 ? null : NumLit(ll >> (int)rl);
				case ">>>": return useD || rl < 0 || rl > 63 ? null : NumLit((long)((ulong)ll >> (int)rl));
				case "&": return useD ? null : NumLit(ll & rl);
				case "|": return useD ? null : NumLit(ll | rl);
				case "^": return useD ? null : NumLit(ll ^ rl);
				default: return null;
			}
		}

		protected static ExpressionSyntax Num(string raw)
		{
			var t = raw.Replace("_", "");
			if (t.EndsWith('n') || t.EndsWith('N')) t = t[..^1];
			if (TryParseAhkInt(t, out var v)) return SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(v));
			if (double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
				return SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(d));
			return SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0L));
		}

		protected static bool TryParseAhkInt(string t, out long v)
		{
			v = 0;
			if (t.Length == 0) return false;
			try
			{
				if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { v = System.Convert.ToInt64(t[2..], 16); return true; }
				if (t.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) { v = System.Convert.ToInt64(t[2..], 2); return true; }
				if (t.StartsWith("0o", StringComparison.OrdinalIgnoreCase)) { v = System.Convert.ToInt64(t[2..], 8); return true; }
				if (t.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0) return false;
				return long.TryParse(t, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out v);
			}
			catch { return false; }
		}

		protected static string DecodeString(string raw) => raw.Length < 2 ? "" : Parser.DecodeEscapes(raw.AsSpan(1, raw.Length - 2));

		protected static ExpressionSyntax[] Cons(ExpressionSyntax head, List<ExpressionSyntax> tail)
		{
			var arr = new ExpressionSyntax[tail.Count + 1];
			arr[0] = head;
			tail.CopyTo(arr, 1);
			return arr;
		}

		protected static ExpressionSyntax[] Cons2(ExpressionSyntax a, ExpressionSyntax b, List<ExpressionSyntax> tail)
		{
			var arr = new ExpressionSyntax[tail.Count + 2];
			arr[0] = a;
			arr[1] = b;
			tail.CopyTo(arr, 2);
			return arr;
		}

		// The first spelling of each name the statements and arrow body read or write, outside the functions
		// nested in them, a loop or catch variable included.
		protected static void CollectSpellings(List<Stmt> body, Expr arrow, HashSet<string> into)
		{
			void Add(string name)
			{
				if (name != null)
					into.Add(name);
			}

			bool AddName(Expr e)
			{
				if (e is NameExpr n)
					Add(n.Name);

				return false;   // visit every node
			}

			foreach (var s in body ?? [])
			{
				VisitScope(s, statement =>
				{
					if (statement is ForStmt fr)
						fr.Vars.ForEach(Add);
					else if (statement is TryStmt tr)
						tr.Catches.ForEach(cb => Add(cb.Var));
				});
				_ = AnyNode(s, AddName);
			}

			_ = AnyNode(arrow, AddName);
		}
	}
}
