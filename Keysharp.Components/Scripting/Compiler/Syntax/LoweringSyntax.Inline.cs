using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{
		/// <summary>What is bound of an inline declaration: by the compilation that binds it, or as the surface holds that.</summary>
		private protected abstract InlineMemberFacts InlineFacts(SyntaxNode member);

		// The usings every module's inline C# has. Keysharp.Builtins is opt-in because Array, String and Buffer conflict with System.
		private protected static readonly string[] DefaultInlineUsings = ["using System;", "using System.Collections.Generic;",
			"using System.Runtime.CompilerServices;", "using System.Runtime.InteropServices;", "using Keysharp.Runtime;"];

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

		private protected static bool IsInlineDeclaration(SyntaxNode node) => node is TypeDeclarationSyntax or MethodDeclarationSyntax { ExpressionBody: not null }
			or MemberDeclarationSyntax { AttributeLists.Count: > 0 } or ParameterSyntax { AttributeLists.Count: > 0 };

		// Only generated source-site and module references are relocated; the rest of the C# remains the author's.
		internal static CompilationUnitSyntax RelocateInlineSites(CompilationUnitSyntax tree, IReadOnlyDictionary<string, string> modules = null, string namespaceName = null)
		{
			var prefix = "global::" + Keywords.MainNamespaceName + "." + Keywords.MainClassName + ".";
			var suffix = "." + NameMangler.ScopeSitesClass + "." + NameMangler.ScopeSiteBaseField;
			tree = tree.ReplaceNodes(tree.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Where(node =>
				node.Name.Identifier.ValueText == NameMangler.ScopeSiteBaseField
				&& node.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: NameMangler.ScopeSitesClass }),
				(original, rewritten) =>
				{
					var path = original.ToString();
					if (!path.StartsWith(prefix, StringComparison.Ordinal) || !path.EndsWith(suffix, StringComparison.Ordinal)) return rewritten;
					var module = path.AsSpan(prefix.Length, path.Length - prefix.Length - suffix.Length).ToString();
					if (module.Contains('.')) return rewritten;
					if (modules != null) module = modules.GetValueOrDefault(module, module);
					return SyntaxFactory.ParseExpression("global::" + (namespaceName ?? Keywords.MainNamespaceName) + "."
						+ Keywords.MainClassName + "." + module + suffix).WithTriviaFrom(rewritten);
				});
			return tree.ReplaceNodes(tree.DescendantNodes().OfType<TypeOfExpressionSyntax>().Where(node =>
				node.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax invocation }
				&& invocation.Expression.ToString() is "global::Keysharp.Runtime.Script.UseModule" or "global::Keysharp.Runtime.Script.ModuleReady"), (original, rewritten) =>
				{
					var path = original.Type.ToString();
					if (!path.StartsWith(prefix, StringComparison.Ordinal)) return rewritten;
					var module = path[prefix.Length..];
					var dot = module.IndexOf('.');
					var top = dot < 0 ? module : module[..dot];
					if (modules != null) module = modules.GetValueOrDefault(top, top) + (dot < 0 ? "" : module[dot..]);
					return rewritten.WithType(SyntaxFactory.ParseTypeName("global::" + (namespaceName ?? Keywords.MainNamespaceName) + "."
						+ Keywords.MainClassName + "." + module).WithTriviaFrom(rewritten.Type));
				});
		}

		internal static CSharpCompilation GuardInlineModuleFields(CSharpCompilation compilation, ref SyntaxTree[] trees)
		{
			if (trees.Length == 0) return compilation;
			var binding = compilation;
			var module = binding.GetTypeByMetadataName(typeof(Keysharp.Runtime.Module).FullName);
			var identity = binding.GetTypeByMetadataName(typeof(Keysharp.Runtime.ModuleIdentityAttribute).FullName);
			var expressionTree = binding.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
			for (var index = 0; index < trees.Length; index++)
			{
				var tree = trees[index];
				var root = new InlineModuleFields(binding.GetSemanticModel(tree), module, identity, expressionTree).Visit(tree.GetRoot());
				if (ReferenceEquals(root, tree.GetRoot())) continue;
				var guarded = tree.WithRootAndOptions(root, tree.Options);
				compilation = compilation.ReplaceSyntaxTree(tree, guarded);
				trees[index] = guarded;
			}
			return compilation;
		}

		private sealed class InlineModuleFields(SemanticModel model, INamedTypeSymbol module, INamedTypeSymbol identity, INamedTypeSymbol expressionTree) : CSharpSyntaxRewriter
		{
			private sealed class FieldAccessors
			{
				internal readonly List<MemberDeclarationSyntax> Members = [];
				internal readonly List<MemberDeclarationSyntax> Properties = [];
				internal readonly Dictionary<IFieldSymbol, string> References = new(SymbolEqualityComparer.Default);
				internal readonly Dictionary<IFieldSymbol, string> Values = new(SymbolEqualityComparer.Default);
				internal string Proxy, Cache, Gate, Read, Tree;
			}

			private FieldAccessors consumer;
			private HashSet<string> names;
			private int nextName;
			private bool quoted;

			public override SyntaxNode Visit(SyntaxNode node)
			{
				if (node is LambdaExpressionSyntax lambda) return VisitLambda(lambda);
				if (node is not TypeDeclarationSyntax) return base.Visit(node);
				var saved = consumer;
				consumer = null;
				var rewritten = (TypeDeclarationSyntax)base.Visit(node);
				if (consumer is { Properties.Count: > 0 })
				{
					consumer.Members.Add(((ClassDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration($"private sealed unsafe class {consumer.Proxy} {{ }}"))
						.WithMembers(SyntaxFactory.List(consumer.Properties)));
					consumer.Members.Add(SyntaxFactory.ParseMemberDeclaration($"private static readonly {consumer.Proxy} {consumer.Cache} = new();"));
					consumer.Members.Add(SyntaxFactory.ParseMemberDeclaration($"private static {consumer.Proxy} {consumer.Gate}(global::System.Type owner) {{ "
						+ $"global::Keysharp.Runtime.Script.UseModule(owner); return {consumer.Cache}; }}"));
				}
				if (consumer is { Members.Count: > 0 })
				{
					consumer.Members[0] = consumer.Members[0].WithLeadingTrivia(rewritten.CloseBraceToken.LeadingTrivia
						.AddRange(consumer.Members[0].GetLeadingTrivia()));
					rewritten = rewritten.WithCloseBraceToken(rewritten.CloseBraceToken.WithLeadingTrivia(default(SyntaxTriviaList)))
						.AddMembers([.. consumer.Members]);
				}
				consumer = saved;
				return rewritten;
			}

			private SyntaxNode VisitLambda(LambdaExpressionSyntax lambda)
			{
				var type = model.GetTypeInfo(lambda).ConvertedType as INamedTypeSymbol;
				var tree = IsExpressionTree(type);
				var opaque = tree && lambda.Body.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(expression =>
					GuardedField(expression) is { } field && (!CanReadExpressionValue(field, expression)
						|| field.Type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer));
				var saved = quoted;
				if (tree) quoted = !opaque;
				var rewritten = (LambdaExpressionSyntax)base.Visit(lambda);
				quoted = saved;
				if (!opaque) return rewritten;
				consumer ??= new();
				if (consumer.Tree == null)
				{
					consumer.Tree = HelperName();
					var delegateType = HelperName();
					consumer.Members.Add(SyntaxFactory.ParseMemberDeclaration($$"""
						private static global::System.Linq.Expressions.Expression<{{delegateType}}> {{consumer.Tree}}<{{delegateType}}>({{delegateType}} callback, string[] names) where {{delegateType}} : global::System.Delegate {
						    var signature = typeof({{delegateType}}).GetMethod("Invoke").GetParameters();
						    var parameters = new global::System.Linq.Expressions.ParameterExpression[signature.Length];
						    for (var index = 0; index < parameters.Length; index++)
						        parameters[index] = global::System.Linq.Expressions.Expression.Parameter(signature[index].ParameterType, names[index]);
						    return global::System.Linq.Expressions.Expression.Lambda<{{delegateType}}>(global::System.Linq.Expressions.Expression.Invoke(global::System.Linq.Expressions.Expression.Constant(callback), parameters), parameters);
						}
						"""));
				}
				ParameterSyntax[] parameters = lambda is SimpleLambdaExpressionSyntax simple ? [simple.Parameter]
					: ((ParenthesizedLambdaExpressionSyntax)lambda).ParameterList.Parameters.ToArray();
				var names = SyntaxFactory.ParseExpression("new string[] { " + string.Join(", ", parameters.Select(parameter => Str(parameter.Identifier.ValueText).ToString())) + " }");
				// A lambda converted to a non-generic tree type names no delegate type, so the helper infers it.
				ExpressionSyntax callback = type.TypeArguments.Length == 0 ? rewritten.WithoutTrivia()
					: SyntaxFactory.CastExpression(SyntaxFactory.ParseTypeName(type.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
						SyntaxFactory.ParenthesizedExpression(rewritten.WithoutTrivia()));
				return Inv(Id(consumer.Tree), callback, names).WithTriviaFrom(rewritten);
			}

			private string HelperName()
			{
				names ??= model.SyntaxTree.GetRoot().DescendantTokens().Select(token => token.ValueText).ToHashSet(StringComparer.Ordinal);
				string name;
				do name = Keywords.InternalPrefix + "Module_Field" + (nextName++).ToString(System.Globalization.CultureInfo.InvariantCulture);
				while (!names.Add(name));
				return name;
			}

			public override SyntaxNode VisitIdentifierName(IdentifierNameSyntax node) => node.Parent is MemberAccessExpressionSyntax { Name: var name } && name == node
				? node : Guard(node, (ExpressionSyntax)base.VisitIdentifierName(node));

			public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node) =>
				Guard(node, (ExpressionSyntax)base.VisitMemberAccessExpression(node));

			private ExpressionSyntax Guard(ExpressionSyntax original, ExpressionSyntax rewritten)
			{
				if (GuardedField(original) is not { } field) return rewritten;
				var value = CanUseOwnStorage(field, original) ? rewritten : GuardStorage(original, rewritten, field);
				if (!ReadsModuleValue(field, original)) return value;
				value = Inv(Access("Keysharp.Runtime.Script.ReadModule"), value.WithoutTrivia());
				return (field.Type.SpecialType == SpecialType.System_Object ? value
					: SyntaxFactory.ParenthesizedExpression(SyntaxFactory.CastExpression(
						SyntaxFactory.ParseTypeName(field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), value)))
					.WithTriviaFrom(rewritten);
			}

			private ExpressionSyntax GuardStorage(ExpressionSyntax original, ExpressionSyntax rewritten, IFieldSymbol field)
			{
				var owner = field.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				if (field.IsVolatile && !UsesReference(original))
				{
					consumer ??= new();
					if (consumer.Proxy == null) (consumer.Proxy, consumer.Cache, consumer.Gate) = (HelperName(), HelperName(), HelperName());
					if (!consumer.Values.TryGetValue(field, out var property))
					{
						consumer.Values.Add(field, property = HelperName());
						consumer.Properties.Add(SyntaxFactory.ParseMemberDeclaration($"public {field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {property} "
							+ $"{{ get => {owner}.@{field.Name}; set => {owner}.@{field.Name} = value; }}"));
					}
					// The receiver starts the module before a write's right-hand side; the property keeps volatile reads and writes.
					return Member(Inv(Id(consumer.Gate), SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(owner))), property).WithTriviaFrom(rewritten);
				}
				if (field.Type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
				{
					consumer ??= new();
					if (!consumer.References.TryGetValue(field, out var helper))
					{
						consumer.References.Add(field, helper = HelperName());
						consumer.Members.Add(SyntaxFactory.ParseMemberDeclaration($"private static unsafe ref {(field.IsReadOnly ? "readonly " : "")}{field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {helper}() {{ "
							+ $"global::Keysharp.Runtime.Script.UseModule(typeof({owner})); return ref {owner}.@{field.Name}; }}"));
					}
					return Inv(Id(helper)).WithTriviaFrom(rewritten);
				}
				if (InExpressionTree(original) && CanReadExpressionValue(field, original))
				{
					consumer ??= new();
					if (consumer.Read == null)
					{
						consumer.Read = HelperName();
						consumer.Members.Add(SyntaxFactory.ParseMemberDeclaration($"private static bool {consumer.Read}(global::System.Type owner) "
							+ "{ global::Keysharp.Runtime.Script.UseModule(owner); return true; }"));
					}
					// The condition starts the module before the field is read. An interpreted tree copies a by-reference
					// argument before the call and writes the copy back after it, which would undo what the body assigned.
					return SyntaxFactory.ParenthesizedExpression(SyntaxFactory.ConditionalExpression(
						Inv(Id(consumer.Read), SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(owner))),
						rewritten.WithoutTrivia(), rewritten.WithoutTrivia())).WithTriviaFrom(rewritten);
				}
				return SyntaxFactory.InvocationExpression(Access("Keysharp.Runtime.Script." + (field.IsReadOnly ? "ModuleValue" : "ModuleField")),
					SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(new[]
					{
						Arg(SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(owner))),
						Arg(rewritten.WithoutTrivia()).WithRefKindKeyword(SyntaxFactory.Token(field.IsReadOnly ? SyntaxKind.InKeyword : SyntaxKind.RefKeyword)
							.WithTrailingTrivia(SyntaxFactory.Space))
					}))).WithTriviaFrom(rewritten);
			}

			private IFieldSymbol GuardedField(ExpressionSyntax original)
			{
				if (original is IdentifierNameSyntax && original.Parent is MemberAccessExpressionSyntax { Name: var name } && name == original) return null;
				if (model.GetSymbolInfo(original).Symbol is not IFieldSymbol { IsStatic: true, IsConst: false, DeclaredAccessibility: Microsoft.CodeAnalysis.Accessibility.Public } field
					|| module == null || SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, module.ContainingAssembly)
					|| !IsModule(field.ContainingType)
					|| original.Ancestors().Any(node => node is AttributeSyntax or TypeOfExpressionSyntax
						|| node is InvocationExpressionSyntax invocation && model.GetOperation(invocation)?.Kind == OperationKind.NameOf)
					|| CanUseOwnStorage(field, original) && !ReadsModuleValue(field, original))
					return null;
				return field;
			}

			private bool ReadsModuleValue(IFieldSymbol field, ExpressionSyntax storage)
			{
				while (storage.Parent is ParenthesizedExpressionSyntax parenthesized) storage = parenthesized;
				if (UsesReference(storage) || storage.Parent is AssignmentExpressionSyntax assignment && assignment.Left == storage) return false;
				return field.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, identity))
					|| field.Type is INamedTypeSymbol type && (SymbolEqualityComparer.Default.Equals(type, module) || IsModule(type));
			}

			// A lambda which names no delegate type also converts to the tree type's non-generic base types.
			private bool IsExpressionTree(INamedTypeSymbol type)
			{
				for (var tree = expressionTree; type != null && tree is { SpecialType: not SpecialType.System_Object }; tree = tree.BaseType)
					if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, tree)) return true;
				return false;
			}

			private bool InExpressionTree(SyntaxNode storage)
			{
				if (quoted) return true;
				// A query clause is a function without a lambda. A field's own type does not place it in a tree.
				for (var operation = model.GetOperation(storage)?.Parent; operation != null; operation = operation.Parent)
					if (operation is Microsoft.CodeAnalysis.Operations.IAnonymousFunctionOperation function)
						return function.Syntax is not LambdaExpressionSyntax && IsExpressionTree(function.Parent?.Type as INamedTypeSymbol);
				return false;
			}

			private static bool CanReadExpressionValue(IFieldSymbol field, ExpressionSyntax storage)
			{
				if (UsesReference(storage)) return false;
				if (field.IsReadOnly || !field.Type.IsValueType) return true;
				while (storage.Parent is ParenthesizedExpressionSyntax parenthesized) storage = parenthesized;
				// A mutable struct receiver must keep its field storage.
				return storage.Parent is not MemberAccessExpressionSyntax;
			}

			private static bool UsesReference(ExpressionSyntax storage)
			{
				while (storage.Parent is ParenthesizedExpressionSyntax parenthesized) storage = parenthesized;
				return storage.Parent is RefExpressionSyntax or MakeRefExpressionSyntax
					or PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.AddressOfExpression }
					|| storage.Parent is ArgumentSyntax argument && argument.RefKindKeyword.RawKind != 0;
			}

			private bool CanUseOwnStorage(IFieldSymbol field, ExpressionSyntax storage)
			{
				// A nested type's code can be called from another module before this one's body has run.
				return SymbolEqualityComparer.Default.Equals(model.GetEnclosingSymbol(storage.SpanStart)?.ContainingType, field.ContainingType);
			}

			private bool IsModule(INamedTypeSymbol type)
			{
				for (var current = type.BaseType; current != null; current = current.BaseType)
					if (SymbolEqualityComparer.Default.Equals(current, module)) return true;
				return false;
			}
		}

		private protected static string ModuleNameFunctionMessage(string name) =>
			$"#CSharp: a public method cannot have its module's exact name ('{name}') — the generated module class "
			+ "is named that, and C# forbids a member named like its enclosing type. Choose a different CLR name "
			+ "and use UserDeclaredName if the script-visible name must stay the same.";

		// Binding and lowering must assign a block to the same partial class before ordering blocks by source position.
		protected static IEnumerable<(string ClassPath, CSharpDirective Dir)> ModuleInlineBlocks(IEnumerable<Stmt> body)
		{
			foreach (var type in body.OfType<ClassDecl>())
				foreach (var block in ClassBlocks(type, null)) yield return block;
			foreach (var block in body.OfType<CSharpDirective>()) yield return (null, block);

			static IEnumerable<(string, CSharpDirective)> ClassBlocks(ClassDecl type, string outer)
			{
				var path = outer == null ? NameMangler.ClassType(type.Name) : outer + "." + NameMangler.ClassType(type.Name);
				foreach (var block in type.CSharpBlocks ?? []) yield return (path, block);
				foreach (var nested in type.Nested)
					foreach (var block in ClassBlocks(nested, path)) yield return block;
			}
		}

		protected string InlineDeclaredName(SyntaxNode member, string physicalName) => InlineFacts(member).Name ?? physicalName;
		protected bool InlineExported(MemberDeclarationSyntax member) => InlineFacts(member).Exported;

		// What constructs an inline C# class: its first visible __New, static or instance, as the runtime takes it.
		protected MethodDeclarationSyntax InlineConstructor(TypeDeclarationSyntax type) => type.Members.OfType<MethodDeclarationSyntax>()
			.FirstOrDefault(method => IsScriptVisible(method) && !InlineFacts(method).Hidden && method.Identifier.ValueText == "__New");

		/// <summary>
		/// Each parameter of an inline C# method a call passes, with its name and whether it is params. A static
		/// constructor's leading <c>object @this</c> is the new object, as the runtime binds it, which no call passes.
		/// </summary>
		protected List<(string Name, bool IsParams)> InlineParameterSlots(MethodDeclarationSyntax method, bool isConstructor)
		{
			var parameters = method.ParameterList.Parameters;
			var receiver = isConstructor && parameters.Count != 0 && method.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword))
				&& StringComparer.OrdinalIgnoreCase.Equals(parameters[0].Identifier.ValueText, "this");
			var slots = new List<(string, bool)>(parameters.Count);
			for (var i = receiver ? 1 : 0; i < parameters.Count; i++)
				slots.Add((InlineDeclaredName(parameters[i], parameters[i].Identifier.ValueText), parameters[i].Modifiers.Any(token => token.IsKind(SyntaxKind.ParamsKeyword))));
			return slots;
		}

		// The names a call can give an inline C# method, or null where a params object[] takes any.
		protected List<string> InlineParameterNames(MethodDeclarationSyntax method, bool isConstructor) =>
			method.ParameterList.Parameters.Any(IsObjectParams) ? null : [.. InlineParameterSlots(method, isConstructor).Select(slot => slot.Name)];
	}
}
