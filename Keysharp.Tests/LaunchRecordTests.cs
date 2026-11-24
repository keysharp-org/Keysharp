using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// Launch records (stage K, D20, D25): every input a compile read decides whether a launch may load its program without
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
	// nothing, an imported file, inline C# from a file of its own and a .cks with no source beside it.
	private string WriteProgram()
	{
		Write("main.ahk", Directives + "#Include \"inc.ahk\"\n#Include <LibInc>\n#Import \"Mod\" { M }\n#Import \"Found\" { F }\n"
			+ "#Import \"Inl\" as Inl\n#Import \"Sealed\" { S }\nFileAppend(IncValue LibValue M() F() Inl.Twice(2) S() \"`n\", \"*\")\n");
		Write("inc.ahk", "IncValue := 1\n");
		Write("other/LibInc.ahk", "LibValue := 2\n");
		Write("Mod.ahk", "#Warning recorded-warning\nM() => 3\n");
		Write("other/Found.ahk", "F() => 4\n");
		Write("Inl.ahk", "#CSharp \"helper.cs\"\n");
		Write("helper.cs", "public static object Twice(object x) => (long)x * 2;\n");
		WriteSealed("S() => 6\n");
		Environment.SetEnvironmentVariable("AhkLibPath", PathOf("other"));
		return PathOf("main.ahk");
	}

	// Sealed.cks, compiled from a source that is then removed.
	private void WriteSealed(string text)
	{
		Write("Sealed.ahk", Directives + text);
		var bytes = Compile(Request(PathOf("Sealed.ahk"), output: ScriptCompilationOutput.Assembly)).AssemblyBytes;
		File.WriteAllBytes(PathOf("Sealed.cks"), bytes);
		File.Delete(PathOf("Sealed.ahk"));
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
		Changes("a .cks file's bytes", () => WriteSealed("S() => 7\n"));
		Changes("a library folder created before the one that had the file", () => Directory.CreateDirectory(PathOf("Lib")));
		Changes("a <lib> include created in an earlier folder", () => Write("Lib/LibInc.ahk", "LibValue := 5\n"));
		Changes("a module created where a lookup found nothing", () => Write("Found.ahk", "F() => 8\n"));
		Changes("a source created beside a .cks", () => Write("Sealed.ahk", "S() => 9\n"));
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

	// A record loads the code a clean compile gives: the same graph bytes, warnings and output, also after an edit.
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
			Assert.That(CompiledUnitFormat.Pack(hit.Graph, interfaces: false), Is.EqualTo(CompiledUnitFormat.Pack(clean.CompiledGraph, interfaces: false)), step + ": graph");
			Assert.That(hit.Warnings ?? "", Is.EqualTo(clean.WarningText ?? ""), step + ": warnings");
			Assert.That(CompiledUnitFormat.Pack(compiled.CompiledGraph, interfaces: false), Is.EqualTo(CompiledUnitFormat.Pack(clean.CompiledGraph, interfaces: false)), step + ": the recording compile");
			Assert.That(RunGraph(hit.Graph), Is.EqualTo(output), step + ": output");
		}
		Same("first", "123446\n");
		Write("Mod.ahk", "#Warning recorded-warning\nM() => 5\n");
		Same("an edit", "125446\n");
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

	// D13 with low against medium: a medium launch takes no record labelled low and no record whose entries it would not take;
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

	// Each integrity level keeps a record of its own (D13 stays as it is for the entries a record names): a level that may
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
		Assert.That(Runner.TryLaunchRecorded(new CliCommand { Kind = CliCommandKind.RunSource, ScriptName = PathOf("bad\0name.ahk") }, out _), Is.False,
			"a request no record can be found for");
		var main = Request(WriteProgram());
		_ = Compile(main);
		var key = Find(main).Key;
		using (var garbage = new MemoryStream())
		using (var writer = new BinaryWriter(garbage))
		{
			writer.Write(2);
			writer.Write(0);
			writer.Write(false);
			writer.Write(0);
			writer.Write(0);
			writer.Write(0);
			writer.Write(new byte[] { 0x4b, 0x53, 0x43, 0x47, 5, 0, 0, 0, 0xff, 0xff, 0xff, 0x7f, 1, 2, 3 });
			writer.Flush();
			CompiledStore.Write(key, garbage.ToArray(), replace: true);
		}
		Assert.That(Find(main), Is.Null, "a record whose graph does not decode");
		Assert.That(Runner.TryLaunchRecorded(new CliCommand { Kind = CliCommandKind.RunSource, ScriptName = main.ScriptPath, NameNoExt = "main" }, out _), Is.False);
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
				byte[] bytes;
				try { bytes = File.ReadAllBytes(file); }
				catch (IOException) { continue; }
				catch (UnauthorizedAccessException) { continue; }
				var content = CompiledStore.Decode(key, bytes);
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
	// On Linux and macOS a record is used only from the user's own folder, closed to others (design 3.5).
	[Test]
	public void ARecordInAFolderOpenToOthersIsNotUsed()
	{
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
