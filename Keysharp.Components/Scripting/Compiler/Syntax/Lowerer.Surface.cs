using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using TokenKind = Keysharp.Components.Scripting.ScriptTokenKind;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		/// <summary>
		/// A unit's inputs to lowering: its modules' statements and its surface, with the hash of what decides the statements.
		/// Beside them the program keeps what maps the unit's numbers back to this request's modules and sites, which only
		/// the link step reads.
		/// </summary>
		private sealed class UnitInput
		{
			public ModuleInfo[] Own;
			public string SourceKey;
			public UnitSurface Surface;
			public string SurfaceKey;
			public List<ModuleInfo> Modules;
			public List<ModuleInfo> Tops;
			// For each own module, its node of each site ordinal.
			public List<Node>[] Nodes;
		}

		// Lowering looks these up whatever a unit's text says.
		private static readonly string[] FixedNames =
			["this", "super", "true", "false", "unset", "value", "thishotkey", "__New", "__Init", "__Delete", Keywords.InternalPrefix + "args"];

		/// <summary>
		/// The files' units, each with its modules: a file with its #Includes. Sections of a module in other files are in that
		/// module's, __Main's modules in the main script's, and a custom AHK in the first file to declare it.
		/// </summary>
		private static List<ModuleInfo[]> SourceUnits(IEnumerable<ModuleInfo> modules) =>
			[.. modules.Where(module => module.Group.Sealed == null).GroupBy(module => module.UnitGroup)
				.Select(unit => unit.OrderBy(module => module == unit.Key.Root ? 0 : 1).ToArray())];

		/// <summary>
		/// The unit's statement tokens, selected nodes, external C# text and parsing context. Source locations are linked
		/// from the fresh parse; inline C# comments remain inputs because they can affect CallerLineNumber.
		/// </summary>
		private string SourceKey(ModuleInfo[] own, List<Node>[] nodes)
		{
			var programs = new List<ProgramNode>();
			var inclusions = new Dictionary<(ProgramNode, int), int>();
			var parents = new List<int>();
			// Only splices the unit's tokens reach affect its key, numbered without unrelated includes of their files.
			int Inclusion(ProgramNode program, int splice)
			{
				if (inclusions.TryGetValue((program, splice), out var known)) return known;
				var parent = splice == 0 ? -1 : Inclusion(program, program.IncludeParents[splice - 1]);
				var number = parents.Count;
				inclusions.Add((program, splice), number);
				parents.Add(parent);
				return number;
			}
			using var hash = SHA256.Create();
			using (var hashing = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
			using (var stream = new BufferedStream(hashing))
			using (var key = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				key.Write(own.Length);
				for (var number = 0; number < own.Length; number++)
				{
					var module = own[number];
					key.Write(module.Statements.Count);
					foreach (var statement in module.Statements)
					{
						key.Write(statement.OpensFile);
						if (statement.OpensFile) continue;
						var program = programs.IndexOf(statement.Program);
						if (program < 0) programs.Add(statement.Program);
						key.Write(program < 0 ? programs.Count - 1 : program);
						key.Write(statement.Places.Count);
						foreach (var place in statement.Places) key.Write(place);
						var span = statement.Program.Statements[statement.Statement - 1];
						key.Write(span.Pack);
						var first = true;
						var newline = false;
						var splice = -1;
						var inclusion = -1;
						for (var index = span.Start; index < span.End; index++)
						{
							var token = statement.Program.Tokens[index];
							if (token.Kind == TokenKind.EndOfFile) break;
							if (token.Kind == TokenKind.Newline) { newline = true; continue; }
							if (newline && !first) key.Write((int)TokenKind.Newline);
							key.Write((int)token.Kind);
							key.Write(token.Text?.Length ?? 0);
							key.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(token.Text.AsSpan()));
							if (token.Inclusion != splice) (splice, inclusion) = (token.Inclusion, Inclusion(statement.Program, token.Inclusion));
							key.Write(inclusion);
							key.Write(!first && !newline && token.LeadingWhitespace);
							(first, newline) = (false, false);
						}
						key.Write(-1);
					}
					key.Write(nodes[number].Count(node => node is CSharpDirective { IsFileForm: true }));
					foreach (var node in nodes[number])
						if (node is CSharpDirective { IsFileForm: true } file) key.Write(CompileInputs.Hash(_resolvedBlocks[file].Code ?? ""));
				}
				key.Write(programs.Count);
				foreach (var program in programs)
				{
					key.Write(program.NamesMain);
					if (program.NamesMain) key.Write(program.InMainScript);
				}
				key.Write(parents.Count);
				foreach (var parent in parents) key.Write(parent);
			}
			return Convert.ToHexString(hash.Hash);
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
			// The sources lowering can ask any name of. Of each other one, the own modules importing it by `{ * }`, which can
			// ask only what that supplies.
			private readonly HashSet<int> answersAll = [];
			private readonly Dictionary<int, SortedSet<int>> wildcardImporters = [];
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
				hasInline = own.Any(module => program.InlineBlocksOf(module).Any());
			}

			/// <summary>
			/// A surface with what emission adds to lowering's: compiled bases and the references of inline C#. It is the binding
			/// part <see cref="Build"/> read, built once, with each script or inline C# class's root and inherited operators set
			/// from the bases resolved since: <see cref="Build"/> leaves them unset, as it runs before any is resolved.
			/// </summary>
			public UnitSurface Complete()
			{
				var surface = Build();
				foreach (var (shape, declaration) in declarations)
					(shape.Root, shape.InheritsOperators) = declaration is ClassDecl type ? program.ClassChain(type)
						: program.InlineChain((TypeDeclarationSyntax)declaration);
				return surface with
				{
					// A class of a sealed instance is compiled against as it is in its image, which the image's hash stands for.
					CompiledBases = [.. program.CompiledBases(own).Select(instance => instance.ImageHash)],
					References = hasInline ? program._referenceKey ??= CompilerHelper.ReferenceKey(program.InlineReferences()) : null,
				};
			}

			public List<ModuleInfo> Modules => modules;
			public List<ModuleInfo> Tops => tops;

			// The class shapes of script and inline C# classes, by the declarations whose bases give their roots and operators.
			private readonly Dictionary<SurfaceClass, object> declarations = new(ReferenceEqualityComparer.Instance);
			// A class is shaped once, however many names of the unit's tables bind it.
			private readonly Dictionary<(object Declaration, string Path), SurfaceClass> shapes = [];
			private UnitSurface built;

			/// <summary>The binding part of the unit's surface, built once: resolving class bases reads it before
			/// <see cref="Complete"/> gives the whole surface.</summary>
			public UnitSurface Build() => built ??= BuildSurface();

			private UnitSurface BuildSurface()
			{
				GatherVocabulary();
				var owned = own.Select(Own).ToArray();
				ReachAhk();
				var tables = new OrderedDictionary<int, SurfaceTable>();
				// A table can reach further sources, which then get theirs, and a source that only { * } imports reached before
				// then answers all names.
				do
					for (var i = 0; i < sources.Count; i++)
						if (!tables.TryGetValue(sources[i], out var table) || !table.Importers.IsDefault && answersAll.Contains(sources[i]))
							tables[sources[i]] = Table(modules[sources[i]], owned);
				while (tables.Any(entry => !entry.Value.Importers.IsDefault && answersAll.Contains(entry.Key)));
				return new UnitSurface
				{
					DebugInstrumentation = program.DebugInstrumentation,
					Modules = [.. modules.Select((module, index) => new SurfaceModule(paths[index], module.IsAhk,
						module.Sealed != null && module.Group.Sealed?.Artifact.IsCachedSource != true))],
					Own = [.. owned],
					Tables = new ReadOnlyDictionary<int, SurfaceTable>(tables),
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

			// The importer is an own module that only imports the source by `{ * }`, NoLookup for a nameless import, or
			// AnyName for every other way to reach a source.
			private const int AnyName = -1, NoLookup = -2;

			private SurfaceSource Source(ModuleSource source, int importer = AnyName)
			{
				if (source == null) return SurfaceSource.None;
				if (source.IsAhk && program._ahkModule != null) ahk = AsSource(program._ahkModule);
				return source.Script is { } module ? new(AsSource(module, importer), null) : new(-1, source.BuiltinType);
			}

			private int AsSource(ModuleInfo module, int importer = AnyName)
			{
				var number = Number(module);
				if (isSource.Add(number)) sources.Add(number);
				if (importer == AnyName)
					answersAll.Add(number);
				else if (importer != NoLookup)
				{
					if (!wildcardImporters.TryGetValue(number, out var importers)) wildcardImporters.Add(number, importers = []);
					importers.Add(importer);
				}
				return number;
			}

			// What lowering can ask of an import's source: what its `{ * }` supplies to the importing module, nothing for a
			// nameless import, or any name.
			private static int ImportReach(ImportDirective import, int module)
			{
				if (import.ReExport || import.BindingName != null) return AnyName;
				var items = NamedImports(import.Named).ToList();
				return items.Count == 0 ? NoLookup : items.All(item => item.Name == "*") ? module : AnyName;
			}

			private void Mention(string name)
			{
				if (!string.IsNullOrEmpty(name)) vocabulary.TryAdd(name, name);
			}

			private void GatherVocabulary()
			{
				foreach (var name in FixedNames) Mention(name);
				var parameters = ParameterNames(out var spellings);
				for (var number = 0; number < own.Length; number++)
				{
					var module = own[number];
					foreach (var name in spellings[number])
						if (!parameters.Contains(name)) Mention(name);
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

				// Code that lists names holds each wildcard export's spelling, and C# gets a bridge for every binding. Under a
				// debugger every function's scope lists its names.
				foreach (var module in own)
				{
					if (program.InlineBlocksOf(module).Any())
						foreach (var name in module.Bindings.Keys.Order(StringComparer.OrdinalIgnoreCase))
							Spell(name);
					if (!program.DebugInstrumentation && !EnumeratesNames(program.SiteNodes(module))) continue;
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

			/// <summary>
			/// The names whose every token in the unit is a function's parameter or a reference in its body to one of its own
			/// parameters: lowering finds them in the function's scope before any binding of the module, so no other module's
			/// binding can reach them. A token the walk doesn't account for keeps its name in the vocabulary. The same scan
			/// gives each own module's identifiers and numbers in the order the unit first spells them.
			/// </summary>
			private HashSet<string> ParameterNames(out List<string>[] spellings)
			{
				var tokens = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				var bound = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				var seen = new HashSet<Node>(ReferenceEqualityComparer.Instance);
				spellings = new List<string>[own.Length];
				for (var number = 0; number < own.Length; number++)
				{
					var names = spellings[number] = [];
					foreach (var entry in own[number].Statements)
					{
						if (entry.OpensFile) continue;
						var (start, end, _, _) = entry.Program.Statements[entry.Statement - 1];
						for (var i = start; i < end; i++)
						{
							var token = entry.Program.Tokens[i];
							if (token.Kind is not (Keysharp.Components.Scripting.ScriptTokenKind.Identifier or Keysharp.Components.Scripting.ScriptTokenKind.Number)) continue;
							ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(tokens, token.Text, out var exists);
							if (!exists) names.Add(token.Text);
							if (token.Kind == Keysharp.Components.Scripting.ScriptTokenKind.Identifier) count++;
						}
						foreach (var element in entry.Body) Walk(element, null);
					}
				}
				return new(bound.Where(name => tokens.GetValueOrDefault(name.Key) == name.Value).Select(name => name.Key), StringComparer.OrdinalIgnoreCase);

				// Only the innermost function's parameters count: in a nested function a name its encloser's parameter has
				// can be its own variable or, in a static one, a global.
				void Walk(Node node, List<Param> parameters)
				{
					if (node == null || !seen.Add(node)) return;
					switch (node)
					{
						case FunctionDecl function:
							Function(function.Params, function.Body, function.ArrowBody);
							return;
						case FatArrowExpr arrow:
							Function(arrow.Params, arrow.Body, arrow.BlockBody);
							return;
						case NameExpr name when parameters != null && parameters.Any(parameter => StringComparer.OrdinalIgnoreCase.Equals(parameter.Name, name.Name)):
							CollectionsMarshal.GetValueRefOrAddDefault(bound, name.Name, out _)++;
							return;
						case ClassDecl or DeclStmt { Keyword: "global" }:
							parameters = null;
							break;
					}
					foreach (var child in AstChildren.Of(node)) Walk(child, parameters);
				}

				void Function(List<Param> parameters, Node body, Node arrow)
				{
					foreach (var parameter in parameters)
					{
						if (parameter.Name != null && !parameter.Anonymous)
							CollectionsMarshal.GetValueRefOrAddDefault(bound, parameter.Name, out _)++;
						Walk(parameter.Default, null);
					}
					Walk(body, parameters);
					Walk(arrow, parameters);
				}
			}

			// A scope lists names for a dereference, ListVars, and a callout that can name a nested function (see ClassifyScope).
			private static bool EnumeratesNames(List<Node> nodes)
			{
				bool regex = false, nested = false;
				foreach (var node in nodes)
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
				var nodes = program.SiteNodes(module);
				// Loops rather than LINQ over value types, which a first compile in a process would have to JIT. Sources are numbered
				// as they are met: reopened names first, then imports.
				var reopened = new List<SurfaceImport>();
				foreach (var import in module.ModuleBindings)
					if (program._reopenImports.Contains(import))
						foreach (var (name, alias) in NamedImports(import.Named))
							reopened.Add(new SurfaceImport(alias, Source(program.ImportSource(import)), name));
				var blocks = new List<CSharpDirective>();
				var importList = new List<SurfaceSource>();
				var appAllowed = false;
				foreach (var node in nodes)
					switch (node)
					{
						case CSharpDirective block: blocks.Add(block); break;
						case ImportDirective import: importList.Add(Source(program.ImportSource(import), ImportReach(import, number))); break;
						case DirectiveStmt directive: appAllowed |= string.Equals(directive.Name, "app", StringComparison.OrdinalIgnoreCase); break;
					}

				var bindings = new OrderedDictionary<string, SurfaceBinding>(StringComparer.OrdinalIgnoreCase);
				var named = new OrderedDictionary<string, SurfaceImport>(StringComparer.OrdinalIgnoreCase);
				var others = new List<string>();
				foreach (var (name, target) in module.Bindings)
				{
					var isOwn = module.OwnBindings.ContainsKey(name);
					module.NamedBindings.TryGetValue(name, out var import);
					// A whole module's import in binding order, which its importers can change and which is the order these
					// fields initialize in. Every other binding is sorted, as importers add them in their load order.
					if (import is { Bound.Member: null })
					{
						named.Add(import.Bound.Name, new(import.Bound.Name, Source(import.Bound.Source), import.Bound.Member));
						bindings.Add(name, new(isOwn, Target(target)));
					}
					else if (import != null || isOwn || vocabulary.ContainsKey(name))
						others.Add(name);
				}
				others.Sort(static (x, y) => StringComparer.OrdinalIgnoreCase.Compare(x, y) is var order and not 0 ? order : StringComparer.Ordinal.Compare(x, y));
				foreach (var name in others)
				{
					var target = module.Bindings[name];
					module.NamedBindings.TryGetValue(name, out var import);
					if (import != null)
						named.Add(import.Bound.Name, new(import.Bound.Name, Source(import.Bound.Source), import.Bound.Member));
					var isOwn = module.OwnBindings.ContainsKey(name);
					var spelling = isOwn || import != null ? name : vocabulary[name];
					bindings.Add(spelling, new(isOwn, Target(target)));
				}
				var modes = new ImmutableArray<bool>[module.Statements.Count];
				for (var i = 0; i < modes.Length; i++) modes[i] = module.Statements[i].Modes;
				var exportedVariables = new List<string>();
				foreach (var (name, kind) in module.Exports)
					if (kind == ExportKind.Variable && module.OwnBindings.ContainsKey(name)) exportedVariables.Add(name);

				return new SurfaceOwnModule
				{
					Module = number,
					DeclaredName = module.Enclosing != null && module != module.Group.Root && module.ClassName != module.DeclaredName ? module.DeclaredName : null,
					BackCompat = IsBackCompat(module.Compat ?? module.Group.Root.Compat),
					StatementModes = ImmutableCollectionsMarshal.AsImmutableArray(modes),
					// Only a module with #App is told whether it is the application's, so a file without one is the same unit as the
					// program's file and as an import.
					AppAllowed = program._mainGroup != null && module == program._mainGroup.Root && !program.IsImport && appAllowed,
					Variables = Canonical(module, module.DirectVariables),
					ExportedVariables = Canonical(module, exportedVariables),
					Bindings = new ReadOnlyDictionary<string, SurfaceBinding>(bindings),
					NamedImports = new ReadOnlyDictionary<string, SurfaceImport>(named),
					Imports = [.. importList],
					ReopenedNames = [.. reopened],
					InlineFacts = blocks.Count == 0 ? []
						: [.. blocks.SelectMany(block => InlineDeclarationNodes(program.Parsed(block).Members)).Select(program.InlineFacts)],
					FileName = blocks.Count == 0 ? null : program.ModuleFileName(module),
					BlockSymbols = [.. blocks.Select(block => Symbols(block.Defines ?? program._inlineDefines))],
					Symbols = blocks.Count == 0 ? [] : Symbols(program._inlineDefines),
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

			private SurfaceTable Table(ModuleInfo module, SurfaceOwnModule[] owned)
			{
				var source = new ModuleSource(module);
				var number = numbers[module];
				ImmutableArray<int> importers = answersAll.Contains(number) ? default
					: wildcardImporters.TryGetValue(number, out var found) ? [.. found] : [];
				var names = new OrderedDictionary<string, SurfaceName>(StringComparer.OrdinalIgnoreCase);
				var bindable = program.Bindable(module);
				// A source binds few of the names a large unit mentions, so the smaller set is walked, in vocabulary order.
				var candidates = sortedVocabulary;
				if (bindable != null && bindable.Count < sortedVocabulary.Count)
				{
					candidates = [];
					foreach (var name in bindable)
						if (vocabulary.TryGetValue(name, out var spelling)) candidates.Add(spelling);
					candidates.Sort(StringComparer.OrdinalIgnoreCase);
				}
				foreach (var name in candidates)
				{
					if (bindable?.Contains(name) == false) continue;
					// Of a source only { * } imports reach, a name reaches the unit where one of them supplies it to a module
					// which doesn't decide it first.
					if (!importers.IsDefault && importers.All(importer => owned[importer].DecidesFirst(name))) continue;
					var (target, supplies) = program.Settled(module, name);
					if (supplies || target != null && importers.IsDefault)
						names.Add(name, new(supplies, Target(target)));
				}
				return new(new ReadOnlyDictionary<string, SurfaceName>(names), enumerated.Contains(module)
					? [.. program.ExportNames(source).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)] : default,
					importers);
			}

			// A target is made once, however many bindings and tables of the unit name it.
			private readonly Dictionary<MemberBinding, SurfaceTarget> targets = new(ReferenceEqualityComparer.Instance);

			private SurfaceTarget Target(MemberBinding target) => target == null ? null
				: targets.TryGetValue(target, out var known) ? known : targets[target] = NewTarget(target);

			private SurfaceTarget NewTarget(MemberBinding target)
			{
				// A closed alias to built-in AHK keeps its saved object instead of using this program's custom AHK.
				var frozenAhk = target.ImportedModule?.BuiltinType == typeof(Ahk) && target.Module?.Group.Sealed is { } instance
					&& (!instance.Instance.InheritsAhk || !instance.Artifact.IsRunning && !instance.Artifact.IsCachedSource);
				var importedModule = target.Kind == ExportKind.Module && !frozenAhk ? Source(target.ImportedModule) : SurfaceSource.None;
				if (target.Builtin != null)
					return new(target.Owner, target.Member, target.Storage, target.Kind, target.Name, target.Constant, -1, target.Builtin, false,
						importedModule, null, null);
				var owner = Number(target.Module);
				return new(Local(target.Owner, target.Module), target.Member, target.Storage, target.Kind, Spelling(target.Name, target.Module), target.Constant,
					owner, null, target.Inline, importedModule,
					Function(target), Class(target));
			}

			private bool IsOwn(ModuleInfo module) => numbers.TryGetValue(module, out var number) && number < own.Length;

			// A declaration's spelling is the unit's own tokens, or else only where the unit's code holds it.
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
				return Keywords.MainClassName + "." + paths[Number(owner)] + path[prefix.Length..];
			}

			private SurfaceFunction Function(MemberBinding target)
			{
				if (target.SealedCallable is { } compiled)
				{
					var cachedSource = target.Module.Group.Sealed.Artifact.IsCachedSource;
					return new(Caseless(compiled.NamedParameters?.Select(name => name ?? "")),
						cachedSource && !target.Inline ? target.Member : null, null, !cachedSource);
				}
				if (target.Declaration is FunctionDecl function && !target.Inline)
					return new(Caseless(Parameters(function.Params)), NameMangler.Global(function.Name), IsOwn(target.Module) ? function.Name : null, false);
				return target.InlineDeclaration is MethodDeclarationSyntax method ? new(Caseless(program.InlineParameterNames(method, false)), null, null, false) : null;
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

			private SurfaceClass Compiled(CompiledClass type, string path, ModuleInfo owner)
			{
				var (root, operators) = program.CompiledChain(owner, type);
				return new(Spelling(type.Name, owner), path, type.IsStruct, Caseless(type.Constructor?.NamedParameters?.Select(name => name ?? "")),
					[.. Mentioned(type.NestedClasses, nested => nested.Name)
						.Select(nested => Compiled(nested, path + "." + NameMangler.Escape(nested.TypePath[(nested.TypePath.LastIndexOf('+') + 1)..]), owner))])
					{ Root = root, InheritsOperators = operators };
			}

			private SurfaceClass Inline(TypeDeclarationSyntax type, string path, ModuleInfo owner)
			{
				if (shapes.TryGetValue((type, path), out var known)) return known;
				var facts = program.InlineFacts(type);
				var constructor = program.InlineConstructor(type);
				var shape = new SurfaceClass(Spelling(program.InlineDeclaredName(type, type.Identifier.ValueText), owner), path, facts.StructClass,
					constructor == null ? default : Caseless(program.InlineParameterNames(constructor, true)),
					[.. InlineNested(type.Members).Select(nested => Inline(nested, path + "." + nested.Identifier.Text, owner))]);
				declarations[shape] = type;
				return shapes[(type, path)] = shape;
			}

			private SurfaceClass Script(ClassDecl type, string path, ModuleInfo owner)
			{
				if (shapes.TryGetValue((type, path), out var known)) return known;
				var constructor = type.Methods.FirstOrDefault(method => !method.Static && StringComparer.OrdinalIgnoreCase.Equals(method.Name, "__New"));
				var inline = (type.CSharpBlocks ?? []).SelectMany(block => program.Parsed(block).Members).ToList();
				// The script's nested class comes before one that inline C# adds under the same name.
				var nested = Mentioned(type.Nested, item => item.Name)
					.Select(item => Script(item, path + "." + NameMangler.ClassType(item.Name), owner))
					.Concat(InlineNested(inline).Select(item => Inline(item, path + "." + item.Identifier.Text, owner)));
				var shape = new SurfaceClass(Spelling(type.Name, owner), path, type.IsStruct, constructor == null ? default : Caseless(Parameters(constructor.Params)),
					[.. nested]);
				declarations[shape] = type;
				return shapes[(type, path)] = shape;
			}

			private IEnumerable<T> Mentioned<T>(IEnumerable<T> classes, Func<T, string> name) =>
				classes.Where(item => vocabulary.ContainsKey(name(item))).OrderBy(name, StringComparer.OrdinalIgnoreCase);

			private IEnumerable<TypeDeclarationSyntax> InlineNested(IEnumerable<MemberDeclarationSyntax> members) =>
				Mentioned(members.OfType<TypeDeclarationSyntax>().Where(type => IsScriptVisible(type)
					&& program.InlineFacts(type) is { ScriptClass: true, Hidden: false }),
					type => program.InlineDeclaredName(type, type.Identifier.ValueText));

			private static ImmutableArray<string> Parameters(List<Param> parameters) =>
				parameters.Any(parameter => parameter.Variadic) ? default : [.. parameters.Select(parameter => parameter.Name)];

			// Names bind without case, which the surface leaves out: the link step spells what quotes them.
			private static ImmutableArray<string> Caseless(IEnumerable<string> names) => names is null or ImmutableArray<string> { IsDefault: true }
				? default : [.. names.Select(name => name.ToUpperInvariant())];
		}

		// Each module's nodes in site order, which the surface, the base resolver and lowering all read.
		private readonly Dictionary<ModuleInfo, List<Node>> _siteNodes = new(ReferenceEqualityComparer.Instance);
		private List<Node> SiteNodes(ModuleInfo module) => _siteNodes.TryGetValue(module, out var nodes) ? nodes
			: _siteNodes[module] = SiteOrder(module);

		// A unit addresses a site by its ordinal in this order. The parse numbered each statement's nodes after its own, so a
		// module's are its statements' runs of their programs' site nodes; a declaration a block hoists is in its block's run.
		private static List<Node> SiteOrder(ModuleInfo module)
		{
			var nodes = new List<Node>();
			ProgramNode program = null;
			int end = 0;
			foreach (var entry in module.Statements)
			{
				if (entry.OpensFile) continue;
				if (entry.Program != program) (program, end) = (entry.Program, 0);
				foreach (var statement in entry.Body)
				{
					if (statement.Site < end) continue;
					for (var site = statement.Site; site < statement.SiteEnd; site++) nodes.Add(program.SiteNodes[site]);
					end = statement.SiteEnd;
				}
			}
			return nodes;
		}

		private IEnumerable<CSharpDirective> InlineBlocksOf(ModuleInfo module) =>
			_inlineBlocks?.Where(block => block.Module == module.CodeName).Select(block => block.Dir) ?? [];


		/// <summary>
		/// A class's built-in root and whether it or a base declares an operator, from the bases binding resolved, through
		/// inline C# and compiled classes too. A compiled inline C# class's root is in its image alone, so it is null.
		/// </summary>
		private (Type Root, bool Operators) ClassChain(ClassDecl type, HashSet<ClassDecl> seen = null)
		{
			var operators = false;
			seen ??= new(ReferenceEqualityComparer.Instance);
			for (var current = type; current != null && seen.Add(current);)
			{
				operators |= current.Methods.Any(method => method.IsOperator);
				if (current.Base == null)
					return (current.IsStruct ? typeof(Keysharp.Builtins.Struct) : typeof(Keysharp.Builtins.KeysharpObject), operators);
				var resolved = _classBases.GetValueOrDefault(current);
				if (resolved?.Builtin is { } builtin)
					return (builtin, operators);
				if (resolved?.InlineDeclaration is { } inline)
					return InlineChain(inline, seen) is var (inlineRoot, inlineOperators) ? (inlineRoot, operators || inlineOperators) : default;
				if (resolved is { Decl: null, Module: null, Type: { } path } && CompiledClassAt(path) is var (module, compiled) && compiled != null)
					return CompiledChain(module, compiled) is var (compiledRoot, compiledOperators) ? (compiledRoot, operators || compiledOperators) : default;
				current = resolved?.Decl;
			}
			return (null, operators);
		}

		private (Type Root, bool Operators) InlineChain(TypeDeclarationSyntax type, HashSet<ClassDecl> seen = null)
		{
			if (_inlineFacts == null) BindInlineDeclarationFacts();
			return _inlineRoots.GetValueOrDefault(type) switch
			{
				(_, { } script) => ClassChain(script, seen),
				(var root, _) => (root, false),
			};
		}

		private (Type Root, bool Operators) CompiledChain(ModuleInfo module, CompiledClass type)
		{
			var operators = false;
			// A shared class descriptor can belong to distinct module instances.
			var seen = new HashSet<(ModuleInfo Module, string Path)>();
			for (; type != null && seen.Add((module, type.TypePath));)
			{
				var instance = module.Group.Sealed;
				operators |= instance.Unit.Descriptor.HasOperators;
				switch (type.Base)
				{
					case null:
						return (type.IsInlineCSharp ? null : type.IsStruct ? typeof(Keysharp.Builtins.Struct) : typeof(Keysharp.Builtins.KeysharpObject), operators);
					case { External: { } external }:
						return (external.AssemblyName == typeof(Keysharp.Builtins.Any).Assembly.GetName().FullName
							? typeof(Keysharp.Builtins.Any).Assembly.GetType(external.TypeName) : null, operators);
					case { Script: { } script }:
						module = SealedModuleAt(instance, script.UnitSlot, script.ModuleSlot);
						type = CompiledClassOf(module, script.TypePath);
						break;
					default:
						return (null, operators);
				}
			}
			return (null, operators);
		}

		// A compiled class by its type path below its module class, its nested classes joined by +.
		private static CompiledClass CompiledClassOf(ModuleInfo module, string typePath)
		{
			IEnumerable<CompiledClass> classes = module.Sealed.Names.Select(name => name.Class).Where(type => type != null);
			while (classes.Any())
			{
				if (classes.FirstOrDefault(type => type.TypePath == typePath) is { } found) return found;
				classes = classes.SelectMany(type => type.NestedClasses.IsDefault ? [] : type.NestedClasses);
			}
			return null;
		}

		private ModuleInfo CompiledOwner(string path) => _sealedModules
			.Where(module => path.StartsWith(ModuleOwner(module) + ".", StringComparison.Ordinal))
			.MaxBy(module => module.CodeName.Length)
			?? throw new InvalidOperationException($"No module declares the base '{path}'.");

		/// <summary>
		/// A module's file name, which [CallerFilePath] in its C# gives, as the file system has it: an import's
		/// spelling of it is the request's.
		/// </summary>
		private string ModuleFileName(ModuleInfo module)
		{
			var file = module.Group.Path ?? _scriptPath;
			if (string.IsNullOrEmpty(file) || file == "*") return "*";
			var name = System.IO.Path.GetFileName(file);
			var directory = System.IO.Path.GetDirectoryName(file);
			if (name.Length == 0 || name.AsSpan().IndexOfAny('*', '?') >= 0 || !CompileInputs.FileExists(file)) return name;
			try
			{
				var found = CompileInputs.GetFiles(string.IsNullOrEmpty(directory) ? "." : directory, name);
				return found.Length == 1 ? System.IO.Path.GetFileName(found[0]) : name;
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				return name;
			}
		}

		private (ModuleInfo Module, CompiledClass Class) CompiledClassAt(string path)
		{
			var module = CompiledOwner(path);
			var rest = path[(ModuleOwner(module).Length + 1)..].Split('.').Select(NameMangler.MetadataName);
			return (module, CompiledClassOf(module, string.Join('+', rest)));
		}

		// A conditional method or attribute can name its symbol in another assembly.
		private static ImmutableArray<string> Symbols(IEnumerable<string> defined) =>
			[.. defined.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

		private string _referenceKey;

		private UnitInput CreateUnitInput(ModuleInfo[] own)
		{
			var builder = _surfaceBuilders.GetValueOrDefault(own) ?? new SurfaceBuilder(this, own);
			var surface = builder.Complete();
			List<Node>[] nodes = [.. own.Select(SiteNodes)];
			return new UnitInput
			{
				Own = own,
				SourceKey = SourceKey(own, nodes),
				Surface = surface,
				SurfaceKey = Convert.ToHexString(surface.Hash()),
				Modules = builder.Modules,
				Tops = builder.Tops,
				Nodes = nodes,
			};
		}
	}
}
