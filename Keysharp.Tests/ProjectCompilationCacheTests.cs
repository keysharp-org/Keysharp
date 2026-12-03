using Keysharp.Compilation;
using Keysharp.Components.Scripting;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Module")]
public class ProjectCompilationCacheTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n#SingleInstance Off\n";
	private const string Library = "First() => 1\nSecond() => 2\n";
	private string root;
	private string previousStore;
	private ProjectCompilationCache cache;

	[SetUp]
	public void CreateProject()
	{
		root = Directory.CreateTempSubdirectory("ks-project-cache-").FullName;
		previousStore = CompiledStore.Folder;
		CompiledStore.Folder = Path.Combine(root, "store");
		cache = new();
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Library);
	}

	[TearDown]
	public void DeleteProject()
	{
		CompiledStore.Folder = previousStore;
		try { Directory.Delete(root, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
	}

	private ScriptCompilationResult Compile(string body, bool text = false, bool generated = false, string directives = Directives, string file = "main.ahk", string includeFile = null)
	{
		var source = directives + body;
		var path = Path.Combine(root, file);
		if (!text) File.WriteAllText(path, source);
		var (bytes, error, result) = new CompilerHelper { ProjectCache = cache }.CompileCodeToByteArray(
			text ? source : path, "cache-" + Path.GetFileNameWithoutExtension(file), emitCode: generated, output: ScriptCompilationOutput.InMemory,
			includeDirOverride: root, sourceIsFile: !text, reportUnitReuse: true, includeFile: includeFile);
		Assert.That(bytes, Is.Not.Null, error);
		return result;
	}

	// The next compile runs as in a new process, whose snapshot can only come from the launch record.
	private void Restart(bool restart = true)
	{
		if (!restart) return;
		cache = new();
		CompiledStore.ClearMemory();
	}

	[Test]
	public void InlineWarningsKeepSourceOrder()
	{
		var firstPath = Path.Combine(root, "First.ahk");
		const string first = "#CSharp\n#warning First warning\npublic static object F() => 1L;\n#EndCSharp\n";
		File.WriteAllText(firstPath, first);
		File.WriteAllText(Path.Combine(root, "Second.ahk"), "#CSharp\n#warning Second warning\npublic static object G() => 1L;\n#EndCSharp\n");
		const string main = "#Import \"First.ahk\" { F }\n#Import \"Second.ahk\" { G }\nValue := F() + G()\n";
		var fresh = Compile(main);
		Assert.That(fresh.Warnings, Does.Contain("First warning").And.Contain("Second warning"));
		File.WriteAllText(firstPath, first.Replace("1L", "2L"));
		var mixed = Compile(main);
		Assert.That(mixed.UnitReuseReport.Instances.Single(instance => instance.Files.Any(file => Path.GetFileName(file) == "First.ahk")).Emitted, Is.True);
		Assert.That(mixed.UnitReuseReport.Instances.Single(instance => instance.Files.Any(file => Path.GetFileName(file) == "Second.ahk")).Reused, Is.True);
		Assert.That(mixed.Warnings, Is.EqualTo(fresh.Warnings));
	}

	// A library's #Module AHK is what the main script's dynamic names fall back to, also when the library comes from the cache.
	[Test]
	public void CachedLibraryAhkModule()
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Library + "#Module AHK\nHelper() => 5\n");
		const string main = "#Import \"Lib\" as Lib\nResult := Lib.First()\nFileAppend(%\"Helper\"%(), \"*\")\n";
		Assert.That(RunGraph(Compile(main).CompiledGraph), Is.EqualTo("5"));
		var edited = Compile(main + "Extra := 1\n");
		Assert.That(edited.UnitReuseReport.FrontendCache, Is.EqualTo("hit"));
		Assert.That(RunGraph(edited.CompiledGraph), Is.EqualTo("5"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AbsoluteRootPathAliasesKeepLibrariesReusable(bool restart)
	{
		var path = Path.Combine(root, "main.ahk");
		var alias = Path.Combine(root, ".", "main.ahk");
		const string main = Directives + "#Import \"Lib\" as Lib\nFileAppend(Lib.First(), \"*\")\n";
		File.WriteAllText(path, main);
		IScriptCompiler compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
		var request = new ScriptCompileRequest { ScriptPath = alias, CompilationName = "cache-main", ReportUnitReuse = true };
		var first = compiler.Compile(request);
		Assert.That(first.Success, Is.True, first.ErrorText);
		var record = LaunchRecord.Find(request);
		Assert.That(record, Is.Not.Null);
		Assert.That(record.Inputs.Where(input => input.Kind == CompileInputs.Kind.Content).Select(input => input.Name),
			Does.Contain(path).And.Not.Contain(alias));
		if (restart)
		{
			compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
			CompiledStore.ClearMemory();
		}
		File.WriteAllText(path, main.Replace("Lib.First()", "Lib.First() + 3"));
		var edited = compiler.Compile(request);
		Assert.That(edited.Success, Is.True, edited.ErrorText);
		Assert.That(edited.UnitReuseReport.FrontendCache, Is.EqualTo(restart ? "record" : "hit"));
		Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(edited.UnitReuseReport.Instances.Where(instance => !instance.IsEntryInstance)
			.All(instance => instance.Reused && !instance.Lowered && !instance.Emitted), Is.True);
		Assert.That(RunGraph(edited.RuntimeGraph), Is.EqualTo("4"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PrivateNameKeys(bool restart)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Library + "_Shared := 7\n_Private := 2\n");
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "Third() => 3\n_Shared := 9\n");
		const string main = "#Import \"Lib\" {First, _Private}\n#Import \"Other\" {Third}\n_Shared := 4\nFileAppend(First() + Third() + _Private + _Shared, \"*\")\n";
		var first = Compile(main);
		var input = first.LoweringInputs.Single(input => input.File == first.ScriptPath);
		Restart(restart);
		var reused = Compile(main);
		var current = reused.LoweringInputs.Single();
		Assert.That(reused.UnitReuseReport.FrontendCache, Is.EqualTo(restart ? "record" : "hit"));
		Assert.That(reused.UnitReuseReport.FrontendFilesReused, Is.EqualTo(2));
		Assert.That((current.SourceKey, current.SurfaceKey), Is.EqualTo((input.SourceKey, input.SurfaceKey)));
		Assert.That(reused.RuntimeGraph.EntryUnit.Descriptor.Key, Is.EqualTo(first.RuntimeGraph.EntryUnit.Descriptor.Key));
		Assert.That(reused.RuntimeGraph.EntryUnit.Descriptor.CodeId, Is.EqualTo(first.RuntimeGraph.EntryUnit.Descriptor.CodeId));
		Assert.That(reused.UnitReuseReport.Instances.All(instance => !instance.Lowered && !instance.Emitted), Is.True);
		Assert.That(RunGraph(reused.CompiledGraph), Is.EqualTo("10"), "explicit imports of underscore names remain available");
	}

	[Test]
	public void PreincludeWorkingDirectory()
	{
		var previousDirectory = Directory.GetCurrentDirectory();
		try
		{
			foreach (var (folder, value) in new[] { ("A", 1), ("B", 2) })
			{
				var directory = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
				File.WriteAllText(Path.Combine(directory, "pre.ahk"), $"PreValue := {value}\n");
			}
			const string main = "#Import \"Lib\" as Lib\nResult := Lib.First()\nFileAppend(PreValue, \"*\")\n";
			Directory.SetCurrentDirectory(Path.Combine(root, "A"));
			var first = Compile(main, includeFile: "pre.ahk");
			Assert.That(RunGraph(first.CompiledGraph), Is.EqualTo("1"));
			Assert.That(Compile(main + "Extra := 0\n", includeFile: "pre.ahk").UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
			Directory.SetCurrentDirectory(Path.Combine(root, "B"));
			var second = Compile(main + "Extra := 1\n", includeFile: "pre.ahk");
			Assert.That(second.UnitReuseReport.FrontendFilesReused, Is.Zero);
			Assert.That(RunGraph(second.CompiledGraph), Is.EqualTo("2"));
		}
		finally { Directory.SetCurrentDirectory(previousDirectory); }
	}

	[TestCase(false)]
	[TestCase(true)]
	public void GeneratedSyntaxRetention(bool generated)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Library
			+ "#CSharp\npublic static object InlineValue() => 3L;\n#EndCSharp\n");
		const string main = "#Import \"Lib\" as Lib\nResult := Lib.First()\n";
		_ = Compile(main, generated: generated);
		var edited = Compile(main + "Extra := 4\n", generated: generated);
		Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(edited.UnitReuseReport.FrontendCache, generated ? Does.StartWith("parsed:") : Is.EqualTo("hit"));
		if (generated)
		{
			Assert.That(edited.ProjectSnapshot, Is.Null);
			Assert.That(edited.GeneratedCode, Does.Contain("First"));
			Assert.That(edited.InlineCode, Does.Contain("InlineValue"));
		}
		if (!generated)
		{
			var printed = Compile(main + "Extra := 5\n", generated: true);
			Assert.That(printed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
			Assert.That(printed.GeneratedCode, Does.Contain("First"));
			Assert.That(printed.InlineCode, Does.Contain("InlineValue"));
		}
	}

	[Test]
	public void GeneratedSyntaxRelease()
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Library
			+ "#CSharp\npublic static object InlineValue() => 3L;\n#EndCSharp\n");
		const string main = "#Import \"Lib\" as Lib\nResult := Lib.First()\n";
		_ = Compile(main, generated: true);
		var generated = Compile(main + "Extra := 1\n", generated: true);
		Assert.That(generated.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(generated.ProjectSnapshot, Is.Null);
		var ordinary = Compile(main + "Extra := 2\n");
		Assert.That(ordinary.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(ordinary.UnitReuseReport.FrontendCache, Is.EqualTo("hit"));
		cache.Clear();
		Assert.That(generated.GeneratedCode, Does.Contain("First"));
		Assert.That(generated.InlineCode, Does.Contain("InlineValue"), "the earlier generated result keeps its lazy view");
		var printed = Compile(main + "Extra := 3\n", generated: true);
		Assert.That(printed.UnitReuseReport.FrontendFilesReused, Is.Zero);
		Assert.That(printed.GeneratedCode, Does.Contain("First"));
		Assert.That(printed.InlineCode, Does.Contain("InlineValue"));
	}

	[Test]
	public void CacheReleaseRecovery()
	{
		IScriptCompiler compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
		var path = Path.Combine(root, "main.ahk");
		var request = new ScriptCompileRequest { ScriptPath = path, CompilationName = "release-cache", ReportUnitReuse = true };
		const string main = Directives + "#Import \"Lib\" as Lib\nResult := Lib.First()\n";
		File.WriteAllText(path, main);
		var first = compiler.Compile(request);
		Assert.That(first.Success, Is.True, first.ErrorText);
		File.WriteAllText(path, main + "Extra := 1\n");
		var warm = compiler.Compile(request);
		Assert.That(warm.Success, Is.True, warm.ErrorText);
		Assert.That(warm.UnitReuseReport.FrontendCache, Is.EqualTo("hit"));

		compiler.ReleaseCaches();
		File.WriteAllText(path, main + "Extra := 2\n");
		var recovered = compiler.Compile(request);
		Assert.That(recovered.Success, Is.True, recovered.ErrorText);
		Assert.That(recovered.UnitReuseReport.FrontendCache, Is.EqualTo("record"));
		Assert.That(recovered.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(recovered.UnitReuseReport.Instances.Where(instance => !instance.IsEntryInstance)
			.All(instance => instance.Reused && !instance.Lowered && !instance.Emitted), Is.True);
	}

	[TestCase(false, false, false)]
	[TestCase(true, false, false)]
	[TestCase(true, true, false)]
	[TestCase(false, false, true)]
	public void AChangedMainUsesCompleteCachedLibraryDeclarations(bool text, bool generated, bool restart)
	{
		var first = Compile("#Import \"Lib\" as Lib\nCompute() => Lib.First()\nResult := Compute()\n", text, generated);
		const string changed = "#Import \"Lib\" as Lib\nCompute() {\nvalue := Lib.Second()\nreturn value + 3\n}\nResult := Compute()\nExtra := 4\n";
		Restart(restart);
		var second = Compile(changed, text, generated);
		Assert.That(second.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), second.UnitReuseReport.FrontendCache);
		Assert.That(second.UnitReuseReport.FrontendCache, generated ? Does.StartWith("parsed:") : Is.EqualTo(restart ? "record" : "hit"));
		Assert.That(second.UnitReuseReport.Instances.Single(instance => instance.IsEntryInstance).Emitted, Is.True);
		Assert.That(second.UnitReuseReport.Instances.Where(instance => !instance.IsEntryInstance)
			.All(instance => instance.Reused && !instance.Lowered && !instance.Emitted), Is.True);
		Assert.That(second.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(1));
		if (generated)
		{
			Assert.That(first.GeneratedCode, Does.Contain("Second"));
			Assert.That(second.GeneratedCode, Does.Contain("Second"));
			Assert.That(second.UnitCode.Count, Is.EqualTo(first.UnitCode.Count));
		}
		cache = new();
		var fresh = Compile(changed, text, generated: true);
		Assert.That(second.CompiledGraph.EntryUnit.Descriptor.CodeId, Is.EqualTo(fresh.CompiledGraph.EntryUnit.Descriptor.CodeId));
		Assert.That(second.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(fresh.CompiledGraph.EntryUnit.CodeImage),
			"a fresh generated-code request yields the entry image of the reusing compile");
	}

	[TestCase("class Derived extends Base {\n}\nResult := Derived().Value()\n", false, TestName = nameof(MainTypeDeclarationsUseTheCompleteFrontend) + "(ScriptClass,WarmCompiler)")]
	[TestCase("#CSharp\npublic static object InlineValue() => 1L;\n#EndCSharp\nResult := InlineValue()\n", false, TestName = nameof(MainTypeDeclarationsUseTheCompleteFrontend) + "(InlineCSharp,WarmCompiler)")]
	[TestCase("class Derived extends Base {\n}\nResult := Derived().Value()\n", true, TestName = nameof(MainTypeDeclarationsUseTheCompleteFrontend) + "(ScriptClass,RestartedCompiler)")]
	[TestCase("#CSharp\npublic static object InlineValue() => 1L;\n#EndCSharp\nResult := InlineValue()\n", true, TestName = nameof(MainTypeDeclarationsUseTheCompleteFrontend) + "(InlineCSharp,RestartedCompiler)")]
	public void MainTypeDeclarationsUseTheCompleteFrontend(string body, bool restart)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "class Base {\nValue() => 1\n}\n");
		var main = "#Import \"Lib\" {Base}\n" + body;
		_ = Compile(main);
		Restart(restart);
		var edited = Compile(main + "Extra := 4\n");
		Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(restart ? 0 : 1));
		Assert.That(edited.ProjectSnapshot, Is.Null);
		Assert.That(edited.UnitReuseReport.FrontendCache, Is.EqualTo(restart ? "root-settings" : "parsed:root-settings"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AChangedMainDefineRecompilesConditionalCallsInImportedCSharp(bool restart)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), """
			#CSharp
			public static long Marks() {
				long count = 0;
				System.Diagnostics.Trace.WriteLine(++count);
				return count;
			}
			#EndCSharp
			""");
		const string main = "#Import \"Lib\" {Marks}\nFileAppend Marks(), \"*\"\n";
		_ = Compile(main, directives: Directives + "#undef TRACE\n");
		Restart(restart);
		var edited = Compile(main, directives: Directives + "#define TRACE\n");
		Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(restart ? 0 : 1));
		Assert.That(edited.UnitReuseReport.Instances.Single(instance => !instance.IsEntryInstance).Emitted, Is.True);
		Assert.That(RunGraph(edited.CompiledGraph), Is.EqualTo("1"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void LibraryContentIsValidatedEvenWhenItsTimestampIsUnchanged(bool restart)
	{
		const string main = "#Import \"Lib\" as Lib\nResult := Lib.First()\n";
		_ = Compile(main);
		var path = Path.Combine(root, "Lib.ahk");
		var stamp = File.GetLastWriteTimeUtc(path);
		File.WriteAllText(path, Library.Replace("=> 1", "=> 7"));
		File.SetLastWriteTimeUtc(path, stamp);
		Restart(restart);
		var changed = Compile(main + "Extra := 4\n");
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.Zero);
		Assert.That(changed.UnitReuseReport.Instances.Single(instance => !instance.IsEntryInstance).Emitted, Is.True);
	}

	[Test]
	public void IncludedLibraryEdits()
	{
		var included = Path.Combine(root, "values.ahk");
		File.WriteAllText(included, "Included() => 1\n");
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Include \"values.ahk\"\nFirst() => Included()\n");
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
		const string main = "#Import \"Lib\" as Lib\n#Import \"Other\" as Other\nFileAppend(Lib.First() + Other.Second(), \"*\")\n";
		_ = Compile(main);
		var stamp = File.GetLastWriteTimeUtc(included);
		File.WriteAllText(included, "Included() => 7\n");
		File.SetLastWriteTimeUtc(included, stamp);
		var changed = Compile(main);
		Assert.That(changed.ProjectSnapshot, Is.Null);
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(changed.UnitReuseReport.Instances.Where(instance => instance.Emitted && !instance.IsEntryInstance)
			.SelectMany(instance => instance.Files).Select(Path.GetFileName), Does.Contain("Lib.ahk").And.Not.Contain("Other.ahk"));
		Assert.That(RunGraph(changed.CompiledGraph), Is.EqualTo("9"));
	}

	[Test]
	public void RootIncludeClosure()
	{
		const string included = "Origin() => A_LineFile\nIncludedValue := 7\n";
		foreach (var name in new[] { "A", "B", "C" }) File.WriteAllText(Path.Combine(root, name + ".ahk"), included);
		string Main(string name) => $"#Import \"Lib\" as Lib\n#Include \"{name}.ahk\"\nFileAppend(Origin() \"|\" IncludedValue \"|\" Lib.First(), \"*\")\n";
		var first = Compile(Main("A"));
		var library = first.CompiledGraph.Instances.Single(instance => instance.CodeId != first.CompiledGraph.EntryUnit.Descriptor.CodeId).CodeId;
		Assert.That(RunGraph(first.CompiledGraph), Is.EqualTo(Path.Combine(root, "A.ahk") + "|7|1"));
		var previous = "A";
		ScriptCompilationResult reused = null;
		foreach (var name in new[] { "B", "C" })
		{
			var changed = Compile(Main(name));
			Assert.That(changed.ProjectSnapshot, Is.Null, "a different include closure gets a fresh compiled projection");
			Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), "the unchanged imported parse group remains useful");
			File.WriteAllText(Path.Combine(root, previous + ".ahk"), included.Replace("7", "99"));
			reused = Compile(Main(name) + $"Extra := {(name == "B" ? 1 : 2)}\n");
			Assert.That(reused.UnitReuseReport.FrontendCache, Is.EqualTo("hit"), "an obsolete root include does not invalidate the current projection");
			Assert.That(reused.CompiledGraph.Instances.Where(instance => instance.CodeId != reused.CompiledGraph.EntryUnit.Descriptor.CodeId)
				.Select(instance => instance.CodeId), Is.EqualTo(new[] { library }));
			var files = reused.CompiledGraph.EntryInstance.Source.Files;
			Assert.That(files.Single(file => file.LookupPath == Path.Combine(root, name + ".ahk")).Text, Is.EqualTo(included));
			Assert.That(files.Select(file => file.LookupPath), Does.Not.Contain(Path.Combine(root, previous + ".ahk")));
			Assert.That(RunGraph(reused.CompiledGraph), Is.EqualTo(Path.Combine(root, name + ".ahk") + "|7|1"));
			var record = LaunchRecord.Find(new ScriptCompileRequest
			{
				ScriptPath = Path.Combine(root, "main.ahk"), CompilationName = "cache-main", Output = ScriptCompilationOutput.InMemory,
			});
			Assert.That(record, Is.Not.Null);
			Assert.That(record.Inputs.Where(input => input.Kind == CompileInputs.Kind.Content).Select(input => input.Name),
				Does.Not.Contain(Path.Combine(root, previous + ".ahk")));
			previous = name;
		}
		cache = new();
		var clean = Compile(Main("C") + "Extra := 2\n", generated: true);
		Assert.That((reused.CompiledGraph.EntryUnit.Descriptor.Key, reused.CompiledGraph.EntryUnit.Descriptor.CodeId),
			Is.EqualTo((clean.CompiledGraph.EntryUnit.Descriptor.Key, clean.CompiledGraph.EntryUnit.Descriptor.CodeId)));
		Assert.That(reused.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(clean.CompiledGraph.EntryUnit.CodeImage));
	}

	[Test]
	public void ParseBudget()
	{
		cache = new(0);
		const string main = "#Import \"Lib\" as Lib\nFileAppend(Lib.First(), \"*\")\n";
		_ = Compile(main, text: true);
		var second = Compile(main, text: true);
		Assert.That(second.ProjectSnapshot, Is.Null);
		Assert.That(second.UnitReuseReport.FrontendFilesReused, Is.Zero);
		Assert.That(second.UnitReuseReport.FrontendCache, Is.EqualTo("budget"));
		Assert.That(RunGraph(second.CompiledGraph), Is.EqualTo("1"));
	}

	[Test]
	public void FailedParsePublication()
	{
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
		const string main = "#Import \"Lib\" as Lib\n#Import \"Other\" as Other\nFileAppend(Lib.First() + Other.Second(), \"*\")\n";
		_ = Compile(main, text: true);
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "First( =>\n");
		var (bytes, error, _) = new CompilerHelper { ProjectCache = cache }.CompileCodeToByteArray(
			Directives + main, "cache-main", output: ScriptCompilationOutput.InMemory, includeDirOverride: root,
			sourceIsFile: false, reportUnitReuse: true);
		Assert.That(bytes, Is.Null);
		Assert.That(error, Is.Not.Empty);
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), Library);
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 3\n");
		var recovered = Compile(main, text: true);
		Assert.That(recovered.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), "the failed request preserves the prior successful generation");
		Assert.That(recovered.ProjectSnapshot, Is.Null);
		Assert.That(RunGraph(recovered.CompiledGraph), Is.EqualTo("4"));
	}

	[Test]
	public void UnreachableParseGroups()
	{
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
		const string both = "#Import \"Lib\" as Lib\n#Import \"Other\" as Other\nFileAppend(Lib.First() + Other.Second(), \"*\")\n";
		_ = Compile(both, text: true);
		var reduced = Compile("#Import \"Lib\" as Lib\nFileAppend(Lib.First(), \"*\")\n", text: true);
		Assert.That(reduced.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		var restored = Compile(both, text: true);
		Assert.That(restored.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), "only the current program's imported parse groups survive");
		Assert.That(RunGraph(restored.CompiledGraph), Is.EqualTo("3"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NewSyntheticLibraryStorageFallsBackToSourceCompilation(bool restart)
	{
		_ = Compile("#Import \"Lib\" as Lib\nResult := Lib.First()\n");
		Restart(restart);
		var changed = Compile("#Import \"Lib\" as Lib\n#Import \"Lib\" {Introduced}\nIntroduced := Lib.First()\nFileAppend(Introduced, \"*\")\n");
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(restart ? 0 : 1));
		Assert.That(changed.ProjectSnapshot, Is.Null);
		Assert.That(changed.CompiledGraph.Units.SelectMany(unit => unit.Descriptor.Modules)
			.SelectMany(module => module.Names).Any(name => name.Name == "Introduced"), Is.True);
		Assert.That(RunGraph(changed.CompiledGraph), Is.EqualTo("1"));
	}

	// An import the edited main script adds changes its directives, and the program has the newly imported file.
	[TestCase(false)]
	[TestCase(true)]
	public void AnAddedImportCompilesTheNewFile(bool restart)
	{
		File.WriteAllText(Path.Combine(root, "Added.ahk"), "Third() => 3\n");
		_ = Compile("#Import \"Lib\" as Lib\nResult := Lib.First()\n");
		Restart(restart);
		var changed = Compile("#Import \"Lib\" as Lib\n#Import \"Added\" {Third}\nResult := Lib.First() + Third()\n");
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(restart ? 0 : 1));
		Assert.That(changed.ProjectSnapshot, Is.Null);
		Assert.That(changed.UnitReuseReport.Instances.SelectMany(instance => instance.Files).Select(Path.GetFileName), Does.Contain("Added.ahk"));
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void MovingRelativeImportsBetweenIncludesMatchesCleanStartup(bool restart, bool swap)
	{
		foreach (var name in new[] { "A", "B" })
		{
			var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
			File.WriteAllText(Path.Combine(directory, "choice.ahk"), "#Import \"Lib.ahk\" as Choice\n");
			File.WriteAllText(Path.Combine(directory, "other.ahk"), "#Import \"Lib.ahk\" as Other\n");
			File.WriteAllText(Path.Combine(directory, "Lib.ahk"), $"#Startup FileAppend(\"{name}\", \"*\")\nTag() => \"{name}\"\n");
		}
		string Main(string choice, string other) => $"#Include \"{choice}/choice.ahk\"\n"
			+ (swap ? $"#Include \"{other}/other.ahk\"\n" : "#Import \"B/Lib.ahk\" as Other\n")
			+ "FileAppend(\"|\" Choice.Tag() Other.Tag(), \"*\")\n";

		var original = RunGraph(Compile(Main("A", "B")).CompiledGraph);
		Assert.That(original, Is.EqualTo("AB|AB").Or.EqualTo("BA|AB"));
		Restart(restart);
		var changed = Main("B", "A");
		var edited = Compile(changed);

		Restart();
		CompiledStore.Folder = Path.Combine(root, "clean");
		var clean = Compile(changed);
		Assert.That(clean.UnitReuseReport.Instances.Any(instance => instance.Reused), Is.False);
		var expected = RunGraph(clean.CompiledGraph);
		Assert.That(expected, Is.EqualTo(swap ? $"{original[1]}{original[0]}|BA" : "B|BB"));
		Assert.That(RunGraph(edited.CompiledGraph), Is.EqualTo(expected));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void InMemorySourceResolvesImportsFromItsCurrentDirectory(bool relativeIncludeDirectory)
	{
		foreach (var name in new[] { "A", "B" })
		{
			var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
			File.WriteAllText(Path.Combine(directory, "Lib.ahk"), $"#Startup FileAppend(\"{name}\", \"*\")\nTag() => \"{name}\"\n");
		}
		const string source = Directives + "#Import \"Lib.ahk\" as Choice\n#Import \"../B/Lib.ahk\" as Other\n"
			+ "FileAppend(\"|\" Choice.Tag() Other.Tag(), \"*\")\n";
		ScriptCompilationResult CompileText()
		{
			var (bytes, error, result) = new CompilerHelper { ProjectCache = cache }.CompileCodeToByteArray(source, "same",
				includeDirOverride: relativeIncludeDirectory ? "." : null, sourceIsFile: false, reportUnitReuse: true);
			Assert.That(bytes, Is.Not.Null, error);
			return result;
		}

		var previousDirectory = Directory.GetCurrentDirectory();
		try
		{
			Directory.SetCurrentDirectory(Path.Combine(root, "A"));
			_ = CompileText();
			Assert.That(CompileText().UnitReuseReport.FrontendFilesReused, Is.EqualTo(2));
			Directory.SetCurrentDirectory(Path.Combine(root, "B"));
			var switched = CompileText();
			Restart();
			CompiledStore.Folder = Path.Combine(root, "clean");
			var clean = CompileText();
			Assert.That(clean.UnitReuseReport.Instances.Any(instance => instance.Reused), Is.False);
			var expected = RunGraph(clean.CompiledGraph);
			Assert.That(expected, Is.EqualTo("B|BB"));
			Assert.That(RunGraph(switched.CompiledGraph), Is.EqualTo(expected));
		}
		finally { Directory.SetCurrentDirectory(previousDirectory); }
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AnEarlierModuleCandidateInvalidatesTheSnapshot(bool restart)
	{
		const string main = "#Import \"Lib\" as Lib\nResult := Lib.First()\n";
		_ = Compile(main);
		File.WriteAllText(Path.Combine(root, "Lib"), "First() => 9\n");
		Restart(restart);
		var changed = Compile(main.Replace("Lib.First()", "Lib.First() + 1"));
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.Zero);
		Assert.That(changed.UnitReuseReport.Instances.Single(instance => !instance.IsEntryInstance).Files.Select(Path.GetFileName), Is.EqualTo(new[] { "Lib" }));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void CyclicLibrariesRemainReusable(bool restart)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Other\" as Other\nFirst() => Other.Second()\n");
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "#Import \"Lib\" as Lib\nSecond() => 2\nEcho() => Lib.First()\n");
		_ = Compile("#Import \"Lib\" as Lib\nResult := Lib.First()\n");
		Restart(restart);
		var changed = Compile("#Import \"Lib\" as Lib\nResult := Lib.First() + 3\n");
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(2), changed.UnitReuseReport.FrontendCache);
		Assert.That(changed.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(1));
	}

	// Each edit in a new process takes the libraries from the record the last compile wrote, a compile that took them too,
	// and gives the program a compile of all files gives.
	[Test]
	public void EveryMainEditInANewProcessTakesTheRecordedLibraries()
	{
		File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Other\" {Second}\nFirst() => Second()\n");
		_ = Compile("#Import \"Lib\" as Lib\nResult := Lib.First()\n");
		ScriptCompilationResult edited = null;
		for (var edit = 1; edit <= 2; edit++)
		{
			Restart();
			edited = Compile($"#Import \"Lib\" as Lib\nResult := Lib.First() + {edit}\n");
			Assert.That(edited.UnitReuseReport.FrontendCache, Is.EqualTo("record"), "edit " + edit);
			Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(2));
			Assert.That(edited.UnitReuseReport.Instances.Where(instance => !instance.IsEntryInstance).All(instance => instance.Reused && !instance.Lowered), Is.True);
			Assert.That(edited.CompiledGraph.Units.All(unit => unit.CodeImage.Length != 0 && !unit.InMergedImage), Is.True,
				"a compile's graph holds every unit's own image, also those a merged image holds");
		}
		var memory = Compile("#Import \"Lib\" as Lib\nResult := Lib.First() + 3\n");
		Assert.That(memory.UnitReuseReport.FrontendCache, Is.EqualTo("hit"));
		var launch = LaunchRecord.Find(new ScriptCompileRequest
		{
			ScriptPath = Path.Combine(root, "main.ahk"), CompilationName = "cache-main", Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(launch, Is.Not.Null);
		Assert.That(launch.Inputs, Is.Unique, "replaying the libraries must not duplicate build inputs in the written launch record");
		Restart();
		CompiledStore.Folder = Path.Combine(root, "clean");
		var clean = Compile("#Import \"Lib\" as Lib\nResult := Lib.First() + 2\n");
		Assert.That(clean.UnitReuseReport.FrontendFilesReused, Is.Zero);
		Assert.That(edited.CompiledGraph.Units.Select(unit => unit.Descriptor.CodeId), Is.EquivalentTo(clean.CompiledGraph.Units.Select(unit => unit.Descriptor.CodeId)));
		Assert.That(edited.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(clean.CompiledGraph.EntryUnit.CodeImage));
	}

	// A store entry the record names that is gone, a library unit's or a merged image's, makes the record a miss.
	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void AMissingStoreEntryFallsBackToTheFullFrontend(bool merging, bool restart)
	{
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = merging;
			File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Other\" as Other\nFirst() => Other.Second()\n");
			File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
			var first = Compile("#Import \"Lib\" as Lib\nFileAppend(Lib.First(), \"*\")\n");
			var graph = first.CompiledGraph;
			File.Delete(Path.Combine(CompiledStore.Folder, merging ? graph.Merged.Single().CodeId
				: graph.Instances.Where((_, index) => index != graph.Schedule.Entry.InstanceIndex).Select(instance => graph.GetUnit(instance.CodeId).Descriptor.Key).First()));
			Restart(restart);
			CompiledStore.ClearMemory();
			var edited = Compile("#Import \"Lib\" as Lib\nFileAppend(Lib.First() + 3, \"*\")\n");
			Assert.That(edited.ProjectSnapshot, Is.Null);
			Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(restart ? 0 : 2));
			Assert.That(edited.UnitReuseReport.Instances.Count(instance => instance.Lowered), Is.EqualTo(merging ? 1 : 2));
			Assert.That(RunGraph(edited.CompiledGraph), Is.EqualTo("5"));
			Restart();
			Assert.That(Compile("#Import \"Lib\" as Lib\nFileAppend(Lib.First() + 4, \"*\")\n").UnitReuseReport.FrontendCache, Is.EqualTo("record"),
				"the compile that missed keeps a record of its own");
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	// The entries of a program in use stay in the store however it is used after a compile that took the libraries rewrote
	// its record: launched from the record, or its main script edited in a compiler that takes the libraries from memory or
	// from the record. A use every other day for longer than an unused entry lasts keeps every unit's entry and the merged
	// image, and the next main edit and the next library edit take them.
	[TestCase("launch", false)]
	[TestCase("launch", true)]
	[TestCase("memory", false)]
	[TestCase("memory", true)]
	[TestCase("record", false)]
	[TestCase("record", true)]
	public void AProgramInUseKeepsItsEntries(string use, bool merging)
	{
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = merging;
			File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Other\" as Other\nFirst() => Other.Second()\n");
			File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
			const string main = "#Import \"Lib\" as Lib\nResult := Lib.First() + ";
			_ = Compile(main + "0\n");
			var program = Compile(main + "1\n");
			Assert.That(program.UnitReuseReport.FrontendCache, Is.EqualTo("hit"));
			var launch = new ScriptCompileRequest { ScriptPath = Path.Combine(root, "main.ahk"), CompilationName = "cache-main", Output = ScriptCompilationOutput.InMemory };
			for (var day = 2; day <= 8; day += 2)
			{
				foreach (var file in Directory.GetFiles(CompiledStore.Folder))
					File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddDays(-2));
				if (use == "launch")
				{
					CompiledStore.ClearMemory();
					Assert.That(LaunchRecord.Find(launch), Is.Not.Null, "day " + day);
					continue;
				}
				Restart(use == "record");
				program = Compile(main + day + "\n");
				Assert.That(program.UnitReuseReport.FrontendCache, Is.EqualTo(use == "record" ? "record" : "hit"), "day " + day);
			}
			CompiledStore.Trim();
			var graph = program.CompiledGraph;
			Assert.That(graph.Units.Select(unit => unit.Descriptor.Key).Concat(graph.Merged.Select(image => image.CodeId))
				.Where(key => !File.Exists(Path.Combine(CompiledStore.Folder, key))), Is.Empty, "every unit's entry and the merged image stay");

			Restart();
			var edited = Compile(main + "9\n");
			Assert.That(edited.UnitReuseReport.FrontendCache, Is.EqualTo("record"));
			Assert.That(edited.UnitReuseReport.Instances.Where(instance => !instance.IsEntryInstance).All(instance => instance.Reused && !instance.Lowered), Is.True);
			File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 3\n");
			Restart();
			var library = Compile(main + "9\n");
			Assert.That(library.UnitReuseReport.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())),
				Is.EquivalentTo(new[] { "Other.ahk" }), "a library edit takes the unchanged library's unit from the store");
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	// Two scripts of the same libraries, edited in turn, each take the libraries, in one compiler or in new processes.
	[TestCase(false)]
	[TestCase(true)]
	public void TwoScriptsEditedInTurnBothTakeTheLibraries(bool restart)
	{
		const string main = "#Import \"Lib\" as Lib\nResult := Lib.First() + ";
		_ = Compile(main + "0\n");
		_ = Compile(main + "0\n", file: "other.ahk");
		for (var edit = 1; edit <= 4; edit++)
		{
			Restart(restart);
			var edited = Compile(main + edit + "\n", file: edit % 2 == 1 ? "main.ahk" : "other.ahk");
			Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), "edit " + edit);
			Assert.That(edited.UnitReuseReport.FrontendCache, Is.EqualTo("record"), "memory holds the other script's");
		}
	}

	[Test]
	public void ImportedStartupDirectivesSurviveAMainBodyEdit()
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#SingleInstance Off\n#NoTrayIcon\nFirst() => 1\n");
		const string diagnostics = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n";
		var first = Compile("#Import \"Lib\" as Lib\nResult := Lib.First()\n", directives: diagnostics);
		var edited = Compile("#Import \"Lib\" as Lib\nResult := Lib.First() + 1\n", directives: diagnostics);
		Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), edited.UnitReuseReport.FrontendCache);
		Assert.That(first.Manifest.NoTrayIcon, Is.True);
		Assert.That(first.Manifest.SingleInstance, Is.EqualTo("Off"));
		Assert.That(edited.Manifest.WriteBinary(), Is.EqualTo(first.Manifest.WriteBinary()));
		Assert.That(edited.CompiledGraph.Application.Manifest, Is.EqualTo(first.CompiledGraph.Application.Manifest));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ImportedCapabilityErrorRoutingSurvivesAMainBodyEdit(bool libraryErrorStdOut)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), (libraryErrorStdOut ? "#ErrorStdOut\n" : "")
			+ "#Requires capability ScreenCapture\nFirst() => 1\n");
		var diagnostics = (libraryErrorStdOut ? "" : "#ErrorStdOut\n") + "#Warn StdOut\n#Warn All, StdOut\n";
		_ = Compile("#Import \"Lib\" as Lib\nResult := Lib.First()\n", directives: diagnostics);
		const string changed = "#Import \"Lib\" as Lib\nResult := Lib.First() + 1\n";
		var edited = Compile(changed, directives: diagnostics);
		Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1), edited.UnitReuseReport.FrontendCache);
		Assert.That(edited.CompiledGraph.Application.ErrorStdOut, Is.True);
		Assert.That(edited.CompiledGraph.Application.CapabilityErrorStdOut, Is.True);
		cache = new();
		var clean = Compile(changed, directives: diagnostics);
		Assert.That(edited.CompiledGraph.Application.ErrorStdOut, Is.EqualTo(clean.CompiledGraph.Application.ErrorStdOut));
		Assert.That(edited.CompiledGraph.Application.CapabilityErrorStdOut, Is.EqualTo(clean.CompiledGraph.Application.CapabilityErrorStdOut));
		Assert.That(edited.CompiledGraph.Application.WarningMode, Is.EqualTo(clean.CompiledGraph.Application.WarningMode));
		Assert.That(edited.CompiledGraph.Units.SelectMany(unit => unit.Descriptor.Capabilities), Does.Contain("ScreenCapture"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AFirstMainEditKeepsTheLibraryMergedImage(bool text)
	{
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = true;
			File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Other\" as Other\nFirst() => Other.Second()\n");
			File.WriteAllText(Path.Combine(root, "Other.ahk"), "Second() => 2\n");
			var first = Compile("#Import \"Lib\" as Lib\nFileAppend(Lib.First(), \"*\")\n", text);
			var firstMerged = first.RuntimeGraph.Merged.Single();
			Assert.That(firstMerged.Instances, Has.Length.EqualTo(2));
			Assert.That(firstMerged.Instances, Does.Not.Contain(first.CompiledGraph.Schedule.Entry.InstanceIndex));
			var edited = Compile("#Import \"Lib\" as Lib\nFileAppend(Lib.First() + 3, \"*\")\n", text);
			var editedMerged = edited.RuntimeGraph.Merged.Single();
			Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(2), edited.UnitReuseReport.FrontendCache);
			Assert.That(editedMerged.CodeId, Is.EqualTo(firstMerged.CodeId));
			Assert.That(editedMerged.CodeImage, Is.SameAs(firstMerged.CodeImage));
			Assert.That(editedMerged.Instances, Does.Not.Contain(edited.CompiledGraph.Schedule.Entry.InstanceIndex));
			Assert.That(edited.UnitReuseReport.Merged.Single().Status, Is.EqualTo("kept"));
			Assert.That(edited.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(1));
			Assert.That(edited.CompiledGraph.Units.All(unit => unit.CodeImage.Length != 0), Is.True);
			Assert.That(RunGraph(edited.CompiledGraph), Is.EqualTo("5"));
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	[Test]
	public void LibrariesDependingOnMainUseTheCompleteFrontend()
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import __Main {Shared}\nFirst() => Shared\n");
		_ = Compile("#Import \"Lib\" as Lib\nShared := 1\nFileAppend(Lib.First(), \"*\")\n");
		var changed = Compile("#Import \"Lib\" as Lib\nShared := 2\nFileAppend(Lib.First(), \"*\")\n");
		Assert.That(changed.UnitReuseReport.FrontendFilesReused, Is.EqualTo(1));
		Assert.That(changed.ProjectSnapshot, Is.Null);
		Assert.That(changed.UnitReuseReport.FrontendCache, Is.EqualTo("parsed:root-dependency"));
		Assert.That(RunGraph(changed.CompiledGraph), Is.EqualTo("2"));
	}
}
