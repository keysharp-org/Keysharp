using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>A module as a surface addresses it, by its number there, or a built-in one by its type.</summary>
	internal readonly record struct SurfaceSource(int Module, Type Builtin)
	{
		public static SurfaceSource None => new(-1, null);
		public bool IsNone => Module < 0 && Builtin == null;
	}

	/// <summary>
	/// A module the unit can name. <paramref name="Path"/> is its class path below Program, whose first part names its
	/// top-level class by that class's number in the surface, so neither a file, a load order nor a role is in it.
	/// </summary>
	internal sealed record SurfaceModule(string Path, bool IsAhk, bool IsCompiled);

	/// <summary>
	/// What lowering uses of a function: the parameter names a call is checked against (null when it isn't), the field
	/// holding a script's function and, only within the unit, its spelling.
	/// </summary>
	internal sealed record SurfaceFunction(ImmutableArray<string> Parameters, string Field, string Spelling, bool IsCompiled);

	/// <summary>
	/// What lowering and a declaration stub use of a class: its type, whether it is a struct, the names its constructor is
	/// checked against, those of its nested classes the unit mentions, its built-in root and whether it inherits operators.
	/// The last two follow from class bases, which the surface sets once bases are resolved.
	/// </summary>
	internal sealed record SurfaceClass(string Name, string Type, bool IsStruct, ImmutableArray<string> Constructor, ImmutableArray<SurfaceClass> Nested)
	{
		public Type Root { get; set; }
		public bool InheritsOperators { get; set; }
	}

	/// <summary>
	/// What a name binds. <paramref name="Name"/> is the unit's own spelling of the name, and the declaration's only where the
	/// unit's code holds that: the link step spells the diagnostics that quote a declaration.
	/// </summary>
	internal sealed record SurfaceTarget(string Owner, string Member, ModuleBindingKind Storage, ExportKind Kind, string Name, string Constant,
		int Module, MemberInfo Builtin, bool IsInline, SurfaceSource ImportedModule, SurfaceFunction Function, SurfaceClass Class);

	/// <summary>One name of a source's table: whether a <c>{ * }</c> import of the source supplies it, and what it binds.</summary>
	internal sealed record SurfaceName(bool WildcardSupplies, SurfaceTarget Target);

	/// <summary>
	/// What the unit can bind of one source: an entry for each name in the unit's vocabulary that the source has and, only
	/// where the unit lists names, each name a <c>{ * }</c> import of it supplies. A source the unit reaches only by
	/// <c>{ * }</c> imports has <paramref name="Importers"/>, the own modules importing it so, and entries only for the names
	/// it supplies that one of them doesn't decide first (<see cref="SurfaceOwnModule.DecidesFirst"/>): no other name of it
	/// can reach the unit, so no other may be asked.
	/// </summary>
	internal sealed record SurfaceTable(IReadOnlyDictionary<string, SurfaceName> Names, ImmutableArray<string> Exports, ImmutableArray<int> Importers);

	/// <summary>An import that binds a name, in the order the module's fields initialize.</summary>
	internal sealed record SurfaceImport(string Name, SurfaceSource Source, string Member);

	/// <summary>A name the module's own code can bind, with what it binds, and whether the module declares it.</summary>
	internal sealed record SurfaceBinding(bool IsOwn, SurfaceTarget Target);

	/// <summary>What the compilation that binds inline C# finds of one declaration.</summary>
	internal readonly record struct InlineMemberFacts(string Name = null, bool Exported = false, bool Hidden = false, bool ScriptClass = false,
		bool StructClass = false, bool VoidExpression = false, int NativeImportAttribute = 0, int IteratorCancellationAttribute = 0,
		ImmutableArray<int> NativeMethodAttributes = default);

	/// <summary>One module of the unit: what its lowering needs that its statements don't hold.</summary>
	internal sealed record SurfaceOwnModule
	{
		public int Module { get; init; }
		/// <summary>The name the module is declared by, or null for a file's initial module, which is named by its role.</summary>
		public string DeclaredName { get; init; }
		public bool BackCompat { get; init; }
		/// <summary>
		/// For each statement, whether each callable taking the mode its #Include splice runs in where the statement starts
		/// is in v2.0 mode, which can come from outside its file (see SourceStatement.Modes). Lowering reads them from the
		/// statements: they are here for the key.
		/// </summary>
		public ImmutableArray<ImmutableArray<bool>> StatementModes { get; init; } = [];
		/// <summary>Whether #App may stand at the module's top level: only in the application's initial module.</summary>
		public bool AppAllowed { get; init; }
		public ImmutableArray<string> Variables { get; init; } = [];
		/// <summary>The module's own exported variables.</summary>
		public ImmutableArray<string> ExportedVariables { get; init; } = [];
		public IReadOnlyDictionary<string, SurfaceBinding> Bindings { get; init; } = ImmutableDictionary<string, SurfaceBinding>.Empty;
		public IReadOnlyDictionary<string, SurfaceImport> NamedImports { get; init; } = ImmutableDictionary<string, SurfaceImport>.Empty;
		/// <summary>The source of each import directive, in site order.</summary>
		public ImmutableArray<SurfaceSource> Imports { get; init; } = [];
		/// <summary>The names a reopened compiled module gives these sections, which no directive of theirs imports.</summary>
		public ImmutableArray<SurfaceImport> ReopenedNames { get; init; } = [];
		/// <summary>The facts of each declaration of the module's inline C#, in the order they are bound.</summary>
		public ImmutableArray<InlineMemberFacts> InlineFacts { get; init; } = [];
		/// <summary>The symbols defined where each #CSharp block was parsed, in site order.</summary>
		public ImmutableArray<ImmutableArray<string>> BlockSymbols { get; init; } = [];
		/// <summary>The program's effective symbols for Roslyn emission of this module's inline C#.</summary>
		public ImmutableArray<string> Symbols { get; init; } = [];
		/// <summary>The module's file name where it has inline C#, which [CallerFilePath] gives, or null.</summary>
		public string FileName { get; init; }

		/// <summary>Whether no <c>{ * }</c> import can supply the name to the module, as lowering's CanWildcardImport has it.</summary>
		public bool DecidesFirst(string name) => name.StartsWith('_') || Bindings.TryGetValue(name, out var binding) && binding.IsOwn
			|| NamedImports.ContainsKey(name) || ReopenedNames.Any(import => StringComparer.OrdinalIgnoreCase.Equals(import.Name, name));
	}

	/// <summary>
	/// All that lowering one unit can read beside its modules' statements: what the unit can bind of other files and what
	/// the program decides about its modules. A unit's key holds <see cref="Hash"/>, the SHA-256 of its canonical bytes.
	/// </summary>
	internal sealed record UnitSurface
	{
		private HashSet<string> vocabulary, ahkBound;
		public bool DebugInstrumentation { get; init; }
		/// <summary>Every module the unit can name, the unit's own first, in the order it declares them.</summary>
		public ImmutableArray<SurfaceModule> Modules { get; init; } = [];
		public ImmutableArray<SurfaceOwnModule> Own { get; init; } = [];
		public IReadOnlyDictionary<int, SurfaceTable> Tables { get; init; } = ImmutableDictionary<int, SurfaceTable>.Empty;
		/// <summary>The custom AHK module, where the unit reaches it or a name it supplies, or -1.</summary>
		public int Ahk { get; init; } = -1;
		/// <summary>The names of the vocabulary that the custom AHK module binds, which every module falls back to.</summary>
		public ImmutableArray<string> AhkNames { get; init; } = [];
		/// <summary>The names the unit mentions, in its own spelling. Lowering looks up no other name.</summary>
		public ImmutableArray<string> Vocabulary { get; init; } = [];
		// Lowering reads none of the rest, which is what emission compiles against.
		/// <summary>The image hashes of the compiled units the unit's classes inherit from, with their dependencies'.</summary>
		public ImmutableArray<string> CompiledBases { get; init; } = [];
		/// <summary>The package and framework references of the unit's inline C# by their content, or null without any.</summary>
		public string References { get; init; }

		// Hashed as it is written: gathering a large surface's bytes first costs more than encoding it.
		public byte[] Hash()
		{
			using var sha = System.Security.Cryptography.SHA256.Create();
			using (var hashing = new System.Security.Cryptography.CryptoStream(Stream.Null, sha, System.Security.Cryptography.CryptoStreamMode.Write))
			using (var stream = new BufferedStream(hashing, 1 << 16))
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				var output = new SurfaceWriter(writer);
				writer.Write(DebugInstrumentation);
				output.List(Modules, output.Module);
				output.List(Own, output.OwnModule);
				output.Map(Tables, output.Table);
				writer.Write(Ahk);
				output.List(AhkNames, output.Text);
				output.List(Vocabulary, output.Text);
				output.List(CompiledBases, output.Text);
				output.Text(References);
			}
			return sha.Hash;
		}

		public int TopOf(int module) => LoweringSyntax.TopModuleNumber(Modules[module].Path);

		/// <summary>The local name under which a top-level class imports another module class, or null.</summary>
		public string ImportName(int top, int target)
		{
			foreach (var own in Own)
				if (TopOf(own.Module) == top)
					foreach (var import in own.NamedImports.Values)
						if (import.Member == null && import.Source.Module >= 0 && TopOf(import.Source.Module) == target)
							return import.Name;
			return null;
		}

		public SurfaceName Find(int module, string name)
		{
			var table = TableOf(module);
			if (table.Names.TryGetValue(name, out var found)) return found;
			RequireMentioned(name);
			if (!table.Importers.IsDefault)
				throw new InvalidOperationException($"Lowering looked up '{name}' in module {Modules[module].Path}, which the unit reaches only by {{ * }} imports.");
			return null;
		}

		public bool Supplies(int module, string name)
		{
			var table = TableOf(module);
			if (table.Names.TryGetValue(name, out var found)) return found.WildcardSupplies;
			RequireMentioned(name);
			if (!table.Importers.IsDefault && table.Importers.All(importer => Own[importer].DecidesFirst(name)))
				throw new InvalidOperationException($"Lowering asked whether module {Modules[module].Path} supplies '{name}', which each module importing it decides first.");
			return false;
		}

		private SurfaceTable TableOf(int module) => Tables.TryGetValue(module, out var table) ? table
			: throw new InvalidOperationException($"The surface has no table for module {Modules[module].Path}.");

		public IReadOnlyList<string> Exports(int module) => Tables.TryGetValue(module, out var table) && !table.Exports.IsDefault ? table.Exports
			: throw new InvalidOperationException($"The surface doesn't list the exports of module {Modules[module].Path}.");

		public bool IsBoundInAhk(string name)
		{
			if ((ahkBound ??= new(AhkNames, StringComparer.OrdinalIgnoreCase)).Contains(name)) return true;
			if (Ahk >= 0) RequireMentioned(name);
			return false;
		}

		// A lookup outside the keyed vocabulary must fail rather than produce code whose inputs its key omits.
		public void RequireMentioned(string name)
		{
			if (!(vocabulary ??= new(Vocabulary, StringComparer.OrdinalIgnoreCase)).Contains(name))
				throw new InvalidOperationException($"Lowering looked up '{name}', which is not in the unit's surface.");
		}

		// A built-in member is named as this build has it: the catalogue is part of the build.
		private enum MemberForm : byte { None, Type, Method, Property }

		private sealed class SurfaceWriter(BinaryWriter writer)
		{
			public void List<T>(ImmutableArray<T> items, Action<T> write) => CompiledUnitFormat.WriteImmutable(writer, items, (_, item) => write(item));

			public void Map<TKey, T>(IReadOnlyDictionary<TKey, T> items, Action<TKey, T> write)
			{
				writer.Write(items.Count);
				foreach (var (key, item) in items) write(key, item);
			}

			public void Text(string text) => CompiledUnitFormat.WriteText(writer, text);

			public void Source(SurfaceSource source)
			{
				writer.Write(source.Module);
				Member(source.Builtin);
			}

			public void Member(MemberInfo member)
			{
				switch (member)
				{
					case null:
						writer.Write((byte)MemberForm.None);
						break;
					case Type type:
						writer.Write((byte)MemberForm.Type);
						Text(type.AssemblyQualifiedName);
						break;
					case MethodInfo method:
						writer.Write((byte)MemberForm.Method);
						Text(method.DeclaringType.AssemblyQualifiedName);
						writer.Write(method.MetadataToken);
						break;
					case PropertyInfo property:
						writer.Write((byte)MemberForm.Property);
						Text(property.DeclaringType.AssemblyQualifiedName);
						Text(property.Name);
						break;
					default:
						throw new InvalidOperationException($"A surface cannot name the member {member.Name}.");
				}
			}

			public void Module(SurfaceModule module)
			{
				Text(module.Path);
				writer.Write(module.IsAhk);
				writer.Write(module.IsCompiled);
			}

			private void Function(SurfaceFunction function)
			{
				writer.Write(function != null);
				if (function == null) return;
				List(function.Parameters, Text);
				Text(function.Field);
				Text(function.Spelling);
				writer.Write(function.IsCompiled);
			}

			private void Class(SurfaceClass type)
			{
				writer.Write(type != null);
				if (type == null) return;
				Text(type.Name);
				Text(type.Type);
				writer.Write(type.IsStruct);
				List(type.Constructor, Text);
				Member(type.Root);
				writer.Write(type.InheritsOperators);
				List(type.Nested, Class);
			}

			private void Target(SurfaceTarget target)
			{
				writer.Write(target != null);
				if (target == null) return;
				Text(target.Owner);
				Text(target.Member);
				writer.Write((int)target.Storage);
				writer.Write((byte)target.Kind);
				Text(target.Name);
				Text(target.Constant);
				writer.Write(target.Module);
				Member(target.Builtin);
				writer.Write(target.IsInline);
				Source(target.ImportedModule);
				Function(target.Function);
				Class(target.Class);
			}

			public void Table(int module, SurfaceTable table)
			{
				writer.Write(module);
				Map(table.Names, (name, binding) =>
				{
					Text(name);
					writer.Write(binding.WildcardSupplies);
					Target(binding.Target);
				});
				List(table.Exports, Text);
				List(table.Importers, writer.Write);
			}

			private void Import(SurfaceImport import)
			{
				Text(import.Name);
				Source(import.Source);
				Text(import.Member);
			}

			public void OwnModule(SurfaceOwnModule module)
			{
				writer.Write(module.Module);
				Text(module.DeclaredName);
				writer.Write(module.BackCompat);
				List(module.StatementModes, modes => List(modes, writer.Write));
				writer.Write(module.AppAllowed);
				List(module.Variables, Text);
				List(module.ExportedVariables, Text);
				Map(module.Bindings, (name, binding) =>
				{
					Text(name);
					writer.Write(binding.IsOwn);
					Target(binding.Target);
				});
				Map(module.NamedImports, (_, import) => Import(import));
				List(module.Imports, Source);
				List(module.ReopenedNames, Import);
				List(module.InlineFacts, facts =>
				{
					Text(facts.Name);
					writer.Write(facts.Exported);
					writer.Write(facts.Hidden);
					writer.Write(facts.ScriptClass);
					writer.Write(facts.StructClass);
					writer.Write(facts.VoidExpression);
					writer.Write(facts.NativeImportAttribute);
					writer.Write(facts.IteratorCancellationAttribute);
					List(facts.NativeMethodAttributes, attribute => writer.Write(attribute));
				});
				List(module.BlockSymbols, symbols => List(symbols, Text));
				List(module.Symbols, Text);
				Text(module.FileName);
			}
		}
	}

	/// <summary>What a module's name binds, as an export.</summary>
	internal enum ExportKind : byte { Function, Variable, Type, Module }
}
