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
	/// checked against, its built-in root, whether it inherits operators and those of its nested classes the unit mentions.
	/// </summary>
	internal sealed record SurfaceClass(string Name, string Type, bool IsStruct, ImmutableArray<string> Constructor, Type Root,
		bool InheritsOperators, ImmutableArray<SurfaceClass> Nested);

	/// <summary>
	/// What a name binds. <paramref name="Name"/> is the unit's own spelling of the name, and the declaration's only where the
	/// unit's code holds that (D16): the link step spells the diagnostics that quote a declaration.
	/// </summary>
	internal sealed record SurfaceTarget(string Owner, string Member, ModuleBindingKind Storage, ExportK Kind, string Name, string Constant,
		int Module, MemberInfo Builtin, bool IsInline, SurfaceSource ImportedModule, SurfaceFunction Function, SurfaceClass Class);

	/// <summary>One name of a source's table: whether a <c>{ * }</c> import of the source supplies it, and what it binds.</summary>
	internal sealed record SurfaceName(string Name, bool WildcardSupplies, SurfaceTarget Target);

	/// <summary>
	/// What the unit can bind of one source: an entry for each name in the unit's vocabulary that the source has and, only
	/// where the unit lists names, each name a <c>{ * }</c> import of it supplies. A source the unit reaches only by
	/// <c>{ * }</c> imports has <paramref name="Importers"/>, the own modules importing it so, and entries only for the names
	/// it supplies that one of them doesn't decide first (<see cref="SurfaceOwnModule.DecidesFirst"/>): no other name of it
	/// can reach the unit, so no other may be asked.
	/// </summary>
	internal sealed record SurfaceTable(int Module, ImmutableArray<SurfaceName> Names, ImmutableArray<string> Exports, ImmutableArray<int> Importers);

	/// <summary>An import that binds a name, in the order the module's fields initialize.</summary>
	internal sealed record SurfaceImport(string Name, SurfaceSource Source, string Member, bool ReExports);

	/// <summary>A name the module's own code can bind, with what it binds, and whether the module declares it.</summary>
	internal sealed record SurfaceBinding(string Name, bool IsOwn, SurfaceTarget Target);

	/// <summary>What the compilation that binds inline C# finds of one declaration.</summary>
	internal readonly record struct InlineMemberFacts(string Name = null, bool Exported = false, bool Hidden = false, bool ScriptClass = false,
		bool StructClass = false);

	/// <summary>One module of the unit: what its lowering needs that its token stream doesn't hold.</summary>
	internal sealed record SurfaceOwnModule
	{
		public int Module { get; init; }
		/// <summary>The name the module is declared by, or null for a file's initial module, which is named by its role.</summary>
		public string DeclaredName { get; init; }
		public bool BackCompat { get; init; }
		/// <summary>
		/// For each statement of the token stream, whether each #Include splice open where it starts is in v2.0 mode, which
		/// can come from outside the stream (see Parser.OpenSplices).
		/// </summary>
		public ImmutableArray<ImmutableArray<bool>> StatementModes { get; init; } = [];
		/// <summary>Whether #App may stand at the module's top level: only in the application's initial module.</summary>
		public bool AppAllowed { get; init; }
		public ImmutableArray<string> Variables { get; init; } = [];
		/// <summary>The module's own exported variables.</summary>
		public ImmutableArray<string> ExportedVariables { get; init; } = [];
		public ImmutableArray<SurfaceBinding> Bindings { get; init; } = [];
		public ImmutableArray<SurfaceImport> NamedImports { get; init; } = [];
		/// <summary>The source of each import directive, in site order.</summary>
		public ImmutableArray<SurfaceSource> Imports { get; init; } = [];
		/// <summary>The names a reopened compiled module gives these sections, which no directive of theirs imports.</summary>
		public ImmutableArray<SurfaceImport> ReopenedNames { get; init; } = [];
		/// <summary>The facts of each declaration of the module's inline C#, in the order they are bound.</summary>
		public ImmutableArray<InlineMemberFacts> InlineFacts { get; init; } = [];
		/// <summary>For each #CSharp block in site order, the defined symbols its text names.</summary>
		public ImmutableArray<ImmutableArray<string>> BlockSymbols { get; init; } = [];
		/// <summary>The program's symbols that the module's C# names, with DEBUG and TRACE, each only where defined.</summary>
		public ImmutableArray<string> Symbols { get; init; } = [];
		/// <summary>The module's file name where it has inline C#, which [CallerFilePath] gives, or null.</summary>
		public string FileName { get; init; }

		/// <summary>The names the module binds before a <c>{ * }</c> import could: its own and those it imports by name.</summary>
		public HashSet<string> DecidedNames()
		{
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var binding in Bindings)
				if (binding.IsOwn) names.Add(binding.Name);
			foreach (var import in NamedImports) names.Add(import.Name);
			foreach (var import in ReopenedNames) names.Add(import.Name);
			return names;
		}

		/// <summary>Whether no <c>{ * }</c> import can supply the name to the module, as lowering's CanWildcardImport has it.</summary>
		public static bool DecidesFirst(HashSet<string> decided, string name) => name.StartsWith('_') || decided.Contains(name);
	}

	/// <summary>
	/// All that lowering one unit can read beside its modules' token streams: what the unit can bind of other files and
	/// what the program decides about its modules. Lowering gets it decoded from <see cref="Encode"/>'s canonical bytes, so
	/// it can read nothing that those bytes don't hold.
	/// </summary>
	internal sealed record UnitSurface
	{
		/// <summary>Every module the unit can name, the unit's own first, in the order it declares them.</summary>
		public ImmutableArray<SurfaceModule> Modules { get; init; } = [];
		public ImmutableArray<SurfaceOwnModule> Own { get; init; } = [];
		public ImmutableArray<SurfaceTable> Tables { get; init; } = [];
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

		public byte[] Encode()
		{
			using var stream = new MemoryStream();
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				var output = new SurfaceWriter(writer);
				output.List(Modules, output.Module);
				output.List(Own, output.OwnModule);
				output.List(Tables, output.Table);
				writer.Write(Ahk);
				output.List(AhkNames, output.Text);
				output.List(Vocabulary, output.Text);
				output.List(CompiledBases, output.Text);
				output.Text(References);
			}
			return stream.ToArray();
		}

		public static UnitSurface Decode(byte[] bytes)
		{
			using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
			var input = new SurfaceReader(reader);
			var surface = new UnitSurface
			{
				Modules = input.List(input.Module),
				Own = input.List(input.OwnModule),
				Tables = input.List(input.Table),
				Ahk = reader.ReadInt32(),
				AhkNames = input.List(input.Text),
				Vocabulary = input.List(input.Text),
				CompiledBases = input.List(input.Text),
				References = input.Text(),
			};
			return reader.BaseStream.Position == reader.BaseStream.Length ? surface
				: throw new InvalidDataException("A unit surface has trailing bytes.");
		}

		// A built-in member is named as this build has it: the catalogue is part of the build.
		private enum MemberForm : byte { None, Type, Method, Property }

		private sealed class SurfaceWriter(BinaryWriter writer)
		{
			public void List<T>(ImmutableArray<T> items, Action<T> write)
			{
				writer.Write7BitEncodedInt(items.IsDefault ? 0 : items.Length + 1);
				if (items.IsDefault) return;
				foreach (var item in items) write(item);
			}

			public void Text(string text)
			{
				writer.Write(text != null);
				if (text != null) writer.Write(text);
			}

			public void Flag(bool value) => writer.Write(value);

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
						writer.Write(type.AssemblyQualifiedName);
						break;
					case MethodInfo method:
						writer.Write((byte)MemberForm.Method);
						writer.Write(method.DeclaringType.AssemblyQualifiedName);
						writer.Write(method.MetadataToken);
						break;
					case PropertyInfo property:
						writer.Write((byte)MemberForm.Property);
						writer.Write(property.DeclaringType.AssemblyQualifiedName);
						writer.Write(property.Name);
						break;
					default:
						throw new InvalidOperationException($"A surface cannot name the member {member.Name}.");
				}
			}

			public void Module(SurfaceModule module)
			{
				writer.Write(module.Path);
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

			public void Table(SurfaceTable table)
			{
				writer.Write(table.Module);
				List(table.Names, name =>
				{
					writer.Write(name.Name);
					writer.Write(name.WildcardSupplies);
					Target(name.Target);
				});
				List(table.Exports, Text);
				List(table.Importers, writer.Write);
			}

			private void Import(SurfaceImport import)
			{
				writer.Write(import.Name);
				Source(import.Source);
				Text(import.Member);
				writer.Write(import.ReExports);
			}

			public void OwnModule(SurfaceOwnModule module)
			{
				writer.Write(module.Module);
				Text(module.DeclaredName);
				writer.Write(module.BackCompat);
				List(module.StatementModes, modes => List(modes, Flag));
				writer.Write(module.AppAllowed);
				List(module.Variables, Text);
				List(module.ExportedVariables, Text);
				List(module.Bindings, binding =>
				{
					writer.Write(binding.Name);
					writer.Write(binding.IsOwn);
					Target(binding.Target);
				});
				List(module.NamedImports, Import);
				List(module.Imports, Source);
				List(module.ReopenedNames, Import);
				List(module.InlineFacts, facts =>
				{
					Text(facts.Name);
					writer.Write(facts.Exported);
					writer.Write(facts.Hidden);
					writer.Write(facts.ScriptClass);
					writer.Write(facts.StructClass);
				});
				List(module.BlockSymbols, symbols => List(symbols, Text));
				List(module.Symbols, Text);
				Text(module.FileName);
			}
		}

		private sealed class SurfaceReader(BinaryReader reader)
		{
			// Resolving a type by its assembly-qualified name loads its assembly by name each time, and every surface names
			// built-in members: the build is fixed for the process, so each name is resolved once.
			private static readonly ConcurrentDictionary<string, Type> types = new(StringComparer.Ordinal);

			public ImmutableArray<T> List<T>(Func<T> read)
			{
				var count = reader.Read7BitEncodedInt() - 1;
				if (count < 0) return default;
				var items = ImmutableArray.CreateBuilder<T>(count);
				for (var i = 0; i < count; i++) items.Add(read());
				return items.MoveToImmutable();
			}

			public string Text() => reader.ReadBoolean() ? reader.ReadString() : null;

			public SurfaceSource Source() => new(reader.ReadInt32(), (Type)Member());

			public MemberInfo Member()
			{
				var form = (MemberForm)reader.ReadByte();
				if (form == MemberForm.None) return null;
				var type = types.GetOrAdd(reader.ReadString(), static name => Type.GetType(name, throwOnError: true));
				if (form == MemberForm.Type) return type;
				if (form == MemberForm.Property)
					return type.GetProperty(reader.ReadString(), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
						?? throw new InvalidDataException("A unit surface names a property this build doesn't have.");
				var method = type.Module.ResolveMethod(reader.ReadInt32()) as MethodInfo
					?? throw new InvalidDataException("A unit surface names a method this build doesn't have.");
				return method;
			}

			public SurfaceModule Module() => new(reader.ReadString(), reader.ReadBoolean(), reader.ReadBoolean());

			private SurfaceFunction Function() => !reader.ReadBoolean() ? null : new(List(Text), Text(), Text(), reader.ReadBoolean());

			private SurfaceClass Class() => !reader.ReadBoolean() ? null
				: new(Text(), Text(), reader.ReadBoolean(), List(Text), (Type)Member(), reader.ReadBoolean(), List(Class));

			private SurfaceTarget Target() => !reader.ReadBoolean() ? null
				: new(Text(), Text(), (ModuleBindingKind)reader.ReadInt32(), (ExportK)reader.ReadByte(), Text(), Text(), reader.ReadInt32(),
					Member(), reader.ReadBoolean(), Source(), Function(), Class());

			public SurfaceTable Table() => new(reader.ReadInt32(),
				List(() => new SurfaceName(reader.ReadString(), reader.ReadBoolean(), Target())), List(Text), List(reader.ReadInt32));

			private SurfaceImport Import() => new(reader.ReadString(), Source(), Text(), reader.ReadBoolean());

			public SurfaceOwnModule OwnModule() => new()
			{
				Module = reader.ReadInt32(),
				DeclaredName = Text(),
				BackCompat = reader.ReadBoolean(),
				StatementModes = List(() => List(reader.ReadBoolean)),
				AppAllowed = reader.ReadBoolean(),
				Variables = List(Text),
				ExportedVariables = List(Text),
				Bindings = List(() => new SurfaceBinding(reader.ReadString(), reader.ReadBoolean(), Target())),
				NamedImports = List(Import),
				Imports = List(Source),
				ReopenedNames = List(Import),
				InlineFacts = List(() => new InlineMemberFacts(Text(), reader.ReadBoolean(), reader.ReadBoolean(), reader.ReadBoolean(), reader.ReadBoolean())),
				BlockSymbols = List(() => List(Text)),
				Symbols = List(Text),
				FileName = Text(),
			};
		}
	}

	/// <summary>What a module's name binds, as an export.</summary>
	internal enum ExportK : byte { Function, Variable, Type, Module }
}
