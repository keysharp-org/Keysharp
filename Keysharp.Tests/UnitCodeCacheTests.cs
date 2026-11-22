using System.Security.Cryptography;
using Keysharp.Compilation;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// Per-unit code reuse through the production compiler: which canonical images a request emits or reuses, read
/// from the request's own unit reuse report.
/// </summary>
[TestFixture, Category("Internal"), Category("Curated")]
public class UnitCodeCacheTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n";
	private const string Twin = "Calls := 0\nBump() {\n\tglobal Calls\n\tCalls += 1\n\treturn Dependency.Bump()\n}\nDependencyCount() => Dependency.Count\n";
	private const string Counter = "Count := 0\nBump() {\n\tglobal Count\n\tCount += 1\n\treturn Count\n}\n";

	// The benchmark harness's synthetic graph, so these expectations and its acceptance rows describe the same units.
	private static readonly (string File, string Text)[] Synthetic =
	[
		("main.ahk", Directives + """
			#Import "lib/LibA.ahk" as LibA
			#Import "cycle/CycA.ahk" as CycA
			#Import "shared-twins/s1/Twin.ahk" as SharedTwin1
			#Import "shared-twins/s2/Twin.ahk" as SharedTwin2
			#Import "indep-twins/a/Twin.ahk" as IndepTwinA
			#Import "indep-twins/b/Twin.ahk" as IndepTwinB
			SharedTwin1.Bump()
			SharedTwin2.Bump()
			IndepTwinA.Bump()
			IndepTwinB.Bump()
			observed := Format("lib={1} cycle={2} shared={3},{4} twins={5},{6} independent={7},{8}"
				, LibA.Value(), CycA.Pair()
				, SharedTwin1.DependencyCount(), SharedTwin2.DependencyCount()
				, SharedTwin1.Calls, SharedTwin2.Calls
				, IndepTwinA.DependencyCount(), IndepTwinB.DependencyCount())
			FileAppend((observed == "lib=42 cycle=ab shared=2,2 twins=1,1 independent=1,1" ? "PASS " : "FAIL ") observed "`n", "*")

			"""),
		("lib/LibA.ahk", "#Include \"LibA.inc.ahk\"\n#Warning unit-cache-warning\nValue() => IncludedValue() + 2\n"),
		("lib/LibA.inc.ahk", "IncludedValue() => 40\n"),
		("cycle/CycA.ahk", "#Import \"CycB.ahk\" as CycB\nPair() => Letter() CycB.Letter()\nLetter() => \"a\"\n"),
		("cycle/CycB.ahk", "#Import \"CycA.ahk\" as CycA\nLetter() => \"b\"\nEcho() => CycA.Letter()\n"),
		("common/Shared.ahk", "Kind := \"shared\"\n" + Counter),
		("shared-twins/s1/Twin.ahk", "#Import \"../../common/Shared.ahk\" as Dependency\n" + Twin),
		("shared-twins/s2/Twin.ahk", "#Import \"../../common/Shared.ahk\" as Dependency\n" + Twin),
		("indep-twins/a/Twin.ahk", "#Import \"Dep.ahk\" as Dependency\n" + Twin),
		("indep-twins/b/Twin.ahk", "#Import \"Dep.ahk\" as Dependency\n" + Twin),
		("indep-twins/a/Dep.ahk", "Kind := \"independent\"\n" + Counter),
		("indep-twins/b/Dep.ahk", "Kind := \"independent\"\n" + Counter),
	];

	private const string Main = "main.ahk", LibA = "lib/liba.ahk", Cycle = "cycle/cyca.ahk+cycle/cycb.ahk", Shared = "common/shared.ahk";
	private const string SharedTwin1 = "shared-twins/s1/twin.ahk", SharedTwin2 = "shared-twins/s2/twin.ahk";
	private const string IndepTwinA = "indep-twins/a/twin.ahk", IndepTwinB = "indep-twins/b/twin.ahk";
	private const string IndepDepA = "indep-twins/a/dep.ahk", IndepDepB = "indep-twins/b/dep.ahk";

	private string root;
	private bool verifyReuse, verifySourceReuse;
	private readonly CompilerComponent compiler = new();

	[SetUp]
	public void CreateRoot()
	{
		root = Path.Combine(Path.GetTempPath(), "ks-unit-cache-" + Guid.NewGuid().ToString("N"));
		UnitCodeCache.Clear();
		// Every reuse is checked against a fresh emission of the same unit.
		verifyReuse = UnitEmissionScope.VerifyReuse;
		UnitEmissionScope.VerifyReuse = true;
		// Every request that takes units from earlier lowerings is compared with one lowering all of them.
		verifySourceReuse = CompilerHelper.VerifySourceReuse;
		CompilerHelper.VerifySourceReuse = true;
	}

	[TearDown]
	public void DeleteRoot()
	{
		UnitEmissionScope.VerifyReuse = verifyReuse;
		CompilerHelper.VerifySourceReuse = verifySourceReuse;
		UnitCodeCache.Clear();
		try { Directory.Delete(root, true); } catch { }
	}

	[Test]
	public void ColdRerunAndMainEdit()
	{
		var entry = WriteGraph(root, Synthetic);
		var cold = Compile(entry);
		var units = Instances(cold.UnitReuseReport, root);
		Assert.That(units.Keys, Is.EquivalentTo(new[] { Main, LibA, Cycle, Shared, SharedTwin1, SharedTwin2, IndepTwinA, IndepTwinB, IndepDepA, IndepDepB }));
		Assert.That(Emitted(cold.UnitReuseReport), Is.EquivalentTo(units.Values.Select(unit => unit.CodeId).Distinct()), "every unique CodeId is emitted once");
		AssertEqualContent(cold.UnitReuseReport);
		Assert.That(cold.WarningText, Does.Contain("unit-cache-warning"));

		var rerun = Compile(entry);
		Assert.That(Emitted(rerun.UnitReuseReport), Is.Empty);
		Assert.That(rerun.UnitReuseReport.Images.Select(image => image.Origin).Distinct(), Is.SubsetOf(new[] { "memory", "request" }));
		Assert.That(rerun.WarningText, Is.EqualTo(cold.WarningText), "a hit keeps this request's warnings");
		AssertEdit(cold.UnitReuseReport, rerun.UnitReuseReport);

		Append(root, "main.ahk", "edited := 1\n");
		AssertEdit(rerun.UnitReuseReport, Compile(entry).UnitReuseReport, Main);
	}

	[Test]
	public void FormattingAndRelocation()
	{
		var entry = WriteGraph(root, Synthetic);
		var before = Compile(entry);
		Assert.That(before.WarningText, Does.Contain("unit-cache-warning"));

		// Comments, blank lines and harmless indentation in main, a library and an include.
		const string padding = "; harmless comment\n\n/* block\ncomment */\n\n";
		foreach (var file in new[] { "main.ahk", "lib/LibA.ahk", "lib/LibA.inc.ahk", "common/Shared.ahk" })
		{
			var path = Path.Combine(root, file);
			File.WriteAllText(path, padding + File.ReadAllText(path).Replace("\n\treturn", "\n\t\treturn") + "\n\n; trailing comment\n");
		}
		var formatted = Compile(entry);
		AssertEdit(before.UnitReuseReport, formatted.UnitReuseReport);
		Assert.That(formatted.WarningText, Does.Contain("unit-cache-warning"));
		Assert.That(formatted.WarningText, Is.Not.EqualTo(before.WarningText), "the warning reports this request's line");

		// The whole graph moved somewhere deeper.
		var moved = Path.Combine(root, "moved", "deeper");
		CopyTree(root, moved, exclude: Path.Combine(root, "moved"));
		var relocated = Compile(Path.Combine(moved, "main.ahk"));
		AssertMoved(formatted.UnitReuseReport, relocated.UnitReuseReport, moved);
		Assert.That(relocated.UnitReuseReport.Instances.SelectMany(instance => instance.Files.Concat(instance.Includes)),
			Has.All.StartWith(moved), "source metadata names the moved files");
		Assert.That(relocated.WarningText, Does.Contain("unit-cache-warning").And.Not.Contain(Path.Combine(root, "lib", "LibA.ahk")));
	}

	[TestCase("common/Shared.ahk", Shared, SharedTwin1, SharedTwin2, Main)]
	[TestCase("lib/LibA.inc.ahk", LibA, Main)]
	[TestCase("cycle/CycB.ahk", Cycle, Main)]
	[TestCase("indep-twins/a/Dep.ahk", IndepDepA, IndepTwinA, Main)]
	public void ImporterClosureInvalidation(string file, params string[] changed)
	{
		var entry = WriteGraph(root, Synthetic);
		var before = Compile(entry);
		Append(root, file, "AddedByEdit() => 7\n");
		var after = Compile(entry);
		AssertEdit(before.UnitReuseReport, after.UnitReuseReport, changed);
		AssertEqualContent(after.UnitReuseReport, file.StartsWith("indep-twins/a/") ? [[SharedTwin1, SharedTwin2]] : null);
	}

	[Test]
	public void DependencyInvalidation()
	{
		var entry = WriteGraph(root,
		[
			("main.ks", Directives + "#Import \"Derived\" { Child }\n#Import \"CycleRight\"\nUnused() {\n#Import \"Scoped\"\n}\nUse() {\n#Import \"Proxy\" { F }\nreturn F()\n}\nx := Child()\n"),
			("Derived.ks", "#Import \"Base\" { Parent }\nclass Child extends Parent {\n}\n"),
			("Base.ks", "class Parent {\nValue() => 1\n}\n"),
			("Scoped.ks", "Value := 1\n"),
			("Proxy.ks", "#Import Export \"Leaf\" { F }\n"),
			("Leaf.ks", "F() => 1\n"),
			("CycleLeft.ks", "#Import \"CycleRight\"\nValue := 3\n"),
			("CycleRight.ks", "#Import \"CycleLeft\"\nValue := 4\n"),
		]);
		var baseline = Compile(entry);
		Assert.That(Instances(baseline.UnitReuseReport, root).Keys, Is.SupersetOf(new[] { "scoped.ks", "proxy.ks", "leaf.ks", "base.ks", "derived.ks", "cycleleft.ks+cycleright.ks" }),
			"unused scoped imports and re-export owners are units of the graph");

		foreach (var (file, changed) in new[]
		{
			("Base.ks", new[] { "base.ks", "derived.ks", "main.ks" }),
			("Scoped.ks", new[] { "scoped.ks", "main.ks" }),
			("Leaf.ks", new[] { "leaf.ks", "proxy.ks", "main.ks" }),
			("CycleLeft.ks", new[] { "cycleleft.ks+cycleright.ks", "main.ks" }),
		})
		{
			Append(root, file, "AddedByEdit() => 7\n");
			var edited = Compile(entry);
			AssertEdit(baseline.UnitReuseReport, edited.UnitReuseReport, changed);
			baseline = edited;
		}

		// The same cycle imported through its other member is the same unit.
		File.WriteAllText(Path.Combine(root, "other.ks"), Directives + "#Import \"CycleLeft\"\n");
		var other = Compile(Path.Combine(root, "other.ks"));
		var cycle = Instances(baseline.UnitReuseReport, root)["cycleleft.ks+cycleright.ks"].CodeId;
		Assert.That(Instances(other.UnitReuseReport, root)["cycleleft.ks+cycleright.ks"].CodeId, Is.EqualTo(cycle));
		Assert.That(Emitted(other.UnitReuseReport), Does.Not.Contain(cycle));
	}

	[Test]
	public void SourceUnitReuse()
	{
		var entry = WriteGraph(root, Synthetic);
		var cold = Compile(entry);
		var all = Instances(cold.UnitReuseReport, root).Keys.ToArray();
		Assert.That(Lowered(cold.UnitReuseReport), Is.EquivalentTo(all), "a cold request lowers every unit");

		// An unchanged request lowers only the application's unit and reports the libraries' warnings again; each such
		// request is compared with one lowering every unit.
		var warm = Compile(entry);
		Assert.That(Lowered(warm.UnitReuseReport), Is.EqualTo(new[] { Main }));
		AssertEdit(cold.UnitReuseReport, warm.UnitReuseReport);
		Assert.That(warm.WarningText, Is.EqualTo(cold.WarningText));
		Assert.That(Execute(warm.CompiledGraph), Does.StartWith("PASS "));

		// A comment in an include lowers its unit again, which keeps its CodeId; nothing else is lowered.
		Append(root, "lib/LibA.inc.ahk", "; a comment\n");
		var commented = Compile(entry);
		Assert.That(Lowered(commented.UnitReuseReport), Is.EquivalentTo(new[] { LibA, Main }));
		AssertEdit(warm.UnitReuseReport, commented.UnitReuseReport);

		// The application's #Warn settings carry into the libraries' warnings, so other settings lower every unit again.
		File.WriteAllText(entry, File.ReadAllText(entry).Replace("#Warn All, StdOut", "#Warn All, OutputDebug"));
		var warned = Compile(entry);
		Assert.That(Lowered(warned.UnitReuseReport), Is.EquivalentTo(all));
		Assert.That(Lowered(Compile(entry).UnitReuseReport), Is.EqualTo(new[] { Main }), "and the next request reuses them");

		// So does a define, which every unit's lowering reads.
		Assert.That(Lowered(Compile(entry, true, "UNIT_CACHE_DEFINE").UnitReuseReport), Is.EquivalentTo(all));
	}

	[Test]
	public void InterfaceInvalidation()
	{
		var entry = WriteGraph(root,
		[
			("main.ks", Directives + "#Import \"Lib\" { F, Mid, K }\n#Import \"CycA\" { Pair }\nFileAppend(F() \"|\" Mid().Kind() \"|\" K.Value \"|\" Pair(), \"*\")\n"),
			("Lib.ks", "F(x := 5) => x\nclass Base0 {\n\tKind() => \"base\"\n}\nclass Other {\n\tKind() => \"other\"\n}\nclass Mid extends Base0 {\n}\nclass K {\n\tstatic Value := 3\n}\n"),
			("CycA.ks", "#Import \"CycB\" { Letter }\nPair() => \"a\" Letter()\n"),
			("CycB.ks", "#Import \"CycA\" { Pair }\nLetter() => \"b\"\nEcho() => Pair()\n"),
		]);
		var before = Compile(entry);
		Assert.That(Execute(before.CompiledGraph), Is.EqualTo("5|base|3|ab"));

		// An edit an importer cannot observe rebuilds only the edited unit; every reuse is checked against a fresh build.
		// One it can observe, such as a parameter default or a base class, rebuilds what observes it.
		foreach (var (file, from, to, output, onlyChanged) in new[]
		{
			("Lib.ks", "Kind() => \"base\"", "Kind() => \"BASE\"", "5|BASE|3|ab", "lib.ks"),
			("Lib.ks", "static Value := 3", "static Value := 4", "5|BASE|4|ab", "lib.ks"),
			("CycB.ks", "Letter() => \"b\"", "Letter() => \"c\"", "5|BASE|4|ac", "cyca.ks+cycb.ks"),
			("Lib.ks", "F(x := 5)", "F(x := 6)", "6|BASE|4|ac", null),
			("Lib.ks", "class Mid extends Base0", "class Mid extends Other", "6|other|4|ac", null),
		})
		{
			var path = Path.Combine(root, file);
			File.WriteAllText(path, File.ReadAllText(path).Replace(from, to));
			var after = Compile(entry);
			Assert.That(Execute(after.CompiledGraph), Is.EqualTo(output), to);
			if (onlyChanged != null)
				AssertEdit(before.UnitReuseReport, after.UnitReuseReport, onlyChanged);
			before = after;
		}

		// A new export changes the unit's interface, so its importer is rebuilt.
		Append(root, "Lib.ks", "G() => 1\n");
		AssertEdit(before.UnitReuseReport, Compile(entry).UnitReuseReport, "lib.ks", "main.ks");
	}

	[Test]
	public void EqualContentImagesAndState()
	{
		var entry = WriteGraph(root, Synthetic);
		var report = Compile(entry, reuse: false).UnitReuseReport;
		var units = Instances(report, root);
		AssertEqualContent(report);
		// One emit per CodeId even without reuse. Shared and Dep have one interface, so all four twins have one CodeId:
		// the first is emitted and the others are same-request hits.
		var twin = units[SharedTwin1].CodeId;
		Assert.That(units[IndepTwinA].CodeId, Is.EqualTo(twin));
		Assert.That(report.Images.Where(image => image.CodeId == twin).Select(image => (image.Status, image.Origin)),
			Is.EqualTo(new[] { ("emit", "emitted"), ("hit", "request"), ("hit", "request"), ("hit", "request") }));
		// Aliases share the one Shared instance; independent twins bind separate equal-content Dep instances.
		Assert.That(units[SharedTwin1].Instance.Bindings, Is.EqualTo(units[SharedTwin2].Instance.Bindings));
		Assert.That(units[IndepTwinA].Instance.Bindings, Is.Not.EqualTo(units[IndepTwinB].Instance.Bindings));
		Assert.That(units[IndepDepA].Instance.InstanceIndex, Is.Not.EqualTo(units[IndepDepB].Instance.InstanceIndex));
		Assert.That(UnitCodeCache.Count, Is.Zero, "a request without reuse stores nothing");
		Assert.That(Emitted(Compile(entry, reuse: false).UnitReuseReport), Is.EquivalentTo(Emitted(report)), "nor finds anything");
	}

	[Test]
	public void InlineCSharpRoot()
	{
		var entry = WriteGraph(root, Synthetic);
		var plain = Compile(entry);
		// Inline C# and an #App resource are root inputs: they change only the root unit's CodeId.
		File.WriteAllText(entry, File.ReadAllText(entry) + "#App { Name: \"UnitCacheApp\" }\n#CSharp\npublic static void Unused() { int unused; }\n#EndCSharp\n");
		var first = Compile(entry);
		AssertEdit(plain.UnitReuseReport, first.UnitReuseReport, Main);
		const string inlineWarning = "The variable 'unused' is declared but never used";
		Assert.That(first.WarningText, Does.Contain(inlineWarning));
		// Its root reports the C#'s warnings from its emission, so it is emitted on every request; the libraries are not.
		var second = Compile(entry);
		var mainCode = Instances(second.UnitReuseReport, root)[Main].CodeId;
		Assert.That(Emitted(second.UnitReuseReport), Is.EqualTo(new[] { mainCode }));
		Assert.That(second.WarningText, Does.Contain(inlineWarning));
		Assert.That(second.WarningText, Does.Contain("unit-cache-warning"), "a reused library keeps this request's warnings");
	}

	[Test]
	public void CachedInstanceState()
	{
		var entry = WriteGraph(root, Synthetic);
		var cold = Compile(entry);
		Assert.That(Execute(cold.CompiledGraph), Does.StartWith("PASS "));
		var hit = Compile(entry);
		Assert.That(Emitted(hit.UnitReuseReport), Is.Empty);
		// The rerun binds the very records the first request stored; running both graphs links them without changing them.
		foreach (var unit in hit.CompiledGraph.Units)
			Assert.That(unit, Is.SameAs(cold.CompiledGraph.GetUnit(unit.Descriptor.CodeId)));
		Assert.That(Execute(hit.CompiledGraph), Does.StartWith("PASS "), "equal-content instances keep separate state, aliases share it");
		foreach (var unit in hit.CompiledGraph.Units)
			Assert.That(Convert.ToHexString(SHA256.HashData(unit.CodeImage)), Is.EqualTo(unit.Descriptor.CodeImageHash), "linking never writes into a cached image");
		Assert.That(hit.CompiledGraph.Units, Has.Length.EqualTo(hit.CompiledGraph.Instances.Select(instance => instance.CodeId).Distinct().Count()));
		Assert.That(hit.CompiledGraph.Instances, Has.Length.EqualTo(cold.UnitReuseReport.Instances.Length));
	}

	[Test]
	public void DefinesAndCacheClearing()
	{
		var entry = WriteGraph(root, Synthetic);
		var plain = Compile(entry);
		var defined = Compile(entry, defines: "KS_UNIT_CACHE_TEST");
		var before = Instances(plain.UnitReuseReport, root);
		var after = Instances(defined.UnitReuseReport, root);
		Assert.That(after.Keys.Where(unit => after[unit].CodeId == before[unit].CodeId), Is.Empty, "a define is build configuration of every unit");
		Assert.That(Emitted(defined.UnitReuseReport), Is.EquivalentTo(after.Values.Select(unit => unit.CodeId).Distinct()));
		Assert.That(Emitted(Compile(entry).UnitReuseReport), Is.Empty, "the plain build is still cached");

		UnitCodeCache.Clear();
		var cleared = Compile(entry);
		Assert.That(Instances(cleared.UnitReuseReport, root).ToDictionary(pair => pair.Key, pair => pair.Value.CodeId),
			Is.EquivalentTo(before.ToDictionary(pair => pair.Key, pair => pair.Value.CodeId)));
		Assert.That(Emitted(cleared.UnitReuseReport), Is.EquivalentTo(Emitted(plain.UnitReuseReport)), "a cleared cache emits again");
		Assert.That(cleared.UnitReuseReport.Images.Where(image => image.Status == "emit").Select(image => image.CodeImageHash),
			Is.EquivalentTo(plain.UnitReuseReport.Images.Where(image => image.Status == "emit").Select(image => image.CodeImageHash)), "emission is deterministic");
	}

	[Test]
	public void ArtifactCacheSeeding()
	{
		// Lib is compiled to Lib.cks while its source stays beside it; the artifact carries Lib's closure.
		var entry = WriteGraph(root,
		[
			("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nFileAppend(Lib.Value(), \"*\")\n"),
			("Lib.ahk", "#Import \"Dep.ahk\" as Dep\nValue() => Dep.Value() + 1\n"),
			("Dep.ahk", "Value() => 1\n"),
		]);
		var library = Path.Combine(root, "Lib.ahk");
		var artifact = Path.Combine(root, "Lib.cks");
		var reference = Instances(Compile(entry, reuse: false).UnitReuseReport, root);
		File.WriteAllBytes(artifact, CompileArtifact(library));
		var written = File.ReadAllBytes(artifact);
		var stamp = File.GetLastWriteTimeUtc(artifact);
		Assert.That(UnitCodeCache.Count, Is.Zero);

		var seeded = Compile(entry);
		var dep = reference["dep.ahk"].CodeId;
		Assert.That(seeded.UnitReuseReport.Images.Single(image => image.CodeId == dep), Has.Property("Origin").EqualTo("artifact").And.Property("Status").EqualTo("hit"));
		Assert.That(Instances(seeded.UnitReuseReport, root)["dep.ahk"].Instance.Files.Single(), Is.EqualTo(Path.Combine(root, "Dep.ahk")).IgnoreCase,
			"reused code is described by the current source");
		Assert.That(File.ReadAllBytes(artifact), Is.EqualTo(written), "an ordinary run never rewrites the artifact");
		Assert.That(File.GetLastWriteTimeUtc(artifact), Is.EqualTo(stamp));
		Assert.That(Directory.GetFiles(root, "*.cks", SearchOption.AllDirectories), Is.EqualTo(new[] { artifact }));

		// A stale candidate is a miss: the edited Dep emits, nothing fails.
		UnitCodeCache.Clear();
		Append(root, "Dep.ahk", "Other() => 2\n");
		var stale = Compile(entry);
		var editedDep = Instances(stale.UnitReuseReport, root)["dep.ahk"].CodeId;
		Assert.That(Emitted(stale.UnitReuseReport), Does.Contain(editedDep));

		// Replacing the candidate with restored timestamps refreshes its view: views are keyed by the file's bytes.
		var replacement = CompileArtifact(library);
		UnitCodeCache.Clear();
		File.WriteAllBytes(artifact, written);
		File.SetLastWriteTimeUtc(artifact, stamp);
		Assert.That(UnitCodeCache.Admit(artifact), Does.Contain(dep).And.Not.Contain(editedDep));
		File.WriteAllBytes(artifact, replacement);
		File.SetLastWriteTimeUtc(artifact, stamp);
		Assert.That(UnitCodeCache.Admit(artifact), Does.Contain(editedDep).And.Not.Contain(dep), "the earlier snapshot's view is not reused");
		UnitCodeCache.Clear();
		var fresh = Compile(entry).UnitReuseReport.Images.Single(image => image.CodeId == editedDep);
		Assert.That((fresh.Status, fresh.Origin), Is.EqualTo(("hit", "artifact")));

		// Corrupt, truncated and unrelated candidates are misses, never failures.
		foreach (var bytes in new[] { new byte[] { 1, 2, 3 }, written[..(written.Length / 2)], File.ReadAllBytes(typeof(UnitCodeCacheTests).Assembly.Location) })
		{
			UnitCodeCache.Clear();
			File.WriteAllBytes(artifact, bytes);
			var report = Compile(entry).UnitReuseReport;
			Assert.That(report.Images.Where(image => image.Origin == "artifact"), Is.Empty);
			Assert.That(Emitted(report), Is.EquivalentTo(report.Instances.Select(instance => instance.CodeId).Distinct()));
		}

		// Reuse disabled ignores candidates.
		UnitCodeCache.Clear();
		File.WriteAllBytes(artifact, replacement);
		Assert.That(Compile(entry, reuse: false).UnitReuseReport.Images.Where(image => image.Origin == "artifact"), Is.Empty);
	}

	// A file compiled to its own artifact supplies its own unit, not just its dependencies', to a source import of it.
	[Test]
	public void ArtifactEntryCacheSeeding()
	{
		const string lib = "#Import \"Dep.ahk\" as Dep\nValue() => Dep.Value() + 1\nWhere() => A_LineNumber \"@\" A_LineFile\nFailLine() => Error(\"x\").Line\n";
		const string dep = "Value() => 1\n";
		var entry = WriteGraph(root,
		[
			("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nFileAppend(Lib.Value() \"|\" Lib.Where() \"|\" Lib.FailLine(), \"*\")\n"),
			("Lib.ahk", Directives + lib),
			("Dep.ahk", dep),
		]);
		var library = Path.Combine(root, "Lib.ahk");
		var artifact = Path.Combine(root, "Lib.cks");
		File.WriteAllBytes(artifact, CompileArtifact(library));
		var written = File.ReadAllBytes(artifact);
		using var stream = new MemoryStream(written, writable: false);
		var pinned = CompiledUnitFormat.Unpack(CompiledArtifactReader.Read(stream, "Lib", written.Length, written.Length).Payload);
		var pinnedLib = pinned.EntryUnit;
		Assert.That(UnitCodeCache.Count, Is.Zero, "nothing is cached in this process before the host compiles");

		var seeded = Compile(entry);
		var units = Instances(seeded.UnitReuseReport, root);
		Assert.That(units["lib.ahk"].CodeId, Is.EqualTo(pinnedLib.Descriptor.CodeId), "the artifact's entry unit is the imported file's unit");
		foreach (var file in new[] { "lib.ahk", "dep.ahk" })
		{
			var image = seeded.UnitReuseReport.Images.Single(candidate => candidate.CodeId == units[file].CodeId);
			Assert.That((image.Status, image.Origin), Is.EqualTo(("hit", "artifact")), file);
			Assert.That(image.CodeImageHash, Is.EqualTo(pinned.GetUnit(units[file].CodeId).Descriptor.CodeImageHash), file);
			Assert.That(seeded.CompiledGraph.GetUnit(units[file].CodeId).CodeImage, Is.EqualTo(pinned.GetUnit(units[file].CodeId).CodeImage), file);
		}
		Assert.That(Emitted(seeded.UnitReuseReport), Is.EqualTo(new[] { units["main.ahk"].CodeId }), "only the host is emitted");
		// The same CodeId as a compile that never saw the artifact.
		UnitCodeCache.Clear();
		Assert.That(Instances(Compile(entry, reuse: false).UnitReuseReport, root)["lib.ahk"].CodeId, Is.EqualTo(pinnedLib.Descriptor.CodeId));
		var libLines = (Directives + lib).Split('\n');
		int Line(string text) => System.Array.FindIndex(libLines, candidate => candidate.StartsWith(text, StringComparison.Ordinal)) + 1;
		Assert.That(Execute(seeded.CompiledGraph), Is.EqualTo($"2|{Line("Where()")}@{library}|{Line("FailLine()")}"));

		// Comments, blank lines and a move leave both units reused from the artifact, described by the current source.
		var moved = Path.Combine(root, "moved");
		_ = Directory.CreateDirectory(moved);
		File.WriteAllText(Path.Combine(moved, "Lib.ahk"), "; a heading\n\n/* and a block\n*/\n" + Directives + lib.Replace("+ 1\n", "+ 1 ; trailing\n"));
		File.WriteAllText(Path.Combine(moved, "Dep.ahk"), "\n\n" + dep);
		File.Copy(entry, Path.Combine(moved, "main.ahk"));
		File.Copy(artifact, Path.Combine(moved, "Lib.cks"));
		UnitCodeCache.Clear();
		var relocated = Compile(Path.Combine(moved, "main.ahk"));
		var now = Instances(relocated.UnitReuseReport, moved);
		foreach (var file in new[] { "lib.ahk", "dep.ahk" })
		{
			Assert.That(now[file].CodeId, Is.EqualTo(units[file].CodeId), file);
			Assert.That(relocated.UnitReuseReport.Images.Single(image => image.CodeId == now[file].CodeId).Origin, Is.EqualTo("artifact"), file);
		}
		Assert.That(Execute(relocated.CompiledGraph), Is.EqualTo($"2|{Line("Where()") + 4}@{Path.Combine(moved, "Lib.ahk")}|{Line("FailLine()") + 4}"),
			"current lines and files, not the artifact's");

		// A functional edit to the dependency that keeps its interface misses for it alone: Lib's code is still the
		// artifact's, and it binds the edited Dep.
		UnitCodeCache.Clear();
		File.WriteAllText(Path.Combine(moved, "Dep.ahk"), "Value() => 2\n");
		var edited = Compile(Path.Combine(moved, "main.ahk"));
		var after = Instances(edited.UnitReuseReport, moved);
		Assert.That(after.Keys.Where(file => after[file].CodeId != now[file].CodeId), Is.EquivalentTo(new[] { "dep.ahk" }));
		Assert.That(edited.UnitReuseReport.Images.Where(image => image.Origin == "artifact").Select(image => image.CodeId), Is.EqualTo(new[] { after["lib.ahk"].CodeId }));
		Assert.That(Execute(edited.CompiledGraph), Does.StartWith("3|"), "the source run uses the edited source, not the artifact's graph");
		Assert.That(File.ReadAllBytes(artifact), Is.EqualTo(written), "no run rewrote the artifact");
		Assert.That(Directory.GetFiles(root, "*.cks", SearchOption.AllDirectories).Order(), Is.EqualTo(new[] { artifact, Path.Combine(moved, "Lib.cks") }.Order()),
			"only the explicitly compiled artifact exists");
	}

	[Test]
	public void CompilationOwnership()
	{
		var helper = new CompilerHelper();
		(byte[] Bytes, string Text, ScriptCompilationResult Compilation) CompileSource(string source) =>
			helper.CompileCodeToByteArray(Directives + source, "ownership", sourceIsFile: false,
				reuseUnchanged: true, emitArtifact: false, reportUnitReuse: true);

		var first = CompileSource("Value() => 42\n");
		Assert.That(first.Bytes, Is.Not.Null, first.Text);
		Assert.That(first.Compilation.DescribeModules, Is.Null, "completed results release the lowerer");
		Assert.That(first.Compilation.UnitReuseReport.Images.Any(image => image.Status == "emit"), Is.True);

		var hit = CompileSource("Value() => 42\n");
		Assert.That(hit.Bytes, Is.Not.Null, hit.Text);
		Assert.That(hit.Compilation.DescribeModules, Is.Null);
		Assert.That(hit.Compilation.UnitReuseReport.Images.All(image => image.Status == "hit"), Is.True);

		var failure = CompileSource("#CSharp\npublic static object Broken() => DoesNotExist;\n#EndCSharp\n");
		Assert.That(failure.Bytes, Is.Null);
		Assert.That(failure.Text, Does.Contain("DoesNotExist"));
		Assert.That(failure.Compilation.ModuleClasses, Is.Not.Null, "the failure occurs after lowering");
		Assert.That(failure.Compilation.DescribeModules, Is.Null, "failed emission releases the lowerer");

		var next = CompileSource("Value() => 42\n");
		Assert.That(next.Bytes, Is.Not.Null, next.Text);
		Assert.That(next.Compilation.DescribeModules, Is.Null);
		Assert.That(next.Compilation.CompiledGraph.EntryUnit.Descriptor.CodeId,
			Is.EqualTo(first.Compilation.CompiledGraph.EntryUnit.Descriptor.CodeId));
	}

	[Test]
	public void StoreBoundsAndFailures()
	{
		// These emitters throw or count to tell a hit from an emission, which the reuse check would call.
		UnitEmissionScope.VerifyReuse = false;
		static CompiledUnit Fake(string codeId, int bytes)
		{
			var image = new byte[bytes];
			image[0] = (byte)codeId[0];
			return new CompiledUnit
			{
				CodeImage = image,
				Descriptor = new UnitDescriptor { CodeId = codeId, CodeImageHash = Convert.ToHexString(SHA256.HashData(image)) },
			};
		}
		static string Id(char c) => new(c, 64);
		static CompiledUnit Get(UnitEmissionScope scope, string codeId, Func<CompiledUnit> emit, bool reusable = true) =>
			scope.GetOrEmit(codeId, emit, reusable);
		var emitted = 0;
		Func<CompiledUnit> Counted(string codeId, int bytes) => () => { emitted++; return Fake(codeId, bytes); };

		var scope = new UnitEmissionScope(reuseAcrossRequests: true, report: true);
		var first = Get(scope, Id('A'), Counted(Id('A'), 30 << 20));
		_ = Get(scope, Id('B'), Counted(Id('B'), 30 << 20));
		Assert.That(UnitCodeCache.Count, Is.EqualTo(2));
		_ = Get(scope, Id('C'), Counted(Id('C'), 30 << 20));
		Assert.That(UnitCodeCache.Count, Is.EqualTo(2), "the least recently used entry is evicted");
		Assert.That(UnitCodeCache.RetainedBytes, Is.LessThanOrEqualTo(UnitCodeCache.Capacity));
		Assert.That(Get(scope, Id('A'), () => throw new AssertionException("same request")), Is.SameAs(first),
			"an evicted record stays valid for the request holding it");
		Assert.That(scope.Images.Select(image => (image.Status, image.Origin)),
			Is.EqualTo(new[] { ("emit", "emitted"), ("emit", "emitted"), ("emit", "emitted"), ("hit", "request") }));

		emitted = 0;
		var next = new UnitEmissionScope(reuseAcrossRequests: true);
		_ = Get(next, Id('A'), Counted(Id('A'), 8));
		Assert.That(emitted, Is.EqualTo(1), "the evicted CodeId is emitted again");
		Assert.That(next.Images, Is.Null, "nothing is recorded without a report request");

		var oversized = Get(next, Id('D'), Counted(Id('D'), (int)UnitCodeCache.Capacity + 1));
		Assert.That(oversized.CodeImage.LongLength, Is.GreaterThan(UnitCodeCache.Capacity), "an oversized unit still compiles");
		emitted = 0;
		_ = Get(new UnitEmissionScope(true), Id('D'), Counted(Id('D'), 8));
		Assert.That(emitted, Is.EqualTo(1), "an oversized unit is not retained");

		Assert.Throws<InvalidOperationException>(() => Get(next, Id('E'), () => throw new InvalidOperationException("emit failed")));
		Assert.Throws<InvalidOperationException>(() => Get(next, Id('F'), () => Fake(Id('G'), 8)), "a record for another CodeId is rejected");
		emitted = 0;
		_ = Get(new UnitEmissionScope(true), Id('E'), Counted(Id('E'), 8));
		_ = Get(new UnitEmissionScope(true), Id('F'), Counted(Id('F'), 8));
		Assert.That(emitted, Is.EqualTo(2), "failed emits leave nothing behind");

		// A unit whose emission reports this request's diagnostics is never reused across requests.
		emitted = 0;
		_ = Get(new UnitEmissionScope(true), Id('R'), Counted(Id('R'), 8), reusable: false);
		_ = Get(new UnitEmissionScope(true), Id('R'), Counted(Id('R'), 8), reusable: false);
		Assert.That(emitted, Is.EqualTo(2));

		var stored = Fake(Id('H'), 8);
		_ = Get(new UnitEmissionScope(true), Id('H'), () => stored);
		var hit = Get(new UnitEmissionScope(true), Id('H'), () => throw new AssertionException("cached"));
		Assert.That(hit, Is.SameAs(stored));
		Assert.That(Convert.ToHexString(SHA256.HashData(hit.CodeImage)), Is.EqualTo(hit.Descriptor.CodeImageHash));
	}

	[Test]
	public void SourceReplayTextBudget()
	{
		var codeId = new string('A', 64);
		UnitCodeCache.Store(new CompiledUnit { CodeImage = [0], Descriptor = new() { CodeId = codeId } }, UnitImageOrigin.Memory);
		var before = UnitCodeCache.RetainedBytes;
		var warning = new string('w', 1 << 20);
		var state = new WarnState("", "", "", "", "", "", []);
		var source = new SourceUnitRecord("inputs", "references", [new("warning.ks", "parse", ["WarningModule"], [], "bindings")],
			[[new(state, state, [warning], [], [], false, false, [], [])]], [], codeId, []);

		UnitCodeCache.StoreSource(source);

		Assert.That(UnitCodeCache.FindSource(source.Fingerprint, source.Key), Is.SameAs(source));
		Assert.That(UnitCodeCache.RetainedBytes - before, Is.GreaterThanOrEqualTo(warning.Length * 2L),
			"replayed warning text counts toward the shared cache budget even when the unit has no recorded sites");
	}

	[Test]
	public void SourceRecordsFollowCanonicalOwner()
	{
		static string Id(char value) => new(value, 64);
		static void Store(char value) => UnitCodeCache.Store(new CompiledUnit
		{
			CodeImage = new byte[30 << 20],
			Descriptor = new UnitDescriptor { CodeId = Id(value) },
		}, UnitImageOrigin.Memory);
		static SourceUnitRecord Source(char value, string path) => new("inputs", "references",
			[new SourceGroupState(path, "parse", [], [], "bindings")], [], [], Id(value), []);
		static SourceUnitRecord Find(SourceUnitRecord source) => UnitCodeCache.FindSource(source.Fingerprint, source.Key);

		var source = Source('A', "first.ks");
		UnitCodeCache.StoreSource(source);
		Assert.That(Find(source), Is.Null, "a summary cannot outlive or precede its canonical code");
		Store('A');
		Store('B');
		UnitCodeCache.StoreSource(source);
		var otherContext = Source('A', "second.ks");
		UnitCodeCache.StoreSource(otherContext);
		Assert.That(Find(source), Is.SameAs(source));
		Assert.That(Find(otherContext), Is.SameAs(otherContext), "one CodeId can describe several source contexts");
		Store('C');
		Assert.That(UnitCodeCache.Find(Id('B'), out _), Is.Null, "source lookups update the code owner's recency");
		Assert.That(Find(source), Is.SameAs(source));

		var beforeReplacement = UnitCodeCache.RetainedBytes;
		var replacement = source with { CodeId = Id('C') };
		UnitCodeCache.StoreSource(replacement);
		Assert.That(UnitCodeCache.RetainedBytes, Is.EqualTo(beforeReplacement), "replacing an index entry releases the old summary");
		Store('D');
		Assert.That(UnitCodeCache.Find(Id('A'), out _), Is.Null);
		Assert.That(Find(otherContext), Is.Null, "eviction removes every summary of the evicted code");
		Assert.That(Find(source), Is.SameAs(replacement), "evicting the old owner preserves a replacement's new owner");

		var large = Source('C', "large.ks") with { Sites = new ParsedSite[1 << 19] };
		UnitCodeCache.StoreSource(large);
		Assert.That(UnitCodeCache.Find(Id('D'), out _), Is.Null, "source summaries share the canonical byte budget");
		Assert.That(Find(large), Is.SameAs(large));
		Assert.That(UnitCodeCache.RetainedBytes, Is.LessThanOrEqualTo(UnitCodeCache.Capacity));
		UnitCodeCache.Clear();
		Assert.That(Find(replacement), Is.Null);
		Assert.That(Find(large), Is.Null);
		Assert.That(UnitCodeCache.RetainedBytes, Is.Zero);
	}

	// Each member imports its first and second target as Left and Right; the bodies are identical, so only the ordered
	// edges tell members apart.
	private static (string File, string Text)[] OrderedCycle(string folder, params (int Left, int Right)[] edges) =>
		[.. edges.Select((edge, member) => ($"{folder}{member}/Types.ahk", $"#Import \"../{folder}{edge.Left}/Types.ahk\" as Left\n"
			+ $"#Import \"../{folder}{edge.Right}/Types.ahk\" as Right\nValue() => 1\nLeftValue() => Left.Value()\nRightValue() => Right.Value()\n"
			+ "Who() => SubStr(A_LineFile, -11, 1)\nLeftWho() => Left.Who()\nRightWho() => Right.Who()\n"))];

	[Test]
	public void CycleCodeIsTheSameThroughEveryMember()
	{
		// The review's graph: equal shapes and out-degrees, unequal in-degrees. Then a rotation-symmetric cycle.
		foreach (var (folder, edges) in new[] { ("m", new[] { (1, 2), (2, 0), (3, 0), (0, 1) }), ("r", new[] { (1, 2), (2, 3), (3, 0), (0, 1) }) })
		{
			var files = OrderedCycle(folder, edges);
			_ = WriteGraph(root, files);
			// An unrelated import first, so request-local group numbers differ from entry to entry as well.
			_ = WriteGraph(root, [("unrelated/Types.ahk", "Value() => 9\n")]);
			string codeId = null;
			byte[] image = null;
			for (var entry = 0; entry < edges.Length; entry++)
			{
				var main = WriteGraph(root, [($"main-{folder}{entry}.ahk", Directives + "#Import \"unrelated/Types.ahk\" as Unrelated\n"
					+ $"#Import \"{folder}{entry}/Types.ahk\" as M\nFileAppend(M.Who() M.LeftWho() M.RightWho() Unrelated.Value(), \"*\")\n")]);
				UnitCodeCache.Clear();
				var result = Compile(main, reuse: false);
				var cycle = result.UnitReuseReport.Instances.Single(instance => instance.Files.Count(file => file.EndsWith("Types.ahk", StringComparison.OrdinalIgnoreCase)) == edges.Length);
				var bytes = result.CompiledGraph.GetUnit(cycle.CodeId).CodeImage;
				codeId ??= cycle.CodeId;
				image ??= bytes;
				Assert.That(cycle.CodeId, Is.EqualTo(codeId), $"{folder}: entered through member {entry}");
				Assert.That(bytes, Is.EqualTo(image), $"{folder}: entered through member {entry}");
				// The entry module and each member's own instance metadata stay the importer's.
				Assert.That(Execute(result.CompiledGraph), Is.EqualTo($"{entry}{edges[entry].Item1}{edges[entry].Item2}9"), $"{folder}{entry}");
			}
		}
	}

	[Test]
	public void CycleRolesAreCode()
	{
		// Exchanging one member's Left and Right is different code, whichever member is entered.
		_ = WriteGraph(root, OrderedCycle("a", (1, 2), (2, 0), (0, 1)));
		_ = WriteGraph(root, OrderedCycle("b", (2, 1), (2, 0), (0, 1)));
		var a = Compile(WriteGraph(root, [("a.ahk", Directives + "#Import \"a0/Types.ahk\" as M\n")]), reuse: false);
		var b = Compile(WriteGraph(root, [("b.ahk", Directives + "#Import \"b0/Types.ahk\" as M\n")]), reuse: false);
		static string CycleId(IScriptCompilationResult result) => result.UnitReuseReport.Instances.Single(instance => instance.Files.Count() == 3).CodeId;
		Assert.That(CycleId(a), Is.Not.EqualTo(CycleId(b)));
	}

	[Test]
	public void CycleOrderingIsTheSameWithSourceAndCompiledDependencies()
	{
		const string literal = "__Main __KSFile_1 SourceBase + 999 __KSSealed_0";
		string Member(string peer, int value, string dependency) => Directives + $"#Import \"{peer}.ahk\" as Peer\n"
			+ $"#Import \"{dependency}\" as Dep\n#Import \"{dependency}:Shared\" as Custom\n"
			+ $"Value() => {value}\nPeerValue() => Peer.Value()\nDependency() => Dep\nCustomDependency() => Custom\nLiteral() => \"{literal}\"\n";
		string Main(string member) => Directives + $"#Import \"{member}.ahk\" as Cycle\n"
			+ "FileAppend(Cycle.Value() \"|\" Cycle.PeerValue() \"|\" Cycle.Dependency().Value() \"|\" Cycle.CustomDependency().Value() \"|\" Cycle.Literal(), \"*\")\n";
		static string CycleId(IScriptCompilationResult result) => result.CompiledGraph.Instances
			.Single(instance => instance.Source.GroupFiles.Length == 2).CodeId;
		var entry = WriteGraph(root,
		[
			("main.ahk", Main("A")),
			("A.ahk", Member("B", 1, "Dep.ahk")),
			("B.ahk", Member("A", 2, "Dep.ahk")),
			("Dep.ahk", Directives + "Value() => 7\n#Module Shared\nValue() => 11\n"),
		]);
		var source = Compile(entry, reuse: false);
		var codeId = CycleId(source);
		var image = source.CompiledGraph.GetUnit(codeId).CodeImage;
		Assert.That(Execute(source.CompiledGraph), Is.EqualTo("1|2|7|11|" + literal));
		File.WriteAllBytes(Path.Combine(root, "Dep.cks"), CompileArtifact(Path.Combine(root, "Dep.ahk")));
		File.Delete(Path.Combine(root, "Dep.ahk"));
		File.WriteAllText(Path.Combine(root, "A.ahk"), Member("B", 1, "Dep.cks"));
		File.WriteAllText(Path.Combine(root, "B.ahk"), Member("A", 2, "Dep.cks"));
		foreach (var member in new[] { "A", "B" })
		{
			File.WriteAllText(entry, Main(member));
			UnitCodeCache.Clear();
			var compiled = Compile(entry, reuse: false);
			Assert.That(CycleId(compiled), Is.EqualTo(codeId), member);
			Assert.That(compiled.CompiledGraph.GetUnit(codeId).CodeImage, Is.EqualTo(image), member);
			Assert.That(Execute(compiled.CompiledGraph), Is.EqualTo((member == "A" ? "1|2|7|11|" : "2|1|7|11|") + literal));
		}
	}

	[Test]
	public void DependencySharingIsValidatedBeforeStartup()
	{
		var graph = Compile(WriteGraph(root, Synthetic), reuse: false).CompiledGraph;
		Assert.That(Execute(graph), Does.StartWith("PASS"));
		int At(string unit) => graph.Instances.Select((instance, position) => (instance, position))
			.Single(entry => entry.instance.Source.GroupFiles.Any(file => entry.instance.Source.Files[file].Name.Replace('\\', '/').EndsWith(unit, StringComparison.OrdinalIgnoreCase))).position;
		// The later independent twin now binds the other twin's equal-CodeId dependency; main's captured sharing is unchanged.
		var twin = At(IndepTwinB);
		var redirected = graph with
		{
			Instances = [.. graph.Instances.Select((instance, position) => position == twin ? instance with { Bindings = [At(IndepDepA)] } : instance)]
		};
		Assert.That(graph.Instances[At(IndepDepA)].CodeId, Is.EqualTo(graph.Instances[At(IndepDepB)].CodeId));
		var original = Keysharp.Runtime.Script.TheScript;
		var error = Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Validate(redirected));
		Assert.That(error.Message, Does.Contain("shares instance"));
		Assert.That(Keysharp.Runtime.Script.TheScript, Is.SameAs(original), "rejected before any script exists");
		// A map that names a slot outside the unit, or a dependency's own slot, is rejected with the unit.
		var main = graph.GetUnit(graph.EntryInstance.CodeId);
		var dependency = main.Descriptor.Dependencies.First(candidate => candidate.Slots.Length != 0);
		foreach (var slots in new int[][] { [main.Descriptor.Dependencies.Length], [dependency.Slot], [] })
		{
			var bad = main with { Descriptor = main.Descriptor with { Dependencies = [.. main.Descriptor.Dependencies.Select(candidate => candidate == dependency ? candidate with { Slots = slots } : candidate)] } };
			Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Validate(graph with { Units = [.. graph.Units.Select(unit => unit == main ? bad : unit)] }), string.Join(",", slots));
		}
	}

	[Test]
	public void WarningPolicyDoesNotChangeCode()
	{
		const string body = "F(Required := Missing) {\n\treturn Missing\n}\nclass Holder {\n\tField := Missing\n\tArrow() => Missing\n}\n"
			+ "Loop2() {\n\tloop {\n\t} until Missing\n\tswitch Missing {\n\tcase Missing: return 1\n\t}\n}\n#HotIf Missing\n#HotIf\n"
			+ "Fails() => Error(\"x\").Line\n#Include \"Lib.inc.ahk\"\n#IncludeAgain \"Lib.inc.ahk\"\nG := 1\nH() {\n\tG := 2\n}\n";
		// Only the warnings selected change; a relocated line count comes with them.
		var policies = new[] { "#Warn VarUnset, Off\n", "#Warn VarUnset, StdOut\n", "#Warn VarUnset, StdOut\n#Warn LocalSameAsGlobal, StdOut\n" };
		string codeId = null;
		byte[] image = null;
		var warnings = new List<int>();
		foreach (var policy in policies)
		{
			UnitCodeCache.Clear();
			var directory = Path.Combine(root, "policy" + warnings.Count);
			var main = WriteGraph(directory, [("main.ahk", "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn LocalSameAsGlobal, Off\n#Import \"Lib.ahk\" as Lib\n"
				+ "FileAppend(\"line=\" Lib.Fails(), \"*\")\n"), ("Lib.ahk", policy + body), ("Lib.inc.ahk", "Included := Missing\n")]);
			var result = Compile(main);
			var lib = Instances(result.UnitReuseReport, directory)["lib.ahk"].CodeId;
			codeId ??= lib;
			Assert.That(lib, Is.EqualTo(codeId), policy);
			image ??= result.CompiledGraph.GetUnit(lib).CodeImage;
			Assert.That(result.CompiledGraph.GetUnit(lib).CodeImage, Is.EqualTo(image), policy);
			var output = Execute(result.CompiledGraph);
			var failLine = System.Array.FindIndex((policy + body).Split('\n'), line => line.StartsWith("Fails()", StringComparison.Ordinal)) + 1;
			Assert.That(output, Does.EndWith("line=" + failLine), policy);
			warnings.Add(System.Text.RegularExpressions.Regex.Matches(output, "Warning:").Count);
		}
		Assert.That(warnings[0], Is.Zero);
		Assert.That(warnings[1], Is.GreaterThan(0));
		Assert.That(warnings[2], Is.GreaterThan(warnings[1]));
	}

	[Test]
	public void PackageCacheLocationIsNotCode()
	{
		var feed = Path.Combine(root, "feed");
		OwnedPackageFeed.WritePackage(feed, "one");
		var main = WriteGraph(root, [("main.ahk", Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue + "Value() => PackageValue()\n")]);
		(string CodeId, string Manifest) Build(string cache)
		{
			OwnedPackageFeed.Configure(root, feed, cache);
			var result = compiler.Compile(new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", ReportUnitReuse = true });
			Assert.That(result.Success, Is.True, result.ErrorText);
			var manifest = System.Text.Encoding.UTF8.GetString(result.CompiledGraph.Application.Resources["Keysharp.Packages.json"]);
			return (result.CompiledGraph.EntryInstance.CodeId, manifest);
		}
		var first = Build(Path.Combine(root, "cache-a"));
		var moved = Build(Path.Combine(root, "cache-b"));
		Assert.That(first.Manifest, Does.Contain("cache-a"), "the manifest records where this build found the assets");
		Assert.That(moved.Manifest, Does.Contain("cache-b"));
		Assert.That(moved.CodeId, Is.EqualTo(first.CodeId), "the same package bytes in another cache");
		// Different package code is a different reference.
		OwnedPackageFeed.WritePackage(feed, "two");
		Assert.That(Build(Path.Combine(root, "cache-c")).CodeId, Is.Not.EqualTo(first.CodeId));
	}

	[Test]
	public void CandidateArtifactsCompareAsSourcePaths()
	{
		var scope = new UnitEmissionScope(reuseAcrossRequests: true);
		scope.OfferArtifact(Path.Combine(root, "a", "Lib.cks"));
		scope.OfferArtifact(Path.Combine(root, "a", ".", "Lib.cks"));
		scope.OfferArtifact(Path.Combine(root, "A", "Lib.cks"));
		var caseSensitive = !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS();
		Assert.That(scope.Candidates, Has.Count.EqualTo(caseSensitive ? 2 : 1),
			"an alias of one file is one candidate; files differing only in case are distinct where the file system says so");
	}

	private IScriptCompilationResult Compile(string entry, bool reuse = true, params string[] defines)
	{
		var result = compiler.Compile(new ScriptCompileRequest
		{
			ScriptPath = entry,
			CompilationName = Path.GetFileNameWithoutExtension(entry),
			Output = ScriptCompilationOutput.InMemory,
			Defines = defines,
			ReuseUnchangedUnits = reuse,
			ReportUnitReuse = true,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		Assert.That(result.UnitReuseReport, Is.Not.Null);
		return result;
	}

	private string Execute(CompiledUnitGraph graph)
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

	private byte[] CompileArtifact(string script)
	{
		var result = compiler.Compile(new ScriptCompileRequest
		{
			ScriptPath = script,
			CompilationName = Path.GetFileNameWithoutExtension(script),
			Output = ScriptCompilationOutput.Assembly,
			OutputDirectory = Path.GetDirectoryName(script),
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result.AssemblyBytes;
	}

	private static string WriteGraph(string directory, IEnumerable<(string File, string Text)> files)
	{
		string entry = null;
		foreach (var (file, text) in files)
		{
			var path = Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllText(path, text);
			entry ??= path;
		}
		return entry;
	}

	private static void Append(string directory, string file, string text) =>
		File.AppendAllText(Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar)), text);

	private static void CopyTree(string from, string to, string exclude)
	{
		foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
		{
			if (file.StartsWith(exclude + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
			var target = Path.Combine(to, Path.GetRelativePath(from, file));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.Copy(file, target);
		}
	}

	/// <summary>Instances by the harness's unit key: member files relative to <paramref name="directory"/>, lowercase, '/', joined by '+'.</summary>
	private static Dictionary<string, (string CodeId, UnitInstanceReport Instance)> Instances(UnitReuseReport report, string directory) =>
		report.Instances.ToDictionary(
			instance => string.Join("+", instance.Files
				.Select(file => Path.GetRelativePath(directory, Path.GetFullPath(Path.Combine(directory, file))).Replace('\\', '/').ToLowerInvariant())
				.Order(StringComparer.Ordinal)),
			instance => (instance.CodeId, instance));

	private string[] Lowered(UnitReuseReport report) =>
		[.. Instances(report, root).Where(instance => instance.Value.Instance.Lowered).Select(instance => instance.Key)];

	private static string[] Emitted(UnitReuseReport report)
	{
		var emitted = report.Images.Where(image => image.Status == "emit").Select(image => image.CodeId).ToArray();
		Assert.That(emitted, Is.Unique, "no CodeId is emitted twice in one request");
		return emitted;
	}

	/// <summary>
	/// Exactly <paramref name="changed"/> bind new code, each new CodeId is emitted once and nothing else is, and every
	/// image kept from <paramref name="before"/> has the same bytes.
	/// </summary>
	private void AssertEdit(UnitReuseReport before, UnitReuseReport after, params string[] changed) =>
		AssertEditIn(root, before, after, changed);

	private void AssertMoved(UnitReuseReport before, UnitReuseReport after, string movedRoot) =>
		AssertEditIn(movedRoot, before, after);

	private void AssertEditIn(string afterRoot, UnitReuseReport before, UnitReuseReport after, params string[] changed)
	{
		var old = Instances(before, root);
		var now = Instances(after, afterRoot);
		Assert.That(now.Keys, Is.EquivalentTo(old.Keys));
		Assert.That(now.Keys.Where(unit => now[unit].CodeId != old[unit].CodeId), Is.EquivalentTo(changed));
		Assert.That(Emitted(after), Is.EquivalentTo(changed.Select(unit => now[unit].CodeId).Distinct()));
		var hashes = before.Images.GroupBy(image => image.CodeId).ToDictionary(group => group.Key, group => group.First().CodeImageHash);
		foreach (var image in after.Images.Where(image => hashes.ContainsKey(image.CodeId)))
			Assert.That(image.CodeImageHash, Is.EqualTo(hashes[image.CodeId]), $"image {image.CodeId} keeps its bytes");
	}

	private static void AssertEqualContent(UnitReuseReport report, string[][] groups = null)
	{
		var units = report.Instances.ToDictionary(instance => instance.InstanceIndex);
		var byKey = report.Instances.GroupBy(instance => instance.CodeId).Where(group => group.Count() > 1).ToArray();
		groups ??= [[SharedTwin1, SharedTwin2], [IndepTwinA, IndepTwinB], [IndepDepA, IndepDepB]];
		foreach (var group in groups)
			Assert.That(byKey.Any(shared => group.All(member => shared.Any(instance =>
				instance.Files.Any(file => file.Replace('\\', '/').EndsWith(member, StringComparison.OrdinalIgnoreCase))))),
				Is.True, $"{string.Join(" and ", group)} bind one CodeId");
	}
}
