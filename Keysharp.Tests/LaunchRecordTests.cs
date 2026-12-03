using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// Launch records: every input a compile read decides whether a launch may load its program without
/// compiling, a record loads what a clean compile gives, and the store's trust rules hold for records as for the entries
/// they name.
/// </summary>
[TestFixture, Category("Module"), Category("Internal")]
public class LaunchRecordTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";
	private string root, previousLibPath;

	[SetUp]
	public void CreateRoot()
	{
		root = Directory.CreateTempSubdirectory("ks-launch-record-").FullName;
		previousLibPath = Environment.GetEnvironmentVariable("AhkLibPath");
	}

	[TearDown]
	public void DeleteRoot()
	{
		Environment.SetEnvironmentVariable("AhkLibPath", previousLibPath);
		try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
	}

	private string PathOf(string file) => Path.Combine(root, file);

	private void Write(string file, string text)
	{
		_ = Directory.CreateDirectory(Path.GetDirectoryName(PathOf(file)));
		File.WriteAllText(PathOf(file), text);
	}

	private static ScriptCompileRequest Request(string script, string[] defines = null, int codePage = 0, string includeFile = null,
		ScriptCompilationOutput output = ScriptCompilationOutput.InMemory) => new()
		{
			ScriptPath = script,
			CompilationName = Path.GetFileNameWithoutExtension(script),
			Defines = defines ?? [],
			CodePage = codePage,
			IncludeFile = includeFile,
			Output = output,
		};

	private static IScriptCompilationResult Compile(ScriptCompileRequest request)
	{
		var result = new CompilerComponent().Compile(request);
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result;
	}

	// The record a new process would find: memory holds nothing of this one's.
	private static LaunchRecord.Hit Find(ScriptCompileRequest request)
	{
		CompiledStore.ClearMemory();
		return LaunchRecord.Find(request);
	}

	// A program that reads each kind of input: an include, a <lib> include and a module found only after lookups that found
	// nothing, imported source files and inline C# from a file of its own.
	private string WriteProgram()
	{
		Write("main.ahk", Directives + "#Include \"inc.ahk\"\n#Include <LibInc>\n#Import \"Mod\" { M }\n#Import \"Found\" { F }\n"
			+ "#Import \"Inl\" as Inl\n#Import \"Stable\" { S }\nFileAppend(IncValue LibValue M() F() Inl.Twice(2) S() \"`n\", \"*\")\n");
		Write("inc.ahk", "IncValue := 1\n");
		Write("other/LibInc.ahk", "LibValue := 2\n");
		Write("Mod.ahk", "#Warning recorded-warning\nM() => 3\n");
		Write("other/Found.ahk", "F() => 4\n");
		Write("Inl.ahk", "#CSharp \"helper.cs\"\n");
		Write("helper.cs", "public static object Twice(object x) => (long)x * 2;\n");
		Write("Stable.ahk", "S() => 6\n");
		Environment.SetEnvironmentVariable("AhkLibPath", PathOf("other"));
		return PathOf("main.ahk");
	}

	// Each input a compile read, changed, misses the record; compiled again, the record holds once more. Settings that reach a
	// compile are the record's key.
	[Test]
	public void EachInputChangesTheOutcome()
	{
		var main = Request(WriteProgram());
		_ = Compile(main);
		var first = Find(main);
		Assert.That(first, Is.Not.Null, "a record of the first compile");
		Assert.That(first.Warnings, Does.Contain("recorded-warning"));

		void Changes(string input, Action change)
		{
			change();
			Assert.That(Find(main), Is.Null, input + " misses");
			_ = Compile(main);
			Assert.That(Find(main), Is.Not.Null, input + ": the compile records it again");
		}
		Changes("the script's bytes", () => File.AppendAllText(main.ScriptPath, "; a comment\n"));
		Changes("an include's bytes", () => Write("inc.ahk", "IncValue := 1 ; same value\n"));
		Changes("a <lib> include's bytes", () => Write("other/LibInc.ahk", "LibValue := 2\n\n"));
		Changes("an imported file's bytes", () => Write("Mod.ahk", "#Warning recorded-warning\nM() => 3 ; same\n"));
		Changes("an inline C# file's bytes", () => Write("helper.cs", "public static object Twice(object x) => (long)x * 2; // same\n"));
		Changes("a source library's bytes", () => Write("Stable.ahk", "S() => 7\n"));
		Changes("a library folder created before the one that had the file", () => Directory.CreateDirectory(PathOf("Lib")));
		Changes("a <lib> include created in an earlier folder", () => Write("Lib/LibInc.ahk", "LibValue := 5\n"));
		Changes("a module created where a lookup found nothing", () => Write("Found.ahk", "F() => 8\n"));
		Changes("an environment variable", () => Environment.SetEnvironmentVariable("AhkLibPath", PathOf("other") + ";" + PathOf("more")));
		if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
			Changes("a file's name as the folder lists it", () => File.Move(PathOf("Inl.ahk"), PathOf("INL.ahk")));
		Changes("an entry the record names", () =>
		{
			var hit = Find(main);
			var unit = hit.Graph.Instances.Skip(hit.SealedInstances).Select(instance => hit.Graph.GetUnit(instance.CodeId)).First(candidate => !candidate.InMergedImage);
			File.Delete(Path.Combine(CompiledStore.Folder, unit.Descriptor.Key));
		});
		var graph = Find(main).Graph;
		if (graph.Merged.Length != 0)
			Changes("a merged image the record names", () => File.Delete(Path.Combine(CompiledStore.Folder, graph.Merged[0].CodeId)));

		Assert.That(Find(Request(main.ScriptPath, defines: ["UNUSED"])), Is.Null, "defines are part of the key");
		Assert.That(Find(Request(main.ScriptPath, codePage: 65001)), Is.Null, "the codepage is part of the key");
		Write("pre.ahk", "PreValue := 1\n");
		var included = Request(main.ScriptPath, includeFile: PathOf("pre.ahk"));
		Assert.That(Find(included), Is.Null, "--include is part of the key");
		_ = Compile(included);
		Assert.That(Find(included), Is.Not.Null);
		Assert.That(Find(main), Is.Not.Null, "a record per key");
		Write("pre.ahk", "PreValue := 2\n");
		Assert.That(Find(included), Is.Null, "the --include file's bytes");
	}

	[Test]
	public void EmptyIncludes()
	{
		Write("main.ahk", Directives + "#Include empty.ahk\n");
		Write("empty.ahk", "");
		var main = Request(PathOf("main.ahk"));
		_ = Compile(main);
		Assert.That(Find(main), Is.Not.Null, "an empty regular file can be checked again");
	}

	[Test]
	public void ZeroLengthStreams()
	{
		if (!OperatingSystem.IsLinux())
			Assert.Ignore("Linux proc files report zero length while containing readable data.");
		const string source = "/proc/version";
		using (var file = File.OpenRead(source))
		{
			Assert.That(file.CanSeek, Is.True);
			Assert.That(file.Length, Is.Zero);
		}
		var expected = File.ReadAllBytes(source);
		Assert.That(expected, Is.Not.Empty);
		Assert.That(CompileInputs.ReadAllBytes(source), Is.EqualTo(expected), "byte reads preserve data outside a recording too");
		using (var inputs = CompileInputs.Start())
		{
			Assert.That(CompileInputs.ReadAllBytes(source), Is.EqualTo(expected));
			Assert.That(CompileInputs.ReadAllText(source), Is.EqualTo(File.ReadAllText(source)));
			Assert.That(inputs.IsComplete, Is.False, "a proc file is not a reusable disk input");
		}
		Write("main.ahk", Directives + "#Include /proc/sys/kernel/pid_max\n");
		var main = Request(PathOf("main.ahk"));
		_ = Compile(main);
		Assert.That(Find(main), Is.Null, "the included kernel value must be read on every compile");
	}

	// A skipped optional include leaves no input that would notice the file becoming readable.
	[Test]
	public void AnUnreadableOptionalIncludeKeepsNoRecord()
	{
		Write("main.ahk", Directives + "#Include *i locked.ahk\n");
		Write("locked.ahk", "x := 1\n");
		var main = Request(PathOf("main.ahk"));
		FileStream holder = null;
		if (OperatingSystem.IsWindows())
			holder = new FileStream(PathOf("locked.ahk"), FileMode.Open, FileAccess.Read, FileShare.None);
		else
			File.SetUnixFileMode(PathOf("locked.ahk"), UnixFileMode.None);
		try
		{
			// A superuser reads the file whatever its mode.
			if (holder == null)
				try { _ = File.ReadAllText(PathOf("locked.ahk")); Assert.Ignore("The file is readable to this user."); }
				catch (UnauthorizedAccessException) { }
			_ = Compile(main);
			Assert.That(Find(main), Is.Null);
		}
		finally
		{
			holder?.Dispose();
			if (!OperatingSystem.IsWindows())
				File.SetUnixFileMode(PathOf("locked.ahk"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
		}
		_ = Compile(main);
		Assert.That(Find(main), Is.Not.Null);
	}

	[Test]
	public void RelativePreincludesHaveARecordForEachWorkingDirectory()
	{
		Write("main.ahk", Directives + "FileAppend(PreValue, \"*\")\n");
		Write("A/pre.ahk", "PreValue := 1\n");
		Write("B/pre.ahk", "PreValue := 2\n");
		var main = Request(PathOf("main.ahk"), includeFile: "pre.ahk");
		var previousDirectory = Directory.GetCurrentDirectory();
		try
		{
			Directory.SetCurrentDirectory(PathOf("A"));
			_ = Compile(main);
			var first = Find(main);
			Assert.That(first, Is.Not.Null);
			Directory.SetCurrentDirectory(PathOf("B"));
			Assert.That(LaunchRecord.KeyOf(main), Is.Not.EqualTo(first.Key));
			Assert.That(Find(main), Is.Null);
			_ = Compile(main);
			var second = Find(main);
			Assert.That(second, Is.Not.Null);
			Assert.That(RunGraph(second.Graph), Is.EqualTo("2"));
			Directory.SetCurrentDirectory(PathOf("A"));
			Assert.That(Find(main)?.Key, Is.EqualTo(first.Key));
			Assert.That(RunGraph(Find(main).Graph), Is.EqualTo("1"));
		}
		finally { Directory.SetCurrentDirectory(previousDirectory); }
	}

	// The build that compiled is part of a record: the parser, compiler and Roslyn by MVID, and every reference by the metadata
	// it gave the compile. A file with other metadata or another MVID no longer holds.
	[Test]
	public void TheBuildIsAnInput()
	{
		var main = Request(WriteProgram());
		_ = Compile(main);
		var inputs = Find(main).Inputs;
		foreach (var assembly in new[] { typeof(Keysharp.Parsing.Syntax.Parser).Assembly, typeof(CompilerHelper).Assembly,
			typeof(Microsoft.CodeAnalysis.Compilation).Assembly, typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly })
			Assert.That(inputs, Does.Contain((CompileInputs.Kind.Assembly, assembly.Location, assembly.ManifestModule.ModuleVersionId.ToString())), assembly.GetName().Name);
		var metadata = inputs.Where(input => input.Kind == CompileInputs.Kind.Metadata).Select(input => Path.GetFileName(input.Name)).ToArray();
		Assert.That(metadata, Is.SupersetOf(new[] { "System.Runtime.dll", "Keysharp.Core.dll", "Semver.dll" }));
		Assert.That(metadata, Does.Contain("System.Text.Json.dll"), "inline C# compiles against the whole framework");

		var copy = PathOf("copy.dll");
		File.Copy(typeof(Semver.SemVersion).Assembly.Location, copy);
		var mvid = typeof(Semver.SemVersion).Assembly.ManifestModule.ModuleVersionId.ToString();
		var hash = inputs.Single(input => input.Kind == CompileInputs.Kind.Metadata && Path.GetFileName(input.Name) == "Semver.dll").Value;
		Assert.That(CompileInputs.Holds(CompileInputs.Kind.Assembly, copy, mvid), Is.True);
		Assert.That(CompileInputs.Holds(CompileInputs.Kind.Metadata, copy, hash), Is.True);
		File.Copy(typeof(Script).Assembly.Location, copy, overwrite: true);
		Assert.That(CompileInputs.Holds(CompileInputs.Kind.Assembly, copy, mvid), Is.False, "another MVID");
		Assert.That(CompileInputs.Holds(CompileInputs.Kind.Metadata, copy, hash), Is.False, "other metadata");
		File.Delete(copy);
		Assert.That(CompileInputs.Holds(CompileInputs.Kind.Metadata, copy, hash), Is.False, "a missing reference");
	}

	[TestCase("ico"), TestCase("png")]
	public void TrayIconInputs(string extension)
	{
		var icon = PathOf("tray." + extension);
		var original = File.ReadAllBytes(Path.Combine(RepositoryRoot, "assets", "Keysharp." + extension));
		var changed = File.ReadAllBytes(Path.Combine(RepositoryRoot, "assets", "Keysharp_s." + extension));
		File.WriteAllBytes(icon, original);
		Write("main.ahk", Directives + $"#TrayIcon \"tray.{extension}\"\nx := 1\n");
		var request = Request(PathOf("main.ahk"));
		var compiled = Compile(request);
		var first = Find(request);
		Assert.That(first, Is.Not.Null);
		var input = first.Inputs.Single(input => input.Kind == CompileInputs.Kind.TrayIcon);
		Assert.That(input.Value, Is.EqualTo(CompileInputs.Hash(compiled.CompiledGraph.Application.Resources[AppManifest.TrayIconResourceName])));
		Assert.That(first.Inputs.Any(input => input.Kind == CompileInputs.Kind.Content && input.Name == icon), Is.False);

		File.WriteAllBytes(icon, changed);
		Assert.That(Find(request), Is.Null);
		var second = Compile(request);
		var recorded = Find(request).Inputs.Single(input => input.Kind == CompileInputs.Kind.TrayIcon);
		Assert.That(recorded.Value, Is.EqualTo(CompileInputs.Hash(second.CompiledGraph.Application.Resources[AppManifest.TrayIconResourceName])));
		Assert.That(recorded.Value, Is.Not.EqualTo(input.Value));
		File.WriteAllBytes(icon, original);
		Assert.That(Find(request), Is.Null, "restoring A cannot validate the portable bytes captured from B");
		_ = Compile(request);
		Assert.That(Find(request), Is.Not.Null);

		var hit = Find(request);
		var prefix = icon.Length.ToString(CultureInfo.InvariantCulture) + ":" + icon;
		foreach (var malformed in new[] { null, "", "-1:xD", "01:xD", "2147483648:xD", prefix, prefix + "Dextra", prefix + "N0",
			prefix + "N01", prefix + "N+1", prefix + "N9223372036854775808", prefix + "R", prefix + "R ", prefix + "R1", prefix + "X" })
		{
			var inputs = hit.Inputs.Select(input => input.Kind == CompileInputs.Kind.TrayIcon ? input with { Name = malformed } : input).ToArray();
			LaunchRecord.Keep(hit.Key, inputs, hit.Graph, hit.SealedInstances, hit.Warnings, hit.Texts);
			Assert.That(Find(request), Is.Null, malformed);
		}
		foreach (var value in new[] { null, "", new string('G', 64), input.Value.ToLowerInvariant() })
			Assert.That(CompileInputs.Holds(input.Kind, input.Name, value), Is.False);
	}

	// A record loads what its compile gave, which is the code a clean compile gives, with the same warnings and output, also
	// after an edit. Only the layout of the merged images may differ, which follows the program's last compile.
	[Test]
	public void ARecordLoadsWhatACleanCompileGives()
	{
		var main = Request(WriteProgram());
		void Same(string step, string output)
		{
			var compiled = Compile(main);
			var hit = Find(main);
			Assert.That(hit, Is.Not.Null, step);
			var store = CompiledStore.Folder;
			CompiledStore.Folder = Path.Combine(root, "clean-" + Guid.NewGuid().ToString("N"));
			CompiledStore.ClearMemory();
			var clean = Compile(main);
			CompiledStore.Folder = store;
			CompiledStore.ClearMemory();
			Assert.That(CompiledUnitFormat.Pack(hit.Graph), Is.EqualTo(CompiledUnitFormat.Pack(compiled.CompiledGraph)), step + ": graph");
			Assert.That(hit.Warnings ?? "", Is.EqualTo(clean.WarningText ?? ""), step + ": warnings");
			static IEnumerable<string> Code(CompiledUnitGraph graph) => graph.Instances.Select(instance => instance.CodeId + ":" + string.Join(",", instance.Bindings));
			Assert.That(Code(hit.Graph), Is.EqualTo(Code(clean.CompiledGraph)), step + ": the code of a clean compile");
			Assert.That(RunGraph(hit.Graph), Is.EqualTo(output), step + ": output");
		}
		Same("first", "123446\n");
		Write("Mod.ahk", "#Warning recorded-warning\nM() => 5\n");
		Same("an edit", "125446\n");
	}

	[Test]
	public void AnEditedMainKeepsIdenticalLibraryTextFromItsOwnFile()
	{
		const string shared = Directives + "#Import \"sub/lib.ahk\" as Child\nValue() => Child.Value() + 1\n";
		const string leaf = "#Include \"leaf.inc.ahk\"\n";
		const string included = "Value() => 1\n";
		var library = Path.Combine("sub", "lib.ahk");
		var leafDir = Path.Combine("sub", "sub");
		Write("main.ahk", shared);
		Write(library, shared);
		Write(Path.Combine(leafDir, "lib.ahk"), leaf);
		Write(Path.Combine(leafDir, "leaf.inc.ahk"), included);
		var request = new ScriptCompileRequest { ScriptPath = PathOf("main.ahk"), CompilationName = "main", ReportUnitReuse = true };

		void CheckTexts(IScriptCompilationResult result, string mainText)
		{
			var files = result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Files);
			foreach (var (path, text) in new[] { ("main.ahk", mainText), (library, shared), (Path.Combine(leafDir, "lib.ahk"), leaf),
				(Path.Combine(leafDir, "leaf.inc.ahk"), included) })
				Assert.That(files.Where(file => file.LookupPath == PathOf(path)).Select(file => file.Text), Is.EqualTo(new[] { text }), path);
		}

		CheckTexts(Compile(request), shared);
		const string edited = shared + "Extra := 1\n";
		Write("main.ahk", edited);
		CompiledStore.ClearMemory();
		var recovered = Compile(request);
		Assert.That(recovered.UnitReuseReport.FrontendCache, Is.EqualTo("record"));
		CheckTexts(recovered, edited);

		var store = CompiledStore.Folder;
		try
		{
			CompiledStore.Folder = PathOf("clean");
			CompiledStore.ClearMemory();
			var fresh = Compile(request);
			Assert.That(fresh.UnitReuseReport.FrontendFilesReused, Is.Zero);
			CheckTexts(fresh, edited);
		}
		finally
		{
			CompiledStore.Folder = store;
			CompiledStore.ClearMemory();
		}
	}

	// The daemon gives a variable its caller lacks an empty value: a record it keeps holds for a launch without the variable.
	[Test]
	public void AnEmptyVariableIsAnUnsetOne()
	{
		Write("main.ahk", Directives + "#Import \"Mod\" { M }\nFileAppend(M(), \"*\")\n");
		Write("Mod.ahk", "M() => 3\n");
		var main = Request(PathOf("main.ahk"));
		Environment.SetEnvironmentVariable("AhkLibPath", "");
		_ = Compile(main);
		Environment.SetEnvironmentVariable("AhkLibPath", null);
		Assert.That(Find(main), Is.Not.Null);
	}

	// A compile from text, a pipe or for --compile keeps no record.
	[Test]
	public void OnlyARunOrValidationOfAFileKeepsARecord()
	{
		var main = Request(WriteProgram());
		var assembly = Request(main.ScriptPath, output: ScriptCompilationOutput.Assembly);
		_ = Compile(assembly);
		Assert.That(Find(main), Is.Null, "--compile keeps none");
		Assert.That(LaunchRecord.KeyOf(new ScriptCompileRequest { SourceText = "x := 1\n" }), Is.Null, "source without a file has none");
		_ = Compile(main);
		Assert.That(Find(main), Is.Not.Null);
	}

	// A medium launch takes no record labelled low and no record whose entries it would not take;
	// a low launch takes a medium record. A medium compile replaces a low record.
	[Test]
	public void ARecordIsUsedOnlyWhereEveryEntryIsTrusted()
	{
#if WINDOWS
		const uint low = 0x1000, medium = 0x2000;
		if (CompiledStore.Level != medium)
			Assert.Ignore("The expectations are those of a medium process.");
		var main = Request(WriteProgram());
		_ = Compile(main);
		var hit = Find(main);
		Assert.That(hit, Is.Not.Null);
		void Label(string key)
		{
			using var icacls = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"),
				$"\"{Path.Combine(CompiledStore.Folder, key)}\" /setintegritylevel L") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
			Assert.That(icacls.WaitForExit(30000) && icacls.ExitCode == 0, Is.True, "icacls labelled the entry low");
		}
		try
		{
			Label(hit.Key);
			Assert.That(Find(main), Is.Null, "a medium launch takes no low record");
			_ = Compile(main);
			Assert.That(Find(main), Is.Not.Null, "a medium compile replaced the low record");
			var named = hit.Graph.Merged.Length != 0 ? hit.Graph.Merged[0].CodeId
				: hit.Graph.GetUnit(hit.Graph.Instances[^1].CodeId).Descriptor.Key;
			Label(named);
			Assert.That(Find(main), Is.Null, "a medium launch takes no record that names a low entry");
			CompiledStore.Level = low;
			Assert.That(Find(main), Is.Null, "a low launch has a record of its own");
			_ = Compile(main);
			Assert.That(Find(main), Is.Not.Null, "a low launch takes its record of medium and low entries");
			CompiledStore.Level = medium;
			Assert.That(Find(main), Is.Null, "and the medium one still names the low entry");
		}
		finally
		{
			CompiledStore.Level = medium;
			CompiledStore.ClearMemory();
		}
#else
		Assert.Ignore("Windows labels entries by integrity level.");
#endif
	}

	// Each integrity level keeps a record of its own: a level that may
	// neither use nor replace another's record still records its own launches.
	[Test]
	public void EachLevelKeepsItsOwnRecord()
	{
#if WINDOWS
		const uint low = 0x1000, medium = 0x2000;
		if (CompiledStore.Level != medium)
			Assert.Ignore("The expectations are those of a medium process.");
		var main = Request(WriteProgram());
		try
		{
			_ = Compile(main);
			var mediumKey = Find(main).Key;
			CompiledStore.Level = low;
			Assert.That(LaunchRecord.KeyOf(main), Is.Not.EqualTo(mediumKey));
			Assert.That(Find(main), Is.Null, "a low launch does not take the medium record");
			_ = Compile(main);
			Assert.That(Find(main), Is.Not.Null, "a low compile records for low");
			CompiledStore.Level = medium;
			Assert.That(Find(main)?.Key, Is.EqualTo(mediumKey), "the medium record stays");
		}
		finally
		{
			CompiledStore.Level = medium;
			CompiledStore.ClearMemory();
		}
#else
		Assert.Ignore("Windows labels entries by integrity level.");
#endif
	}

	// Whatever is wrong with a record, a launch compiles as usual and never fails because of it.
	[Test]
	public void AFaultyRecordIsAMiss()
	{
		Assert.That(Runner.TryLaunchRecorded(new CliCommand { Kind = CliCommandKind.RunSource, ScriptName = PathOf("bad\0name.ahk") }, out _, out _), Is.False,
			"a request no record can be found for");
		var main = Request(WriteProgram());
		var compiled = Compile(main);
		var key = Find(main).Key;
		var record = CompiledStore.Read(key);
		var badCount = (byte[])record.Clone();
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badCount.AsSpan(sizeof(int)), int.MaxValue);
		CompiledStore.Write(key, badCount, replace: true);
		Assert.That(Find(main), Is.Null, "a record that claims more sealed instances than its graph has");
		CompiledStore.Write(key, record[..^1], replace: true);
		Assert.That(Find(main), Is.Null, "a record whose graph does not decode");
		Assert.That(Runner.TryLaunchRecorded(new CliCommand { Kind = CliCommandKind.RunSource, ScriptName = main.ScriptPath, NameNoExt = "main" }, out _, out _), Is.False);
		var graph = compiled.CompiledGraph;
		var instances = graph.Instances.ToArray();
		var first = instances[0];
		instances[0] = first with { Source = first.Source with { Files = [null], GroupFiles = [0] } };
		LaunchRecord.Keep(key, [], graph with { Instances = instances, Merged = [] }, graph.Instances.Length, null,
			new Dictionary<string, (string Text, int CodePage)>());
		Assert.That(LaunchRecord.Unmerged(key), Is.Null, "a layout hint with a missing source file is a miss");
	}

	[TestCase(false), TestCase(true)]
	public void RecordListCountsFitTheirSerializedBytes(bool decoded)
	{
		var main = Request(WriteProgram());
		_ = Compile(main);
		var key = Find(main).Key;
		var record = CompiledStore.Read(key);
		const int payloadLength = 256 << 10;
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(record.AsSpan(0, sizeof(int)));
		writer.Write(0);
		CompiledUnitFormat.WriteText(writer, null);
		CompiledUnitFormat.WriteText(writer, null);
		if (decoded) writer.Write(0);
		writer.Write(payloadLength);
		writer.Flush();
		stream.SetLength(stream.Length + payloadLength);
		CompiledStore.Write(key, stream.ToArray(), replace: true);
		Assert.That(CompiledStore.Read(key), Is.Not.Null);
		foreach (var layoutHint in new[] { false, true })
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			object hit = layoutHint ? LaunchRecord.Unmerged(key) : LaunchRecord.Find(key);
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.That(hit, Is.Null);
			Assert.That(allocated, Is.LessThan(1L << 20), "an impossible count is rejected before allocating its tuple array");
		}
	}

	// Writers racing to keep the record of one script: each publishes a whole record, a reader never sees a torn one, and the
	// record that stays is used only if it describes the files as they are.
	[Test]
	public void RacingWritersLeaveAWholeRecord()
	{
		var main = Request(WriteProgram());
		_ = Compile(main);
		var key = Find(main).Key;
		var older = CompiledStore.Read(key);
		Write("Mod.ahk", "#Warning recorded-warning\nM() => 5\n");
		_ = Compile(main);
		CompiledStore.ClearMemory();
		var newer = CompiledStore.Read(key);
		Assert.That(newer, Is.Not.EqualTo(older));
		var file = Path.Combine(CompiledStore.Folder, key);
		var torn = 0;
		using var stop = new CancellationTokenSource();
		var reader = Task.Run(() =>
		{
			while (!stop.IsCancellationRequested)
			{
				byte[] content;
				try
				{
					using var handle = File.OpenHandle(file);
					content = CompiledStore.ReadWhole(handle, key);
				}
				catch (IOException) { continue; }
				catch (UnauthorizedAccessException) { continue; }
				if (content == null || !content.AsSpan().SequenceEqual(older) && !content.AsSpan().SequenceEqual(newer))
					_ = Interlocked.Increment(ref torn);
			}
		});
		Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => CompiledStore.Write(key, i % 2 == 0 ? older : newer, replace: true));
		stop.Cancel();
		reader.Wait();
		Assert.That(torn, Is.Zero, "every read gave one whole record");
		CompiledStore.ClearMemory();
		var kept = CompiledStore.Read(key);
		Assert.That(kept, Is.EqualTo(older).Or.EqualTo(newer));
		Assert.That(Find(main) != null, Is.EqualTo(kept.AsSpan().SequenceEqual(newer)), "only the record of the files as they are holds");
	}

#if !WINDOWS
	// On Linux and macOS a record is used only from the user's own folder, closed to others.
	[Test]
	public void ARecordInAFolderOpenToOthersIsNotUsed()
	{
		if (OperatingSystem.IsWindows()) { Assert.Ignore("Unix file permissions are required."); return; }
		var main = Request(WriteProgram());
		_ = Compile(main);
		Assert.That(Find(main), Is.Not.Null);
		var mode = File.GetUnixFileMode(CompiledStore.Folder);
		try
		{
			File.SetUnixFileMode(CompiledStore.Folder, mode | UnixFileMode.OtherWrite | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
			Assert.That(Find(main), Is.Null, "a folder others can write");
		}
		finally { File.SetUnixFileMode(CompiledStore.Folder, mode); }
		Assert.That(Find(main), Is.Not.Null);
	}
#endif
}
