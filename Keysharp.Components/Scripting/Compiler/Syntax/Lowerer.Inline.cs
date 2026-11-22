using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		private Dictionary<SyntaxNode, InlineMemberFacts> _inlineFacts;
		private IReadOnlyList<MetadataReference> _inlineReferences;
		private IReadOnlyList<ModuleInfo> _inlineModules;
		internal Func<IReadOnlyList<Keysharp.Internals.Os.PackageResolver.PackageRef>, IReadOnlyList<MetadataReference>> InlineReferenceProvider { get; init; }

		private bool PrepareInlineDeclarations(IReadOnlyList<ModuleInfo> modules)
		{
			if (_inlineBlocks == null) return true;
			_inlineModules = modules;
			foreach (var (_, _, directive) in _inlineBlocks)
				ReportInlineSyntaxErrors(Parsed(directive), directive.CodeLine - 1, directive.CodeFile ?? _scriptPath ?? "*");
			if (Diagnostics.Count > 0) return false;
			_inlineReferences = InlineReferenceProvider?.Invoke(_packages);
			return InlineReferenceProvider == null || _inlineReferences != null;
		}

		private protected override InlineMemberFacts InlineFacts(SyntaxNode member)
		{
			if (member is MemberDeclarationSyntax { AttributeLists.Count: 0 } and not TypeDeclarationSyntax
				|| member is ParameterSyntax { AttributeLists.Count: 0 })
				return default;
			if (_inlineFacts == null) BindInlineDeclarationFacts();
			return _inlineFacts.GetValueOrDefault(member);
		}

		// Script types provide their identity and Any ancestry here; the final compilation validates their actual bases.
		private static ClassDeclarationSyntax InlineScriptClassSkeleton(ClassDecl declaration) =>
			SyntaxFactory.ClassDeclaration(NameMangler.ClassType(declaration.Name)).AddModifiers(PublicTok, PartialTok)
				.WithBaseList(BaseList(declaration.IsStruct ? "Keysharp.Builtins.Struct" : "Keysharp.Builtins.Any"))
				.WithMembers(SyntaxFactory.List<MemberDeclarationSyntax>(declaration.Nested.Select(InlineScriptClassSkeleton)));

		// Bind attributes in their real C# scope so aliases, constants and nameof have the same meaning as in the final compilation.
		private void BindInlineDeclarationFacts()
		{
			_inlineFacts = new(ReferenceEqualityComparer.Instance);
			var declarations = new List<SyntaxNode>();
			var trees = new List<SyntaxTree>();
			// Partial declarations of each class along a path from Program, the innermost holding the members.
			static ClassDeclarationSyntax Nest(string path, IEnumerable<MemberDeclarationSyntax> members)
			{
				var parts = path.Split('.');
				var nested = SyntaxFactory.ClassDeclaration(parts[^1]).AddModifiers(PublicTok, PartialTok).WithMembers(SyntaxFactory.List(members));
				for (var i = parts.Length - 2; i >= 0; i--)
					nested = SyntaxFactory.ClassDeclaration(parts[i]).AddModifiers(PublicTok, PartialTok).AddMembers(nested);
				return nested;
			}
			foreach (var module in _inlineModules)
			{
				var members = new List<MemberDeclarationSyntax>
				{
					Nest(module.CodeName, module.Body.OfType<ClassDecl>().Select(InlineScriptClassSkeleton))
				};
				var usings = new HashSet<string>(StringComparer.Ordinal)
				{
					"using System;", "using System.Collections.Generic;", "using System.Runtime.CompilerServices;",
					"using System.Runtime.InteropServices;", "using Keysharp.Runtime;"
				};
				foreach (var (_, path, directive) in _inlineBlocks.Where(block => block.Module == module.CodeName).OrderBy(block => block.Dir.SourceOrder))
				{
					var parsed = Parsed(directive);
					foreach (var use in parsed.Usings) usings.Add(use);
					var blockMembers = new List<MemberDeclarationSyntax>();
					foreach (var declaration in parsed.Members)
					{
						var annotated = declaration.ReplaceNodes(declaration.DescendantNodesAndSelf().Where(IsInlineDeclaration),
							(original, rewritten) =>
							{
								var annotation = new SyntaxAnnotation("InlineDeclaration", declarations.Count.ToString(CultureInfo.InvariantCulture));
								declarations.Add(original);
								return rewritten.WithAdditionalAnnotations(annotation);
							});
						blockMembers.Add(FreezeConditionals(annotated));
					}
					members.Add(Nest(path == null ? module.CodeName : module.CodeName + "." + path, blockMembers));
				}
				var program = SyntaxFactory.ClassDeclaration("Program").AddModifiers(PublicTok, PartialTok)
					.WithMembers(SyntaxFactory.List(members));
				var scope = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName("Keysharp.CompiledMain"))
					.WithUsings(SyntaxFactory.List(usings.Select(text => SyntaxFactory.ParseCompilationUnit(text).Usings[0])))
					.AddMembers(program);
				trees.Add(CSharpSyntaxTree.Create(SyntaxFactory.CompilationUnit().AddMembers(scope)));
			}
			var references = _inlineReferences ?? CompilerHelper.CompilationReferences(_includeDir ?? Directory.GetCurrentDirectory(), true);
			var compilation = CSharpCompilation.Create("InlineDeclarations", trees, references,
				new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
			var nameAttribute = compilation.GetTypeByMetadataName(typeof(UserDeclaredNameAttribute).FullName);
			var exportAttribute = compilation.GetTypeByMetadataName(typeof(Export).FullName);
			var hiddenAttribute = compilation.GetTypeByMetadataName(typeof(PublicHiddenFromUser).FullName);
			var anyType = compilation.GetTypeByMetadataName(typeof(Keysharp.Builtins.Any).FullName);
			var structType = compilation.GetTypeByMetadataName(typeof(Keysharp.Builtins.Struct).FullName);
			foreach (var tree in trees)
			{
				var model = compilation.GetSemanticModel(tree);
				foreach (var node in tree.GetRoot().GetAnnotatedNodes("InlineDeclaration"))
				{
					var original = declarations[int.Parse(node.GetAnnotations("InlineDeclaration").Single().Data, CultureInfo.InvariantCulture)];
					var symbol = model.GetDeclaredSymbol(node is FieldDeclarationSyntax field ? field.Declaration.Variables.First() : node);
					var attributes = symbol?.GetAttributes() ?? [];
					bool Has(INamedTypeSymbol attribute) => attribute != null && attributes.Any(item => SymbolEqualityComparer.Default.Equals(item.AttributeClass, attribute));
					var name = attributes.FirstOrDefault(item => nameAttribute != null && SymbolEqualityComparer.Default.Equals(item.AttributeClass, nameAttribute));
					var visible = name is { ConstructorArguments.Length: > 0 } ? name.ConstructorArguments[0].Value as string : null;
					var scriptClass = false;
					var structClass = false;
					for (var type = (symbol as INamedTypeSymbol)?.BaseType; type != null; type = type.BaseType)
					{
						if (SymbolEqualityComparer.Default.Equals(type, structType)) structClass = true;
						if (SymbolEqualityComparer.Default.Equals(type, anyType)) { scriptClass = true; break; }
					}
					_inlineFacts[original] = new(visible, Has(exportAttribute), Has(hiddenAttribute), scriptClass, structClass);
				}
			}
		}
	}
}
