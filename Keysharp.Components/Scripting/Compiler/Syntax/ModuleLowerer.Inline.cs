using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{
		private static bool IsInlineGeneratedName(string name) => name is HolderAlias or NameMangler.ScopeSitesClass
			or NameMangler.ScopeOperatorsClass or Keywords.CheckpointsClassName
			|| name.StartsWith(Keywords.InternalPrefix + "Module_", StringComparison.Ordinal);

		private static StringComparer InlineNameComparer(MemberDeclarationSyntax member) =>
			member is EnumDeclarationSyntax or DelegateDeclarationSyntax or EventDeclarationSyntax or EventFieldDeclarationSyntax
				? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

		private void CheckInlineClassMember(MemberDeclarationSyntax member, string at, bool generatedClass)
		{
			if (InlineExported(member))
				Diag($"{at}#CSharp: [Export] is valid only at module scope");
			CheckInlineClassMemberReceiver(member, at);
			if (member is MethodDeclarationSyntax method && IsScriptVisible(method))
				_ = CheckInlineBoundarySignature(method, at);
			CheckInlineGeneratedNames(member, at, generatedClass);
			CheckInlineBoundaryProperty(member, at);
		}

		private void CheckInlineGeneratedNames(MemberDeclarationSyntax member, string at, bool generatedClass)
		{
			foreach (var name in DeclaredNames(member))
				if ((generatedClass && Keywords.InlineReservedClassNames.Contains(name, InlineNameComparer(member))) || IsInlineGeneratedName(name))
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
		}

		private void CheckInlineBoundaryProperty(MemberDeclarationSyntax member, string at)
		{
			if (member is PropertyDeclarationSyntax property && IsScriptVisible(property) && IsUnsupportedBoundaryReturn(property.Type))
				Diag($"{at}#CSharp: public property '{property.Identifier.Text}' has a type that cannot be handed to a script. "
					+ "Use a supported scalar/reference type or make it non-public.");
		}

		private void CheckInlineScriptTypeMembers(MemberDeclarationSyntax member, UnitSite block, int wrapperOffset)
		{
			if (member is not TypeDeclarationSyntax type || !IsScriptVisible(type) || !InlineFacts(type).ScriptClass)
				return;
			foreach (var child in type.Members)
			{
				var at = MarkBlockLine(block, child.GetLocation().GetLineSpan().StartLinePosition.Line - wrapperOffset);
				if (InlineFacts(type).Hidden)
					CheckInlineGeneratedNames(child, at, false);
				else
					CheckInlineClassMember(child, at, false);
				CheckInlineScriptTypeMembers(child, block, wrapperOffset);
			}
		}

		private MemberDeclarationSyntax MarkInlineBoundary(MemberDeclarationSyntax member, bool moduleScope, CSharpDirective block)
		{
			var facts = InlineFacts(member);
			var emitted = member is TypeDeclarationSyntax type && facts.ScriptClass
				? type.WithMembers(SyntaxFactory.List(type.Members.Select(child => MarkInlineBoundary(child, false, block)))) : member;
			if (!IsScriptVisible(member) || member is not (MethodDeclarationSyntax or PropertyDeclarationSyntax)
				&& !(moduleScope && member is FieldDeclarationSyntax))
				return emitted;
			if (emitted is MethodDeclarationSyntax callable)
			{
				if (callable.Modifiers.Any(token => token.IsKind(SyntaxKind.ExternKeyword)) && facts.NativeImportAttribute > 0)
					emitted = WrapInlineNative(callable, facts);
				else if (callable.Body != null && callable.Body.DescendantNodes(node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
					.OfType<YieldStatementSyntax>().Any())
					emitted = WrapInlineIterator(callable);
			}
			if (emitted is MethodDeclarationSyntax method && InlineBody(method.Body, method.ExpressionBody, facts.VoidExpression, block, method.SemicolonToken) is { } body)
				emitted = method.WithBody(body)
					.WithExpressionBody(null).WithSemicolonToken(default);
			else if (emitted is PropertyDeclarationSyntax property)
			{
				if (property.ExpressionBody != null)
					emitted = property.WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.SingletonList(
						SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration)
							.WithBody(InlineBody(null, property.ExpressionBody, false, block, property.SemicolonToken)))))
						.WithExpressionBody(null).WithSemicolonToken(default);
				else if (property.AccessorList is { } accessors)
					emitted = property.WithAccessorList(accessors.WithAccessors(SyntaxFactory.List(accessors.Accessors.Select(accessor =>
						InlineBody(accessor.Body ?? (accessor.ExpressionBody == null && accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken)
							&& !property.Modifiers.Any(token => token.IsKind(SyntaxKind.AbstractKeyword) || token.IsKind(SyntaxKind.ExternKeyword))
							? SyntaxFactory.Block(accessor.IsKind(SyntaxKind.GetAccessorDeclaration)
								? InlineReturn(InlineAutoField)
								: ExprStmt(Assign(InlineAutoField, Id("value")))) : null),
							accessor.ExpressionBody, !accessor.IsKind(SyntaxKind.GetAccessorDeclaration), block, accessor.SemicolonToken) is { } accessorBody
							? accessor.WithBody(accessorBody).WithExpressionBody(null).WithSemicolonToken(default) : accessor))));
			}
			// Leading directives must precede the injected attribute and retain their line boundary.
			var leading = emitted.GetLeadingTrivia();
			emitted = emitted.WithoutLeadingTrivia();
			return emitted.WithAttributeLists(emitted.AttributeLists.Insert(0, Attr("Keysharp.Runtime.InlineCSharp")))
				.WithLeadingTrivia(leading);
		}

		private static readonly ExpressionSyntax InlineAutoField = ((PropertyDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
			"object P { get => field; }", options: new CSharpParseOptions(LanguageVersion.LatestMajor)))
			.AccessorList.Accessors[0].ExpressionBody.Expression;

		private static ReturnStatementSyntax InlineReturn(ExpressionSyntax value) => SyntaxFactory.ReturnStatement(value)
			.WithReturnKeyword(SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(SyntaxFactory.Space));

		private string InlineHelperName(SyntaxNode declaration)
		{
			var name = NewTemp(false);
			while (declaration.DescendantTokens().Any(token => token.ValueText == name)) name = NewTemp(false);
			return name;
		}

		private static T WithoutInlineAttribute<T>(T declaration, int ordinal) where T : SyntaxNode
		{
			if (ordinal == 0) return declaration;
			var attribute = declaration.ChildNodes().OfType<AttributeListSyntax>().SelectMany(list => list.Attributes).ElementAt(ordinal - 1);
			return declaration.RemoveNode(attribute.Parent is AttributeListSyntax { Attributes.Count: 1 } single ? single : attribute,
				SyntaxRemoveOptions.KeepExteriorTrivia);
		}

		private static InvocationExpressionSyntax InlineHelperCall(string name, ParameterListSyntax parameters) =>
			SyntaxFactory.InvocationExpression(Id(name), SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(parameters.Parameters.Select(parameter =>
				Arg(Id(parameter.Identifier.ValueText)).WithRefKindKeyword(parameter.Modifiers.FirstOrDefault(token =>
					token.IsKind(SyntaxKind.RefKeyword) || token.IsKind(SyntaxKind.InKeyword) || token.IsKind(SyntaxKind.OutKeyword)))))));

		private MethodDeclarationSyntax WrapInlineIterator(MethodDeclarationSyntax method)
		{
			var cancellations = method.ParameterList.Parameters.Select(parameter => InlineFacts(parameter).IteratorCancellationAttribute).ToArray();
			var name = InlineHelperName(method);
			var modifiers = method.Modifiers.Where(token => token.IsKind(SyntaxKind.StaticKeyword) || token.IsKind(SyntaxKind.AsyncKeyword))
				.Select(token => token.WithTrailingTrivia(SyntaxFactory.Space));
			var helper = SyntaxFactory.LocalFunctionStatement(method.ReturnType, Tok(name))
				.WithModifiers(SyntaxFactory.TokenList(modifiers)).WithParameterList(method.ParameterList).WithBody(method.Body);
			var parameters = method.ParameterList.WithParameters(SyntaxFactory.SeparatedList(method.ParameterList.Parameters.Select((parameter, index) =>
				WithoutInlineAttribute(parameter, cancellations[index]))));
			return method.WithModifiers(SyntaxFactory.TokenList(method.Modifiers.Where(token => !token.IsKind(SyntaxKind.AsyncKeyword))))
				.WithParameterList(parameters).WithBody(SyntaxFactory.Block(InlineReturn(InlineHelperCall(name, parameters)), helper));
		}

		private MethodDeclarationSyntax WrapInlineNative(MethodDeclarationSyntax method, InlineMemberFacts facts)
		{
			var name = InlineHelperName(method);
			var importOrdinal = facts.NativeImportAttribute;
			var import = method.AttributeLists.SelectMany(list => list.Attributes).ElementAt(importOrdinal - 1);
			var attributes = method.AttributeLists;
			if (!import.ArgumentList.Arguments.Any(argument => argument.NameEquals?.Name.Identifier.ValueText == "EntryPoint"))
				attributes = SyntaxFactory.List(attributes.Select(list => list.ReplaceNode(import,
					import.AddArgumentListArguments(SyntaxFactory.AttributeArgument(Str(method.Identifier.ValueText))
						.WithNameEquals(SyntaxFactory.NameEquals(SyntaxFactory.IdentifierName("EntryPoint")))))));
			var ordinal = 0;
			attributes = SyntaxFactory.List(attributes.Select(list => list.WithAttributes(SyntaxFactory.SeparatedList(
				list.Attributes.Where(_ => facts.NativeMethodAttributes.Contains(++ordinal) || list.Target?.Identifier.ValueText == "return"))))
				.Where(list => list.Attributes.Count != 0));
			var nativeTrivia = new InlineNativeTrivia();
			attributes = SyntaxFactory.List(attributes.Select(list => (AttributeListSyntax)nativeTrivia.Visit(list)));
			var helper = SyntaxFactory.LocalFunctionStatement(method.ReturnType, Tok(name)).WithParameterList(method.ParameterList)
				.WithModifiers(SyntaxFactory.TokenList(StaticTok.WithTrailingTrivia(SyntaxFactory.Space),
					SyntaxFactory.Token(SyntaxKind.ExternKeyword).WithTrailingTrivia(SyntaxFactory.Space)))
				.WithAttributeLists(attributes).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)).WithoutLeadingTrivia();
			var call = InlineHelperCall(name, method.ParameterList);
			StatementSyntax invoke = method.ReturnType is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword }
				? ExprStmt(call) : InlineReturn(call);
			var wrapper = WithoutInlineAttribute(method, importOrdinal);
			return wrapper.WithModifiers(SyntaxFactory.TokenList(wrapper.Modifiers.Where(token => !token.IsKind(SyntaxKind.ExternKeyword)))).WithSemicolonToken(default)
				.WithBody(SyntaxFactory.Block(invoke, helper));
		}

		private sealed class InlineNativeTrivia() : CSharpSyntaxRewriter(true)
		{
			// The wrapper retains the original conditional region; the duplicated helper keeps only its selected attributes.
			public override SyntaxTrivia VisitTrivia(SyntaxTrivia trivia) => trivia.Kind() is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia
				or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia or SyntaxKind.DisabledTextTrivia ? default : base.VisitTrivia(trivia);
		}

		private StatementSyntax InlineStamp(CSharpDirective block)
		{
			var siteBase = Access(Keywords.MainNamespaceName + "." + ModuleOwner(_surface.TopOf(_number)) + "."
				+ NameMangler.ScopeSitesClass + "." + NameMangler.ScopeSiteBaseField);
			// Direct CLR calls share their caller's frame, whose location must survive the call.
			var location = Access("Keysharp.Runtime.CallStack.Top.Location");
			return SyntaxFactory.IfStatement(SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, location, IntLit(0)),
				ExprStmt(Assign(location, SiteLocation(block, siteBase))))
				.WithTrailingTrivia(SyntaxFactory.EndOfLine(System.Environment.NewLine));
		}

		private BlockSyntax InlineBody(BlockSyntax body, ArrowExpressionClauseSyntax arrow, bool discard, CSharpDirective block, SyntaxToken semicolon)
		{
			if (body == null)
			{
				if (arrow == null) return null;
				var expression = arrow.Expression;
				var keywordTail = SyntaxFactory.TriviaList(SyntaxFactory.Space).AddRange(arrow.ArrowToken.TrailingTrivia);
				var end = semicolon.WithTrailingTrivia(default(SyntaxTriviaList));
				body = SyntaxFactory.Block(expression is ThrowExpressionSyntax thrown
					? SyntaxFactory.ThrowStatement(thrown.Expression).WithSemicolonToken(end)
						.WithThrowKeyword(thrown.ThrowKeyword.WithLeadingTrivia(arrow.ArrowToken.TrailingTrivia.AddRange(thrown.ThrowKeyword.LeadingTrivia)))
					: discard ? SyntaxFactory.ExpressionStatement(expression).WithSemicolonToken(end)
						.WithLeadingTrivia(arrow.ArrowToken.TrailingTrivia.AddRange(expression.GetLeadingTrivia()))
					: SyntaxFactory.ReturnStatement(expression).WithReturnKeyword(SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(keywordTail)).WithSemicolonToken(end));
				body = body.WithLeadingTrivia(arrow.GetLeadingTrivia())
					.WithCloseBraceToken(body.CloseBraceToken.WithTrailingTrivia(semicolon.TrailingTrivia));
			}
			return body.WithStatements(body.Statements.InsertRange(0, new StatementSyntax[]
			{
				CallStmt("Keysharp.Runtime.Script.UseModule", SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(
					"global::" + Keywords.MainNamespaceName + "." + CurrentModuleOwner))),
				InlineStamp(block)
			}));
		}

		private ConstructorDeclarationSyntax ReadyInlineModule(ConstructorDeclarationSyntax initializer)
		{
			var failed = InlineHelperName(initializer);
			var body = initializer.Body ?? SyntaxFactory.Block(initializer.ExpressionBody.Expression is ThrowExpressionSyntax thrown
				? SyntaxFactory.ThrowStatement(thrown.Expression).WithThrowKeyword(thrown.ThrowKeyword
					.WithTrailingTrivia(thrown.ThrowKeyword.TrailingTrivia.Add(SyntaxFactory.Space))) : ExprStmt(initializer.ExpressionBody.Expression));
			var ready = CallStmt("Keysharp.Runtime.Script.ModuleReady",
				SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(
					"global::" + Keywords.MainNamespaceName + "." + CurrentModuleOwner)));
			var guarded = SyntaxFactory.TryStatement().WithBlock(body).AddCatches(SyntaxFactory.CatchClause().WithBlock(
				SyntaxFactory.Block(ExprStmt(Assign(Id(failed), BoolLit(true))), SyntaxFactory.ThrowStatement())))
				.WithFinally(SyntaxFactory.FinallyClause(SyntaxFactory.Block(SyntaxFactory.IfStatement(
					SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, Id(failed)), ready))));
			return initializer.WithExpressionBody(null).WithSemicolonToken(default).WithBody(SyntaxFactory.Block(
				LocalDeclVar(failed, BoolLit(false)).NormalizeWhitespace(), guarded));
		}

		private sealed record InlineEmission(string ClassPath, System.Text.StringBuilder Body);

		// The module's generated field names and declared globals, which its C# cannot declare again.
		private HashSet<string> _moduleGlobals;

		/// <summary>
		/// The module's inline C# as one tree, so its usings reach every block of the module and no other module's. Its
		/// symbols are those the surface holds for emission.
		/// </summary>
		private LoweredInlineSource BuildInlineSource()
		{
			var usings = new List<string>(DefaultInlineUsings);
			var seenUsing = new HashSet<string>(DefaultInlineUsings, StringComparer.Ordinal);

			foreach (var (_, block) in _inlineBlocks)
				foreach (var use in Parsed(block).Usings)
					if (seenUsing.Add(use))
						usings.Add(use);

			var emissions = new List<InlineEmission>();

			// Preserve block order so stateful C# directives such as #nullable and #pragma reach later
			// blocks in this module and naturally stop at the module tree boundary.
			foreach (var (classPath, block) in _inlineBlocks)
			{
				var parsed = Parsed(block);
				var body = new System.Text.StringBuilder();
				var site = SiteOf(block);
				var wrapperOffset = parsed.WrapperOffset;

				foreach (var member in parsed.Members)
				{
					var isFunction = classPath == null && member is MethodDeclarationSyntax function && IsScriptVisible(function)
						&& function.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword));
					var at = MarkBlockLine(site, member.GetLocation().GetLineSpan().StartLinePosition.Line - wrapperOffset);

					if (classPath == null)
					{
						CheckInlineNameCollision(member, isFunction, at);

						if (!isFunction && member is MethodDeclarationSyntax instance && IsScriptVisible(instance)
							&& !instance.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword)))
							Diag($"{at}#CSharp: public method '{instance.Identifier.Text}' at module scope must be 'static' to be callable "
								 + "from a script -- module imports expose static members. "
								 + "Add 'static', or make it non-public if no script was meant to call it.");

						if (!isFunction && InlineExported(member))
							Diag($"{at}#CSharp: [Export] is supported only on public static module methods");
						CheckInlineBoundaryProperty(member, at);
					}
					else
						CheckInlineClassMember(member, at, true);

					CheckInlineScriptTypeMembers(member, site, wrapperOffset);
					if (isFunction && member is MethodDeclarationSyntax method) _ = CheckInlineBoundarySignature(method, at);
					var emitted = FreezeConditionals(MarkInlineBoundary(member, classPath == null, block));
					// Readiness is recorded only after the constructor succeeds, including an early return.
					if (classPath == null && emitted is ConstructorDeclarationSyntax initializer
						&& initializer.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword)))
						emitted = ReadyInlineModule(initializer.WithIdentifier(Tok(
							_currentModuleClass[(_currentModuleClass.LastIndexOf('.') + 1)..]).WithTriviaFrom(initializer.Identifier)));
					_ = body.AppendLine(emitted.ToFullString());
				}
				var trailing = parsed.Probe.Members.OfType<ClassDeclarationSyntax>().FirstOrDefault()?.CloseBraceToken.LeadingTrivia ?? default;
				_ = body.Append(inlineConditionalFreezer.VisitList(trailing).ToFullString());

				emissions.Add(new InlineEmission(classPath, body));
			}

			var text = new System.Text.StringBuilder(emissions.Sum(emission => emission.Body.Length + 200) + usings.Sum(use => use.Length));
			_ = text.AppendLine("namespace " + Keywords.MainNamespaceName);
			_ = text.AppendLine("{");

			foreach (var directive in usings)
				_ = text.AppendLine(directive);

			foreach (var emission in emissions)
			{
				var parts = (Keywords.MainClassName + "." + (emission.ClassPath == null ? _currentModuleClass : _currentModuleClass + "." + emission.ClassPath)).Split('.');

				foreach (var part in parts)
				{
					_ = text.AppendLine($"public partial class {part}");
					_ = text.AppendLine("{");
				}

				_ = text.Append(emission.Body);

				for (var i = parts.Length - 1; i >= 0; i--)
					_ = text.AppendLine("}");
			}

			_ = text.AppendLine("}");
			var unit = SyntaxFactory.ParseCompilationUnit(text.ToString(), options: new CSharpParseOptions(
				LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular, _own.Symbols));
			if (!unit.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
				unit = unit.NormalizeWhitespace("\t", System.Environment.NewLine);
			return new LoweredInlineSource(unit, _own.Symbols);
		}

		private void CheckInlineNameCollision(MemberDeclarationSyntax member, bool isFunction, string at)
		{
			// The last part of a nested module's path names the class the members join. A top-level class is named by the
			// program, which checks that name itself.
			var cut = _currentModuleClass.LastIndexOf('.');
			var className = cut < 0 ? null : _currentModuleClass[(cut + 1)..];
			var comparer = InlineNameComparer(member);
			foreach (var name in DeclaredNames(member))
			{
				if ((_result.HasStartup && comparer.Equals(name, NameMangler.StartupMethod))
					|| Keywords.InlineReservedModuleNames.Contains(name, comparer)
					|| IsInlineGeneratedName(name)
					|| name.StartsWith(Keywords.InternalPrefix, StringComparison.Ordinal) && _moduleGlobals != null
						&& _moduleGlobals.TryGetValue(name, out var generated) && comparer.Equals(name, generated))
				{
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
					continue;
				}
				if (isFunction)
				{
					// Module functions may use script names, but not their generated binding names.
					if (className != null && name.Equals(className, StringComparison.Ordinal))
						Diag(at + ModuleNameFunctionMessage(name));
					continue;
				}

				var visible = InlineDeclaredName(member, name);
				if (_moduleGlobals != null && _moduleGlobals.TryGetValue(visible, out var global) && comparer.Equals(visible, global))
					Diag($"{at}#CSharp: '{visible}' collides with a variable or function the script declares; rename one of them");
				else if (className != null && comparer.Equals(name, className))
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
			}
		}
	}
}
