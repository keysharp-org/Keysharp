using Keysharp.Compilation.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	/// <summary>
	/// Places the request's units once its files' inputs to lowering and its plan are known, and returns, for each input by its
	/// index, the lowering of the entry kept under its unit's key, which is then neither lowered nor emitted (D10). A unit is
	/// taken whole, with every file it covers.
	/// </summary>
	private static IReadOnlyDictionary<int, LoweredUnit> FindKeptUnits(ScriptCompilationResult compilation, Lowerer lowerer, string applicationName)
	{
		compilation.UnitPlan = lowerer.UnitPlan;
		compilation.LoweringInputs = lowerer.LoweringInputs;
		var links = compilation.Links = PlanLinks(compilation, applicationName);
		var kept = new Dictionary<int, LoweredUnit>();
		if (!compilation.ReusesUnits) return kept;
		var plan = compilation.UnitPlan;
		var inputs = compilation.LoweringInputs;
		var inputIndexes = new Dictionary<string, int>(inputs.Count, StringComparer.Ordinal);
		for (var index = 0; index < inputs.Count; index++)
			inputIndexes[inputs[index].Root] = index;
		var units = new List<PlannedUnit>();
		var unitFiles = new List<int[]>();
		for (var position = plan.Sealed.Length; position < links.Units.Length; position++)
		{
			var unit = links.Units[position];
			if (unit.IsProgram) continue;
			var files = new int[unit.Groups.Length];
			var complete = true;
			for (var i = 0; i < files.Length && complete; i++)
				complete = inputIndexes.TryGetValue(plan.Groups[unit.Groups[i]].Root, out files[i]);
			if (!complete) continue;
			units.Add(unit);
			unitFiles.Add(files);
		}
		// A lookup waits mostly on the file system, as a miss does as long as a hit, so the units are looked up in parallel.
		var entries = new UnitEntry[units.Count];
		Parallel.For(0, units.Count, index =>
		{
			var files = unitFiles[index];
			var counts = new int[files.Length];
			for (var i = 0; i < files.Length; i++) counts[i] = inputs[files[i]].Streams.Count;
			entries[index] = CompiledStore.Read(units[index].Key) is { } content ? UnitEntry.Decode(content, counts) : null;
		});
		for (var index = 0; index < units.Count; index++)
		{
			if (entries[index] is not { } entry) continue;
			units[index].Entry = entry;
			for (var i = 0; i < unitFiles[index].Length; i++)
				kept[unitFiles[index][i]] = entry.Files[i];
		}
		return kept;
	}

	private static string build;

	/// <summary>The build's part of every unit's key. A test sets another, as an update of Keysharp would give.</summary>
	internal static string Build
	{
		get => build ??= BuildKey();
		set => build = value;
	}

	// A file kept code may name on disk. A script read from a named pipe is text without one, which can hold secrets.
	private static bool IsFile(string path) => path != null && !path.IsNamedPipe();

	// What makes up the build, which every unit's key holds: Core fixes the runtime the code calls, the parser, compiler and
	// Roslyn the code emitted, the framework and the runtime's libraries what it compiles against, and the platform which
	// Core it is. An operating system's version is no part of it, so its updates keep the cache (D16).
	private static string BuildKey()
	{
		using var key = new UnitKeyWriter();
		key.Add(CompiledUnitFormat.Version.ToString(CultureInfo.InvariantCulture));
		key.Add(typeof(CompiledUnitFormat).Module.ModuleVersionId.ToString());
		key.Add(typeof(Keysharp.Parsing.Syntax.Parser).Module.ModuleVersionId.ToString());
		key.Add(typeof(CompilerHelper).Module.ModuleVersionId.ToString());
		key.Add(typeof(Microsoft.CodeAnalysis.Compilation).Module.ModuleVersionId.ToString());
		key.Add(typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Module.ModuleVersionId.ToString());
		key.Add(typeof(object).Module.ModuleVersionId.ToString());
		key.Add(OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "other");
		// What a unit without inline C# compiles against, by the metadata compiled against, as a reference of inline C# is.
		key.Add(ReferenceKey(CompilationReferences(AppContext.BaseDirectory, false)));
		return key.Finish();
	}

	/// <summary>
	/// What an entry of the store holds for one unit beside its key: its image, the lowering of each of its files without
	/// code, which the link step takes as a fresh lowering's (warnings, effects, sites and scopes), and for inline C# the
	/// shapes its compilation gave its declarations and Roslyn's warnings. It holds no path and no source text.
	/// </summary>
	internal sealed class UnitEntry(byte[] image, LoweredUnit[] files, ImmutableArray<CompiledModuleInterface> inlineInterfaces, string[] inlineWarnings)
	{
		// An entry starts with its image, which a launch record reads alone (CompiledStore.ReadUnitImage).
		private const int Version = CompiledStore.UnitEntryVersion;
		internal byte[] Image { get; } = image;
		internal LoweredUnit[] Files { get; } = files;
		internal string[] InlineWarnings { get; } = inlineWarnings;

		/// <summary>
		/// The interfaces of this program's modules with the shapes inline C# gives the names they declare, which a compilation
		/// gave when the entry was kept: those are their own text's, which the key holds.
		/// </summary>
		internal ImmutableArray<CompiledModuleInterface> CompleteInterfaces(ImmutableArray<CompiledModuleInterface> modules)
		{
			if (inlineInterfaces.IsDefaultOrEmpty) return modules;
			var kept = inlineInterfaces.ToDictionary(module => module.Address.ModuleSlot);
			return [.. modules.Select(module => module with { Names = [.. module.Names.Select(name =>
			{
				if (name.Callable == null && name.Class == null || name.Target.Script is not { UnitSlot: -1 }) return name;
				var shaped = kept[module.Address.ModuleSlot].Names.First(candidate => candidate.Name == name.Name);
				return name with { Callable = shaped.Callable, Class = shaped.Class };
			})] })];
		}

		internal byte[] Encode()
		{
			using var stream = new MemoryStream();
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				writer.Write(Version);
				writer.Write(Image.Length);
				writer.Write(Image);
				writer.Write(Files.Length);
				foreach (var file in Files) WriteLowered(writer, file);
				var interfaces = inlineInterfaces.IsDefaultOrEmpty ? [] : CompiledUnitFormat.WriteModules(inlineInterfaces);
				writer.Write(interfaces.Length);
				writer.Write(interfaces);
				Strings(writer, InlineWarnings);
			}
			return stream.ToArray();
		}

		/// <summary>The entry in <paramref name="content"/> when it is whole and holds one file of each module count of
		/// <paramref name="modules"/>, or null.</summary>
		internal static UnitEntry Decode(byte[] content, int[] modules)
		{
			try
			{
				using var reader = new BinaryReader(new MemoryStream(content, writable: false), Encoding.UTF8);
				if (reader.ReadInt32() != Version) return null;
				var image = reader.ReadBytes(reader.ReadInt32());
				var files = new LoweredUnit[reader.ReadInt32()];
				if (files.Length != modules.Length) return null;
				for (var i = 0; i < files.Length; i++)
					if ((files[i] = ReadLowered(reader)).Modules.Length != modules[i]) return null;
				var interfaces = reader.ReadBytes(reader.ReadInt32());
				var entry = new UnitEntry(image, files, interfaces.Length == 0 ? []
					: CompiledUnitFormat.ReadModules(interfaces), Strings(reader));
				return reader.BaseStream.Position == reader.BaseStream.Length && image.Length != 0 ? entry : null;
			}
			catch (Exception error) when (error is EndOfStreamException or IOException or ArgumentException or InvalidDataException
				or NotSupportedException or OverflowException or TypeLoadException or FileLoadException)
			{
				return null;
			}
		}

		private static void WriteLowered(BinaryWriter writer, LoweredUnit unit)
		{
			writer.Write(unit.Modules.Length);
			foreach (var module in unit.Modules)
			{
				if (module.Diagnostics.Count != 0 || module.InlineDiagnostics.Count != 0)
					throw new InvalidOperationException("A unit with errors is never kept.");
				writer.Write(module.SiteShape);
				writer.Write(module.HasStartup);
				writer.Write(module.IsPersistent);
				writer.Write(module.SetsErrorStdOut);
				writer.Write(module.Warnings.Count);
				foreach (var warning in module.Warnings)
				{
					writer.Write((byte)warning.Kind);
					writer.Write(warning.Message);
					Site(writer, warning.Site);
				}
				Strings(writer, module.DirectiveWarnings);
				Strings(writer, [.. module.Experimental.Select(type => type.AssemblyQualifiedName)]);
				writer.Write(module.DllLoads.Count);
				foreach (var load in module.DllLoads)
				{
					writer.Write(load.Path);
					writer.Write(load.IgnoreMissing);
					Site(writer, load.Site);
				}
				// A declaration is code, which a kept unit's image holds: what the schedule reads of an operator class is kept.
				writer.Write(module.Operators.Count);
				foreach (var entry in module.Operators)
				{
					Site(writer, entry.Class);
					writer.Write(entry.Declares);
				}
				Strings(writer, [.. module.Components]);
				Strings(writer, [.. module.Providers]);
			}
			writer.Write(unit.Scopes.Count);
			var tops = new List<int>(unit.Scopes.Keys);
			tops.Sort();
			foreach (var top in tops)
			{
				var scope = unit.Scopes[top];
				writer.Write(top);
				writer.Write(scope.Sites.Count);
				foreach (var site in scope.Sites) Site(writer, site);
				writer.Write(scope.Aliases.Count);
				foreach (var alias in scope.Aliases) writer.Write(alias);
			}
		}

		private static LoweredUnit ReadLowered(BinaryReader reader)
		{
			var modules = new LoweredModule[Count(reader)];
			for (var i = 0; i < modules.Length; i++)
			{
				var module = modules[i] = new LoweredModule
				{
					SiteShape = reader.ReadUInt64(),
					HasStartup = reader.ReadBoolean(),
					IsPersistent = reader.ReadBoolean(),
					SetsErrorStdOut = reader.ReadBoolean(),
				};
				for (var count = Count(reader); count > 0; count--)
				{
					var kind = reader.ReadByte();
					if (!Enum.IsDefined((WarningKind)kind)) throw new InvalidDataException("Unknown warning kind.");
					module.Warnings.Add(new((WarningKind)kind, reader.ReadString(), Site(reader)));
				}
				module.DirectiveWarnings.AddRange(Strings(reader));
				foreach (var name in Strings(reader))
					module.Experimental.Add(Type.GetType(name, throwOnError: true));
				for (var count = Count(reader); count > 0; count--)
					module.DllLoads.Add(new(reader.ReadString(), reader.ReadBoolean(), Site(reader)));
				for (var count = Count(reader); count > 0; count--)
					module.Operators.Add(new(Site(reader), null, reader.ReadBoolean()));
				module.Components.UnionWith(Strings(reader));
				module.Providers.UnionWith(Strings(reader));
			}
			var scopes = new Dictionary<int, CodeScope>();
			for (var count = Count(reader); count > 0; count--)
			{
				var scope = new CodeScope();
				scopes.Add(reader.ReadInt32(), scope);
				for (var sites = Count(reader); sites > 0; sites--) _ = scope.SiteIndex(Site(reader));
				for (var aliases = Count(reader); aliases > 0; aliases--) _ = scope.AliasIndex(reader.ReadInt32());
			}
			return new(modules, scopes);
		}

		private static int Count(BinaryReader reader) => reader.ReadInt32() is var count and >= 0 ? count : throw new InvalidDataException("A negative count.");

		private static void Site(BinaryWriter writer, UnitSite site)
		{
			writer.Write(site.Module);
			writer.Write(site.Ordinal);
		}

		private static UnitSite Site(BinaryReader reader) => new(reader.ReadInt32(), reader.ReadInt32());

		private static void Strings(BinaryWriter writer, IReadOnlyCollection<string> strings)
		{
			writer.Write(strings.Count);
			foreach (var text in strings) writer.Write(text);
		}

		private static string[] Strings(BinaryReader reader)
		{
			var strings = new string[Count(reader)];
			for (var i = 0; i < strings.Length; i++) strings[i] = reader.ReadString();
			return strings;
		}
	}
}
