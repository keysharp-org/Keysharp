using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using DeclaredAccess = Microsoft.CodeAnalysis.Accessibility;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		private DeclarationBinding _declarationBinding;

		/// <summary>
		/// The program's declarations, bound: each module's classes with the members lowering generates for them, over their
		/// resolved bases, and all inline C# in its own scope. No body is bound and nothing is lowered.
		/// </summary>
		private sealed class DeclarationBinding
		{
			public readonly CSharpCompilation Compilation;
			private readonly HashSet<SyntaxTree> generated = [];
			private readonly Dictionary<INamedTypeSymbol, ModuleInfo> modules = new(SymbolEqualityComparer.Default);
			private readonly Dictionary<string, ModuleInfo> paths = new(StringComparer.Ordinal);
			private readonly INamedTypeSymbol root;

			public DeclarationBinding(Lowerer program, IReadOnlyList<ModuleInfo> sources)
			{
				var trees = new List<SyntaxTree>();
				foreach (var module in sources)
				{
					var tree = program.GeneratedDeclarations(module);
					generated.Add(tree);
					trees.Add(tree);
					if (program.InlineBlocksOf(module).Count != 0)
						trees.Add(program.InlineDeclarationTree(module, [], member => member));
				}
				Compilation = CSharpCompilation.Create("InheritedDeclarations", trees, program.InlineReferences(),
					new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
				root = Compilation.Assembly.GetTypeByMetadataName(Keywords.MainNamespaceName + ".Program");
				foreach (var module in sources)
				{
					modules.Add(Type("Program." + module.CodeName), module);
					paths.Add(string.Join('.', module.CodeName.Split('.').Select(NameMangler.MetadataName)), module);
				}
			}

			/// <summary>The type of a class path of the program.</summary>
			public INamedTypeSymbol Type(string path)
			{
				var type = root;
				foreach (var part in path.Split('.').Skip(1))
					type = type?.GetTypeMembers(NameMangler.MetadataName(part), 0).FirstOrDefault();
				return type ?? throw new InvalidOperationException($"The program declares no type '{path}'.");
			}

			public bool Declares(ITypeSymbol type) => type is INamedTypeSymbol { TypeKind: not TypeKind.Error } named
				&& SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, Compilation.Assembly);

			public bool IsModule(INamedTypeSymbol type) => modules.ContainsKey(type);

			/// <summary>The module that declares a type, or null for the program's own class.</summary>
			public ModuleInfo Owner(INamedTypeSymbol type)
			{
				for (var current = type.OriginalDefinition; current != null; current = current.ContainingType)
					if (modules.TryGetValue(current, out var module))
						return module;
				return null;
			}

			/// <summary>Whether inline C# declares a symbol, all or part of it.</summary>
			public bool IsWritten(ISymbol symbol) => symbol.DeclaringSyntaxReferences.Any(reference => !generated.Contains(reference.SyntaxTree));

			/// <summary>A text in which each module is named by <paramref name="local"/>, as the program's names are the request's.</summary>
			public string Localize(string text, Func<ModuleInfo, string> local)
			{
				const string prefix = "global::" + Keywords.MainNamespaceName + ".Program.";
				var start = text.IndexOf(prefix, StringComparison.Ordinal);
				if (start < 0) return text;
				var result = new StringBuilder(text.Length);
				var done = 0;
				for (; start >= 0; start = text.IndexOf(prefix, done, StringComparison.Ordinal))
				{
					result.Append(text, done, start - done);
					var first = start + prefix.Length;
					var path = "";
					ModuleInfo owner = null;
					var end = first;
					for (var at = first; at < text.Length;)
					{
						var length = text.AsSpan(at).IndexOfAny(".<>,()[]{}?*&:; \"'");
						var next = length < 0 ? text.Length : at + length;
						path += (path.Length == 0 ? "" : ".") + NameMangler.MetadataName(text[at..next]);
						if (paths.TryGetValue(path, out var module)) (owner, end) = (module, next);
						if (next == text.Length || text[next] != '.') break;
						at = next + 1;
					}
					result.Append(owner == null ? prefix : "Program." + local(owner));
					done = end;
				}
				return result.Append(text, done, text.Length - done).ToString();
			}
		}

		private IReadOnlyList<MetadataReference> InlineReferences() =>
			_inlineReferences ??= CompilerHelper.CompilationReferences(_includeDir ?? Directory.GetCurrentDirectory(), true);

		// A module's classes as lowering declares them to C#, without bodies.
		private SyntaxTree GeneratedDeclarations(ModuleInfo module)
		{
			var type = NestedDeclaration(module.CodeName, module.Body.OfType<ClassDecl>().Select(Declaration),
				BaseList("Keysharp.Runtime.Module"));
			var program = SyntaxFactory.ClassDeclaration("Program").AddModifiers(PublicTok, PartialTok).AddMembers(type);
			var scope = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(Keywords.MainNamespaceName)).AddMembers(program);
			return CSharpSyntaxTree.Create(SyntaxFactory.CompilationUnit().AddMembers(scope));

			MemberDeclarationSyntax Declaration(ClassDecl declaration)
			{
				var members = new List<MemberDeclarationSyntax>();
				foreach (var method in declaration.Methods)
				{
					var parameters = DeclaredParameters(method.Params);
					if (method.IsOperator && method.Params.Count == 0)
						parameters.Add(SyntaxFactory.Parameter(Tok("KS_operatorRight")).WithType(ObjType));
					Method(MethodImplementationName(declaration, method), parameters);
				}
				foreach (var property in declaration.Properties)
				{
					var parameters = DeclaredParameters(property.Params);
					if (property.HasGet)
						Method(property.Static ? NameMangler.StaticGetter(property.Name) : NameMangler.Getter(property.Name), parameters);
					if (property.HasSet)
						Method(property.Static ? NameMangler.StaticSetter(property.Name) : NameMangler.Setter(property.Name),
							[.. parameters, SyntaxFactory.Parameter(Tok(NameMangler.Escape("value"))).WithType(ObjType)]);
				}
				if (HasInstanceInit(declaration)) Method(NameMangler.InstanceInit, [ThisParam()]);
				if (HasStaticInit(declaration)) Method(NameMangler.StaticInit(), [ThisParam()]);
				members.AddRange(declaration.Nested.Select(Declaration));

				var resolved = _classBases.GetValueOrDefault(declaration);
				var extends = resolved?.Builtin is { } builtin ? builtin.FullName.Replace('+', '.')
					: resolved?.Type ?? (declaration.IsStruct ? "Keysharp.Builtins.Struct" : "Keysharp.Builtins.KeysharpObject");
				return SyntaxFactory.ClassDeclaration(Tok(NameMangler.ClassType(declaration.Name))).AddModifiers(PublicTok, PartialTok)
					.WithBaseList(BaseList(extends)).WithMembers(SyntaxFactory.List(members));

				void Method(string name, IEnumerable<ParameterSyntax> parameters) => members.Add(ObjMethod(name,
					SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(parameters)), SyntaxFactory.Block()));
			}
		}

		// What C# calling a script method sees of its parameters, its constant defaults included: such a caller compiles them in.
		private static List<ParameterSyntax> DeclaredParameters(List<Param> parameters)
		{
			var declared = new List<ParameterSyntax> { ThisParam() };
			foreach (var parameter in parameters)
			{
				var syntax = SyntaxFactory.Parameter(Tok(NameMangler.Local(parameter.Name))).WithType(ObjType);
				if (!parameter.Variadic && parameter.Default != null)
					syntax = syntax.AddAttributeLists(Attr("System.Runtime.InteropServices.Optional"),
						Attr("System.Runtime.InteropServices.DefaultParameterValue", (parameter.ByRef ? null : DefaultLiteral(parameter.Default)) ?? Null));
				else if (!parameter.Variadic && parameter.Optional)
					syntax = syntax.AddAttributeLists(Attr("System.Runtime.InteropServices.Optional"));
				declared.Add(syntax);
			}
			return declared;
		}

		/// <summary>
		/// What a unit's C# can observe of other files through inheritance, as bound. A class's bases in other files are all
		/// that leads there: the unit's C# gets a bridge typed object for a binding and has no name for another unit's
		/// assembly. With inline C# in the unit that is every type it can reach from those bases, by what they declare to a
		/// deriving class in another assembly. Without, it is what inline C# declares in those bases, which C# deriving from
		/// them must fit. A body, an initializer that is no constant and a member no such class can reach are not in it.
		/// </summary>
		private sealed class InheritanceReader(Lowerer program, ModuleInfo[] own, Func<ModuleInfo, string> local)
		{
			private static readonly SymbolDisplayFormat Signature = new(
				globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
				typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
				genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints
					| SymbolDisplayGenericsOptions.IncludeVariance,
				memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers
					| SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeType,
				parameterOptions: SymbolDisplayParameterOptions.IncludeExtensionThis | SymbolDisplayParameterOptions.IncludeParamsRefOut
					| SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue,
				kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword,
				miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
					| SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

			private readonly List<string> bases = [];
			private readonly List<SealedInstance> compiled = [];
			private readonly Queue<INamedTypeSymbol> pending = new();
			private readonly HashSet<INamedTypeSymbol> queued = new(SymbolEqualityComparer.Default);
			private readonly bool hasInline = own.Any(module => program.InlineBlocksOf(module).Count != 0);
			private bool basesHaveInline;
			private DeclarationBinding binding;

			public (ImmutableArray<SurfaceDeclaration> Declarations, ImmutableArray<string> Compiled) Read(IReadOnlyList<ModuleInfo> sources)
			{
				foreach (var module in own)
					foreach (var type in module.Body.OfType<ClassDecl>())
						FindBases(type);

				var interfaces = new List<string>();
				foreach (var instance in compiled)
					interfaces.Add(instance.Unit.Descriptor.InterfaceId);

				if (bases.Count == 0 || !hasInline && !basesHaveInline)
					return ([], [.. interfaces]);

				binding = program._declarationBinding ??= new DeclarationBinding(program, sources);
				foreach (var path in bases)
					for (var type = binding.Type(path); type != null && binding.Declares(type); type = type.BaseType)
						Queue(type);

				var declarations = ImmutableArray.CreateBuilder<SurfaceDeclaration>();
				while (pending.TryDequeue(out var type))
				{
					// The unit's own are its own text. Their bases are roots themselves.
					if (binding.Owner(type) is not { } owner || own.Contains(owner)) continue;
					if (hasInline || binding.IsWritten(type))
						declarations.Add(Declare(type));
				}
				return (declarations.ToImmutable(), [.. interfaces]);
			}

			private void FindBases(ClassDecl type)
			{
				foreach (var nested in type.Nested) FindBases(nested);
				var seen = new HashSet<ClassDecl>(ReferenceEqualityComparer.Instance);
				for (var current = type; current != null && seen.Add(current);)
				{
					if (program._classBases.GetValueOrDefault(current) is not { Type: { } path } resolved) return;
					if (resolved.Module == null)
					{
						AddCompiled(program.CompiledOwner(path).Group.Sealed);
						return;
					}
					if (!own.Contains(resolved.Module))
					{
						if (!bases.Contains(path)) bases.Add(path);
						basesHaveInline |= resolved.InlineDeclaration != null || resolved.Decl?.CSharpBlocks is { Count: > 0 };
					}
					current = resolved.Decl;
				}
			}

			// A compiled unit's interface is its public metadata, which refers to its dependencies' without holding them.
			private void AddCompiled(SealedInstance instance)
			{
				if (compiled.Contains(instance)) return;
				compiled.Add(instance);
				foreach (var dependency in instance.Instance.Bindings)
					AddCompiled(instance.Artifact.Instances[dependency]);
			}

			private void Queue(ITypeSymbol type)
			{
				switch (type)
				{
					case IArrayTypeSymbol array:
						Queue(array.ElementType);
						break;
					case IPointerTypeSymbol pointer:
						Queue(pointer.PointedAtType);
						break;
					case IFunctionPointerTypeSymbol function:
						Queue(function.Signature.ReturnType);
						foreach (var parameter in function.Signature.Parameters) Queue(parameter.Type);
						break;
					case INamedTypeSymbol named:
						for (var containing = named; containing != null; containing = containing.ContainingType)
							foreach (var argument in containing.TypeArguments)
								if (argument is not ITypeParameterSymbol) Queue(argument);
						if (binding.Declares(named) && queued.Add(named.OriginalDefinition))
							pending.Enqueue(named.OriginalDefinition);
						break;
				}
			}

			// A type a signature names is reachable from the unit's C#, and only from that.
			private void Reach(ITypeSymbol type)
			{
				if (hasInline) Queue(type);
			}

			private SurfaceDeclaration Declare(INamedTypeSymbol type)
			{
				var lines = ImmutableArray.CreateBuilder<string>();
				var header = new StringBuilder(Attributes(type.GetAttributes())).Append(SyntaxFacts.GetText(type.DeclaredAccessibility)).Append(' ');
				if (type.IsStatic) header.Append("static ");
				else if (type.TypeKind == TypeKind.Class && type.IsAbstract) header.Append("abstract ");
				else if (type.TypeKind == TypeKind.Class && type.IsSealed) header.Append("sealed ");
				if (type.IsValueType && type.IsReadOnly) header.Append("readonly ");
				if (type.IsRefLikeType) header.Append("ref ");
				if (type.IsRecord) header.Append("record ");
				header.Append(type.ToDisplayString(Signature));
				if (type.EnumUnderlyingType is { } underlying) header.Append(" : ").Append(underlying.ToDisplayString(Signature));
				else if (type.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Struct)
				{
					var extends = type.TypeKind == TypeKind.Class && type.BaseType is { } baseType ? type.Interfaces.Prepend(baseType) : type.Interfaces;
					var listed = extends.ToList();
					if (listed.Count != 0) header.Append(" : ").AppendJoin(", ", listed.Select(item => item.ToDisplayString(Signature)));
					foreach (var item in listed) Reach(item);
				}
				foreach (var parameter in type.TypeParameters)
					foreach (var constraint in parameter.ConstraintTypes) Reach(constraint);
				lines.Add(Local(header.ToString()));

				var constructible = false;
				foreach (var member in type.GetMembers().OrderBy(member => member.MetadataName, StringComparer.Ordinal))
				{
					var reachable = member.DeclaredAccessibility is DeclaredAccess.Public or DeclaredAccess.Protected or DeclaredAccess.ProtectedOrInternal;
					var constructor = member is IMethodSymbol { MethodKind: MethodKind.Constructor };
					constructible |= constructor && reachable;
					if (member is IMethodSymbol { MethodKind: MethodKind.StaticConstructor or MethodKind.Destructor } or IMethodSymbol { AssociatedSymbol: not null })
						continue;
					// An abstract member must be implemented, and a struct's layout and definite assignment follow its fields,
					// whoever can reach them. A constant without a value is kept by its text, which others' can refer to.
					var observed = reachable || member.IsAbstract || member is IFieldSymbol { IsStatic: false } && type.IsValueType
						|| member is IFieldSymbol { IsConst: true, HasConstantValue: false };
					if (!observed) continue;
					if (member is INamedTypeSymbol nested)
					{
						if (binding.IsModule(type) || !hasInline && !binding.IsWritten(nested)) continue;
						Reach(nested);
						lines.Add(Local($"{SyntaxFacts.GetText(nested.DeclaredAccessibility)} {nested.ToDisplayString(Signature)}"));
					}
					else if (hasInline || binding.IsWritten(member) || member.IsImplicitlyDeclared)
						lines.Add(Local(Member(member)));
				}
				if (type.TypeKind == TypeKind.Class && !type.IsStatic && !constructible)
					lines.Add("no accessible constructor");
				return new SurfaceDeclaration(Local(type.ToDisplayString(Signature)), lines.ToImmutable());
			}

			private string Member(ISymbol member)
			{
				var line = new StringBuilder(Attributes(member.GetAttributes())).Append(member.ToDisplayString(Signature));
				switch (member)
				{
					case IFieldSymbol field:
						Reach(field.Type);
						if (field.IsVolatile) line.Append(" volatile");
						if (field.IsRequired) line.Append(" required");
						if (field.IsFixedSizeBuffer) line.Append(CultureInfo.InvariantCulture, $" [{field.FixedSize}]");
						if (field.IsConst)
							line.Append(" = ").Append(field.HasConstantValue ? Primitive(field.ConstantValue, field.Type) : WrittenText(field));
						break;
					case IPropertySymbol property:
						Reach(property.Type);
						Parameters(line, property.Parameters);
						if (property.IsRequired) line.Append(" required");
						line.Append(" {");
						Accessor(line, property.GetMethod, "get");
						Accessor(line, property.SetMethod, property.SetMethod?.IsInitOnly == true ? "init" : "set");
						line.Append(" }");
						break;
					case IEventSymbol handler:
						Reach(handler.Type);
						break;
					case IMethodSymbol method:
						Reach(method.ReturnType);
						foreach (var parameter in method.TypeParameters)
							foreach (var constraint in parameter.ConstraintTypes) Reach(constraint);
						Parameters(line, method.Parameters);
						if (method.IsReadOnly) line.Append(" readonly");
						if (method.GetReturnTypeAttributes() is { IsEmpty: false } returned) line.Append(" return ").Append(Attributes(returned));
						break;
				}
				return line.ToString();
			}

			private void Accessor(StringBuilder line, IMethodSymbol accessor, string kind)
			{
				if (accessor == null || !(accessor.IsAbstract
					|| accessor.DeclaredAccessibility is DeclaredAccess.Public or DeclaredAccess.Protected or DeclaredAccess.ProtectedOrInternal)) return;
				line.Append(' ').Append(Attributes(accessor.GetAttributes())).Append(SyntaxFacts.GetText(accessor.DeclaredAccessibility));
				if (accessor.IsReadOnly) line.Append(" readonly");
				line.Append(' ').Append(kind).Append(';');
			}

			private void Parameters(StringBuilder line, ImmutableArray<IParameterSymbol> parameters)
			{
				foreach (var parameter in parameters)
				{
					Reach(parameter.Type);
					var attributes = Attributes(parameter.GetAttributes());
					if (attributes.Length != 0) line.Append(CultureInfo.InvariantCulture, $" {parameter.Ordinal}: ").Append(attributes);
					if (parameter.IsOptional) line.Append(CultureInfo.InvariantCulture, $" {parameter.Ordinal} optional");
					// The display gives a default that bound. One that didn't is kept as written.
					if (!parameter.HasExplicitDefaultValue
						&& parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax { Default: { } unbound })
						line.Append(unbound.WithoutTrivia().NormalizeWhitespace(" ", " ").ToFullString());
				}
			}

			private string Attributes(ImmutableArray<AttributeData> attributes)
			{
				if (attributes.IsEmpty) return "";
				var text = new StringBuilder();
				foreach (var attribute in attributes)
				{
					if (attribute.AttributeClass is not { } type) continue;
					text.Append('[');
					if (type.TypeKind == TypeKind.Error || attribute.AttributeConstructor == null
						|| attribute.ConstructorArguments.Any(argument => argument.Kind == TypedConstantKind.Error))
						text.Append(attribute.ApplicationSyntaxReference?.GetSyntax().NormalizeWhitespace(" ", " ").ToFullString());
					else
					{
						Reach(type);
						text.Append(type.ToDisplayString(Signature)).Append('(').AppendJoin(", ", attribute.ConstructorArguments.Select(Argument)
							.Concat(attribute.NamedArguments.Select(argument => argument.Key + " = " + Argument(argument.Value)))).Append(')');
					}
					text.Append("] ");
				}
				return text.ToString();
			}

			private string Argument(TypedConstant constant)
			{
				if (constant.IsNull) return "null";
				switch (constant.Kind)
				{
					case TypedConstantKind.Array:
						return "[" + string.Join(", ", constant.Values.Select(Argument)) + "]";
					case TypedConstantKind.Type:
						var type = (ITypeSymbol)constant.Value;
						Reach(type);
						return "typeof(" + type.ToDisplayString(Signature) + ")";
					case TypedConstantKind.Error:
						return "error";
					default:
						Reach(constant.Type);
						return Primitive(constant.Value, constant.Type);
				}
			}

			private static string Primitive(object value, ITypeSymbol type) => value == null ? "null"
				: $"({type.ToDisplayString(Signature)}){SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)}";

			private static string WrittenText(ISymbol symbol) =>
				symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().WithoutTrivia().NormalizeWhitespace(" ", " ").ToFullString();

			private string Local(string text) => binding.Localize(text, local);
		}

		private ModuleInfo CompiledOwner(string path) => _sealedModules
			.Where(module => path.StartsWith(ModuleOwner(module) + ".", StringComparison.Ordinal))
			.MaxBy(module => module.CodeName.Length)
			?? throw new InvalidOperationException($"No module declares the base '{path}'.");

		/// <summary>
		/// A module's file name, which [CallerFilePath] in its C# gives (D12), as the file system has it: an import's
		/// spelling of it is the request's.
		/// </summary>
		private string ModuleFileName(ModuleInfo module)
		{
			var file = module.Group.Path ?? _scriptPath;
			if (string.IsNullOrEmpty(file) || file == "*") return "*";
			var name = System.IO.Path.GetFileName(file);
			var directory = System.IO.Path.GetDirectoryName(file);
			if (name.Length == 0 || name.AsSpan().IndexOfAny('*', '?') >= 0 || !File.Exists(file)) return name;
			try
			{
				var found = Directory.GetFiles(string.IsNullOrEmpty(directory) ? "." : directory, name);
				return found.Length == 1 ? System.IO.Path.GetFileName(found[0]) : name;
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				return name;
			}
		}
	}
}
