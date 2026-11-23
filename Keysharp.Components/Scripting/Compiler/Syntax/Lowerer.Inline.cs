using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		private Dictionary<SyntaxNode, InlineMemberFacts> _inlineFacts;
		// Each inline C# class's first base outside inline C#: a built-in type, or a script class.
		private readonly Dictionary<TypeDeclarationSyntax, (Type Builtin, ClassDecl Script)> _inlineRoots = new(ReferenceEqualityComparer.Instance);
		private readonly List<ClassDecl> _skeletons = [];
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
		private ClassDeclarationSyntax InlineScriptClassSkeleton(ClassDecl declaration)
		{
			_skeletons.Add(declaration);
			return SyntaxFactory.ClassDeclaration(NameMangler.ClassType(declaration.Name)).AddModifiers(PublicTok, PartialTok)
				.WithBaseList(BaseList(declaration.IsStruct ? "Keysharp.Builtins.Struct" : "Keysharp.Builtins.Any"))
				.WithMembers(SyntaxFactory.List<MemberDeclarationSyntax>(declaration.Nested.Select(InlineScriptClassSkeleton)))
				.WithAdditionalAnnotations(new SyntaxAnnotation(ScriptClassAnnotation, (_skeletons.Count - 1).ToString(CultureInfo.InvariantCulture)));
		}

		private const string ScriptClassAnnotation = "ScriptClass";

		// Partial declarations of each class along a path from Program, the innermost holding the members.
		private static ClassDeclarationSyntax NestedDeclaration(string path, IEnumerable<MemberDeclarationSyntax> members, BaseListSyntax bases = null)
		{
			var parts = path.Split('.');
			var nested = SyntaxFactory.ClassDeclaration(Tok(parts[^1])).AddModifiers(PublicTok, PartialTok).WithBaseList(bases)
				.WithMembers(SyntaxFactory.List(members));
			for (var i = parts.Length - 2; i >= 0; i--)
				nested = SyntaxFactory.ClassDeclaration(Tok(parts[i])).AddModifiers(PublicTok, PartialTok).AddMembers(nested);
			return nested;
		}

		// One module's inline C#, as written, in the scope the final compilation gives it.
		private SyntaxTree InlineDeclarationTree(ModuleInfo module, IEnumerable<MemberDeclarationSyntax> classes,
			Func<MemberDeclarationSyntax, MemberDeclarationSyntax> marked)
		{
			var members = new List<MemberDeclarationSyntax> { NestedDeclaration(module.CodeName, classes) };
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
					blockMembers.Add(FreezeConditionals(marked(declaration)));
				members.Add(NestedDeclaration(path == null ? module.CodeName : module.CodeName + "." + path, blockMembers));
			}
			var program = SyntaxFactory.ClassDeclaration("Program").AddModifiers(PublicTok, PartialTok)
				.WithMembers(SyntaxFactory.List(members));
			var scope = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName("Keysharp.CompiledMain"))
				.WithUsings(SyntaxFactory.List(usings.Select(text => SyntaxFactory.ParseCompilationUnit(text).Usings[0])))
				.AddMembers(program);
			return CSharpSyntaxTree.Create(SyntaxFactory.CompilationUnit().AddMembers(scope));
		}

		// The first base of an inline C# class that it doesn't declare: a built-in, or a script class as its skeleton stands for it.
		private (Type Builtin, ClassDecl Script) InlineRoot(INamedTypeSymbol type)
		{
			for (var current = type.BaseType; current != null; current = current.BaseType)
			{
				if (current.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax())
					.FirstOrDefault(syntax => syntax.HasAnnotations(ScriptClassAnnotation)) is { } skeleton)
					return (null, _skeletons[int.Parse(skeleton.GetAnnotations(ScriptClassAnnotation).First().Data, CultureInfo.InvariantCulture)]);
				if (current.DeclaringSyntaxReferences.IsEmpty)
				{
					var name = current.MetadataName;
					for (var containing = current.ContainingType; containing != null; containing = containing.ContainingType)
						name = containing.MetadataName + "+" + name;
					var space = current.ContainingNamespace?.ToDisplayString() is { Length: > 0 } text ? text + "." : "";
					return (typeof(Keysharp.Builtins.Any).Assembly.GetType(space + name), null);
				}
			}
			return default;
		}

		// Bind attributes in their real C# scope so aliases, constants and nameof have the same meaning as in the final compilation.
		private void BindInlineDeclarationFacts()
		{
			_inlineFacts = new(ReferenceEqualityComparer.Instance);
			var declarations = new List<SyntaxNode>();
			var trees = new List<SyntaxTree>();
			foreach (var module in _inlineModules)
				trees.Add(InlineDeclarationTree(module, module.Body.OfType<ClassDecl>().Select(InlineScriptClassSkeleton),
					declaration => declaration.ReplaceNodes(declaration.DescendantNodesAndSelf().Where(IsInlineDeclaration),
						(original, rewritten) =>
						{
							var annotation = new SyntaxAnnotation("InlineDeclaration", declarations.Count.ToString(CultureInfo.InvariantCulture));
							declarations.Add(original);
							return rewritten.WithAdditionalAnnotations(annotation);
						})));
			var compilation = CSharpCompilation.Create("InlineDeclarations", trees, InlineReferences(),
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
					if (original is TypeDeclarationSyntax declared && symbol is INamedTypeSymbol named)
						_inlineRoots[declared] = InlineRoot(named);
				}
			}
		}
	}
}
