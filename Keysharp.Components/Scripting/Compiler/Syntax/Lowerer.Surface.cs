using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		/// <summary>One entry of a module's token stream: a statement of a file that was parsed, or, with no file, where another file's sections of the module begin.</summary>
		private readonly record struct StreamEntry(ProgramNode Program, int Statement, Semver.SemVersion Mode, List<Stmt> Elements);

		/// <summary>
		/// A unit's inputs to lowering: a token stream for each of its modules and its surface, as bytes. Beside them the program
		/// keeps what maps the unit's numbers back to this request's modules and sites, which only the link step reads.
		/// </summary>
		private sealed class UnitInput
		{
			public ModuleInfo[] Own;
			public byte[][] Streams;
			public byte[] Surface;
			public List<ModuleInfo> Modules;
			public List<ModuleInfo> Tops;
			// For each own module, the front end's node of each site ordinal, from a walk of the same statements.
			public List<Node>[] Nodes;
		}

		// Lowering looks these up whatever a unit's text says.
		private static readonly string[] FixedNames =
			["this", "super", "true", "false", "unset", "value", "thishotkey", "__New", "__Init", "__Delete", Keywords.InternalPrefix + "args"];

		/// <summary>
		/// The files' units, each with its modules: a file with its #Includes. Sections of a module in other files are in that
		/// module's, and AHK and __Main's modules in the main script's.
		/// </summary>
		private static List<ModuleInfo[]> SourceUnits(IEnumerable<ModuleInfo> modules) =>
			[.. modules.Where(module => module.Group.Sealed == null).GroupBy(module => module.Group)
				.Select(unit => unit.OrderBy(module => module == unit.Key.Root ? 0 : 1).ToArray())];

		private static byte[] WriteTokenStream(ModuleInfo module)
		{
			using var stream = new MemoryStream();
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				writer.Write7BitEncodedInt(module.Stream.Count);
				foreach (var entry in module.Stream)
					if (entry.Program == null)
						Parser.WriteFileBoundary(writer);
					else
						Parser.WriteStatement(writer, entry.Program, entry.Program.Statements[entry.Statement - 1],
							[.. Parser.SiteOrder(entry.Elements).OfType<CSharpDirective>().Where(directive => directive.IsFileForm).Select(directive => directive.Code ?? "")]);
			}
			return stream.ToArray();
		}

		/// <summary>
		/// Writes one unit's surface from the final bindings, in an order that only the unit's own text and the names it
		/// binds decide. It holds an entry for every name of the unit's vocabulary in every source the unit can reach, so it
		/// needs no knowledge of what lowering will look up: a lookup outside it fails the compile.
		/// </summary>
		private sealed class SurfaceBuilder
		{
			private readonly Lowerer program;
			private readonly ModuleInfo[] own;
			private readonly Dictionary<ModuleInfo, int> numbers = new(ReferenceEqualityComparer.Instance);
			private readonly List<ModuleInfo> modules = [], tops = [];
			private readonly List<string> paths = [];
			private readonly Dictionary<ModuleInfo, int> topNumbers = new(ReferenceEqualityComparer.Instance);
			private readonly List<int> sources = [];
			private readonly HashSet<int> isSource = [];
			// The unit's spelling of each name it mentions, and those of them whose declaration's spelling its code holds.
			private readonly Dictionary<string, string> vocabulary = new(StringComparer.OrdinalIgnoreCase);
			private readonly HashSet<string> spelled = new(StringComparer.OrdinalIgnoreCase);
			private readonly HashSet<ModuleInfo> enumerated = new(ReferenceEqualityComparer.Instance);
			private List<string> sortedVocabulary;
			private int ahk = -1;
			private string[] ahkNames = [];
			private readonly bool hasInline;

			public SurfaceBuilder(Lowerer program, ModuleInfo[] own)
			{
				(this.program, this.own) = (program, own);
				foreach (var module in own) Number(module);
				hasInline = own.Any(module => program.InlineBlocksOf(module).Count != 0);
			}

			public List<ModuleInfo> Modules => modules;
			public List<ModuleInfo> Tops => tops;

			public UnitSurface Build()
			{
				GatherVocabulary();
				var owned = own.Select(Own).ToArray();
				ReachAhk();
				var tables = new List<SurfaceTable>();
				// A table can reach further sources, which then get theirs.
				for (var i = 0; i < sources.Count; i++)
					tables.Add(Table(modules[sources[i]]));
				return new UnitSurface
				{
					Modules = [.. modules.Select((module, index) => new SurfaceModule(paths[index], module.IsAhk, module.Sealed != null))],
					Own = [.. owned],
					Tables = [.. tables],
					Ahk = ahk,
					AhkNames = [.. ahkNames],
					Vocabulary = [.. sortedVocabulary],
				};
			}

			// Owning a target gives a module a number. Only being a source gives it a table.
			private int Number(ModuleInfo module)
			{
				if (numbers.TryGetValue(module, out var number)) return number;
				string path;
				if (module.Enclosing is { } enclosing)
				{
					var parent = Number(enclosing);
					path = paths[parent] + "." + module.ClassName;
				}
				else
				{
					if (!topNumbers.TryGetValue(module, out var top))
					{
						topNumbers.Add(module, top = tops.Count);
						tops.Add(module);
					}
					path = TopModuleName(top);
				}
				numbers.Add(module, number = modules.Count);
				modules.Add(module);
				paths.Add(path);
				return number;
			}

			private SurfaceSource Source(ModuleSource source)
			{
				if (source == null) return SurfaceSource.None;
				if (source.IsAhk && program._ahkModule != null) ahk = AsSource(program._ahkModule);
				return source.Script is { } module ? new(AsSource(module), null) : new(-1, source.BuiltinType);
			}

			private int AsSource(ModuleInfo module)
			{
				var number = Number(module);
				if (isSource.Add(number)) sources.Add(number);
				return number;
			}

			private void Mention(string name)
			{
				if (!string.IsNullOrEmpty(name)) vocabulary.TryAdd(name, name);
			}

			private void GatherVocabulary()
			{
				foreach (var name in FixedNames) Mention(name);
				foreach (var module in own)
				{
					foreach (var entry in module.Stream)
					{
						if (entry.Program == null) continue;
						var (start, end, _) = entry.Program.Statements[entry.Statement - 1];
						for (var i = start; i < end; i++)
							if (entry.Program.Tokens[i].Kind is Keysharp.Parsing.Lexing.TokenKind.Identifier or Keysharp.Parsing.Lexing.TokenKind.Number)
								Mention(entry.Program.Tokens[i].Text);
					}
					foreach (var import in module.AllImports)
					{
						Mention(import.BindingName);
						foreach (var (name, alias) in NamedImports(import.Named))
						{
							if (name == "*") continue;
							Mention(name);
							Mention(alias);
						}
					}
					// With them the names that only importers create, whose first spelling is the storage's.
					foreach (var name in module.OwnBindings.Keys.Where(name => !module.OwnBindings[name].Synthetic)) Mention(name);
					foreach (var name in module.OwnBindings.Keys.Order(StringComparer.OrdinalIgnoreCase)) Mention(name);
				}

				// Code that lists names holds each wildcard export's spelling, and C# gets a bridge for every binding.
				foreach (var module in own)
				{
					if (program.InlineBlocksOf(module).Count != 0)
						foreach (var name in module.Bindings.Keys.Order(StringComparer.OrdinalIgnoreCase))
							Spell(name);
					if (!EnumeratesNames(module)) continue;
					foreach (var import in module.AllImports.Where(import => NamedImports(import.Named).Any(item => item.Name == "*")))
					{
						if (program.ImportSource(import) is not { } source) continue;
						if (source.Script is { } script) enumerated.Add(script);
						foreach (var name in program.ExportNames(source).Order(StringComparer.OrdinalIgnoreCase))
							Spell(name);
					}
				}
				sortedVocabulary = [.. vocabulary.Values.Order(StringComparer.OrdinalIgnoreCase)];

				void Spell(string name)
				{
					spelled.Add(name);
					vocabulary[name] = name;
				}
			}

			// A scope lists names for a dereference, ListVars, and a callout that can name a nested function (see ClassifyScope).
			private static bool EnumeratesNames(ModuleInfo module)
			{
				bool regex = false, nested = false;
				foreach (var node in Parser.SiteOrder(module.Elements))
				{
					if (node is Expr expression)
					{
						if (IsDeref(expression) || IsListVarsTrigger(expression)) return true;
						regex |= IsRegexTrigger(expression);
						nested |= expression is FatArrowExpr { Name: not null };
					}
					else if (node is FunctionDecl)
						nested = true;
					if (regex && nested) return true;
				}
				return false;
			}

			private void ReachAhk()
			{
				if (program._ahkModule is not { } custom) return;
				ahkNames = [.. sortedVocabulary.Where(custom.Bindings.ContainsKey)];
				if (ahk >= 0 || numbers.ContainsKey(custom) || vocabulary.ContainsKey("AHK") || ahkNames.Length != 0)
					ahk = AsSource(custom);
			}

			private SurfaceOwnModule Own(ModuleInfo module)
			{
				var number = AsSource(module);
				var nodes = Parser.SiteOrder(module.Elements);
				var blocks = nodes.OfType<CSharpDirective>().ToList();
				var reopened = module.ModuleBindings.Where(program._reopenImports.Contains).SelectMany(import => NamedImports(import.Named)
					.Select(item => new SurfaceImport(item.Alias, Source(program.ImportSource(import)), item.Name, false))).ToArray();
				var imports = nodes.OfType<ImportDirective>().Select(import => Source(program.ImportSource(import))).ToArray();

				var bindings = new List<SurfaceBinding>();
				var named = new List<SurfaceImport>();
				var others = new List<(string Name, MemberBinding Target)>();
				foreach (var (name, target) in module.Bindings)
				{
					var isOwn = module.OwnBindings.TryGetValue(name, out var original);
					if (module.NamedBindings.TryGetValue(name, out var import))
					{
						// In binding order, which is the order these fields initialize in.
						named.Add(new(import.Bound.Name, Source(import.Bound.Source), import.Bound.Member, import.Directive.ReExport));
						bindings.Add(new(name, isOwn, Target(target, module)));
					}
					else if (isOwn && !original.Synthetic)
						bindings.Add(new(name, true, Target(target, module)));
					else if (isOwn || vocabulary.ContainsKey(name))
						others.Add((name, target));
				}
				foreach (var (name, target) in others.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
					bindings.Add(new(module.OwnBindings.ContainsKey(name) ? name : vocabulary[name], module.OwnBindings.ContainsKey(name), Target(target, module)));

				return new SurfaceOwnModule
				{
					Module = number,
					DeclaredName = module.Enclosing != null && module != module.Group.Root && module.ClassName != module.DeclaredName ? module.DeclaredName : null,
					BackCompat = IsBackCompat(module.Compat ?? module.Group.Root.Compat),
					StatementModes = [.. module.Stream.Select(entry => entry.Program == null || IsBackCompat(entry.Mode))],
					AppAllowed = program._mainGroup != null && module == program._mainGroup.Root && !program.IsImport,
					Variables = Canonical(module, module.DirectVariables),
					ExportedVariables = Canonical(module, module.Exports.Where(export => export.Value == ExportK.Variable
						&& module.OwnBindings.ContainsKey(export.Key)).Select(export => export.Key)),
					Bindings = [.. bindings],
					NamedImports = [.. named],
					Imports = [.. imports],
					ReopenedNames = [.. reopened],
					InlineFacts = [.. blocks.SelectMany(block => InlineDeclarationNodes(program.Parsed(block).Members)).Select(program.InlineFacts)],
					BlockSymbols = [.. blocks.Select(block => NamedSymbols(block.Defines, [block.Code]))],
					Symbols = blocks.Count == 0 ? [] : NamedSymbols(program._inlineDefines, blocks.Select(block => block.Code)),
				};
			}

			// The module's declared names in its own order, then those only importers create, sorted.
			private static ImmutableArray<string> Canonical(ModuleInfo module, IEnumerable<string> names)
			{
				var declared = new List<string>();
				var created = new List<string>();
				foreach (var name in names)
					(module.OwnBindings.TryGetValue(name, out var binding) && binding.Synthetic ? created : declared).Add(name);
				created.Sort(StringComparer.OrdinalIgnoreCase);
				return [.. declared, .. created];
			}

			private SurfaceTable Table(ModuleInfo module)
			{
				var source = new ModuleSource(module);
				var names = new List<SurfaceName>();
				foreach (var name in sortedVocabulary)
				{
					var target = program.ResolveMemberBinding(source, name);
					var supplies = WildcardSupplies(source, name);
					if (target != null || supplies)
						names.Add(new(name, supplies, Target(target, null)));
				}
				return new(numbers[module], [.. names], enumerated.Contains(module)
					? [.. program.ExportNames(source).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)] : default);
			}

			private SurfaceTarget Target(MemberBinding target, ModuleInfo within)
			{
				if (target == null) return null;
				if (target.Builtin != null)
					return new(target.Owner, target.Member, target.Storage, target.Kind, target.Name, target.Constant, -1, target.Builtin, false,
						target.Kind == ExportK.Module ? Source(target.ImportedModule) : SurfaceSource.None, null, null);
				var owner = Number(target.Module);
				return new(Local(target.Owner, target.Module), target.Member, target.Storage, target.Kind, Spelling(target.Name, target.Module), target.Constant,
					owner, null, target.Inline, target.Kind == ExportK.Module ? Source(target.ImportedModule) : SurfaceSource.None,
					Function(target), Class(target));
			}

			private bool IsOwn(ModuleInfo module) => numbers.TryGetValue(module, out var number) && number < own.Length;

			// A declaration's spelling is the unit's own tokens, or else only where the unit's code holds it (D16).
			private string Spelling(string name, ModuleInfo owner) => name == null ? null
				: spelled.Contains(name) || IsOwn(owner) ? name
				: vocabulary.TryGetValue(name, out var mentioned) ? mentioned
				: name.ToLowerInvariant();

			// A class path of the program under the surface's name of its module.
			private string Local(string path, ModuleInfo owner)
			{
				var prefix = ModuleOwner(owner);
				if (path != prefix && !path.StartsWith(prefix + ".", StringComparison.Ordinal))
					throw new InvalidOperationException($"'{path}' is not declared by module {owner.CodeName}.");
				return "Program." + paths[Number(owner)] + path[prefix.Length..];
			}

			private SurfaceFunction Function(MemberBinding target)
			{
				if (target.SealedCallable is { } compiled)
				{
					_ = AsSource(target.Module);   // a compiled function's member is looked up in its module
					return new(Names(compiled.NamedParameters?.Select(name => name ?? "")), null, null, true);
				}
				if (target.Declaration is FunctionDecl function && !target.Inline)
					return new(Parameters(function.Params), NameMangler.Global(function.Name), IsOwn(target.Module) ? function.Name : null, false);
				return target.InlineDeclaration is MethodDeclarationSyntax method ? new(program.InlineParameters(method), null, null, false) : null;
			}

			private SurfaceClass Class(MemberBinding target)
			{
				if (target.SealedClass is { } compiled)
					return Compiled(compiled, Local(target.SealedClassType, target.Module), target.Module);
				if (target.InlineDeclaration is TypeDeclarationSyntax inline)
					return Inline(inline, Local(target.Owner, target.Module), target.Module);
				return target.Declaration is ClassDecl type
					? Script(type, Local(target.Owner, target.Module) + "." + NameMangler.ClassType(type.Name), target.Module) : null;
			}

			private SurfaceClass Compiled(CompiledClass type, string path, ModuleInfo owner) => new(Spelling(type.Name, owner), path, type.IsStruct,
				Names(type.Constructor?.NamedParameters?.Select(name => name ?? "")), null, false,
				[.. Mentioned(type.NestedClasses, nested => nested.Name)
					.Select(nested => Compiled(nested, path + "." + Escape(nested.TypePath[(nested.TypePath.LastIndexOf('+') + 1)..]), owner))], []);

			private SurfaceClass Inline(TypeDeclarationSyntax type, string path, ModuleInfo owner)
			{
				var facts = program.InlineFacts(type);
				var constructor = type.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(method => IsScriptVisible(method)
					&& !program.InlineFacts(method).Hidden && !method.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword))
					&& method.Identifier.ValueText == "__New");
				return new(Spelling(program.InlineDeclaredName(type, type.Identifier.ValueText), owner), path, facts.StructClass, constructor == null ? default : program.InlineParameters(constructor),
					facts.StructClass ? typeof(Keysharp.Builtins.Struct) : typeof(Keysharp.Builtins.Any), false,
					[.. InlineNested(type.Members).Select(nested => Inline(nested, path + "." + nested.Identifier.Text, owner))],
					DeclarationsWithoutBodies(type.Members));
			}

			private SurfaceClass Script(ClassDecl type, string path, ModuleInfo owner)
			{
				var constructor = type.Methods.FirstOrDefault(method => !method.Static && StringComparer.OrdinalIgnoreCase.Equals(method.Name, "__New"));
				var inline = (type.CSharpBlocks ?? []).SelectMany(block => program.Parsed(block).Members).ToList();
				var (root, operators, inherited) = program.ClassChain(type);
				// The script's nested class comes before one that inline C# adds under the same name.
				var nested = Mentioned(type.Nested, item => item.Name)
					.Select(item => Script(item, path + "." + NameMangler.ClassType(item.Name), owner))
					.Concat(InlineNested(inline).Select(item => Inline(item, path + "." + item.Identifier.Text, owner)));
				return new(Spelling(type.Name, owner), path, type.IsStruct, constructor == null ? default : Parameters(constructor.Params),
					root, operators, [.. nested], inherited);
			}

			private IEnumerable<T> Mentioned<T>(IEnumerable<T> classes, Func<T, string> name) =>
				classes.Where(item => vocabulary.ContainsKey(name(item))).OrderBy(name, StringComparer.OrdinalIgnoreCase);

			private IEnumerable<TypeDeclarationSyntax> InlineNested(IEnumerable<MemberDeclarationSyntax> members) =>
				Mentioned(members.OfType<TypeDeclarationSyntax>().Where(type => IsScriptVisible(type)
					&& program.InlineFacts(type) is { ScriptClass: true, Hidden: false }),
					type => program.InlineDeclaredName(type, type.Identifier.ValueText));

			private static ImmutableArray<string> Parameters(List<Param> parameters) =>
				parameters.Any(parameter => parameter.Variadic) ? default : [.. parameters.Select(parameter => parameter.Name)];

			private static ImmutableArray<string> Names(IEnumerable<string> names) => names == null ? default : [.. names];
		}

		private List<CSharpDirective> InlineBlocksOf(ModuleInfo module) =>
			_inlineBlocks?.Where(block => block.Module == module.CodeName).Select(block => block.Dir).ToList() ?? [];

		private ImmutableArray<string> InlineParameters(MethodDeclarationSyntax method) => method.ParameterList.Parameters.Any(IsObjectParams) ? default
			: [.. method.ParameterList.Parameters.Select(parameter => InlineDeclaredName(parameter, parameter.Identifier.ValueText))];

		/// <summary>
		/// What C# deriving from these members compiles against: each one that is not private, without its body or
		/// initializer, on one line.
		/// </summary>
		private static ImmutableArray<string> DeclarationsWithoutBodies(IEnumerable<MemberDeclarationSyntax> members) =>
			[.. members.Where(IsInheritable).Select(member => WithoutBody(member).WithoutTrivia().NormalizeWhitespace(" ", " ").ToFullString())];

		private static bool IsInheritable(MemberDeclarationSyntax member) => member.Modifiers.Any(token =>
			token.IsKind(SyntaxKind.PublicKeyword) || token.IsKind(SyntaxKind.ProtectedKeyword) || token.IsKind(SyntaxKind.InternalKeyword));

		private static MemberDeclarationSyntax WithoutBody(MemberDeclarationSyntax member)
		{
			var semicolon = SyntaxFactory.Token(SyntaxKind.SemicolonToken);
			switch (member)
			{
				case BaseMethodDeclarationSyntax method when method.Body != null || method.ExpressionBody != null:
					return method.WithBody(null).WithExpressionBody(null).WithSemicolonToken(semicolon);
				case FieldDeclarationSyntax field when !field.Modifiers.Any(token => token.IsKind(SyntaxKind.ConstKeyword)):
					return field.WithDeclaration(field.Declaration.WithVariables(SyntaxFactory.SeparatedList(
						field.Declaration.Variables.Select(variable => variable.WithInitializer(null)))));
				case PropertyDeclarationSyntax { ExpressionBody: not null } property:
					return property.WithExpressionBody(null).WithSemicolonToken(default).WithInitializer(null).WithAccessorList(SyntaxFactory.AccessorList(
						SyntaxFactory.SingletonList(SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration).WithSemicolonToken(semicolon))));
				case IndexerDeclarationSyntax { ExpressionBody: not null } indexer:
					return indexer.WithExpressionBody(null).WithSemicolonToken(default).WithAccessorList(SyntaxFactory.AccessorList(
						SyntaxFactory.SingletonList(SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration).WithSemicolonToken(semicolon))));
				case BasePropertyDeclarationSyntax { AccessorList: { } accessors } property:
					var bare = property.WithAccessorList(accessors.WithAccessors(SyntaxFactory.List(accessors.Accessors.Select(
						accessor => accessor.WithBody(null).WithExpressionBody(null).WithSemicolonToken(semicolon)))));
					return bare is PropertyDeclarationSyntax { Initializer: not null } initialized
						? initialized.WithInitializer(null).WithSemicolonToken(default) : bare;
				case TypeDeclarationSyntax type:
					return type.WithMembers(SyntaxFactory.List(type.Members.Where(IsInheritable).Select(WithoutBody)));
				default:
					return member;
			}
		}

		/// <summary>
		/// A class's built-in root, whether it or a base declares an operator, and the declarations of the inline C# in its
		/// chain, from the bases binding resolved.
		/// </summary>
		private (Type Root, bool Operators, ImmutableArray<string> Inherited) ClassChain(ClassDecl type)
		{
			var operators = false;
			var inherited = ImmutableArray.CreateBuilder<string>();
			var seen = new HashSet<ClassDecl>(ReferenceEqualityComparer.Instance);
			for (var current = type; current != null && seen.Add(current);)
			{
				operators |= current.Methods.Any(method => method.IsOperator);
				if (current.CSharpBlocks != null)
					inherited.AddRange(DeclarationsWithoutBodies(current.CSharpBlocks.SelectMany(block => Parsed(block).Members)));
				if (current.Base == null)
					return (current.IsStruct ? typeof(Keysharp.Builtins.Struct) : typeof(Keysharp.Builtins.KeysharpObject), operators, inherited.ToImmutable());
				var resolved = _classBases.GetValueOrDefault(current);
				if (resolved?.Builtin is { } builtin)
					return (builtin, operators, inherited.ToImmutable());
				if (resolved?.InlineDeclaration is { } inline)
				{
					inherited.AddRange(DeclarationsWithoutBodies(inline.Members));
					break;
				}
				current = resolved?.Decl;
			}
			return (null, operators, inherited.ToImmutable());
		}

		/// <summary>Those of <paramref name="defined"/> that C# <paramref name="texts"/> name, in strings and comments too, with
		/// DEBUG and TRACE, which .NET's own methods test, each only where it is defined.</summary>
		private static ImmutableArray<string> NamedSymbols(IEnumerable<string> defined, IEnumerable<string> texts)
		{
			var named = new HashSet<string>(StringComparer.Ordinal) { "DEBUG", "TRACE" };
			foreach (var text in texts)
			{
				for (var i = 0; i < text?.Length;)
				{
					if (!SyntaxFacts.IsIdentifierStartCharacter(text[i]))
					{
						i++;
						continue;
					}
					var start = i++;
					while (i < text.Length && SyntaxFacts.IsIdentifierPartCharacter(text[i])) i++;
					named.Add(text[start..i]);
				}
			}
			return [.. (defined ?? []).Where(named.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
		}

		private UnitInput CreateUnitInput(ModuleInfo[] own)
		{
			var builder = new SurfaceBuilder(this, own);
			var surface = builder.Build();
			return new UnitInput
			{
				Own = own,
				Streams = [.. own.Select(WriteTokenStream)],
				Surface = surface.Encode(),
				Modules = builder.Modules,
				Tops = builder.Tops,
				Nodes = [.. own.Select(module => Parser.SiteOrder(module.Elements))],
			};
		}
	}
}
