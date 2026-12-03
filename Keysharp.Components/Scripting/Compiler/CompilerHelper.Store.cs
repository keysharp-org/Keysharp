using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Keysharp.Compilation.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	/// <summary>
	/// Places the request's units once its files' inputs to lowering and its plan are known, and returns, for each input by its
	/// index, the lowering of the entry kept under its unit's key, which is then neither lowered nor emitted, or only
	/// lowered when the compile prints its code. A unit is taken whole, with every file it covers.
	/// </summary>
	private static IReadOnlyDictionary<int, LoweredUnit> FindKeptUnits(ScriptCompilationResult compilation, Lowerer lowerer, string applicationName)
	{
		compilation.UnitPlan = lowerer.UnitPlan;
		compilation.LoweringInputs = lowerer.LoweringInputs;
		var kept = new Dictionary<int, LoweredUnit>();
		// Projects choose editable class names after lowering can check their generated and inline members.
		if (compilation.ExportsProject) return kept;
		var links = compilation.Links = PlanLinks(compilation, applicationName);
		if (!compilation.ReusesUnits || compilation.RefreshesStore) return kept;
		var plan = compilation.UnitPlan;
		var inputs = compilation.LoweringInputs;
		var candidates = links.Units.Skip(plan.Sealed.Length).Where(unit => !unit.IsProgram)
			.Where(unit => unit.Inputs.All(input => input >= 0)).ToArray();
		// One opening of the store's folder reads them all.
		var contents = CompiledStore.ReadAll([.. candidates.Select(unit => unit.Key)], remember: true, partial: true) ?? new byte[candidates.Length][];
		for (var i = 0; i < candidates.Length; i++)
		{
			var unit = candidates[i];
			var content = contents[i];
			unit.Entry = content != null ? UnitEntry.Decode(content, [.. unit.Inputs.Select(input => inputs[input].Surface.Own.Length)], unit.Key) : null;
			unit.ReplacesEntry = content != null && unit.Entry == null;
		}
		// A unit whose C# is printed is lowered again for it, and is still not emitted.
		if (!compilation.PrintsCode)
			foreach (var unit in candidates)
				if (unit.Entry is { } entry)
					for (var i = 0; i < unit.Inputs.Length; i++) kept[unit.Inputs[i]] = entry.Files[i];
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
	// Core it is. An operating system's version is no part of it, so its updates keep the cache.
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
	/// code, which the link step takes as a fresh lowering's (warnings, effects, sites and scopes), and for inline C#
	/// Roslyn's warnings. It holds no path and no source text.
	/// </summary>
	internal sealed class UnitEntry(byte[] image, LoweredUnit[] files, string[] inlineWarnings)
	{
		// An entry starts with its image, which a launch record reads alone (CompiledStore.UnitImage).
		private const int Version = CompiledStore.UnitEntryVersion;
		internal byte[] Image { get; } = image;
		internal LoweredUnit[] Files { get; } = files;
		internal string[] InlineWarnings { get; } = inlineWarnings;

		internal byte[] Encode()
		{
			using var stream = new MemoryStream();
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				writer.Write(Version);
				CompiledUnitFormat.WriteBlob(writer, Image);
				writer.Write(Files.Length);
				foreach (var file in Files) WriteLowered(writer, file);
				Strings(writer, InlineWarnings);
			}
			return stream.ToArray();
		}

		/// <summary>The entry in <paramref name="content"/> when it is whole, names <paramref name="key"/> and holds one file
		/// of each module count of <paramref name="modules"/>, or null.</summary>
		internal static UnitEntry Decode(byte[] content, int[] modules, string key)
		{
			try
			{
				using var reader = CompiledUnitFormat.BlockReader(content);
				if (reader.ReadInt32() != Version) return null;
				var image = CompiledUnitFormat.ReadBytes(reader, int.MaxValue);
				if (CompiledUnitFormat.ReadCount(reader) != modules.Length) return null;
				var files = new LoweredUnit[modules.Length];
				for (var i = 0; i < files.Length; i++)
					files[i] = ReadLowered(reader, modules[i]);
				var entry = new UnitEntry(image, files, Strings(reader));
				if (reader.BaseStream.Position != reader.BaseStream.Length || image.Length == 0) return null;
				using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
				if (!pe.HasMetadata) return null;
				var metadata = pe.GetMetadataReader();
				return metadata.IsAssembly && metadata.StringComparer.Equals(metadata.GetAssemblyDefinition().Name,
					UnitNames.AssemblyPlaceholder(UnitNames.Vocabulary(key), 0)) ? entry : null;
			}
			catch (Exception error) when (error is EndOfStreamException or IOException or ArgumentException or InvalidDataException
				or NotSupportedException or OverflowException or TypeLoadException or FileLoadException or BadImageFormatException)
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
				writer.Write(module.HasStartup);
				writer.Write(module.IsPersistent);
				writer.Write(module.SetsErrorStdOut);
				writer.Write(module.Warnings.Count);
				foreach (var warning in module.Warnings)
				{
					writer.Write((byte)warning.Kind);
					CompiledUnitFormat.WriteText(writer, warning.Message);
					Site(writer, warning.Site);
				}
				Strings(writer, module.DirectiveWarnings);
				Strings(writer, [.. module.Experimental.Select(type => type.AssemblyQualifiedName)]);
				writer.Write(module.DllLoads.Count);
				foreach (var load in module.DllLoads)
				{
					CompiledUnitFormat.WriteText(writer, load.Path);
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

		private static LoweredUnit ReadLowered(BinaryReader reader, int expectedModules)
		{
			if (Count(reader) != expectedModules) throw new InvalidDataException("Unexpected module count.");
			var modules = new LoweredModule[expectedModules];
			for (var i = 0; i < modules.Length; i++)
			{
				var module = modules[i] = new LoweredModule
				{
					HasStartup = reader.ReadBoolean(),
					IsPersistent = reader.ReadBoolean(),
					SetsErrorStdOut = reader.ReadBoolean(),
				};
				for (var count = Count(reader); count > 0; count--)
				{
					var kind = reader.ReadByte();
					if (!Enum.IsDefined((WarningKind)kind)) throw new InvalidDataException("Unknown warning kind.");
					module.Warnings.Add(new((WarningKind)kind, CompiledUnitFormat.ReadText(reader), Site(reader)));
				}
				module.DirectiveWarnings.AddRange(Strings(reader));
				foreach (var name in Strings(reader))
					module.Experimental.Add(Type.GetType(name, throwOnError: true));
				for (var count = Count(reader); count > 0; count--)
					module.DllLoads.Add(new(CompiledUnitFormat.ReadText(reader), reader.ReadBoolean(), Site(reader)));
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

		private static int Count(BinaryReader reader) => CompiledUnitFormat.ReadCount(reader);

		private static void Site(BinaryWriter writer, UnitSite site)
		{
			writer.Write(site.Module);
			writer.Write(site.Ordinal);
		}

		private static UnitSite Site(BinaryReader reader) => new(reader.ReadInt32(), reader.ReadInt32());

		private static void Strings(BinaryWriter writer, IReadOnlyList<string> strings) => CompiledUnitFormat.WriteList(writer, strings, CompiledUnitFormat.WriteText);

		private static string[] Strings(BinaryReader reader) =>
			CompiledUnitFormat.ReadList(reader, CompiledUnitFormat.ReadText,
				(int)Math.Max(0, (reader.BaseStream.Length - reader.BaseStream.Position - sizeof(int)) / sizeof(int)))
			?? throw new InvalidDataException("A missing list.");
	}

	/// <summary>
	/// The build that compiled and the references it compiled against, as inputs of the compile, or null when they cannot be
	/// checked again, as for an assembly with modules beyond its manifest's.
	/// </summary>
	private static List<(CompileInputs.Kind Kind, string Name, string Value)> BuildInputs(ScriptCompilationResult compilation)
	{
		if (compilation.ReferenceSnapshot == null) return null;
		// The curated references are those beside Core, which a launch from another installation would compile against.
		_ = CompileInputs.Variable(CompileInputs.CoreDirectory);
		var build = new List<(CompileInputs.Kind, string, string)>();
		foreach (var assembly in new[] { typeof(Keysharp.Parsing.Syntax.Parser).Assembly, typeof(CompilerHelper).Assembly,
			typeof(Microsoft.CodeAnalysis.Compilation).Assembly, typeof(CSharpCompilation).Assembly })
		{
			if (string.IsNullOrEmpty(assembly.Location)) return null;
			build.Add((CompileInputs.Kind.Assembly, assembly.Location, assembly.ManifestModule.ModuleVersionId.ToString()));
		}
		foreach (var reference in compilation.ReferenceSnapshot)
		{
			if (reference is not PortableExecutableReference { FilePath: { Length: > 0 } path } pe || ReferenceHashes(pe).Content is not { } hash)
				return null;
			build.Add((CompileInputs.Kind.Metadata, path, hash));
		}
		return build;
	}

	/// <summary>
	/// Keeps under <paramref name="key"/> the launch record of a successful compile of a script file for a run or validation:
	/// what it read, as <paramref name="inputs"/> recorded it, and its <paramref name="build"/>. None is kept for a
	/// compile that resolved packages, which their provider resolves from sources the record cannot check.
	/// </summary>
	private static void KeepLaunchRecord(ScriptCompilationResult compilation, CompileInputs inputs, List<(CompileInputs.Kind Kind, string Name, string Value)> build,
		string key, string settings)
	{
		if (build == null || !inputs.IsComplete || compilation.Packages != null || compilation.RuntimeGraph is not { } graph)
			return;
		LaunchRecord.Keep(key, [.. inputs.Entries.Concat(build).Distinct()], graph, compilation.UnitPlan.Sealed.Length, compilation.Warnings, inputs.Texts, settings);
	}
}
