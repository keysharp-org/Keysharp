using System.Collections.Generic;
using System.Linq;
using Keysharp.Components.Scripting;
using Keysharp.Runtime;
using Keysharp.Internals.Input.Keyboard;
using Keysharp.Internals.Input.Mouse;
using Keysharp.Internals.Interop;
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
			var active = _errorStdOutActive;
			foreach (var (module, _, directive) in _inlineBlocks)
			{
				_errorStdOutActive = active;
				ActivateErrorStdOutBefore(modules.First(own => own.CodeName == module).FirstErrorStdOutSourceOrder, Order(directive));
				var source = _resolvedBlocks[directive];
				ReportInlineSyntaxErrors(Parsed(directive), source.Line - 1, source.File ?? "*");
			}
			_errorStdOutActive = active;
			if (Diagnostics.Count > 0) return false;
			_inlineReferences = InlineReferenceProvider?.Invoke(_packages);
			return InlineReferenceProvider == null || _inlineReferences != null;
		}

		private protected override InlineMemberFacts InlineFacts(SyntaxNode member)
		{
			if (_inlineModules == null || !IsInlineDeclaration(member))
				return default;
			if (_inlineFacts == null) BindInlineDeclarationFacts();
			return _inlineFacts.GetValueOrDefault(member);
		}

		// Script types provide their identity and Any ancestry here; the final compilation validates their actual bases.
		private ClassDeclarationSyntax InlineScriptClassSkeleton(ClassDecl declaration)
		{
			var index = _skeletons.Count;
			_skeletons.Add(declaration);
			return SyntaxFactory.ClassDeclaration(NameMangler.ClassType(declaration.Name)).AddModifiers(PublicTok, PartialTok)
				.WithBaseList(BaseList(declaration.IsStruct ? "Keysharp.Builtins.Struct" : "Keysharp.Builtins.Any"))
				.WithMembers(SyntaxFactory.List<MemberDeclarationSyntax>(declaration.Nested.Select(InlineScriptClassSkeleton)))
				.WithAdditionalAnnotations(new SyntaxAnnotation(ScriptClassAnnotation, index.ToString(CultureInfo.InvariantCulture)));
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
				var usings = new HashSet<string>(DefaultInlineUsings, StringComparer.Ordinal);
				foreach (var (_, path, directive) in _inlineBlocks.Where(block => block.Module == module.CodeName).OrderBy(block => Order(block.Dir)))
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
			var nativeImportAttribute = compilation.GetTypeByMetadataName(typeof(System.Runtime.InteropServices.DllImportAttribute).FullName);
			var iteratorCancellationAttribute = compilation.GetTypeByMetadataName(typeof(EnumeratorCancellationAttribute).FullName);
			var nativeAttributes = new[] { "System.Runtime.InteropServices.DllImportAttribute", "System.Runtime.InteropServices.PreserveSigAttribute",
				"System.Runtime.InteropServices.SuppressGCTransitionAttribute", "System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute",
				"System.Runtime.InteropServices.LCIDConversionAttribute", "System.Runtime.InteropServices.UnmanagedCallConvAttribute",
				"System.Security.SuppressUnmanagedCodeSecurityAttribute" }.Select(compilation.GetTypeByMetadataName).Where(type => type != null).ToArray();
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
					var voidExpression = node is MethodDeclarationSyntax { ExpressionBody: { } expression }
						&& (symbol is IMethodSymbol { ReturnsVoid: true }
							|| symbol is IMethodSymbol { IsAsync: true, ReturnType: INamedTypeSymbol { Arity: 0 } }
							|| model.GetTypeInfo(expression.Expression).Type?.SpecialType == SpecialType.System_Void);
					var lists = node switch { MethodDeclarationSyntax method => method.AttributeLists, ParameterSyntax parameter => parameter.AttributeLists, _ => default };
					var indexedAttributes = lists.SelectMany(list => list.Attributes).Select((attribute, index) =>
						(Type: (model.GetSymbolInfo(attribute).Symbol as IMethodSymbol)?.ContainingType, Ordinal: index + 1)).ToArray();
					var targetAttribute = node is MethodDeclarationSyntax ? nativeImportAttribute : iteratorCancellationAttribute;
					var attributeOrdinal = targetAttribute == null ? 0 : indexedAttributes.FirstOrDefault(item =>
						SymbolEqualityComparer.Default.Equals(item.Type, targetAttribute)).Ordinal;
					var nativeImport = node is MethodDeclarationSyntax ? attributeOrdinal : 0;
					ImmutableArray<int> nativeOrdinals = nativeImport == 0 ? [] : [.. indexedAttributes.Where(item =>
						nativeAttributes.Any(type => SymbolEqualityComparer.Default.Equals(type, item.Type))).Select(item => item.Ordinal)];
					_inlineFacts[original] = new(visible, Has(exportAttribute), Has(hiddenAttribute), scriptClass, structClass, voidExpression, nativeImport,
						node is ParameterSyntax ? attributeOrdinal : 0, nativeOrdinals);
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
				foreach (var block in InlineBlocksOf(module))
				{
					var parsed = Parsed(block);
					foreach (var type in parsed.Members.SelectMany(member => member.DescendantNodesAndSelf().OfType<TypeDeclarationSyntax>()))
					{
						if (type.BaseList?.Types.FirstOrDefault()?.Type is not NameSyntax written) continue;
						var head = written;
						while (head is QualifiedNameSyntax qualified) head = qualified.Left;
						if (head is not SimpleNameSyntax simple || !module.Bindings.TryGetValue(simple.Identifier.ValueText, out var binding)) continue;
						var imported = written == head
							? binding is { Kind: ExportKind.Type } && binding.Module != module
							: binding is { Kind: ExportKind.Module };
						// The declarations' compilation is needed only for a base that names an import.
						if (!imported) continue;
						if (_inlineFacts == null) BindInlineDeclarationFacts();
						if (!_inlineUnresolvedBases.Contains(type)) continue;
						var source = _resolvedBlocks[block];
						var line = source.Line + type.GetLocation().GetLineSpan().StartLinePosition.Line - parsed.WrapperOffset;
						var at = $"{System.IO.Path.GetFileName(source.File ?? "*")}:{line}:1: ";
						var name = type.Identifier.ValueText;
						Diag(module, block, $"{at}#CSharp: class '{name}' extends '{written}', a class of another module, which C# cannot name. "
							+ $"Declare '{name}' in the script, as class {name} extends {written}, with its C# in a #CSharp block inside it.");
					}
				}
		}

		// ---- #CSharp ----
		private void PrescanCSharpDirectives(ModuleInfo module)
		{
			var active = _errorStdOutActive;
			foreach (var (path, directive) in ModuleInlineBlocks(module.Body))
			{
				_errorStdOutActive = active;
				ActivateErrorStdOutBefore(module.FirstErrorStdOutSourceOrder, Order(directive));
				if (!(_csharpSeen ??= new(ReferenceEqualityComparer.Instance)).Add(directive) || !ResolveInlineBlockSource(directive, module))
					continue;
				(_inlineBlocks ??= []).Add((module.CodeName, path, directive));
			}
			_errorStdOutActive = active;
			_inlineBlocks?.Sort((left, right) => Order(left.Dir).CompareTo(Order(right.Dir)));
		}

		private bool ResolveInlineBlockSource(CSharpDirective d, ModuleInfo module)
		{
			var code = d.Code;
			var line = d.CodeLine;
			var file = d.File ?? _scriptPath;
			if (d.Args.Length > 0)
				Diag($"{NodeAnchor(d)}#CSharp takes no options"
					 + (d.Args.AsSpan().Trim().Equals("unsafe", System.StringComparison.OrdinalIgnoreCase)
						? " - `unsafe` is no longer needed, pointer code is always allowed"
						: $"; got `{d.Args}`"));

			if (d.IsFileForm)
			{
				var baseDir = d.File != null ? System.IO.Path.GetDirectoryName(d.File) : module.Dir ?? _includeDir;
				var path = ResolveInlineFile(d, baseDir, module.Group);

				if (path == null)
					return false;

				try
				{
					code = CompileInputs.ReadAllText(path);
				}
				catch (System.Exception ex)
				{
					Diag($"{NodeAnchor(d)}#CSharp: cannot read '{path}': {ex.Message}");
					return false;
				}

				line = 1;
				file = path;
			}
			(_resolvedBlocks ??= [])[d] = (code, line, file, null);
			return true;
		}

		private string ResolveInlineFile(CSharpDirective d, string baseDir, ModuleGroup group)
		{
			if (d.LibraryForm)
			{
				var name = ModulePaths.NormalizeSeparators((d.FilePath ?? "").Trim());
				var library = Parser.FindLibraryFile(name, _includeDir, [".cs"], baseDir, group.Path, MainScriptPath);

				if (library != null)
					return library;

				Diag($"{NodeAnchor(d)}#CSharp: library not found: <{name}>");
				return null;
			}

			var raw = ModulePaths.NormalizeSeparators(
						  ModulePaths.Expand((d.FilePath ?? "").Trim(), _includeDir, d.File ?? _scriptPath ?? _includeDir, MainScriptPath));

			if (raw.Length == 0)
			{
				Diag($"{NodeAnchor(d)}#CSharp: the file form needs a path, e.g. `#CSharp \"helper.cs\"`");
				return null;
			}

			if (System.IO.Path.IsPathRooted(raw))
			{
				if (raw.IsNamedPipe() || CompileInputs.FileExists(raw))
					return System.IO.Path.GetFullPath(raw);

				Diag($"{NodeAnchor(d)}#CSharp: cannot find '{raw}'");
				return null;
			}

			var tried = new List<string>();
			// A file path is used verbatim; module suffix rules do not apply.
			var found = SearchModulePath(baseDir, group, dir => [System.IO.Path.Combine(dir, raw)], tried);

			if (found != null)
				return found;

			Diag($"{NodeAnchor(d)}#CSharp: cannot find '{raw}'. Looked in: {string.Join(", ", tried)}");
			return null;
		}

		private string SearchModulePath(string localDir, ModuleGroup group, System.Func<string, IEnumerable<string>> candidates, List<string> tried = null)
		{
			var dirs = new List<string>();

			if (!string.IsNullOrEmpty(localDir))
				dirs.Add(localDir);

			dirs.AddRange(group.SearchPath ??= ModulePaths.SearchDirectories(false, _includeDir, group.Path, MainScriptPath));

			foreach (var dir in dirs)
			{
				IEnumerable<string> cands;

				// One invalid candidate must not prevent searching later directories.
				try { cands = [.. candidates(dir).Select(System.IO.Path.GetFullPath)]; }
				catch { continue; }

				foreach (var c in cands)
				{
					if (!c.IsNamedPipe() && (CompileInputs.FileExists(c) || HostModule(c) != null))
						return c;

					if (tried != null && !tried.Contains(c, SourcePathComparer))
						tried.Add(c);
				}
			}

			return null;
		}

		private Dictionary<CSharpDirective, (string Code, int Line, string File, ParsedBlock Parsed)> _resolvedBlocks;

		private ParsedBlock Parsed(CSharpDirective d)
		{
			// Unsupported scopes are diagnosed during lowering, without resolving file-form blocks.
			var block = _resolvedBlocks?.TryGetValue(d, out var resolved) == true
				? resolved : (Code: d.Code, Line: d.CodeLine, File: d.File ?? _scriptPath, Parsed: (ParsedBlock)null);
			if (block.Parsed == null)
			{
				block.Parsed = ParseBlock(block.Code, d.Defines ?? _inlineDefines);
				(_resolvedBlocks ??= [])[d] = block;
			}
			return block.Parsed;
		}

		private IReadOnlyCollection<string> _inlineDefines = [];

		/// <summary>The preprocessor symbols for inline C# in a transpiled project.</summary>
		public IReadOnlyCollection<string> InlineDefines => [.. InlineSources.SelectMany(source => source.Symbols).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
	}
}
