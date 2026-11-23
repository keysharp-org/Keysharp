using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{
		/// <summary>Reports an error: to the program, or as the result of one module's lowering.</summary>
		private protected abstract void Diag(string message);

		/// <summary>What is bound of an inline declaration: by the compilation that binds it, or as the surface holds that.</summary>
		private protected abstract InlineMemberFacts InlineFacts(SyntaxNode member);

		private protected readonly record struct BuiltinBinding(string Owner, string Member, ModuleBindingKind Storage, ExportK Kind,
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
				module != null ? ExportK.Module : type != null ? ExportK.Type : member is System.Reflection.PropertyInfo ? ExportK.Variable : ExportK.Function,
				Script.GetUserDeclaredName(member) ?? member.Name, ConstantOf(member), module);
		}

		private protected static ParsedBlock ParseBlock(string code, IEnumerable<string> symbols)
		{
			var options = new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular, symbols);
			var (usings, body) = SplitUsings(code ?? "", options);
			var members = ParseInlineMembers(body, options, out var wrapperOffset, out var probe);
			return new ParsedBlock(usings, [.. members], probe, wrapperOffset, body, options);
		}

		// The declarations whose facts the binder binds, in the order a surface lists them.
		private protected static IEnumerable<SyntaxNode> InlineDeclarationNodes(IEnumerable<MemberDeclarationSyntax> members) =>
			members.SelectMany(member => member.DescendantNodesAndSelf().Where(IsInlineDeclaration));

		private protected static bool IsInlineDeclaration(SyntaxNode node) => node is TypeDeclarationSyntax
			or MemberDeclarationSyntax { AttributeLists.Count: > 0 } or ParameterSyntax { AttributeLists.Count: > 0 };

		/// <summary>
		/// A parameter's default as the constant a C# caller that omits it compiles in, or null where the callee computes it.
		/// It depends on the default's own syntax alone, so the declarations that C# in another file inherits can hold it.
		/// </summary>
		private protected static LiteralExpressionSyntax DefaultLiteral(Expr expression) => expression switch
		{
			LiteralExpr literal => (LiteralExpressionSyntax)(literal.Kind == LiteralKind.Number ? Num(literal.Raw) : Str(DecodeString(literal.Raw))),
			NameExpr name => name.Name.ToLowerInvariant() switch
			{
				"true" => (LiteralExpressionSyntax)BoolLit(true),
				"false" => (LiteralExpressionSyntax)BoolLit(false),
				"unset" => (LiteralExpressionSyntax)Null,
				_ => null,
			},
			UnaryExpr { Op: "-", Postfix: false } negated => DefaultLiteral(negated.Operand) switch
			{
				{ Token.Value: long value } => (LiteralExpressionSyntax)NumLit(unchecked(-value)),
				{ Token.Value: double value } => (LiteralExpressionSyntax)NumLit(-value),
				_ => null,
			},
			BinaryExpr binary when BinOps.ContainsKey(binary.Op) && DefaultLiteral(binary.Left) is { } left && DefaultLiteral(binary.Right) is { } right
				=> TryFoldBinary(binary.Op, left, right) as LiteralExpressionSyntax,
			_ => null,
		};

		private protected static bool HasInstanceInit(ClassDecl type) =>
			type.Fields.Any(field => !field.Static && field.Init != null) || type.InstanceInit.Count > 0;

		private protected static bool HasStaticInit(ClassDecl type) =>
			type.Fields.Any(field => field.Static && field.Init != null || field.TypeExpr != null) || type.StaticInit.Count > 0;

		private protected static string ModuleNameFunctionMessage(string name) =>
			$"#CSharp: a public method cannot have its module's exact name ('{name}') — the generated module class "
			+ "is named that, and C# forbids a member named like its enclosing type. Choose a different CLR name "
			+ "and use UserDeclaredName if the script-visible name must stay the same.";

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
	}
}
