using System.Buffers.Binary;
using Keysharp.Compilation;
using Keysharp.Compilation.Syntax;
using Keysharp.Components.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NativeStore = Keysharp.Internals.Os.NativeLibraryStore;

namespace Keysharp.Tests;

/// <summary>
/// Units kept by their key: what each kind of edit compiles again, every
/// reusing compile against a clean one, and the store under them: links, trimming, last use, racing writers, damaged
/// entries and a changed build. Low against medium integrity is in <see cref="UnitMergeTests"/>; an elevated process is
/// tested by a script the maintainer runs.
/// </summary>
[TestFixture, Category("Module"), Category("Internal")]
public class UnitStoreTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";
	private string root;
	private string nativeFolder;
	private long nativeLimit;

	[SetUp]
	public void CreateRoot()
	{
		root = Directory.CreateTempSubdirectory("ks-unit-store-").FullName;
		nativeFolder = NativeStore.Folder;
		nativeLimit = NativeStore.Limit;
		NativeStore.Folder = Path.Combine(root, "deployment");
	}

	[TearDown]
	public void DeleteRoot()
	{
		CompilerHelper.Build = null;
#if WINDOWS
		CompiledStore.BeforeCreate = null;
#endif
		CompiledStore.Limit = 1L << 30;
		CompiledStore.RefreshInterval = TimeSpan.FromDays(1);
		NativeStore.Folder = nativeFolder;
		NativeStore.Limit = nativeLimit;
		try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
	}

	private static readonly (string File, string Text)[] Program =
	[
		("main.ahk", Directives + "#Import \"Lib\" { Value, Count, Speed, Echo }\n#Import \"CycA\" as CycA\n#Import \"Inl\" as Inl\n"
			+ "FileAppend(Echo(Value()) \"|\" Count(1, 2) \"|\" Speed() \"|\" CycA.Pair() \"|\" Inl.Twice(4) \"`n\", \"*\")\n"),
		("Lib.ahk", "#Include \"Lib.inc.ahk\"\nValue() => Base + 1\nCount(x, y) => x + y\nArrowHolder := Echo(x) => x\n#if FAST\nSpeed() => 2\n#else\nSpeed() => 1\n#endif\n"),
		("Lib.inc.ahk", "Base := 40\n"),
		("CycA.ahk", "#Import \"CycB\" as CycB\nPair() => Letter() CycB.Letter()\nLetter() => \"a\"\n"),
		("CycB.ahk", "#Import \"CycA\" as CycA\nLetter() => \"b\"\nEcho() => CycA.Letter()\n"),
		("Inl.ahk", "; above the block\n#CSharp\n"
			+ "[System.Diagnostics.Conditional(\"OPT\" + \"IONAL\")] private static void AddBonus(ref long value) => value++;\n"
			+ "public static object Twice(object x) { long value = (long)x * 2; AddBonus(ref value); return value; }\n#EndCSharp\n"),
		("Other.ahk", "Unrelated() => 3\n"),
	];

	[Test]
	public void StoreCleanupPreservesFixtureOverrides()
	{
		var sibling = Directory.CreateTempSubdirectory("keysharp-test-store-sibling-").FullName;
		using var cleanup = new TestDirectory(sibling);
		var sentinel = Path.Combine(sibling, "kept.txt");
		File.WriteAllText(sentinel, "kept");
		CompiledStore.Folder = sibling;
		Assert.That(RunScript(Directives + "FileAppend(\"pass\", \"*\")", "store-cleanup", true, false).Trim(), Is.EqualTo("pass"));
		Assert.That(File.ReadAllText(sentinel), Is.EqualTo("kept"));
	}

	// Every edit compiles only the affected units, and the reusing compile gives what a clean one gives: code, bindings,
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
		Edit("Lib.ahk", "; a comment\n\n" + Read("Lib.ahk").Replace("Value() =>", "  Value() =>").Replace("\n", "\r\n"));
		_ = Step("R3 comments, blank lines, indentation and line endings");
		Edit("Lib.inc.ahk", "; included comment\n\n" + Read("Lib.inc.ahk"));
		Edit("main.ahk", "; main comment\n\n" + Read("main.ahk").Replace("#Warn StdOut\n", "#Warn StdOut ; directive comment\n")
			.Replace("FileAppend(", "    FileAppend("));
		_ = Step("R3 formatting main and included code");
		Edit("Lib.ahk", Read("Lib.ahk").Replace("Base + 1", "Base + 1 ; trailing comment"));
		_ = Step("R3 a trailing code comment");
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
		defines = ["OPTIONAL"];
		Assert.That(Step("a conditional call whose symbol is a constant expression", "Inl.ahk").Output, Does.EndWith("|9\n"));
		defines = ["FAST"];
		Assert.That(Step("R10 a define that changes what survives", "Lib.ahk", "Inl.ahk").Output, Does.Contain("|2|"));
		defines = null;
		_ = Step("unchanged means still kept: back at older content");
		Edit("Inl.ahk", Read("Inl.ahk").Replace("; above the block", "; above the block, edited"));
		_ = Step("R12 a comment above #CSharp");
		Edit("Inl.ahk", Read("Inl.ahk").Replace("#CSharp\n", "#CSharp\n// inside the inline C# block\n"));
		_ = Step("D17 a comment inside #CSharp", "Inl.ahk");
		Edit("Inl.ahk", Read("Inl.ahk").Replace("* 2", "* 3"));
		Assert.That(Step("R12 an inline C# body", "Inl.ahk").Output, Does.EndWith("|12\n"));
		Edit("Lib.ahk", Read("Lib.ahk") + "Broken( =>\n");
		Assert.That(new CompilerHelper().CompileCodeToByteArray(main, "main").Bytes, Is.Null, "a failed compile");
		Edit("Lib.ahk", Read("Lib.ahk").Replace("Broken( =>\n", ""));
		_ = Step("a failed compile kept nothing and evicted nothing");
		CompilerHelper.Build = new string('0', 64);
		_ = Step("a changed build runs no entry of another", "main.ahk", "Lib.ahk", "CycA.ahk", "CycB.ahk", "Inl.ahk", "Other.ahk");
		CompilerHelper.Build = null;
		_ = Step("the build's own entries are still kept");
	}

	[TestCase(false, false), TestCase(true, false), TestCase(false, true)]
	public void FormattingReusesCodeWithFreshSites(bool debugInstrumentation, bool reopenMain)
	{
		CompiledStore.Folder = Path.Combine(root, "compiled");
		CompiledStore.ClearMemory();
		var main = Path.Combine(root, "main.ahk");
		var library = Path.Combine(root, "Lib.ahk");
		var source = Directives + (reopenMain ? "#Module __Main\n" : "") + "Fail() {\n\tthrow Error(\"failed\")\n}\nUnused() => NeverSet\n";
		File.WriteAllText(library, source);
		File.WriteAllText(main, Directives + "#Import \"Lib.ahk\" as Lib\ntry " + (reopenMain ? "Fail" : "Lib.Fail")
			+ "()\ncatch as e\n\tFileAppend(\"error:\" e.Line, \"*\")\n");
		var helper = new CompilerHelper { DebugInstrumentation = debugInstrumentation };
		var (bytes, text, before) = helper.CompileCodeToByteArray(main, "main", reportUnitReuse: true);
		Assert.That(bytes, Is.Not.Null, text);
		var beforeGraph = before.CompiledGraph;
		var line = reopenMain ? 7 : 6;
		Assert.That(RunGraph(beforeGraph), Does.EndWith("error:" + line));
		File.WriteAllText(library, "; moved\n\n" + source.Replace("\t", "    "));
		var (afterBytes, afterText, after) = helper.CompileCodeToByteArray(main, "main", reportUnitReuse: true);
		Assert.That(afterBytes, Is.Not.Null, afterText);
		Assert.That(after.UnitReuseReport.Instances.All(instance => instance.Reused), Is.True, "formatting lowers and emits nothing");
		var afterGraph = after.CompiledGraph;
		Assert.That(afterGraph.Instances.Select(instance => instance.CodeId), Is.EqualTo(beforeGraph.Instances.Select(instance => instance.CodeId)));
		var beforeSource = beforeGraph.Instances.Single(instance => instance.Source.Warnings.Any(warning => warning.Message.Contains("NeverSet"))).Source;
		var afterSource = afterGraph.Instances.Single(instance => instance.Source.Warnings.Any(warning => warning.Message.Contains("NeverSet"))).Source;
		var beforeWarning = beforeSource.Warnings.Single(warning => warning.Message.Contains("NeverSet"));
		var afterWarning = afterSource.Warnings.Single(warning => warning.Message.Contains("NeverSet"));
		Assert.That(afterSource.Sites[afterWarning.Site].Line, Is.EqualTo(beforeSource.Sites[beforeWarning.Site].Line + 2));
		Assert.That(RunGraph(afterGraph), Does.EndWith("error:" + (line + 2)));
	}

	// A surface holds only the bindings that can reach its file, and a custom AHK module is the unit of the file that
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
			("Param.ahk", "#Warn Unreachable, Off\n#Import \"M\" { * }\nGet(Pick) => Pick\n"),
			("Own.ahk", "#Warn Unreachable, Off\n#Import \"M\" { * }\nPick := 2\nGet() => Pick\n"),
			("Named.ahk", "#Warn Unreachable, Off\n#Import \"M\" { * }\n#Import \"Elsewhere\" { Pick }\nGet() => Pick\n"),
			("Hidden.ahk", "#Warn Unreachable, Off\n#Import \"M\" { * }\nGet() => IsSet(_Hidden) ? \"set\" : \"none\"\n"),
			("Custom.ahk", "#Module AHK\nExtra() => \"one\"\n"),
			("Uses.ahk", "Get() => Extra()\n"),
			("Reads.ahk", "Get() => IsSet(Everywhere) ? Everywhere : \"-\"\n"),
		];
		foreach (var (file, text) in files) File.WriteAllText(Path.Combine(root, file), text);
		var main = Path.Combine(root, "main.ahk");
		(string[] Lowered, string Output) Step(string name, params string[] allowed) => CompileStep(main, null, name, allowed);
		void Append(string file, string text) => File.AppendAllText(Path.Combine(root, file), text);

		Assert.That(Step("first", [.. files.Select(file => file.File)]).Output, Is.EqualTo("123noneone-"));
		Append("Custom.ahk", "; a comment in the custom AHK source\n");
		_ = Step("D16 a custom AHK comment");
		Append("M.ahk", "Pick := 9\n_Hidden := 1\n");
		Assert.That(Step("R5 a name each importer decides first, and one no { * } exports", "M.ahk").Output, Is.EqualTo("123noneone-"));
		File.WriteAllText(Path.Combine(root, "Custom.ahk"), "#Module AHK\nExtra() => \"two\"\n");
		Assert.That(Step("R12 a custom AHK body", "Custom.ahk").Output, Is.EqualTo("123nonetwo-"));
		Append("Custom.ahk", "Everywhere := \"ahk\"\n");
		Assert.That(Step("R12 a custom AHK name", "Custom.ahk", "Reads.ahk").Output, Is.EqualTo("123nonetwoahk"));
	}

	[Test]
	public void ReopenedSectionsCompileIndependently()
	{
		var main = Path.Combine(root, "main.ahk");
		var library = Path.Combine(root, "Reopen.ahk");
		File.WriteAllText(main, Directives + "#Import \"Reopen.ahk\" as Reopen\nFileAppend(Reopen.Own() Added(), \"*\")\n");
		File.WriteAllText(library, "Own() => 1\n#Module __Main\nAdded() => 2\n");
		Assert.That(CompileStep(main, null, "first", "main.ahk", "Reopen.ahk").Output, Is.EqualTo("12"));
		File.WriteAllText(library, "Own() => 3\n#Module __Main\nAdded() => 2\n");
		Assert.That(CompileStep(main, null, "own body", "Reopen.ahk").Output, Is.EqualTo("32"));
		File.WriteAllText(library, "Own() => 3\n#Module __Main\nAdded() => 4\n");
		Assert.That(CompileStep(main, null, "reopened body", "main.ahk").Output, Is.EqualTo("34"));
		File.WriteAllText(library, "Extra() => 0\nOwn() => 3\n#Module __Main\nAdded() => 4\n");
		Assert.That(CompileStep(main, null, "preceding declaration", "Reopen.ahk").Output, Is.EqualTo("34"));
		File.WriteAllText(Path.Combine(root, "Reopened.ahk"), "Added() => 4\n");
		File.WriteAllText(library, "Extra() => 0\nOwn() => 3\n#Module __Main\n#Include Reopened.ahk\n");
		Assert.That(CompileStep(main, null, "reopened include", "main.ahk").Output, Is.EqualTo("34"));
		File.WriteAllText(Path.Combine(root, "Owned.ahk"), "Included() => 9\n");
		File.WriteAllText(library, "#Include Owned.ahk\nExtra() => 0\nOwn() => 3\n#Module __Main\n#Include Reopened.ahk\n");
		Assert.That(CompileStep(main, null, "own include shifts reopened splice", "Reopen.ahk").Output, Is.EqualTo("34"));
	}

	[Test]
	public void StructPackFollowsModuleSwitchesAcrossIncludes()
	{
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(Path.Combine(root, "Switch.ahk"), "#Module Other\n");
		const string include = "#Include Switch.ahk\n";
		const string declaration = "struct S {\nA : Int8\nB : Int32\n}\n";
		void Write(bool before) => File.WriteAllText(main, Directives + "#StructPack 1\n"
			+ (before ? include : "") + declaration + (before ? "" : include) + "FileAppend(S().Size, \"*\")\n");
		Write(true);
		Assert.That(CompileStep(main, null, "module switch before struct", "main.ahk").Output, Is.EqualTo("8"));
		Write(false);
		Assert.That(CompileStep(main, null, "module switch after struct", "main.ahk").Output, Is.EqualTo("5"));
		Write(true);
		Assert.That(CompileStep(main, null, "original module switch").Output, Is.EqualTo("8"));
	}

	// Compiles main, checks that it lowered exactly the files allowed and gives what a clean compile gives: code, bindings,
	// schedule, source map and warnings, as the bytes of the graph without its merged images and the warning text. The
	// merged images follow the layout of the last launch, which a clean compile has none of, so of them only their
	// instances are checked. Returns its output.
	private (string[] Lowered, string Output) CompileStep(string main, string[] defines, string name, params string[] allowed)
	{
		var store = CompiledStore.Folder;
		CompiledStore.ClearMemory();
		var (bytes, text, reused) = new CompilerHelper().CompileCodeToByteArray(main, "main", reportUnitReuse: true, defines: defines);
		Assert.That(bytes, Is.Not.Null, name + ": " + text);
		var lowered = reused.UnitReuseReport.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())).Order().ToArray();
		Assert.That(lowered, Is.EqualTo(allowed.Order().ToArray()), name);
		Assert.That(reused.UnitReuseReport.Instances.All(instance => instance.Lowered == instance.Emitted && instance.Lowered != instance.Reused), Is.True, name);

		CompiledStore.Folder = Path.Combine(root, "clean-" + Guid.NewGuid().ToString("N"));
		CompiledStore.ClearMemory();
		var (_, cleanText, clean) = new CompilerHelper().CompileCodeToByteArray(main, "main", reportUnitReuse: true, defines: defines);
		CompiledStore.Folder = store;
		CompiledStore.ClearMemory();
		Assert.That(clean.UnitReuseReport.Instances.Any(instance => instance.Reused), Is.False, name + ": a clean compile reuses nothing");
		var graph = reused.CompiledGraph;
		var merged = graph.Merged.SelectMany(image => image.Instances).ToArray();
		Assert.That(merged.All(instance => instance >= 0 && instance < graph.Instances.Length), Is.True, name + ": merged instances are the graph's");
		Assert.That(merged.Distinct().Count(), Is.EqualTo(merged.Length), name + ": no instance is in two merged images");
		Assert.That(CompiledUnitFormat.Pack(graph with { Merged = [] }), Is.EqualTo(CompiledUnitFormat.Pack(clean.CompiledGraph with { Merged = [] })),
			name + ": the graph a clean compile gives");
		Assert.That(reused.Warnings ?? "", Is.EqualTo(clean.Warnings ?? ""), name + ": warnings");
		return (lowered, RunGraph(reused.CompiledGraph));
	}

	// A reference's key is the metadata it compiles against, not the MVID its file claims.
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
	public void ImportCompilationFlags()
	{
		CompiledStore.Folder = Path.Combine(root, "compiled");
		CompiledStore.ClearMemory();
		var main = Path.Combine(root, "main.ahk");
		var plugin = Path.Combine(root, "Plugin.ahk");
		File.WriteAllText(main, Directives);
		File.WriteAllText(plugin, Directives + "Value() => 42\nMarker := Value()\n");
		var compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
		var host = compiler.Compile(new ScriptCompileRequest { ScriptPath = main });
		Assert.That(host.Success, Is.True, host.ErrorText);
		var hostGraph = host.CompiledGraph;
		var hostBytes = CompiledUnitFormat.Pack(hostGraph);
		var emitted = Import();
		Assert.That(emitted.UnitReuseReport.Instances.Single(instance => instance.IsEntryInstance).Reused, Is.False);
		var reused = Import();
		Assert.That(reused.UnitReuseReport.Instances.Single(instance => instance.IsEntryInstance).Reused, Is.True);
		var refreshed = Import(refresh: true);
		Assert.That(refreshed.UnitReuseReport.Instances.Single(instance => instance.IsEntryInstance).Reused, Is.False);
		foreach (var result in new[] { emitted, reused, refreshed })
		{
			Assert.That(result.GeneratedCode, Is.Not.Null.And.Not.Empty);
			Assert.That(result.GeneratedCode, Does.Not.Contain("KS_frame.Location ="));
			Assert.That(result.CompiledCode, Does.Contain("KS_frame.Location ="));
		}
		Assert.That(reused.GeneratedCode, Is.EqualTo(emitted.GeneratedCode));
		Assert.That(refreshed.CompiledCode, Is.EqualTo(emitted.CompiledCode));
		Assert.That(CompiledUnitFormat.Pack(hostGraph), Is.EqualTo(hostBytes), "imports preserve the caller's host graph");

		File.WriteAllText(plugin, Directives + "#CSharp\npublic static object Broken() => MissingImportValue;\n#EndCSharp\n");
		var failed = Import(succeeds: false);
		Assert.That(failed.ErrorText, Does.Contain("MissingImportValue"));
		Assert.That(failed.GeneratedCode, Is.Not.Null.And.Not.Empty);
		Assert.That(failed.CompiledCode, Is.Null);
		Assert.That(failed.CompiledGraph, Is.Null);

		IScriptCompilationResult Import(bool refresh = false, bool succeeds = true)
		{
			var result = compiler.Compile(new ScriptCompileRequest
			{
				IncludeDirectory = root, EmitGeneratedCode = true, ReportUnitReuse = true, RefreshStore = refresh,
				Import = new ScriptImportRequest { Host = hostGraph, ModuleName = "Plugin.ahk", Importer = main, ScriptPath = main },
			});
			Assert.That(result.Success, Is.EqualTo(succeeds), result.ErrorText);
			return result;
		}
	}

	[Test]
	public void PinnedInlineReferences()
	{
		CompiledStore.Folder = Path.Combine(root, "compiled");
		CompiledStore.ClearMemory();
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "HostValue() => 1\n");
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), Directives
			+ "#CSharp\npublic static object PinnedValue() => (long)Owned.Pinned.Version.Value;\n#EndCSharp\nRead() => PinnedValue()\n");
		var compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
		var host = compiler.Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory });
		Assert.That(host.Success, Is.True, host.ErrorText);
		var firstHost = WithPackage("1.0.0", 1);
		var secondHost = WithPackage("2.0.0", 2);
		var first = Import(firstHost);
		var second = Import(secondHost);
		Assert.That(second.CompiledGraph.EntryInstance.CodeId, Is.Not.EqualTo(first.CompiledGraph.EntryInstance.CodeId),
			"a host's pinned reference metadata enters an inline unit's key before reuse");
		Assert.That(second.UnitReuseReport.Instances.Single(instance => instance.IsEntryInstance).Reused, Is.False);
		var reused = Import(secondHost);
		Assert.That(reused.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(second.CompiledGraph.EntryUnit.CodeImage));
		Assert.That(reused.UnitReuseReport.Instances.Single(instance => instance.IsEntryInstance).Reused, Is.True);

		IScriptCompilationResult Import(CompiledUnitGraph graph)
		{
			var result = compiler.Compile(new ScriptCompileRequest
			{
				Output = ScriptCompilationOutput.InMemory, IncludeDirectory = root, ReportUnitReuse = true,
				Import = new ScriptImportRequest { Host = graph, ModuleName = "Plugin.ahk", Importer = main, ScriptPath = main },
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			return result;
		}

		CompiledUnitGraph WithPackage(string version, int value)
		{
			var directory = Directory.CreateDirectory(Path.Combine(root, version)).FullName;
			var assembly = Path.Combine(directory, "Owned.Pinned.dll");
			var compilation = CSharpCompilation.Create("Owned.Pinned",
				[CSharpSyntaxTree.ParseText($"namespace Owned.Pinned {{ public static class Version {{ public const int Value = {value}; }} }}")],
				[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
				new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
			using (var image = File.Create(assembly))
				Assert.That(compilation.Emit(image).Success, Is.True);
			var manifest = new PackageManifest
			{
				Packages = [new PackageManifest.Entry
				{
					Id = "Owned.Pinned", Requested = version, Resolved = version, Direct = true,
					Managed = [new PackageManifest.Asset
					{
						Source = assembly,
						Deployed = Path.Combine(".keysharp", "packages", "nuget", "Owned.Pinned", version, "managed", "Owned.Pinned.dll"),
					}],
				}],
			};
			var graph = host.CompiledGraph;
			var resources = new Dictionary<string, byte[]>(graph.Application.Resources)
			{
				[PackageManifest.ResourceName] = Encoding.UTF8.GetBytes(manifest.Write()),
			};
			return graph with { Application = graph.Application with { Resources = resources, LoadPackages = true } };
		}
	}

	[Test]
	public void CompiledBaseDepth()
	{
		var main = Path.Combine(root, "main.ahk");
		var source = new StringBuilder(Directives).AppendLine("class C0 extends Array { }");
		for (var index = 1; index <= 70; index++) source.AppendLine($"class C{index} extends C{index - 1} {{ }}");
		File.WriteAllText(main, source.ToString());
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), Directives + "#Import __Main { C70 }\nclass Derived extends C70 { }\n");
		var helper = new CompilerHelper();
		var (_, diagnostics, host) = helper.CompileCodeToByteArray(main, "deep-host", sourceIsFile: true);
		Assert.That(host.Errors.HasErrors, Is.False, diagnostics);
		var imported = helper.CompileImport(new ScriptCompileRequest
		{
			Output = ScriptCompilationOutput.InMemory, IncludeDirectory = root,
			Import = new ScriptImportRequest { Host = host.CompiledGraph, ModuleName = "Plugin.ahk", Importer = main, ScriptPath = main },
		}, AppContext.BaseDirectory);
		Assert.That(imported.Bytes, Is.Not.Null, imported.Text);
		var shape = imported.Compilation.LoweringInputs.Single().Surface.Own.Single().Bindings["Derived"].Target.Class;
		Assert.That(shape.Root, Is.EqualTo(typeof(Keysharp.Builtins.Array)),
			"the canonical class surface keeps a compiled base's root beyond 64 levels");
	}

	[TestCase(0), TestCase(1), TestCase(2)]
	public void EntryCountBounds(int section)
	{
		const int padding = 128 * 1024;
		var key = new string('a', 64);
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(CompiledStore.UnitEntryVersion);
			CompiledUnitFormat.WriteBlob(writer, [1]);
			writer.Write(section == 0 ? padding : 1);
			if (section > 0)
				writer.Write(section == 1 ? padding : 1);
			if (section > 1)
			{
				writer.Write(false);
				writer.Write(false);
				writer.Write(false);
				writer.Write(0);
				writer.Write(padding);
			}
			writer.Write(new byte[padding]);
		}
		var malformed = stream.ToArray();
		_ = CompilerHelper.UnitEntry.Decode(malformed, [1], key);
		var before = GC.GetAllocatedBytesForCurrentThread();
		var entry = CompilerHelper.UnitEntry.Decode(malformed, [1], key);
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(entry, Is.Null);
		Assert.That(allocated, Is.LessThan(padding), "a count is rejected before allocating its entries");
		var image = UnitLinker.WriteName(File.ReadAllBytes(typeof(CompilerHelper).Assembly.Location), UnitNames.AssemblyPlaceholder(UnitNames.Vocabulary(key), 0));
		var valid = new CompilerHelper.UnitEntry(image,
			[new LoweredUnit([new LoweredModule()], new Dictionary<int, CodeScope>())], [null, ""]);
		Assert.That(CompilerHelper.UnitEntry.Decode(valid.Encode(), [1], key).InlineWarnings, Is.EqualTo(new string[] { null, "" }));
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

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void ReadRetention(bool unit, bool remember)
	{
		var key = new string('b', 64);
		byte[] image = [1, 2, 3, 4];
		byte[] content = unit ? [.. BitConverter.GetBytes(CompiledStore.UnitEntryVersion), .. BitConverter.GetBytes(image.Length), .. image] : image;
		CompiledStore.Write(key, content);
		CompiledStore.ClearMemory();
		var read = unit ? CompiledStore.UnitImage(CompiledStore.Read(key, remember)) : CompiledStore.Read(key, remember);
		Assert.That(read, Is.EqualTo(image));
		File.Delete(Path.Combine(CompiledStore.Folder, key));
		Assert.That(unit ? CompiledStore.UnitImage(CompiledStore.Read(key)) : CompiledStore.Read(key), remember ? Is.EqualTo(image) : Is.Null);
	}

	// Only the daemon keeps entries in memory: a script that compiled in its own process would hold them while it runs.
	[Test]
	public void OnlyTheDaemonRemembersEntries()
	{
		var key = new string('b', 64);
		byte[] content = [1, 2, 3];
		CompiledStore.RemembersEntries = false;
		CompiledStore.Write(key, content);
		Assert.That(CompiledStore.Read(key), Is.EqualTo(content));
		File.Delete(Path.Combine(CompiledStore.Folder, key));
		Assert.That(CompiledStore.Read(key), Is.Null);
	}

	[Test]
	public void ReplacingAnEntryKeepsAnOpenReadersBytes()
	{
		var key = new string('e', 64);
		byte[] older = [1, 2, 3], newer = [4, 5, 6];
		CompiledStore.Write(key, older);
		using var reader = File.Open(Path.Combine(CompiledStore.Folder, key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		CompiledStore.Write(key, newer, replace: true);
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(key), Is.EqualTo(newer));
		Assert.That(CompiledStore.ReadWhole(reader.SafeFileHandle, key), Is.EqualTo(older));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void LaunchReadRetention(bool merging)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 1\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" { Value }\nFileAppend(Value() + 1, \"*\")\n");
		var request = new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", Output = ScriptCompilationOutput.InMemory };
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = merging;
			var compiled = new Keysharp.Components.Scripting.Compiler.CompilerComponent().Compile(request);
			Assert.That(compiled.Success, Is.True, compiled.ErrorText);
			CompiledStore.ClearMemory();
			var hit = LaunchRecord.Find(request);
			Assert.That(hit, Is.Not.Null);
			var keys = hit.Graph.Units.Select(unit => unit.Descriptor.Key).Concat(hit.Graph.Merged.Select(image => image.CodeId))
				.Append(LaunchRecord.KeyOf(request)).ToArray();
			foreach (var key in keys) File.Delete(Path.Combine(CompiledStore.Folder, key));
			Assert.That(keys.Where(key => CompiledStore.Read(key) != null), Is.Empty, "a launch retains its live graph without an extra store entry owner");
			Assert.That(RunGraph(hit.Graph), Is.EqualTo("42"));
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	[TestCase(false), TestCase(true)]
	public void DeletedDiskStoreIsRestoredFromRememberedEntries(bool merging)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 1\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" { Value }\nFileAppend(Value() + 1, \"*\")\n");
		var request = new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", ReportUnitReuse = true };
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = merging;
			var compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
			var first = compiler.Compile(request);
			Assert.That(first.Success, Is.True, first.ErrorText);
			Assert.That(first.CompiledGraph.Merged, merging ? Is.Not.Empty : Is.Empty);
			Directory.Delete(CompiledStore.Folder, recursive: true);
			var reused = compiler.Compile(request);
			Assert.That(reused.Success, Is.True, reused.ErrorText);
			Assert.That(reused.UnitReuseReport.Instances.Where(instance => !instance.IsEntryInstance).All(instance => instance.Reused && !instance.Emitted), Is.True);
			CompiledStore.ClearMemory();
			var launch = LaunchRecord.Find(request);
			Assert.That(launch, Is.Not.Null, "the next process needs no compiler after the daemon restored its entries");
			Assert.That(RunGraph(launch.Graph), Is.EqualTo("42"));
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	/// <summary>
	/// A native library a single-file executable carries is written to the store with its group, replacing a damaged file, and
	/// loaded from the file that was checked, which on Windows stays open so that nothing can write, rename or delete it,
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
		string FolderOf((string, byte[])[] group) => Path.Combine([NativeStore.Folder, .. NativeStore.NativeGroupPath(
			NativeStore.NativeGroupFolder(group.OrderBy(file => file.Item1, StringComparer.Ordinal).Select(file => (file.Item1, System.Security.Cryptography.SHA256.HashData(file.Item2)))))]);
		var name = Unique();
		(string, byte[])[] group = [(name, library), ("companion.txt", "companion"u8.ToArray())];
		var folder = FolderOf(group);
#if WINDOWS
		Assert.That(folder, Does.Contain(Path.Combine(NativeStore.NativeFolder, NativeStore.Level.ToString())), "each level keeps its own");
#endif
		void CreateGroup(string path)
		{
#if WINDOWS
			using var identity = WindowsIdentity.GetCurrent();
			var security = $"O:{identity.User.Value}S:(ML;;NW;;;S-1-16-{NativeStore.Level})";
			const uint access = StoreFiles.ListDirectory | StoreFiles.Traverse | StoreFiles.ReadAttributes | StoreFiles.Synchronize;
			const uint share = StoreFiles.ShareRead | StoreFiles.ShareWrite | StoreFiles.ShareDelete;
			using var natives = StoreFiles.OpenFolder(Path.GetDirectoryName(Path.GetDirectoryName(path)), create: true, identity.User.Value);
			Assert.That(natives, Is.Not.Null);
			using var level = StoreFiles.OpenIn(natives, Path.GetFileName(Path.GetDirectoryName(path)), access, share, StoreFiles.FileOpenIf, security, folder: true);
			Assert.That(level, Is.Not.Null);
			using var created = StoreFiles.OpenIn(level, Path.GetFileName(path), access, share, StoreFiles.FileOpenIf, security, folder: true);
			Assert.That(created, Is.Not.Null);
#endif
		}
		CreateGroup(folder);
		var file = Path.Combine(folder, name);
		File.WriteAllBytes(file, library[..^1]);

		var handle = NativeStore.LoadNative(group, name);
		Assert.That(handle, Is.Not.EqualTo(nint.Zero));
		Assert.That(File.ReadAllBytes(file), Is.EqualTo(library), "a damaged file is replaced");
		Assert.That(File.ReadAllText(Path.Combine(folder, "companion.txt")), Is.EqualTo("companion"), "the group is written together");
		Assert.That(NativeStore.LoadNative(group, name), Is.EqualTo(handle));
		Assert.Throws<IOException>(() => File.OpenWrite(file).Dispose(), "no write while it may be loaded");
		Assert.Throws<IOException>(() => File.Move(file, file + ".moved"), "no rename while it may be loaded");
#if WINDOWS
		using (var read = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			Assert.That(CompileDaemonSecurity.GetLabelLevel(read), Is.EqualTo(NativeStore.Level), "labelled with the writer's level");
#endif

		// A group kept from before is used as it is, and its load refreshes its last use.
		var kept = Unique();
		(string, byte[])[] keptGroup = [(kept, library)];
		var keptFolder = FolderOf(keptGroup);
		CreateGroup(keptFolder);
		File.WriteAllBytes(Path.Combine(keptFolder, kept), library);
		Directory.SetLastWriteTimeUtc(keptFolder, DateTime.UtcNow.AddDays(-3));
		Assert.That(NativeStore.LoadNative(keptGroup, kept), Is.Not.EqualTo(nint.Zero));
		Assert.That(Directory.GetLastWriteTimeUtc(keptFolder), Is.GreaterThan(DateTime.UtcNow.AddHours(-1)), "a load refreshes the last use");

		// Trimming counts groups toward the bound, least recently used first, and keeps a group whose files a process holds.
		var unused = Path.Combine(Path.GetDirectoryName(folder), new string('A', 64));
		CreateGroup(unused);
		File.WriteAllBytes(Path.Combine(unused, "old.dll"), new byte[1000]);
		Directory.SetLastWriteTimeUtc(unused, DateTime.UtcNow.AddDays(-30));
		NativeStore.Limit = 1;
		NativeStore.Trim();
		Assert.That(Directory.Exists(unused), Is.False, "an unused group is trimmed");
		Assert.That(File.Exists(file) && File.Exists(Path.Combine(keptFolder, kept)), Is.True, "a held group stays");

		var previous = NativeStore.Folder;
		try
		{
			NativeStore.Folder = null;
			var other = "ks-native-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source);
			var refused = Assert.Throws<DllNotFoundException>(() => NativeStore.LoadNative([(other, library)], other));
			Assert.That(refused.Message, Does.Contain(other).And.Contain("per-user cache folder"));
		}
		finally { NativeStore.Folder = previous; }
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
			Assert.Throws<DllNotFoundException>(() => NativeStore.LoadNative([(alone, stored)], alone),
				"an import found only in the working folder or on the path is not loaded");
			Assert.That(Loaded("ksdecoy0_win.dll"), Is.False, "nothing was loaded from there");
			var grouped = Unique();
			Assert.That(NativeStore.LoadNative([(grouped, stored), ("ksdecoy0_win.dll", decoy)], grouped), Is.Not.EqualTo(nint.Zero));
			Assert.That(LoadedFrom("ksdecoy0_win.dll"), Does.StartWith(Path.Combine(NativeStore.Folder, NativeStore.NativeFolder)).IgnoreCase,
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
		var damaged = File.ReadAllBytes(file);
		damaged[damaged.Length - System.Security.Cryptography.SHA256.HashSizeInBytes - 1] ^= 1;
		File.WriteAllBytes(file, damaged);
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(key), Is.Null, "a payload bit flip is a miss");
		CompiledStore.Write(key, content);
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(key), Is.EqualTo(content), "a damaged entry is replaced");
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

		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "Value := 1\n");
		ScriptCompilationResult Compile()
		{
			var (bytes, text, result) = new CompilerHelper().CompileCodeToByteArray(main, "repair", reportUnitReuse: true);
			Assert.That(bytes, Is.Not.Null, text);
			return result;
		}
		var unitKey = Compile().CompiledGraph.EntryUnit.Descriptor.Key;
		var malformed = CompiledStore.Read(unitKey).ToArray();
		BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(8 + BinaryPrimitives.ReadInt32LittleEndian(malformed.AsSpan(4))), 0);
		CompiledStore.Write(unitKey, malformed, replace: true);
		CompiledStore.ClearMemory();
		Assert.That(Compile().UnitReuseReport.Instances.Single().Emitted, Is.True, "a whole entry with the wrong file count is a miss");
		CompiledStore.ClearMemory();
		Assert.That(Compile().UnitReuseReport.Instances.Single().Reused, Is.True, "the compile persisted its replacement");
	}

	[TestCase(false), TestCase(true)]
	public void InvalidStoredAssemblyIsRecompiled(bool merging)
	{
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" { Value }\nFileAppend(Value(), \"*\")\n");
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 2\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = merging;
			ScriptCompilationResult Compile()
			{
				var (bytes, text, result) = new CompilerHelper().CompileCodeToByteArray(main, "invalid-image", reportUnitReuse: true);
				Assert.That(bytes, Is.Not.Null, text);
				return result;
			}
			var first = Compile();
			Assert.That(first.CompiledGraph.Merged, merging ? Is.Not.Empty : Is.Empty);
			bool IsLibrary(UnitInstanceReport instance) => instance.Files.Any(file => Path.GetFileName(file) == "Lib.ahk");
			var library = first.UnitReuseReport.Instances.Single(IsLibrary);
			var key = first.CompiledGraph.GetUnit(library.CodeId).Descriptor.Key;
			var content = CompiledStore.Read(key).ToArray();
			content.AsSpan(8, BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(4))).Clear();
			CompiledStore.Write(key, content, replace: true);
			CompiledStore.ClearMemory();
			var repaired = Compile();
			Assert.That(repaired.UnitReuseReport.Instances.Single(IsLibrary).Emitted, Is.True);
			Assert.That(RunGraph(repaired.CompiledGraph), Is.EqualTo("42"));
			CompiledStore.ClearMemory();
			Assert.That(Compile().UnitReuseReport.Instances.Single(IsLibrary).Reused, Is.True);
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	// A refused record requests a refresh; a wrong unit identity is rejected before the compiler reuses or merges it.
	[TestCase(false, false, false), TestCase(false, true, false), TestCase(true, false, false), TestCase(true, true, false)]
	[TestCase(false, false, true), TestCase(true, false, true)]
	public void RefusedStoredImageIsReplaced(bool daemon, bool recorded, bool merging)
	{
		if (daemon && !CompileDaemonClient.IsPermitted) Assert.Ignore("The daemon request hook requires a process permitted to use a compile daemon.");
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 1\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" { Value }\nFileAppend(Value() + 1, \"*\")\n");
		var previousMerging = CompiledUnitLoader.MergingOverride;
		var previousDaemon = Environment.GetEnvironmentVariable("KEYSHARP_DAEMON");
		var startingDaemon = CompileService.StartingDaemon;
		var previousOutput = Console.Out;
		try
		{
			CompiledUnitLoader.MergingOverride = merging;
			var request = Runner.Parse(["--errorstdout", main]).CreateCompileRequest();
			var initial = new CompilerComponent().Compile(request);
			Assert.That(initial.Success, Is.True, initial.ErrorText);
			var graph = initial.RuntimeGraph;
			var unit = graph.Units.First(other => other.Descriptor.CodeId != graph.EntryUnit.Descriptor.CodeId);
			var replacement = graph.Units.First(other => other.Descriptor.CodeId != unit.Descriptor.CodeId).CodeImage;
			var entry = CompiledStore.Read(unit.Descriptor.Key);
			var originalLength = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(4));
			byte[] corrupted = [.. entry.AsSpan(0, 4), .. BitConverter.GetBytes(replacement.Length), .. replacement, .. entry.AsSpan(8 + originalLength)];
			CompiledStore.Write(unit.Descriptor.Key, corrupted, replace: true);
			// A surviving merged image would bypass the damaged canonical image and mask the admission check.
			if (merging)
			{
				Assert.That(graph.Merged, Is.Not.Empty);
				foreach (var merged in graph.Merged)
					File.Delete(Path.Combine(CompiledStore.Folder, merged.CodeId));
			}
			CompiledStore.ClearMemory();
			var record = Path.Combine(CompiledStore.Folder, LaunchRecord.KeyOf(request));
			var oldWrite = DateTime.UtcNow.AddMinutes(-5);
			if (recorded) File.SetLastWriteTimeUtc(record, oldWrite);
			else File.Delete(record);
			var refreshes = new List<bool>();
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", "1");
			CompileService.StartingDaemon = fresh =>
			{
				refreshes.Add(fresh.RefreshStore);
				return daemon ? CompileOutcome.From(fresh, new CompilerComponent().Compile(fresh)) : CompileOutcome.Unavailable;
			};
			using var output = new StringWriter();
			Console.SetOut(output);
			InvokeCompiledScript(() => Assert.That(Runner.Execute(Runner.Parse(["--errorstdout", main])), Is.Zero));
			Assert.That(output.ToString(), Is.EqualTo("42"));
			bool[] expectedRefreshes = CompileDaemonClient.IsPermitted ? recorded ? [true] : [false] : [];
			Assert.That(refreshes, Is.EqualTo(expectedRefreshes),
				recorded ? "the record path requests one fresh compilation" : "a wrong unit identity is repaired during the first compilation");
			Assert.That(File.GetLastWriteTimeUtc(record), Is.GreaterThan(oldWrite), "the repaired launch record was published");
			Assert.That(CompiledStore.UnitImage(CompiledStore.Read(unit.Descriptor.Key)), Is.Not.Null.And.Not.EqualTo(replacement));
		}
		finally
		{
			Console.SetOut(previousOutput);
			CompileService.StartingDaemon = startingDaemon;
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", previousDaemon);
			CompiledUnitLoader.MergingOverride = previousMerging;
		}
	}

	[Test]
	public void OversizedEntriesUseBoundedReads()
	{
		if (OperatingSystem.IsWindows()) Assert.Ignore("The Unix replacement path is not used on Windows.");
		var key = new string('c', 64);
		byte[] content = [1, 2, 3];
		CompiledStore.Write(key, content);
		using (var file = File.OpenWrite(Path.Combine(CompiledStore.Folder, key)))
			file.SetLength(257L << 20);
		CompiledStore.ClearMemory();
		var before = GC.GetAllocatedBytesForCurrentThread();
		CompiledStore.Write(key, content);
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(allocated, Is.LessThan(1L << 20), "a damaged entry beyond the read limit is replaced without allocating its contents");
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(key), Is.EqualTo(content));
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
		// All used within the week, so the bound alone decides.
		for (var i = 0; i < keys.Length; i++)
			File.SetLastWriteTimeUtc(Path.Combine(CompiledStore.Folder, keys[i]), DateTime.UtcNow.AddDays(i - 6));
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
		Assert.That(left, Is.EqualTo(new[] { keys[0], keys[4], Path.GetFileName(fresh), "trimmed" }.Order()), "the two most recently used remain");
		Assert.That(File.Exists(Path.Combine(outside, new string('9', 64))), Is.True, "nothing a link names is deleted");
		if (linked) Assert.That(Directory.Exists(Path.Combine(CompiledStore.Folder, new string('8', 64))), Is.True, "a link is not deleted");
	}

	[Test]
	public void AnIncompleteTrimMarkDoesNotDeferCleanup()
	{
		var key = new string('1', 64);
		CompiledStore.Write(key, [1]);
		Assert.That(CompiledStore.Trim(), Is.True);
		var mark = Path.Combine(CompiledStore.Folder, "trimmed");
		Assert.That(new FileInfo(mark).Length, Is.Zero, "taking the lock alone records no completion");
		CompiledStore.Limit = 0;
		CompiledStore.TrimIfDue();
		Assert.That(File.Exists(Path.Combine(CompiledStore.Folder, key)), Is.False, "a fresh incomplete mark does not postpone cleanup");
		Assert.That(File.ReadAllBytes(mark), Is.EqualTo(new byte[] { 1 }));
	}

	[Test]
	public void ACompetingTrimLeavesTheCompletionTimeAlone()
	{
		var key = new string('1', 64);
		CompiledStore.Write(key, [1]);
		CompiledStore.Limit = 0;
		var mark = Path.Combine(CompiledStore.Folder, "trimmed");
		File.WriteAllBytes(mark, [1]);
		File.SetLastWriteTimeUtc(mark, DateTime.UtcNow.AddDays(-8));
		var before = File.GetLastWriteTimeUtc(mark);
#if WINDOWS
		using (var held = File.OpenHandle(mark, FileMode.Open, FileAccess.Read, FileShare.None))
#else
		using (var held = CompileDaemonSecurity.TryLock(mark, TimeSpan.Zero))
#endif
		{
			Assert.That(held, Is.Not.Null);
			Assert.That(Task.Run(CompiledStore.TrimIfDue).Wait(5000), Is.True, "a competing trim skips instead of waiting");
			Assert.That(File.Exists(Path.Combine(CompiledStore.Folder, key)), Is.True);
			Assert.That(File.GetLastWriteTimeUtc(mark), Is.EqualTo(before), "skipped work is not marked complete");
		}
		CompiledStore.RefreshInterval = TimeSpan.Zero;
		CompiledStore.TrimIfDue();
		Assert.That(File.Exists(Path.Combine(CompiledStore.Folder, key)), Is.False);
		Assert.That(File.GetLastWriteTimeUtc(mark), Is.GreaterThan(before));
	}

	[Test]
	public void RacingTrimsKeepExactlyTheNewestEntries()
	{
		var keys = Enumerable.Range(1, 64).Select(index => index.ToString("X64")).ToArray();
		var now = DateTime.UtcNow;
		foreach (var key in keys) CompiledStore.Write(key, new byte[1000]);
		for (var index = 0; index < keys.Length; index++)
			File.SetLastWriteTimeUtc(Path.Combine(CompiledStore.Folder, keys[index]), now.AddMinutes(index - keys.Length));
		var length = new FileInfo(Path.Combine(CompiledStore.Folder, keys[0])).Length;
		CompiledStore.Limit = 32 * length;
		Parallel.For(0, 8, _ => CompiledStore.Trim());
		var left = Directory.GetFiles(CompiledStore.Folder).Select(Path.GetFileName).Where(CompiledUnitFormat.IsCodeId).Order();
		Assert.That(left, Is.EqualTo(keys.Skip(32).Order()));
	}

	// An entry unused for a week is deleted whatever the store's size, as one of an earlier build is. One in use stays, read
	// from the disk or served for days from the memory of a long-running process such as the daemon.
	[Test]
	public void AnEntryUnusedForAWeekIsTrimmedWithinTheBound()
	{
		byte[] content = [1, 2, 3, 4];
		var (unused, recent, read, remembered) = (new string('1', 64), new string('2', 64), new string('3', 64), new string('4', 64));
		string PathOf(string key) => Path.Combine(CompiledStore.Folder, key);
		foreach (var key in new[] { unused, recent, read, remembered }) CompiledStore.Write(key, content);
		foreach (var key in new[] { unused, read, remembered }) File.SetLastWriteTimeUtc(PathOf(key), DateTime.UtcNow.AddDays(-8));
		File.SetLastWriteTimeUtc(PathOf(recent), DateTime.UtcNow.AddDays(-6));

		Assert.That(CompiledStore.Read(remembered), Is.EqualTo(content));
		Assert.That(File.GetLastWriteTimeUtc(PathOf(remembered)), Is.LessThan(DateTime.UtcNow.AddDays(-7)), "a hit from memory within the interval touches no file");
		// A shorter interval stands for the day that passes while memory serves the entry.
		CompiledStore.RefreshInterval = TimeSpan.Zero;
		Assert.That(CompiledStore.Read(remembered), Is.EqualTo(content));
		CompiledStore.RefreshInterval = TimeSpan.FromDays(1);
		CompiledStore.ClearMemory();
		Assert.That(CompiledStore.Read(read), Is.EqualTo(content));
		var (absent, today) = (new string('5', 64), new string('6', 64));
		CompiledStore.Write(today, content);
		File.SetLastWriteTimeUtc(PathOf(today), DateTime.UtcNow.AddHours(-12));
		CompiledStore.MarkUsed([absent, today]);
		Assert.That(File.Exists(PathOf(absent)), Is.False, "marking a key the store does not hold creates nothing");
		Assert.That(File.GetLastWriteTimeUtc(PathOf(today)), Is.LessThan(DateTime.UtcNow.AddHours(-11)), "nor touches an entry used within the interval");

		CompiledStore.Trim();
		var left = Directory.GetFiles(CompiledStore.Folder).Select(Path.GetFileName).Where(CompiledUnitFormat.IsCodeId).Order().ToArray();
		Assert.That(left, Is.EqualTo(new[] { recent, read, remembered, today }.Order()), "only the entry unused for a week is deleted, far below the bound");
	}

	// A launch from a record reads no unit a merged image holds, but the next edit of the script compiles from those units'
	// entries: the launch renews them with the record, so they stay while the program is launched.
	[Test]
	public void ALaunchRecordKeepsTheUnitsOfItsMergedImage()
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 1\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" { Value }\nFileAppend(Value() + 1, \"*\")\n");
		var request = new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", Output = ScriptCompilationOutput.InMemory };
		CompiledUnitLoader.MergingOverride = true;
		try
		{
			var result = new Keysharp.Components.Scripting.Compiler.CompilerComponent().Compile(request);
			Assert.That(result.Success, Is.True, result.ErrorText);
			CompiledStore.ClearMemory();
			var held = LaunchRecord.Find(request).Graph.Units.Where(unit => unit.InMergedImage).Select(unit => unit.Descriptor.Key).ToArray();
			Assert.That(held, Is.Not.Empty, "units a merged image holds");
			var entries = Directory.GetFiles(CompiledStore.Folder).Where(file => CompiledUnitFormat.IsCodeId(Path.GetFileName(file))).ToArray();
			foreach (var file in entries) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-8));

			CompiledStore.ClearMemory();
			Assert.That(LaunchRecord.Find(request), Is.Not.Null, "a launch a week later");
			CompiledStore.Trim();
			Assert.That(entries.Where(File.Exists), Is.EqualTo(entries), "the record, its merged image and every unit it names stay");
			Assert.That(held.All(key => File.Exists(Path.Combine(CompiledStore.Folder, key))), Is.True);
		}
		finally
		{
			CompiledUnitLoader.MergingOverride = null;
		}
	}

	// A library nobody edits is lowered and emitted once: another script that imports it, from another folder and with other
	// imports beside it, takes its units from the store.
	[Test]
	public void AnotherScriptTakesTheUnitsOfAnUnchangedLibrary()
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 1\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		File.WriteAllText(Path.Combine(root, "Extra.ahk"), "Extra() => 2\n");
		var one = Path.Combine(root, "one.ahk");
		File.WriteAllText(one, Directives + "#Import \"Lib\" as Lib\n#Import \"Extra\" { Extra }\nFileAppend(Lib.Value() + Extra(), \"*\")\n");
		var two = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "other")).FullName, "two.ahk");
		File.WriteAllText(two, Directives + "#Import \"..\\Lib\" { Value }\nFileAppend(\"two \" Value(), \"*\")\n");
		UnitReuseReport Compile(string main)
		{
			CompiledStore.ClearMemory();
			var (bytes, text, compilation) = new CompilerHelper().CompileCodeToByteArray(main, Path.GetFileNameWithoutExtension(main), reportUnitReuse: true);
			Assert.That(bytes, Is.Not.Null, text);
			return compilation.UnitReuseReport;
		}
		_ = Compile(one);
		var report = Compile(two);
		Assert.That(report.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())), Is.EqualTo(new[] { "two.ahk" }));
		Assert.That(report.Instances.Where(instance => !instance.IsEntryInstance).Select(instance => Path.GetFileName(instance.Files.Single())).Order(),
			Is.EqualTo(new[] { "Dep.ahk", "Lib.ahk" }));
		Assert.That(report.Instances.Where(instance => !instance.IsEntryInstance).All(instance => instance.Reused && !instance.Emitted), Is.True);
	}

	// Every compile that keeps code trims after the last of it: one for the generated code, as Keyview's, keeps no units but
	// keeps merged images, and a run's keeps its launch record after its units.
	[TestCase(true), TestCase(false)]
	public void EveryCompileThatKeepsCodeTrims(bool emitCode)
	{
		File.WriteAllText(Path.Combine(root, "Lib.ahk"), "#Import \"Dep\" as Dep\nValue() => Dep.Base() + 1\n");
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), "Base() => 40\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Lib\" as Lib\nFileAppend(Lib.Value(), \"*\")\n");
		string[] Compile(string store, long limit)
		{
			CompiledStore.Folder = Path.Combine(root, store);
			CompiledStore.Limit = limit;
			CompiledStore.ClearMemory();
			var (bytes, text, _) = new CompilerHelper().CompileCodeToByteArray(main, "main", emitCode: emitCode);
			Assert.That(bytes, Is.Not.Null, text);
			return Directory.Exists(CompiledStore.Folder) ? [.. Directory.GetFiles(CompiledStore.Folder).Select(Path.GetFileName).Where(CompiledUnitFormat.IsCodeId)] : [];
		}
		Assert.That(Compile("kept", 1L << 30), Is.Not.Empty, "the compile keeps code");
		Assert.That(Compile("bounded", 1), Is.Empty, "and then trims to the bound");
	}

#if WINDOWS
	// An elevated write follows no link. A junction at any folder above the store's, or one put in place of the store's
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

}
