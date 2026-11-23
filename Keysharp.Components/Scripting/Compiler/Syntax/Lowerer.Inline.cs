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
		// Each inline C# class whose base the declarations' compilation cannot find.
		private readonly HashSet<TypeDeclarationSyntax> _inlineUnresolvedBases = new(ReferenceEqualityComparer.Instance);
		private IReadOnlyList<MetadataReference> _inlineReferences;
		private IReadOnlyList<ModuleInfo> _inlineModules;
		internal Func<IReadOnlyList<Keysharp.Internals.Os.PackageResolver.PackageRef>, IReadOnlyList<MetadataReference>> InlineReferenceProvider { get; init; }

		private IReadOnlyList<MetadataReference> InlineReferences() =>
			_inlineReferences ??= CompilerHelper.CompilationReferences(_includeDir ?? Directory.GetCurrentDirectory(), true);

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
				var program = SyntaxFactory.ClassDeclaration(Keywords.MainClassName).AddModifiers(PublicTok, PartialTok)
					.WithMembers(SyntaxFactory.List(members));
				var scope = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(Keywords.MainNamespaceName))
					.WithUsings(SyntaxFactory.List(usings.Select(text => SyntaxFactory.ParseCompilationUnit(text).Usings[0])))
					.AddMembers(program);
				trees.Add(CSharpSyntaxTree.Create(SyntaxFactory.CompilationUnit().AddMembers(scope)));
			}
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
					{
						_inlineRoots[declared] = InlineRoot(named);
						if (named.BaseType is { TypeKind: TypeKind.Error }) _inlineUnresolvedBases.Add(declared);
					}
				}
			}
		}

		/// <summary>
		/// Reports a class declared in inline C# whose base C# cannot find, where that base is a script class the module
		/// imports or a class of a module it imports: C# names only its own module's script classes. A script class with a
		/// #CSharp block in it can extend any class.
		/// </summary>
		private void CheckInlineClassBases(IReadOnlyList<ModuleInfo> modules)
		{
			if (_inlineBlocks == null) return;
			foreach (var module in modules)
				foreach (var (_, _, block) in _inlineBlocks.Where(entry => entry.Module == module.CodeName))
				{
					var parsed = Parsed(block);
					foreach (var type in parsed.Members.SelectMany(member => member.DescendantNodesAndSelf().OfType<TypeDeclarationSyntax>()))
					{
						if (type.BaseList?.Types.FirstOrDefault()?.Type is not NameSyntax written) continue;
						var head = written;
						while (head is QualifiedNameSyntax qualified) head = qualified.Left;
						if (head is not SimpleNameSyntax simple || !module.Bindings.TryGetValue(simple.Identifier.ValueText, out var binding)) continue;
						var imported = written == head
							? binding is { Kind: ExportK.Type } && binding.Module != module
							: binding is { Kind: ExportK.Module };
						// The declarations' compilation is needed only for a base that names an import.
						if (!imported) continue;
						if (_inlineFacts == null) BindInlineDeclarationFacts();
						if (!_inlineUnresolvedBases.Contains(type)) continue;
						var line = block.CodeLine + type.GetLocation().GetLineSpan().StartLinePosition.Line - parsed.WrapperOffset;
						var at = $"{System.IO.Path.GetFileName(block.CodeFile ?? _scriptPath ?? "*")}:{line}:1: ";
						var name = type.Identifier.ValueText;
						Diag($"{at}#CSharp: class '{name}' extends '{written}', a class of another module, which C# cannot name. "
							+ $"Declare '{name}' in the script, as class {name} extends {written}, with its C# in a #CSharp block inside it.");
					}
				}
		}
	}
}
