using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{
		protected const string FrameLocal = "KS_frame";

		/// <summary>
		/// Whether <paramref name="node"/> is location instrumentation, which --transpile leaves out: the frame local,
		/// a stamp, or a case guard. They are recognized by shape rather than annotated, because Roslyn keeps every
		/// annotation in a weak table whose entries make each garbage collection of a large program slower.
		/// </summary>
		internal static bool IsLocationInstrumentation(SyntaxNode node) => node switch
		{
			LocalDeclarationStatementSyntax { Declaration.Variables: [{ Identifier.ValueText: FrameLocal }] } => true,
			ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: var target } } => IsFrameLocation(target),
			BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression,
				Left: BinaryExpressionSyntax { Left: ParenthesizedExpressionSyntax { Expression: AssignmentExpressionSyntax { Left: var target } } } } => IsFrameLocation(target),
			_ => false
		};

		protected static bool IsFrameLocation(ExpressionSyntax target) =>
			target is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: FrameLocal }, Name.Identifier.ValueText: "Location" };

		protected static readonly System.StringComparer SourcePathComparer = Parser.SourcePathComparer;

		internal static string ScopeAlias(int index) => "__KSM" + index.ToString(CultureInfo.InvariantCulture);

		/// <summary>
		/// The class each top-level module class holds for its site base: <c>Program.SourceBase</c> plus its offset in its
		/// unit's site table. It is a class of its own, so reading the base never runs the module's type initializer.
		/// </summary>
		internal static ClassDeclarationSyntax ScopeSitesDeclaration(int offset) =>
			SyntaxFactory.ClassDeclaration(NameMangler.ScopeSitesClass).AddModifiers(PrivateTok, StaticTok).AddMembers(
				SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword)))
					.AddVariables(SyntaxFactory.VariableDeclarator(NameMangler.ScopeSiteBaseField).WithInitializer(SyntaxFactory.EqualsValueClause(
						SyntaxFactory.BinaryExpression(SyntaxKind.AddExpression, Access(Keywords.MainClassName + "." + NameMangler.SourceBaseField), IntLit(offset))))))
				.AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword), StaticTok, SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)));
	}
}
