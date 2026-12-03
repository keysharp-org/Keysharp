using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{
		// The scope whose code is being built on this thread, which the static syntax helpers number aliases in. It is
		// empty outside UnitLowering.Lower and holds nothing but what that unit's code addressed so far.
		[ThreadStatic] private static CodeScope t_scope;

		internal readonly struct ScopeUse(CodeScope previous) : IDisposable
		{
			public void Dispose() => t_scope = previous;
		}

		internal static ScopeUse UseScope(CodeScope scope)
		{
			var use = new ScopeUse(t_scope);
			t_scope = scope;
			return use;
		}

		/// <summary>What a unit's code calls the top-level module class numbered <paramref name="top"/> in its surface.</summary>
		internal static string TopModuleName(int top) => TopModulePrefix + top.ToString(CultureInfo.InvariantCulture);

		private const string TopModulePrefix = Keywords.InternalPrefix + "T";

		/// <summary>The number of the top-level class that a surface's module path starts with.</summary>
		internal static int TopModuleNumber(ReadOnlySpan<char> path)
		{
			var end = path.IndexOf('.');
			var first = end < 0 ? path : path[..end];
			return first.StartsWith(TopModulePrefix, StringComparison.Ordinal)
				&& int.TryParse(first[TopModulePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var top) ? top : -1;
		}

		/// <summary>
		/// The alias the scope being built names the module class path <paramref name="dotted"/> (<c>Program.KS_Tn...</c>)
		/// through, or null when it names no module or no scope is being built.
		/// </summary>
		private protected static string ModuleAlias(string dotted)
		{
			if (t_scope is not { } scope) return null;
			var rest = dotted.AsSpan(Keywords.MainClassName.Length + 1);
			var top = TopModuleNumber(rest);
			if (top < 0) return null;
			var end = rest.IndexOf('.');
			var alias = scope.AliasNames[scope.AliasIndex(top)];
			return end < 0 ? alias : alias + rest[end..].ToString();
		}

		// What code generation can't know stays a mark in its messages, which the link step replaces: a node's place, a
		// line within a #CSharp block and the spelling of a declaration in another file.
		private protected const char SiteMark = '\u0001', SpellingMark = '\u0002', BlockLineMark = '\u0003', MarkEnd = '\u0004',
			ParameterMark = '\u0005';

		private protected static string MarkSite(UnitSite site) =>
			$"{SiteMark}{site.Module.ToString(CultureInfo.InvariantCulture)},{site.Ordinal.ToString(CultureInfo.InvariantCulture)}{MarkEnd}";

		// A parameter of what a module binds to a name, which the link step spells as its declaration does.
		private protected static string MarkParameter(int module, int index, string name) =>
			$"{ParameterMark}{module.ToString(CultureInfo.InvariantCulture)},{index.ToString(CultureInfo.InvariantCulture)},{name}{MarkEnd}";

		private protected static string MarkSpelling(int module, string name) =>
			$"{SpellingMark}{module.ToString(CultureInfo.InvariantCulture)},{name}{MarkEnd}";

		/// <param name="line">The line within the block's text, from 0.</param>
		private protected static string MarkBlockLine(UnitSite block, int line) =>
			$"{BlockLineMark}{block.Module.ToString(CultureInfo.InvariantCulture)},{block.Ordinal.ToString(CultureInfo.InvariantCulture)},{line.ToString(CultureInfo.InvariantCulture)}{MarkEnd}";

		protected const string FrameLocal = "KS_frame";

		/// <summary>
		/// Whether <paramref name="node"/> is location instrumentation, which readable code views leave out: the frame local,
		/// a stamp, or a case guard. They are recognized by shape rather than annotated, because Roslyn keeps every
		/// annotation in a weak table whose entries make each garbage collection of a large program slower.
		/// </summary>
		internal static bool IsLocationInstrumentation(SyntaxNode node) => node switch
		{
			LocalDeclarationStatementSyntax { Declaration.Variables: [{ Identifier.ValueText: FrameLocal }] } => true,
			ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: var target } } => IsFrameLocation(target),
			ExpressionStatementSyntax { Expression: InvocationExpressionSyntax
				{ Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Hit", Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "DebugCheckpoint" } },
					ArgumentList.Arguments: [{ Expression: IdentifierNameSyntax { Identifier.ValueText: FrameLocal } }, _, _] } } => true,
			BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression,
				Left: BinaryExpressionSyntax { Left: ParenthesizedExpressionSyntax { Expression: AssignmentExpressionSyntax { Left: var target } } } } => IsFrameLocation(target),
			_ => false
		};

		protected static bool IsFrameLocation(ExpressionSyntax target) =>
			target is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: FrameLocal }, Name.Identifier.ValueText: "Location" };

		protected static readonly System.StringComparer SourcePathComparer = Parser.SourcePathComparer;

		/// <summary><paramref name="name"/> with every character an identifier cannot hold replaced.</summary>
		internal static string IdentifierStem(string name) => new((name ?? "Script")
			.Select(character => SyntaxFacts.IsIdentifierPartCharacter(character) && char.GetUnicodeCategory(character) != UnicodeCategory.Format ? character : '_').ToArray());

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
