using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{

		// The dispatcher keeps this frame until return. Capturing the class avoids Roslyn's ref-local handling.
		// Build the local directly to avoid initializing Roslyn's parser.
		private static readonly StatementSyntax LocationDecl = SyntaxFactory.LocalDeclarationStatement(
				SyntaxFactory.VariableDeclaration(Ty("Keysharp.Runtime.CallStack.Frame"))
					.AddVariables(SyntaxFactory.VariableDeclarator(FrameLocal).WithInitializer(SyntaxFactory.EqualsValueClause(
						Access("Keysharp.Runtime.CallStack.Top")))));
		private readonly ObjectStackPool<List<Stmt>> _scratchLowerBody = new(() => [], item => item.Clear());
		// The scope being lowered, null outside a module's lowering, where no location may be written.

		private bool _stamped;

		/// <summary>The location of <paramref name="node"/> as the code being lowered writes it: its scope's base plus the
		/// site's number in that scope, or 0 when the node has none.</summary>
		private ExpressionSyntax SiteLocation(Node node)
		{
			var site = SiteOf(node);
			if (site.Ordinal == 0) return IntLit(0);
			return SyntaxFactory.BinaryExpression(SyntaxKind.AddExpression, ScopeSiteBase, IntLit(_codeScope.SiteIndex(site)));
		}

		// Every top-level module class declares this; simple-name lookup finds it from any class nested in it.
		private static readonly ExpressionSyntax ScopeSiteBase = SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
			SyntaxFactory.IdentifierName(NameMangler.ScopeSitesClass), SyntaxFactory.IdentifierName(NameMangler.ScopeSiteBaseField));

		private ExpressionSyntax SetLocation(Node node)
		{
			_stamped = true;
			return Assign(Member(Id(FrameLocal), "Location"), SiteLocation(node));
		}

		private StatementSyntax Stamp(Node node) => ExprStmt(SetLocation(node));

		// A case value evaluated at run time records its own location, as the switch's is left behind by then.
		// `(KS_frame.Location = location) >= int.MinValue && test` does so without changing the test's result.
		private ExpressionSyntax CaseGuard(Expr value, ExpressionSyntax test) => value is LiteralExpr ? test
			: SyntaxFactory.BinaryExpression(SyntaxKind.LogicalAndExpression,
				SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanOrEqualExpression,
					SyntaxFactory.ParenthesizedExpression(SetLocation(value)), Access("System.Int32.MinValue")),
				test);

		// Adds a lowered statement to a body, after its stamp unless it runs nothing able to raise an error.
		private void AddStmt(List<StatementSyntax> body, Stmt s)
		{
			if (LowerStmt(s) is not { } lowered)
				return;

			if (s is not (Block or LabelStmt or FunctionDecl or DirectiveStmt or BreakStmt or ContinueStmt or GotoStmt { Expression: null or LiteralExpr }
				or ReturnStmt { Value: null }))
				body.Add(Stamp(s));

			body.Add(lowered);
		}

		// The body of an if, loop, try or catch, lowered as a statement list so that a single statement records its location too.
		private BlockSyntax LowerBody(Stmt body)
		{
			if (body is Block block)
			{
				return SyntaxFactory.Block(LowerStmtList(block.Body));
			}
			else
			{
				var bodyList = _scratchLowerBody.Get();
				bodyList.Add(body);
				var result = SyntaxFactory.Block(LowerStmtList(bodyList, body));
				_scratchLowerBody.Return(bodyList);
				return result;
			}
		}
	}
}
