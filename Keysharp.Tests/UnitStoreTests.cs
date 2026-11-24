using Keysharp.Compilation;
using Keysharp.Components.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Tests;

/// <summary>
/// Units kept by their key (D10, stage F): what each kind of edit compiles again (R1-R12 as D16 amends them), every
/// reusing compile against a clean one, and the store under them: links, trimming, last use, racing writers, damaged
/// entries and a changed build. D13 at low against medium is in <see cref="UnitMergeTests"/>; an elevated process is
/// tested by a script the maintainer runs.
/// </summary>
[TestFixture, Category("Module"), Category("Internal")]
public class UnitStoreTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";
	private string root;

	[SetUp]
	public void CreateRoot() => root = Directory.CreateTempSubdirectory("ks-unit-store-").FullName;

	[TearDown]
	public void DeleteRoot()
	{
		CompilerHelper.Build = null;
#if WINDOWS
		CompiledStore.BeforeCreate = null;
#endif
		CompiledStore.Limit = 1L << 30;
		try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
	}

	private static readonly (string File, string Text)[] Program =
	[
		("main.ahk", Directives + "#Import \"Lib\" { Value, Count, Speed }\n#Import \"CycA\" as CycA\n#Import \"Inl\" as Inl\n"
			+ "FileAppend(Value() \"|\" Count(1, 2) \"|\" Speed() \"|\" CycA.Pair() \"|\" Inl.Twice(4) \"`n\", \"*\")\n"),
		("Lib.ahk", "#Include \"Lib.inc.ahk\"\nValue() => Base + 1\nCount(x, y) => x + y\n#if FAST\nSpeed() => 2\n#else\nSpeed() => 1\n#endif\n"),
		("Lib.inc.ahk", "Base := 40\n"),
		("CycA.ahk", "#Import \"CycB\" as CycB\nPair() => Letter() CycB.Letter()\nLetter() => \"a\"\n"),
		("CycB.ahk", "#Import \"CycA\" as CycA\nLetter() => \"b\"\nEcho() => CycA.Letter()\n"),
		("Inl.ahk", "; above the block\n#CSharp\npublic static object Twice(object x) => (long)x * 2;\n#EndCSharp\n"),
		("Other.ahk", "Unrelated() => 3\n"),
	];

	// Every edit compiles at most what D16 allows, and the reusing compile gives what a clean one gives: code, bindings,
	// schedule, source map and warnings, as the whole graph's bytes and the warning text.
	[Test]
	public void EachEditCompilesOnlyWhatItMayAndEqualsACleanCompile()
	{
		foreach (var (file, text) in Program) File.WriteAllText(Path.Combine(root, file), text);
		var main = Path.Combine(root, "main.ahk");
		string[] defines = null;

		(string[] Lowered, string Output) Step(string name, params string[] allowed) => CompileStep(main, defines, name, allowed);
		void Edit(string file, string text) => File.WriteAllText(Path.Combine(root, file), text);
		string Read(string file) => File.ReadAllText(Path.Combine(root, file));

		Assert.That(Step("first", "main.ahk", "Lib.ahk", "CycA.ahk", "CycB.ahk", "Inl.ahk").Output, Is.EqualTo("41|3|1|ab|8\n"));
		_ = Step("R1 unchanged");
		CompiledStore.ClearMemory();
		_ = Step("R11 memory lost, as after a restart without a daemon");
		Edit("Lib.ahk", "; a comment\n\n" + Read("Lib.ahk").Replace("Value() =>", "  Value() =>").Replace("\n", "\r\n"));
		_ = Step("R3 comments, blank lines, indentation and line endings");
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Read("Lib.ahk"), new UTF8Encoding(true));
		_ = Step("R3 encoding");
		Edit("Lib.ahk", Read("Lib.ahk").Replace("Base + 1", "Base + 2"));
		Assert.That(Step("R4 a body", "Lib.ahk").Output, Does.StartWith("42|"));
		Edit("Lib.inc.ahk", "Base := 50\n");
		Assert.That(Step("R2/R4 an include's constant", "Lib.ahk").Output, Does.StartWith("52|"));
		Edit("Lib.ahk", Read("Lib.ahk") + "Unmentioned() => 0\n");
		_ = Step("R5 a name no importer mentions", "Lib.ahk");
		Edit("Lib.ahk", Read("Lib.ahk").Replace("Count(x, y) => x + y", "Count(x, y, z := 0) => x + y + z"));
		_ = Step("R5 a parameter of a name main binds", "Lib.ahk", "main.ahk");
		Edit("Lib.ahk", "#Warn VarUnset, Off\n" + Read("Lib.ahk"));
		_ = Step("R6 a declaration setting", "Lib.ahk");
		Edit("CycB.ahk", Read("CycB.ahk").Replace("\"b\"", "\"c\""));
		Assert.That(Step("R8 inside a cycle", "CycB.ahk").Output, Does.Contain("|ac|"));
		Edit("main.ahk", Read("main.ahk").Replace("#Import \"Inl\" as Inl\n", "#Import \"Inl\" as Inl\n#Import \"Other\" as Other\n"));
		_ = Step("R7 an import added", "main.ahk", "Other.ahk");
		defines = ["UNUSED"];
		_ = Step("R10 a define nothing tests");
		defines = ["FAST"];
		Assert.That(Step("R10 a define that changes what survives", "Lib.ahk").Output, Does.Contain("|2|"));
		defines = null;
		_ = Step("unchanged means still kept: back at older content");
		Edit("Inl.ahk", "; above the block, edited\n#CSharp\npublic static object Twice(object x) => (long)x * 2;\n#EndCSharp\n");
		_ = Step("R12 a comment above #CSharp");
		Edit("Inl.ahk", Read("Inl.ahk").Replace("* 2", "* 3"));
		Assert.That(Step("R12 an inline C# body", "Inl.ahk").Output, Does.EndWith("|12\n"));
		Edit("Lib.ahk", Read("Lib.ahk") + "Broken( =>\n");
		Assert.That(new CompilerHelper().CompileCodeToByteArray(main, "main", emitArtifact: false).Bytes, Is.Null, "a failed compile");
		Edit("Lib.ahk", Read("Lib.ahk").Replace("Broken( =>\n", ""));
		_ = Step("a failed compile kept nothing and evicted nothing");
		CompilerHelper.Build = new string('0', 64);
		_ = Step("a changed build runs no entry of another", "main.ahk", "Lib.ahk", "CycA.ahk", "CycB.ahk", "Inl.ahk", "Other.ahk");
		CompilerHelper.Build = null;
		_ = Step("the build's own entries are still kept");
	}

	// D26: a surface holds only the bindings that can reach its file, and a custom AHK module is the unit of the file that
	// declares it, so neither a name its importers can't see nor that module's code compiles another file.
	[Test]
	public void SurfacesHoldOnlyWhatReachesTheirFile()
	{
		(string File, string Text)[] files =
		[
			("main.ahk", Directives + "#Import \"Param\" as P\n#Import \"Own\" as O\n#Import \"Named\" as N\n#Import \"Hidden\" as H\n"
				+ "#Import \"Uses\" as U\n#Import \"Reads\" as R\n#Import \"Custom\"\nFileAppend(P.Get(1) O.Get() N.Get() H.Get() U.Get() R.Get(), \"*\")\n"),
			("M.ahk", "Other := 0\n"),
			("Elsewhere.ahk", "Pick := 3\n"),
			("Param.ahk", "#Import \"M\" { * }\nGet(Pick) => Pick\n"),
			("Own.ahk", "#Import \"M\" { * }\nPick := 2\nGet() => Pick\n"),
			("Named.ahk", "#Import \"M\" { * }\n#Import \"Elsewhere\" { Pick }\nGet() => Pick\n"),
			("Hidden.ahk", "#Import \"M\" { * }\nGet() => IsSet(_Hidden) ? \"set\" : \"none\"\n"),
			("Custom.ahk", "#Module AHK\nExtra() => \"one\"\n"),
			("Uses.ahk", "Get() => Extra()\n"),
			("Reads.ahk", "Get() => IsSet(Everywhere) ? Everywhere : \"-\"\n"),
		];
		foreach (var (file, text) in files) File.WriteAllText(Path.Combine(root, file), text);
		var main = Path.Combine(root, "main.ahk");
		(string[] Lowered, string Output) Step(string name, params string[] allowed) => CompileStep(main, null, name, allowed);
		void Append(string file, string text) => File.AppendAllText(Path.Combine(root, file), text);

		Assert.That(Step("first", [.. files.Select(file => file.File)]).Output, Is.EqualTo("123noneone-"));
		Append("M.ahk", "Pick := 9\n_Hidden := 1\n");
		Assert.That(Step("R5 a name each importer decides first, and one no { * } exports", "M.ahk").Output, Is.EqualTo("123noneone-"));
		File.WriteAllText(Path.Combine(root, "Custom.ahk"), "#Module AHK\nExtra() => \"two\"\n");
		Assert.That(Step("R12 a custom AHK body", "Custom.ahk").Output, Is.EqualTo("123nonetwo-"));
		Append("Custom.ahk", "Everywhere := \"ahk\"\n");
		Assert.That(Step("R12 a custom AHK name", "Custom.ahk", "Reads.ahk").Output, Is.EqualTo("123nonetwoahk"));
	}

	// Compiles main, checks that it lowered exactly the files allowed and gives what a clean compile gives: code, bindings,
	// schedule, source map and warnings, as the whole graph's bytes and the warning text. Returns its output.
	private (string[] Lowered, string Output) CompileStep(string main, string[] defines, string name, params string[] allowed)
	{
		var store = CompiledStore.Folder;
		CompiledStore.ClearMemory();
		var (bytes, text, reused) = new CompilerHelper().CompileCodeToByteArray(main, "main", emitArtifact: false, reportUnitReuse: true, defines: defines);
		Assert.That(bytes, Is.Not.Null, name + ": " + text);
		var lowered = reused.UnitReuseReport.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())).Order().ToArray();
		Assert.That(lowered, Is.EqualTo(allowed.Order().ToArray()), name);
		Assert.That(reused.UnitReuseReport.Instances.All(instance => instance.Lowered == instance.Emitted && instance.Lowered != instance.Reused), Is.True, name);

		CompiledStore.Folder = Path.Combine(root, "clean-" + Guid.NewGuid().ToString("N"));
		CompiledStore.ClearMemory();
		var (_, cleanText, clean) = new CompilerHelper().CompileCodeToByteArray(main, "main", emitArtifact: false, reportUnitReuse: true, defines: defines);
		CompiledStore.Folder = store;
		CompiledStore.ClearMemory();
		Assert.That(clean.UnitReuseReport.Instances.Any(instance => instance.Reused), Is.False, name + ": a clean compile reuses nothing");
		Assert.That(CompiledUnitFormat.Pack(reused.CompiledGraph), Is.EqualTo(CompiledUnitFormat.Pack(clean.CompiledGraph)), name + ": the graph a clean compile gives");
		Assert.That(reused.Warnings ?? "", Is.EqualTo(clean.Warnings ?? ""), name + ": warnings");
		return (lowered, RunGraph(reused.CompiledGraph));
	}

	// A surface is built once: resolving class bases reads its binding part, and the roots and operators of its classes are
	// completed from the bases resolved. The bytes, which the key holds, are those of a surface built after the bases.
	[Test]
	public void SurfacesBuiltOnceAreThoseBuiltAfterTheBases()
	{
		foreach (var file in Directory.GetFiles(Path.Combine(path, "merge", "cross"), "*.ahk", SearchOption.AllDirectories))
		{
			var target = Path.Combine(root, Path.GetRelativePath(Path.Combine(path, "merge", "cross"), file));
			Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.Copy(file, target);
		}
		File.WriteAllText(Path.Combine(root, "inl.ahk"), "#Import \"a\" { Base }\nclass FromCSharp extends Base {\n#CSharp\npublic static object Twice(object @this) => 2L;\n#EndCSharp\n}\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, File.ReadAllText(main) + "\n#Import \"inl\" { FromCSharp }\nFileAppend(FromCSharp().Twice(), \"*\")\n");
		Dictionary<string, byte[]> Surfaces()
		{
			CompiledStore.ClearMemory();
			var (bytes, text, compilation) = new CompilerHelper().CompileCodeToByteArray(main, "main", emitArtifact: false, emitCode: true);
			Assert.That(bytes, Is.Not.Null, text);
			return compilation.LoweringInputs.ToDictionary(input => input.File, input => input.Surface);
		}
		var once = Surfaces();
		try
		{
			Keysharp.Compilation.Syntax.Lowerer.FreshSurfaces = true;
			var fresh = Surfaces();
			Assert.That(once.Keys, Is.EquivalentTo(fresh.Keys));
			foreach (var (file, surface) in once)
				Assert.That(surface, Is.EqualTo(fresh[file]), file);
		}
		finally
		{
			Keysharp.Compilation.Syntax.Lowerer.FreshSurfaces = false;
		}
	}

	// A reference's key is the metadata it compiles against, not the MVID its file claims (D10).
	[Test]
	public void ReferencesAreKeyedByTheirMetadataNotTheirMvid()
	{
		byte[] Library(int value)
		{
			var compilation = CSharpCompilation.Create("Shared", [CSharpSyntaxTree.ParseText($"public static class C {{ public const int V = {value}; }}")],
				[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
			using var stream = new MemoryStream();
			Assert.That(compilation.Emit(stream).Success, Is.True);
			return stream.ToArray();
		}
		static Guid Mvid(byte[] image)
		{
			using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image));
			var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
			return reader.GetGuid(reader.GetModuleDefinition().Mvid);
		}
		var one = Library(1);
		var two = Library(2);
		var mvid = Mvid(one).ToByteArray();
		var other = Mvid(two).ToByteArray();
		var at = two.AsSpan().IndexOf(other);
		Assert.That(at, Is.GreaterThan(0));
		mvid.CopyTo(two, at);
		Assert.That(Mvid(two), Is.EqualTo(Mvid(one)), "both claim one MVID");
		Assert.That(CompilerHelper.ReferenceKey([MetadataReference.CreateFromImage(two)]),
			Is.Not.EqualTo(CompilerHelper.ReferenceKey([MetadataReference.CreateFromImage(one)])));
		Assert.That(CompilerHelper.ReferenceKey([MetadataReference.CreateFromImage(Library(1))]),
			Is.EqualTo(CompilerHelper.ReferenceKey([MetadataReference.CreateFromImage(one)])), "the same metadata is the same key");
	}

	[Test]
	public void RacingWritersLeaveOneWholeEntry()
	{
		var key = new string('d', 64);
		var content = System.Security.Cryptography.RandomNumberGenerator.GetBytes(50_000);
		Parallel.For(0, 16, round =>
		{
			CompiledStore.ClearMemory();
			CompiledStore.Write(key, content);
			_ = CompiledStore.Read(key);
		});
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(key), Is.EqualTo(content));
		if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
			Assert.That(Directory.GetFiles(CompiledStore.Folder).Select(Path.GetFileName), Is.EqualTo(new[] { key }), "one entry and no temporary file");
	}

	/// <summary>
	/// A native library a single-file executable carries is written to the store with its group, replacing a damaged file, and
	/// loaded from the file that was checked, which stays open so that nothing can write, rename or delete it (D13 on Windows),
	/// in a folder of its level. A load refreshes a group's last use, and trimming takes groups least recently used first, past
	/// one that a process holds. Where the store has no folder to trust nothing is loaded, with an error that says why.
	/// </summary>
	[Test]
	public void NativeLibrariesAreCheckedAndHeldWhileLoaded()
	{
		// Elsewhere the test store's folder is below the temporary folder, which a store on Linux and macOS does not use unless
		// it is private all the way up; the executable tests load native libraries from the user's own cache folder there.
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("tested through executables on Linux and macOS");
		var source = CompilerHelper.ResolveAppNativeDependencyPath(AppContext.BaseDirectory, CompilerHelper.requiredNativeDependencies.Single());
		if (!File.Exists(source))
			Assert.Ignore($"no native library at {source}");
		var library = File.ReadAllBytes(source);
		// Names of their own, so that no module of the test host's is found in their place.
		string Unique() => "ks-native-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source);
		string FolderOf((string, byte[])[] group) => Path.Combine([CompiledStore.Folder, .. CompiledStore.NativeGroupPath(
			CompiledStore.NativeGroupFolder(group.Select(file => (file.Item1, System.Security.Cryptography.SHA256.HashData(file.Item2)))))]);
		var name = Unique();
		(string, byte[])[] group = [(name, library), ("companion.txt", "companion"u8.ToArray())];
		var folder = FolderOf(group);
#if WINDOWS
		Assert.That(folder, Does.Contain(Path.Combine(CompiledStore.NativeFolder, CompiledStore.Level.ToString())), "each level keeps its own");
#endif
		_ = Directory.CreateDirectory(folder);
		var file = Path.Combine(folder, name);
		File.WriteAllBytes(file, library[..^1]);

		var handle = CompiledStore.LoadNative(group, name);
		Assert.That(handle, Is.Not.EqualTo(nint.Zero));
		Assert.That(File.ReadAllBytes(file), Is.EqualTo(library), "a damaged file is replaced");
		Assert.That(File.ReadAllText(Path.Combine(folder, "companion.txt")), Is.EqualTo("companion"), "the group is written together");
		Assert.That(CompiledStore.LoadNative(group, name), Is.EqualTo(handle));
		Assert.Throws<IOException>(() => File.OpenWrite(file).Dispose(), "no write while it may be loaded");
		Assert.Throws<IOException>(() => File.Move(file, file + ".moved"), "no rename while it may be loaded");
#if WINDOWS
		using (var read = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			Assert.That(CompileDaemonSecurity.GetLabelLevel(read), Is.EqualTo(CompiledStore.Level), "labelled with the writer's level");
#endif

		// A group kept from before is used as it is, and its load refreshes its last use.
		var kept = Unique();
		(string, byte[])[] keptGroup = [(kept, library)];
		var keptFolder = FolderOf(keptGroup);
		_ = Directory.CreateDirectory(keptFolder);
		File.WriteAllBytes(Path.Combine(keptFolder, kept), library);
		Directory.SetLastWriteTimeUtc(keptFolder, DateTime.UtcNow.AddDays(-3));
		Assert.That(CompiledStore.LoadNative(keptGroup, kept), Is.Not.EqualTo(nint.Zero));
		Assert.That(Directory.GetLastWriteTimeUtc(keptFolder), Is.GreaterThan(DateTime.UtcNow.AddHours(-1)), "a load refreshes the last use");

		// Trimming counts groups toward the bound, least recently used first, and keeps a group whose files a process holds.
		var unused = Path.Combine(Path.GetDirectoryName(folder), new string('A', 64));
		_ = Directory.CreateDirectory(unused);
		File.WriteAllBytes(Path.Combine(unused, "old.dll"), new byte[1000]);
		Directory.SetLastWriteTimeUtc(unused, DateTime.UtcNow.AddDays(-30));
		CompiledStore.Limit = 1;
		CompiledStore.Trim();
		Assert.That(Directory.Exists(unused), Is.False, "an unused group is trimmed");
		Assert.That(File.Exists(file) && File.Exists(Path.Combine(keptFolder, kept)), Is.True, "a held group stays");

		var previous = CompiledStore.Folder;
		try
		{
			CompiledStore.Folder = null;
			var other = "ks-native-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source);
			var refused = Assert.Throws<DllNotFoundException>(() => CompiledStore.LoadNative([(other, library)], other));
			Assert.That(refused.Message, Does.Contain(other).And.Contain("per-user cache folder"));
		}
		finally { CompiledStore.Folder = previous; }
	}

	/// <summary>
	/// A native library's own imports are taken from its own folder and System32 only: an import that is neither, nor a known
	/// DLL, is not taken from the working folder or the path. That holds for a library of the store, which a single-file
	/// executable carries, and for one deployed beside a .cks or restored for a source run, which a package's loader loads; and
	/// a package's library that is missing fails rather than being searched for. The library is a copy of System32's
	/// aadjcsp.dll whose import of msvcp110_win.dll is renamed to a name that only those folders hold, one per case, as a
	/// module already loaded would answer for its name.
	/// </summary>
	[Test]
	public void ANativeLibrarysImportsComeOnlyFromItsFolderAndSystem32()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("the search of a library's imports is Windows' own");
		var system = Environment.SystemDirectory;
		var (source, dependency) = (Path.Combine(system, "aadjcsp.dll"), Path.Combine(system, "msvcp110_win.dll"));
		if (!File.Exists(source) || !File.Exists(dependency))
			Assert.Ignore("no aadjcsp.dll importing msvcp110_win.dll in System32");
		var original = File.ReadAllBytes(source);
		var at = original.AsSpan().IndexOf(Encoding.ASCII.GetBytes("msvcp110_win.dll"));
		if (at < 0)
			Assert.Ignore("aadjcsp.dll does not name msvcp110_win.dll");
		var decoy = File.ReadAllBytes(dependency);
		// A copy importing decoyName, which has the length of the name it replaces, and the decoy in the working folder and on PATH.
		byte[] Importing(string decoyName)
		{
			var library = (byte[])original.Clone();
			Encoding.ASCII.GetBytes(decoyName).CopyTo(library, at);
			foreach (var folder in new[] { "working", "path" })
				File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, decoyName), decoy);
			return library;
		}
		bool Loaded(string module) => Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(loaded => loaded.ModuleName.Equals(module, StringComparison.OrdinalIgnoreCase));
		string LoadedFrom(string module) => Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Single(loaded => loaded.ModuleName.Equals(module, StringComparison.OrdinalIgnoreCase)).FileName;
		string Unique() => "ks-native-" + Guid.NewGuid().ToString("N") + ".dll";

		var (previousDirectory, previousPath) = (Environment.CurrentDirectory, Environment.GetEnvironmentVariable("PATH"));
		try
		{
			Environment.CurrentDirectory = Directory.CreateDirectory(Path.Combine(root, "working")).FullName;
			Environment.SetEnvironmentVariable("PATH", Path.Combine(root, "path") + Path.PathSeparator + previousPath);

			var stored = Importing("ksdecoy0_win.dll");
			var alone = Unique();
			Assert.Throws<DllNotFoundException>(() => CompiledStore.LoadNative([(alone, stored)], alone),
				"an import found only in the working folder or on the path is not loaded");
			Assert.That(Loaded("ksdecoy0_win.dll"), Is.False, "nothing was loaded from there");
			var grouped = Unique();
			Assert.That(CompiledStore.LoadNative([(grouped, stored), ("ksdecoy0_win.dll", decoy)], grouped), Is.Not.EqualTo(nint.Zero));
			Assert.That(LoadedFrom("ksdecoy0_win.dll"), Does.StartWith(Path.Combine(CompiledStore.Folder, CompiledStore.NativeFolder)).IgnoreCase,
				"the import comes from the group");

			var deployed = Importing("ksdecoy1_win.dll");
			var lone = Directory.CreateDirectory(Path.Combine(root, "deployed-alone")).FullName;
			var name = Unique();
			File.WriteAllBytes(Path.Combine(lone, name), deployed);
			Keysharp.Internals.Os.NuGetPackageLoader.AddNativeAliases(Path.Combine(lone, name));
			Assert.Throws<DllNotFoundException>(() => Keysharp.Internals.Os.NuGetPackageLoader.ResolveNative(Path.GetFileNameWithoutExtension(name)),
				"a deployed library's import found only in the working folder or on the path is not loaded");
			Assert.That(Loaded("ksdecoy1_win.dll"), Is.False, "nothing was loaded from there");
			var beside = Directory.CreateDirectory(Path.Combine(root, "deployed-beside")).FullName;
			name = Unique();
			File.WriteAllBytes(Path.Combine(beside, name), deployed);
			File.WriteAllBytes(Path.Combine(beside, "ksdecoy1_win.dll"), decoy);
			Keysharp.Internals.Os.NuGetPackageLoader.AddNativeAliases(Path.Combine(beside, name));
			Assert.That(Keysharp.Internals.Os.NuGetPackageLoader.ResolveNative(Path.GetFileNameWithoutExtension(name)), Is.Not.EqualTo(nint.Zero));
			Assert.That(LoadedFrom("ksdecoy1_win.dll"), Does.StartWith(beside).IgnoreCase, "the import comes from beside it");

			name = Unique();
			Keysharp.Internals.Os.NuGetPackageLoader.AddNativeAliases(Path.Combine(root, "missing", name));
			Assert.Throws<DllNotFoundException>(() => Keysharp.Internals.Os.NuGetPackageLoader.ResolveNative(Path.GetFileNameWithoutExtension(name)),
				"a package's library that is missing is not searched for");
		}
		finally
		{
			Environment.CurrentDirectory = previousDirectory;
			Environment.SetEnvironmentVariable("PATH", previousPath);
		}
	}

	[Test]
	public void DamagedRenamedAndDeletedEntriesAreMisses()
	{
		var (key, other) = (new string('e', 64), new string('f', 64));
		byte[] content = [1, 2, 3, 4];
		CompiledStore.Write(key, content);
		var file = Path.Combine(CompiledStore.Folder, key);
		Assert.That(File.Exists(file), Is.True);
		File.Move(file, Path.Combine(CompiledStore.Folder, other));
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(other), Is.Null, "an entry under another key's name is a miss");
		Assert.That(CompiledStore.Read(key), Is.Null, "a deleted entry is a miss");
		CompiledStore.Write(key, content);
		File.WriteAllBytes(file, File.ReadAllBytes(file)[..^1]);
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(key), Is.Null, "a truncated entry is a miss");
		File.WriteAllBytes(file, []);
		Assert.That(CompiledStore.Read(key), Is.Null, "an empty entry is a miss");
	}

	// The disk is bounded, least recently used first; a hit refreshes the last use at most daily; trimming deletes no link
	// and nothing a link names, and removes temporary files a writer left an hour or more ago.
	[Test]
	public void TrimmingKeepsTheMostRecentlyUsedWithinTheBound()
	{
		var content = new byte[1000];
		var keys = Enumerable.Range(1, 5).Select(i => new string((char)('0' + i), 64)).ToArray();
		foreach (var key in keys) CompiledStore.Write(key, content);
		var length = new FileInfo(Path.Combine(CompiledStore.Folder, keys[0])).Length;
		for (var i = 0; i < keys.Length; i++)
			File.SetLastWriteTimeUtc(Path.Combine(CompiledStore.Folder, keys[i]), DateTime.UtcNow.AddDays(i - 10));
		// A hit on the oldest makes it the most recent.
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(keys[0]), Is.EqualTo(content));
		Assert.That(File.GetLastWriteTimeUtc(Path.Combine(CompiledStore.Folder, keys[0])), Is.GreaterThan(DateTime.UtcNow.AddHours(-1)), "a hit refreshes the last use");
		var stale = Path.Combine(CompiledStore.Folder, keys[1] + ".old.tmp");
		var fresh = Path.Combine(CompiledStore.Folder, keys[1] + ".new.tmp");
		File.WriteAllBytes(stale, [1]);
		File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
		File.WriteAllBytes(fresh, [1]);
		var outside = Path.Combine(root, "outside");
		Directory.CreateDirectory(outside);
		File.WriteAllBytes(Path.Combine(outside, new string('9', 64)), content);
		var linked = OperatingSystem.IsWindows() ? Junction(Path.Combine(CompiledStore.Folder, new string('8', 64)), outside) : Symlink(Path.Combine(CompiledStore.Folder, new string('8', 64)), outside);

		CompiledStore.Limit = 3 * length - 1;
		CompiledStore.Trim();
		var left = Directory.GetFiles(CompiledStore.Folder).Select(Path.GetFileName).Order().ToArray();
		Assert.That(left, Is.EqualTo(new[] { keys[0], keys[4], Path.GetFileName(fresh) }.Order()), "the two most recently used remain");
		Assert.That(File.Exists(Path.Combine(outside, new string('9', 64))), Is.True, "nothing a link names is deleted");
		if (linked) Assert.That(Directory.Exists(Path.Combine(CompiledStore.Folder, new string('8', 64))), Is.True, "a link is not deleted");
	}

	[Test]
	public void AChangedBuildRunsNoEntryOfAnother()
	{
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" as Lib\nFileAppend(Lib.V(), \"*\")\n");
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "V() => 1\n");
		bool Reused()
		{
			CompiledStore.ClearMemory();
			var (bytes, text, compilation) = new CompilerHelper().CompileCodeToByteArray(main, "main", emitArtifact: false, reportUnitReuse: true);
			Assert.That(bytes, Is.Not.Null, text);
			return compilation.UnitReuseReport.Instances.All(instance => instance.Reused);
		}
		Assert.That(Reused(), Is.False);
		Assert.That(Reused(), Is.True);
		CompilerHelper.Build = new string('1', 64);
		Assert.That(Reused(), Is.False, "an update");
		CompilerHelper.Build = null;
		Assert.That(Reused(), Is.True, "the first build's entries are its own");
	}

#if WINDOWS
	// D13: an elevated write follows no link. A junction at any folder above the store's, or one put in place of the store's
	// folder between the check and the write, redirects nothing: the entry goes where the folder that was checked is, or
	// nowhere. Low against medium in process; the maintainer's script runs it elevated.
	[TestCase(0x2000u), TestCase(0x1000u)]
	public void TheStoreFollowsNoLinkAboveItsEntries(uint level)
	{
		var previous = CompiledStore.Level;
		try
		{
			CompiledStore.Level = level;
			var target = Path.Combine(root, "target");
			Directory.CreateDirectory(target);
			Assert.That(Junction(Path.Combine(root, "ancestor"), target), Is.True);
			CompiledStore.Folder = Path.Combine(root, "ancestor", "store", "compiled");
			var key = new string('a', 64);
			CompiledStore.Write(key, [1, 2, 3]);
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(key), Is.Null);
			Assert.That(Directory.GetFileSystemEntries(target), Is.Empty, "nothing is created through a junction at an ancestor");

			// The store's folder is renamed once it is open, and a junction takes its name.
			var real = Path.Combine(root, "real", "compiled");
			var moved = Path.Combine(root, "real", "moved");
			CompiledStore.Folder = real;
			CompiledStore.Write(new string('b', 64), [4]);
			CompiledStore.BeforeCreate = () =>
			{
				Directory.Move(real, moved);
				Assert.That(Junction(real, target), Is.True);
			};
			CompiledStore.Write(key, [1, 2, 3]);
			CompiledStore.BeforeCreate = null;
			Assert.That(Directory.GetFileSystemEntries(target), Is.Empty, "nothing is created through a junction swapped in before the write");
			Assert.That(File.Exists(Path.Combine(moved, key)), Is.True, "the entry went to the folder that was checked");
		}
		finally
		{
			CompiledStore.Level = previous;
		}
	}
#endif

	private static bool Junction(string link, string target)
	{
		using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"")
		{ UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
		_ = process.StandardOutput.ReadToEnd();
		return process.WaitForExit(30000) && process.ExitCode == 0;
	}

	private static bool Symlink(string link, string target)
	{
		try
		{
			_ = Directory.CreateSymbolicLink(link, target);
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	private string RunGraph(CompiledUnitGraph graph)
	{
		var assembly = CompiledUnitLoader.Load(graph, isCompiled: false);
		using var output = new StringWriter();
		var previous = Console.Out;
		try
		{
			Console.SetOut(output);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				var status = StaTask.RunSync(() => CompiledUnitLoader.Execute(assembly, System.Array.Empty<string>()));
#else
				var status = CompiledUnitLoader.Execute(assembly, System.Array.Empty<string>());
#endif
				Assert.That(status, Is.EqualTo(0), output.ToString());
			});
			return output.ToString();
		}
		finally { Console.SetOut(previous); }
	}
}
