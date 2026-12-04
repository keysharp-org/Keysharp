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
		private bool _stamped;
		private readonly HashSet<int> _checkpoints = [];

		/// <summary>The location of <paramref name="node"/> as the code being lowered writes it: its scope's base plus the
		/// site's number in that scope, or 0 when the node has none.</summary>
		private ExpressionSyntax SiteLocation(Node node, ExpressionSyntax siteBase = null)
		{
			var site = SiteOf(node);
			if (site.Ordinal == 0) return IntLit(0);
			return SyntaxFactory.BinaryExpression(SyntaxKind.AddExpression, siteBase ?? ScopeSiteBase, IntLit(_codeScope.SiteIndex(site)));
		}

		// Every top-level module class declares this; simple-name lookup finds it from any class nested in it.
		private static readonly ExpressionSyntax ScopeSiteBase = SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
			SyntaxFactory.IdentifierName(NameMangler.ScopeSitesClass), SyntaxFactory.IdentifierName(NameMangler.ScopeSiteBaseField));

		private ExpressionSyntax SetLocation(Node node)
		{
			_stamped = true;
			return Assign(Member(Id(FrameLocal), "Location"), SiteLocation(node));
		}

		private StatementSyntax Stamp(Node node)
		{
			if (!DebugInstrumentation) return ExprStmt(SetLocation(node));
			_stamped = true;
			if (SiteOf(node) is { Ordinal: > 0 } site) _checkpoints.Add(_codeScope.SiteIndex(site));
			// A node's column is a position, which code doesn't hold: the debugger reads it from the site.
			return ExprStmt(Inv(Access("Keysharp.Runtime.DebugCheckpoint.Hit"), Id(FrameLocal), SiteLocation(node), IntLit(0)));
		}

		private ClassDeclarationSyntax WithCheckpoints(ClassDeclarationSyntax module)
		{
			if (!DebugInstrumentation) return module;
			var type = ArrayOf(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword)));
			var locations = _checkpoints.Order().Select(index => (ExpressionSyntax)SyntaxFactory.BinaryExpression(
				SyntaxKind.AddExpression, ScopeSiteBase, IntLit(index)));
			var array = SyntaxFactory.ArrayCreationExpression(type).WithInitializer(SyntaxFactory.InitializerExpression(
				SyntaxKind.ArrayInitializerExpression, SyntaxFactory.SeparatedList(locations)));
			return module.AddMembers(SyntaxFactory.ClassDeclaration(Keywords.CheckpointsClassName)
				.AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword), StaticTok).AddMembers(
					SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(type).AddVariables(
						SyntaxFactory.VariableDeclarator(Keywords.CheckpointsFieldName).WithInitializer(SyntaxFactory.EqualsValueClause(array))))
					.AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword), StaticTok, SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword))));
		}

		// Each use creates its own: a rewriter's recursion depth is unsynchronized, and modules are lowered in parallel.
		private sealed class LeaveRewriter : CSharpSyntaxRewriter
		{
			public override SyntaxNode VisitReturnStatement(ReturnStatementSyntax node)
			{
				if (node.Expression is null or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression or (int)SyntaxKind.DefaultLiteralExpression })
					return SyntaxFactory.Block(ExprStmt(Inv(Access("Keysharp.Runtime.DebugCheckpoint.Leave"), Id(FrameLocal))), node);
				return node.WithExpression(Inv(Access("Keysharp.Runtime.DebugCheckpoint.Leave"), Id(FrameLocal), node.Expression));
			}
			public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
			public override SyntaxNode VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
			public override SyntaxNode VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
			public override SyntaxNode VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;
		}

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

			if (s is not (Block or LabelStmt or FunctionDecl or DirectiveStmt)
				&& (DebugInstrumentation || s is not (BreakStmt or ContinueStmt or GotoStmt { Expression: null or LiteralExpr } or ReturnStmt { Value: null })))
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
