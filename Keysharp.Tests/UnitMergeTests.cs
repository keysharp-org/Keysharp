using Keysharp.Compilation;
using Keysharp.Compilation.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// A run's units merged into one assembly before they load (D18, stage E2): the planner's rule, the merger's refusals,
/// the merged image's equivalence with the units it was merged from, and the kept image.
/// </summary>
[TestFixture, Category("Module"), Category("Internal")]
public partial class UnitMergeTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";
	private string root;

	[SetUp]
	public void CreateRoot() => root = Path.Combine(Path.GetTempPath(), "ks-unit-merge-" + Guid.NewGuid().ToString("N"));

	[TearDown]
	public void DeleteRoot()
	{
		CompiledUnitLoader.MergingOverride = null;
		try { Directory.Delete(root, true); } catch { }
	}

	[Test]
	public void StoreKeepsWholeEntriesOfTheirKey()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Only Windows keeps entries on disk, as only Windows merges.");
		var previous = CompiledStore.Folder;
		CompiledStore.Folder = Path.Combine(root, "store");
		try
		{
			var key = new string('a', 64);
			var content = System.Security.Cryptography.RandomNumberGenerator.GetBytes(1000);
			CompiledStore.Write(key, content);
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(key), Is.EqualTo(content), "an entry outlives the memory that held it");
			Assert.That(CompiledStore.Read(new string('b', 64)), Is.Null);
			var file = Path.Combine(CompiledStore.Folder, key);
			Assert.That(File.Exists(file), Is.True);
			var bytes = File.ReadAllBytes(file);
			bytes[100] ^= 1;
			File.WriteAllBytes(file, bytes);
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(key), Is.Null, "a damaged entry is a miss");
			CompiledStore.Write(key, content);
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(key), Is.EqualTo(content), "a damaged entry is replaced");
		}
		finally
		{
			CompiledStore.Folder = previous;
			CompiledStore.ClearMemory();
		}
	}

	[Test]
	public void CrossFileScriptGivesOneOutputMergedAndPerFile()
	{
		var main = CopyFixture("cross");
		var merged = Compile(main, merging: true).CompiledGraph;
		Assert.That(merged.Merged, Has.Length.EqualTo(1));
		Assert.That(merged.Merged[0].Instances, Has.Length.EqualTo(merged.Instances.Length));
		Assert.That(AssertMergedImagesAreEquivalent(merged), Is.GreaterThan(1000));
		Assert.That(Compile(main, merging: false).CompiledGraph.Merged, Is.Empty);
		var perFile = Run(main, merging: false);
		Assert.That(perFile, Does.Contain("kind | derived>a.base"));
		Assert.That(Run(main, merging: true), Is.EqualTo(perFile));
	}

	// The planner's rule: only a run, a validation or a run-time import merges, only units without inline C#, and only two
	// or more. A .cks is one unit already.
	[Test]
	public void PlannerMergesTwoOrMoreUnitsWithoutInlineCSharp()
	{
		var single = Write(("single.ahk", Directives + "FileAppend(1, \"*\")\n"));
		Assert.That(Compile(single, merging: true).CompiledGraph.Merged, Is.Empty, "one unit has nothing to merge with");
		var pair = Write(("lib.ahk", "Value() => 2\n"), ("inline.ahk", "#CSharp\npublic static object Twice(object x) => (long)x * 2;\n#EndCSharp\n"),
			("pair.ahk", Directives + "#Import \"inline.ahk\" {Twice}\n#Import \"lib.ahk\" {Value}\nFileAppend(Twice(Value()), \"*\")\n"));
		var graph = Compile(pair, merging: true).CompiledGraph;
		Assert.That(graph.Merged, Has.Length.EqualTo(1));
		Assert.That(graph.Merged[0].Instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Is.EquivalentTo(new[] { "pair.ahk", "lib.ahk" }));
		Assert.That(graph.Merged[0].Dependencies.Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Is.EqualTo(new[] { "inline.ahk" }));
		Assert.That(Compile(pair, merging: true, ScriptCompilationOutput.Assembly).CompiledGraph.Merged, Is.Empty, "compiled output merges nothing");
		Assert.That(Run(pair, merging: true), Is.EqualTo("4"));
	}

	// Only Windows merges: elsewhere loading costs little whatever the layout.
	[Test]
	public void OnlyWindowsMerges()
	{
		var main = CopyFixture("cross");
		var graph = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory }).CompiledGraph;
		Assert.That(graph.Merged.Length != 0, Is.EqualTo(OperatingSystem.IsWindows()));
	}

	// D18: the Module category's scripts give one output merged and per file.
	[TestCase("module-basic"), TestCase("module-body-thread"), TestCase("module-compatibility-mode"), TestCase("module-dynamic-names"),
		TestCase("module-export"), TestCase("module-extends"), TestCase("module-import-file"), TestCase("module-import"),
		TestCase("module-object-members"), TestCase("module-order"), TestCase("module-scoped-import"), TestCase("module-startup-state"),
		TestCase("module-wildcard-own-vars")]
	public void ModuleScriptGivesOneOutputMergedAndPerFile(string name)
	{
		var code = Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code");
		foreach (var file in Directory.EnumerateFiles(code, "*", SearchOption.AllDirectories))
		{
			var copy = Path.Combine(root, Path.GetRelativePath(code, file));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(copy));
			File.Copy(file, copy);
		}
		var script = Path.Combine(root, name + ".ahk");
		var perFile = Run(script, merging: false);
		Assert.That(HasPassed(perFile), Is.True, perFile);
		Assert.That(Run(script, merging: true), Is.EqualTo(perFile));
		if (Compile(script, merging: true).CompiledGraph is { Merged.Length: > 0 } graph)
			_ = AssertMergedImagesAreEquivalent(graph);
	}

	// S0/selfbind, a cycle with bases both ways, typed fields, operators and statics, identical copies, a diamond and two
	// versions of one imported .cks, merged and per file.
	[Test]
	public void BindingShapesGiveOneOutputMergedAndPerFile()
	{
		const string step = "#Import \"next\\Step.ahk\" {Get as GetNext}\nGet(n) {\n  return n > 4 ? \"...\" : \"LETTER>\" GetNext(n + 1)\n}\n";
		const string counter = "Count := 0\nNext() {\nglobal Count\nreturn ++Count\n}\n";
		Write(("a/Step.ahk", step.Replace("LETTER", "D")), ("a/next/Step.ahk", step.Replace("LETTER", "E")),
			("a/next/next/Step.ahk", "Get(n) {\n  return \"F\"\n}\n"),
			("c.ahk", "#Requires AutoHotkey v2.1-alpha\n#Import \"d.ahk\" {DD, Pt}\nclass CC {\n  static Init := \"c-static\"\n  Who() => \"CC\"\n  static Call2() => DD.Name\n}\n"
				+ "class CFromD extends DD {\n  Who() => \"CFromD>\" super.Who()\n}\nstruct Line {\n  p : Pt\n  q : Pt\n}\n"
				+ "class Num {\n  static Of(v) {\n    n := Num(), n.v := v\n    return n\n  }\n  +(other) => Num.Of(this.v + other.v)\n}\n"),
			("d.ahk", "#Requires AutoHotkey v2.1-alpha\n#Import \"c.ahk\" {CC, Num}\nclass DD {\n  static Name := \"dd-static\"\n  Who() => \"DD\"\n}\n"
				+ "class DFromC extends CC {\n  Who() => \"DFromC>\" super.Who()\n}\nclass Num2 extends Num {\n}\nstruct Pt {\n  x : Int32\n  y : Int32\n}\n"),
			("L/Counter.ahk", counter), ("R/Counter.ahk", counter), ("Shared.ahk", counter),
			("A.ahk", "#Import \"Shared.ahk\" as S\nNextA() => S.Next()\n"), ("B.ahk", "#Import \"Shared.ahk\" as S\nNextB() => S.Next()\n"),
			("v1/lib.ahk", "Version() => 1\n" + counter), ("v2/lib.ahk", "Version() => 2\n" + counter));
		foreach (var version in new[] { "v1", "v2" })
		{
			var library = Path.Combine(root, version, "lib.ahk");
			File.WriteAllBytes(Path.ChangeExtension(library, ".cks"), Compile(library, merging: true, ScriptCompilationOutput.Assembly).AssemblyBytes);
			File.Delete(library);
		}
		var main = Write(("main.ahk", Directives + "#Requires AutoHotkey v2.1-alpha\n#Import \"a/Step.ahk\" {Get}\n#Import \"c.ahk\" {CC, CFromD, Line, Num}\n"
			+ "#Import \"d.ahk\" {DFromC, Num2}\n#Import \"L/Counter.ahk\" as L\n#Import \"R/Counter.ahk\" as R\n#Import \"A.ahk\" { NextA }\n#Import \"B.ahk\" { NextB }\n"
			+ "#Import \"v1/lib.cks\" as One\n#Import \"v2/lib.cks\" as Two\n"
			+ "t := Num2.Of(2) + Num2.Of(3)\n"
			+ "FileAppend(\"chain=\" Get(0) \" \" CFromD().Who() \" \" DFromC().Who() \" \" CC.Init \" \" CC.Call2() \" \" Line().Size \" \" t.v \" \" Type(t)"
			+ " \" \" L.Next() L.Next() R.Next() \"|\" NextA() NextB() NextA() \" \" One.Version() Two.Version() One.Next() One.Next() Two.Next(), \"*\")\n"));
		const string expected = "chain=D>E>F CFromD>DD DFromC>CC c-static dd-static 16 5 Num 121|123 12121";
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true, out var assemblies, out var instances), Is.EqualTo(expected));
		Assert.That(assemblies, Is.LessThan(instances), "the source units load as one assembly");
		var graph = Compile(main, merging: true).CompiledGraph;
		Assert.That(graph.Merged, Has.Length.EqualTo(1));
		Assert.That(graph.Merged[0].Dependencies, Is.Not.Empty, "the imported programs stay outside");
		_ = AssertMergedImagesAreEquivalent(graph);
	}

	// A run-time import into a merged program adds its own units, which merge as a run's do, and binds the loaded ones.
	[Test]
	public void ModuleImportIntoMergedProgram()
	{
		var main = Write(("shared.ahk", "class Shape {\n  Name() => \"shape\"\n}\nCount := 0\nBump() {\nglobal Count\nreturn ++Count\n}\n"),
			("helper.ahk", "#Import \"shared.ahk\" {Bump}\nHelp() => \"help\" Bump()\n"),
			("more.ahk", "Extra() => \"more\"\n"),
			("extra.ahk", "#Import \"shared.ahk\" {Shape, Bump}\n#Import \"more.ahk\" {Extra}\nclass Circle extends Shape {\n  Name() => \"circle>\" super.Name()\n}\n"
				+ "Make() => Circle()\nUse() => Extra() Bump()\n"),
			("main.ahk", Directives + "#Import \"shared.ahk\" {Shape, Bump}\n#Import \"helper.ahk\" {Help}\n"
				+ "x := Help()\nm := Module.Import(\"extra.ahk\")\nc := m.Make()\n"
				+ "FileAppend(x \" \" c.Name() \" \" (c is Shape) \" \" m.Use() \" \" Bump(), \"*\")\n"));
		const string expected = "help1 circle>shape 1 more2 3";
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true, out var assemblies, out var instances), Is.EqualTo(expected));
		Assert.That(instances, Is.EqualTo(5));
		Assert.That(assemblies, Is.EqualTo(2), "the program's three units load as one assembly and the import's two as another");
	}

	// Units with inline C# keep their assemblies beside the merged one, and code binds across both ways.
	[Test]
	public void InlineCSharpUnitsBindTheMergedOneBothWays()
	{
		var main = Write(("plain.ahk", "#Import \"inline.ahk\" {Twice}\nQuad(x) => Twice(Twice(x))\nBase() => 5\nclass Animal {\n  Sound() => \"...\"\n}\n"),
			("inline.ahk", "#Import \"plain.ahk\" {Base, Animal}\n#CSharp\npublic static object Twice(object x) => (long)x * 2;\n#EndCSharp\n"
				+ "FromPlain() => Twice(Base())\nclass Dog extends Animal {\n#CSharp\n  public static object Bark(object @this) => \"woof\";\n#EndCSharp\n  Sound() => this.Bark() super.Sound()\n}\n"),
			("other.ahk", "#Import \"plain.ahk\" {Quad}\nOther() => Quad(1)\n"),
			("main.ahk", Directives + "#Import \"inline.ahk\" {FromPlain, Dog}\n#Import \"other.ahk\" {Other}\n"
				+ "FileAppend(FromPlain() \" \" Other() \" \" Dog().Sound(), \"*\")\n"));
		const string expected = "10 4 woof...";
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true), Is.EqualTo(expected));
		var graph = Compile(main, merging: true).CompiledGraph;
		var merged = graph.Merged.Single();
		Assert.That(merged.Instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Is.EquivalentTo(new[] { "main.ahk", "other.ahk" }),
			"inheritance through inline C# joins plain.ahk to inline.ahk's unit (B2)");
		_ = AssertMergedImagesAreEquivalent(graph);
	}

	// A CLR type named by a script's class finds the class the calling file binds, as when each file is its own assembly,
	// although the merged assembly holds the other file's class of that name too.
	[Test]
	public void ClrNamesResolveFromTheCallingFileAsPerFile()
	{
		var main = Write(("b.ahk", "#Import Ks { Clr }\nclass Shape {\n}\nFromB() => IsObject(Clr.System.Collections.Generic.List[\"Shape\"]())\n"),
			("a.ahk", "#Import \"b.ahk\" {FromB}\nclass Shape {\n}\nFromA() => FromB()\n"),
			("main.ahk", Directives + "#Import Ks { Clr }\n#Import \"a.ahk\" {Shape, FromA}\n"
				+ "FileAppend(IsObject(Clr.System.Collections.Generic.List[\"Shape\"]()) \" \" FromA(), \"*\")\n"));
		var perFile = Run(main, merging: false);
		Assert.That(perFile, Is.EqualTo("1 1"));
		Assert.That(Run(main, merging: true), Is.EqualTo(perFile));
	}

	// One assembly holds 16 MB of string literals. A program over that runs from several merged assemblies, which bind each
	// other as units do, across a cycle and a base class (D18).
	[Test]
	public void LiteralsBeyondOneAssemblyRunFromSeveralMergedAssemblies()
	{
		string Big(char c) => "Text() => \"" + new string(c, 3_000_000) + "\"\n";
		var main = Write(("a.ahk", "#Import \"d.ahk\" {DText}\n" + Big('a') + "class Base {\n  Who() => \"base\"\n}\nFromD() => SubStr(DText(), 1, 1)\n"),
			("b.ahk", Big('b')), ("c.ahk", Big('c')),
			("d.ahk", "#Import \"a.ahk\" {Base}\n" + Big('d').Replace("Text()", "DText()") + "class Derived extends Base {\n  Who() => \"derived>\" super.Who()\n}\n"),
			("main.ahk", Directives + "#Import \"a.ahk\" as A\n#Import \"b.ahk\" as B\n#Import \"c.ahk\" as C\n#Import \"d.ahk\" as D\n"
				+ "FileAppend(StrLen(A.Text()) StrLen(B.Text()) StrLen(C.Text()) StrLen(D.DText()) \" \" D.Derived().Who() \" \" A.FromD(), \"*\")\n"));
		var graph = Compile(main, merging: true).CompiledGraph;
		Assert.That(graph.Merged, Has.Length.EqualTo(2), "two merged assemblies, each below the limit");
		Assert.That(graph.Merged.SelectMany(image => image.Instances).Count(), Is.EqualTo(graph.Instances.Length));
		_ = AssertMergedImagesAreEquivalent(graph);
		const string expected = "3000000300000030000003000000 derived>base d";
		Assert.That(Run(main, merging: true), Is.EqualTo(expected));
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
	}

	// The equivalence and the resolution of every reference over a large library, such as a private copy of win32.ahk,
	// named by KEYSHARP_UNIT_LIBRARY_SCRIPT: a script that imports it, loaded merged and never run.
	[Test, Explicit("Needs a library copy named by KEYSHARP_UNIT_LIBRARY_SCRIPT.")]
	public void EveryMergedTokenResolvesInALibrary()
	{
		var main = Environment.GetEnvironmentVariable("KEYSHARP_UNIT_LIBRARY_SCRIPT");
		if (string.IsNullOrEmpty(main) || !File.Exists(main))
			Assert.Ignore("KEYSHARP_UNIT_LIBRARY_SCRIPT names no script.");
		var graph = Compile(main, merging: true).CompiledGraph;
		var tokens = AssertMergedImagesAreEquivalent(graph);
		TestContext.Out.WriteLine($"{graph.Instances.Length} instances, {graph.Merged.Sum(image => image.Instances.Length)} merged into {graph.Merged.Length} image(s) of "
			+ $"{graph.Merged.Sum(image => image.CodeImage.LongLength)} bytes, {tokens} tokens equivalent");
		var entry = CompiledUnitLoader.Load(graph, isCompiled: false);
		TestContext.Out.WriteLine($"{CompiledUnitLinkTests.CheckReferences(entry)} references resolve");
	}

	[Test]
	public void MergedAssembliesStopBeforeALimit()
	{
		var sizes = new Dictionary<int, (int, int[])> { [0] = (6_000_000, [1, 2]), [1] = (6_000_000, [1, 2]), [2] = (6_000_000, [1, 2]),
			[3] = (100, [Lowerer.AssemblyLimit - 5, 2]), [4] = (100, [10, 2]), [5] = (100, [1, 2]) };
		Assert.That(Lowerer.MergedAssemblies([[0, 1, 2, 3, 4, 5]], unit => sizes[unit]), Is.EqualTo(new[] { new[] { 0, 1 }, new[] { 2, 3 }, new[] { 4, 5 } }));
		Assert.That(Lowerer.MergedAssemblies([[0, 1]], unit => (Lowerer.AssemblyLimit, [1])), Is.Empty, "a unit alone at the limit merges with nothing");
		Assert.That(Lowerer.MergedAssemblies([[0, 1, 2], [3, 5], [4]], unit => sizes[unit]), Is.EqualTo(new[] { new[] { 0, 1 }, new[] { 3, 5 } }),
			"each group is split on its own, and a group of one merges with nothing");
	}

	// D25's merge groups, a parameter of the planner: membership follows each unit's file below the main script's folder, so
	// no other unit and no text decides it; the application apart loads as its own assembly; one group is one image.
	[Test]
	public void MergeGroupsFollowFileIdentity()
	{
		var dir = Path.Combine(root, "app");
		var groups = Enumerable.Range(0, 40).Select(index => new SourceUnitGroup(index,
			Path.Combine(dir, index == 0 ? "main.ahk" : Path.Combine("lib", $"L{index}.ahk")), "M" + index, [], [], index == 7)).ToArray();
		int[][] units = [.. groups.Select(group => new[] { group.Index })];
		var previous = CompiledUnitLoader.MergingOverride;
		CompiledUnitLoader.MergingOverride = true;
		try
		{
			Assert.That(Lowerer.MergeGroups(groups, units, -1, 0, dir, Lowerer.MergeGrouping.OneImage),
				Is.EqualTo(new[] { Enumerable.Range(0, 40).Where(unit => unit != 7).ToArray() }), "one image holds every unit without inline C#");
			Assert.That(Lowerer.MergeGroups(groups, units, 0, 0, dir, new(8, false)), Is.Empty, "compiled output merges nothing");
			var eight = Lowerer.MergeGroups(groups, units, -1, 0, dir, new(8, false));
			Assert.That(eight.Length, Is.InRange(2, 8));
			Assert.That(eight.SelectMany(group => group).Order(), Is.EqualTo(Enumerable.Range(0, 40).Where(unit => unit != 7)), "each merging unit is in one group");
			Assert.That(eight.All(group => group.SequenceEqual(group.Order())), Is.True, "a group keeps the plan's order");
			var apart = Lowerer.MergeGroups(groups, units, -1, 0, dir, new(8, true));
			Assert.That(apart.SelectMany(group => group), Does.Not.Contain(0), "the application's unit is in no group");
			Assert.That(apart.SelectMany(group => group).Order(), Is.EqualTo(eight.Where(group => group.Count(unit => unit != 0) > 1)
				.SelectMany(group => group.Where(unit => unit != 0)).Order()), "the application apart moves no other unit");

			// A unit's group is its file's: the same files in another folder, spelled otherwise, keep theirs.
			var moved = Path.Combine(root, "elsewhere");
			for (var unit = 0; unit < groups.Length; unit++)
			{
				var respelled = Path.Combine(moved, Path.GetRelativePath(dir, groups[unit].Path).ToUpperInvariant().Replace(Path.DirectorySeparatorChar, '/'));
				Assert.That(Lowerer.FileIdentityHash(respelled, moved), Is.EqualTo(Lowerer.FileIdentityHash(groups[unit].Path, dir)), groups[unit].Path);
			}
			Assert.That(Lowerer.MergeGrouping.Parse("app+8"), Is.EqualTo(new Lowerer.MergeGrouping(8, true)));
			Assert.That(Lowerer.MergeGrouping.Parse("3"), Is.EqualTo(new Lowerer.MergeGrouping(3, false)));
			Assert.That(Lowerer.MergeGrouping.Parse("eight"), Is.Null);
		}
		finally { CompiledUnitLoader.MergingOverride = previous; }
	}

	// A grouped run gives the output of one image, from more than one merged image, and the application apart is merged
	// into none of them.
	[Test]
	public void GroupedRunGivesOneOutput()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Only Windows merges.");
		var files = Enumerable.Range(0, 12).Select(index => ($"lib/L{index}.ahk",
			$"#Import \"L{(index + 1) % 12}.ahk\" as Next\nV{index}() => {index}\nNext{index}() => Next.V{(index + 1) % 12}()\n")).ToList();
		files.Add(("main.ahk", Directives + string.Concat(Enumerable.Range(0, 12).Select(index => $"#Import \"lib/L{index}.ahk\" as A{index}\n"))
			+ "s := 0\n" + string.Concat(Enumerable.Range(0, 12).Select(index => $"s += A{index}.V{index}() + A{index}.Next{index}()\n")) + "FileAppend(s, \"*\")\n"));
		var main = Write([.. files]);
		var oneImage = Run(main, merging: true);
		Assert.That(oneImage, Is.EqualTo("132"));
		var previous = Lowerer.Grouping;
		try
		{
			Lowerer.Grouping = new(3, true);
			var graph = Compile(main, merging: true).CompiledGraph;
			Assert.That(graph.Merged, Has.Length.GreaterThanOrEqualTo(2));
			Assert.That(graph.Merged.SelectMany(image => image.Instances).Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Does.Not.Contain("main.ahk"));
			_ = AssertMergedImagesAreEquivalent(graph);
			Assert.That(Run(main, merging: true, out var assemblies, out var instances), Is.EqualTo(oneImage));
			Assert.That(assemblies, Is.EqualTo(instances - graph.Merged.Sum(image => image.Instances.Length) + graph.Merged.Length));
		}
		finally { Lowerer.Grouping = previous; }
	}

	// D13 with low against medium: a medium process takes no entry labelled low and replaces it; a low process takes one
	// labelled medium and leaves it.
	[Test]
	public void StoreTrustsOnlyEntriesAtItsLevelOrAbove()
	{
#if WINDOWS
		var previous = (CompiledStore.Folder, CompiledStore.Level);
		CompiledStore.Folder = Path.Combine(root, "store");
		const uint low = 0x1000, medium = 0x2000;
		if (previous.Level != medium)
			Assert.Ignore("The expectations are those of a medium process.");
		try
		{
			var key = new string('c', 64);
			var file = Path.Combine(CompiledStore.Folder, key);
			byte[] content = [1, 2, 3], other = [4, 5, 6];
			CompiledStore.Write(key, content);
			CompiledStore.ClearMemory();
			CompiledStore.Level = low;
			Assert.That(CompiledStore.Read(key), Is.EqualTo(content), "a low process takes a medium entry");
			CompiledStore.ClearMemory();
			CompiledStore.Write(key, other);
			CompiledStore.ClearMemory();
			CompiledStore.Level = medium;
			Assert.That(CompiledStore.Read(key), Is.EqualTo(content), "a low writer leaves a medium entry");

			var label = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"), $"\"{file}\" /setintegritylevel L")
			{ UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
			Assert.That(label.WaitForExit(30000) && label.ExitCode == 0, Is.True, "icacls labelled the entry low");
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(key), Is.Null, "a medium process takes no low entry");
			CompiledStore.Level = low;
			Assert.That(CompiledStore.Read(key), Is.EqualTo(content), "a low process takes a low entry");
			CompiledStore.Level = medium;
			CompiledStore.ClearMemory();
			CompiledStore.Write(key, other);
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(key), Is.EqualTo(other), "a medium writer replaces a low entry, labelled medium");
		}
		finally
		{
			(CompiledStore.Folder, CompiledStore.Level) = previous;
			CompiledStore.ClearMemory();
		}
#else
		Assert.Ignore("Windows labels entries by integrity level.");
#endif
	}

	private static string InstanceFile(CompiledUnitGraph graph, int instance)
	{
		var source = graph.Instances[instance].Source;
		return source.GroupFiles.Length != 0 ? source.Files[source.GroupFiles[0]].Name : "*";
	}

	// The fixtures of this class, copied out of the repository so that nothing they write lands there.
	private string CopyFixture(string name)
	{
		var source = Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code", "merge", name);
		foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
		{
			var copy = Path.Combine(root, name, Path.GetRelativePath(source, file));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(copy));
			File.Copy(file, copy);
		}
		return Path.Combine(root, name, "main.ahk");
	}

	private string Write(params (string File, string Text)[] files)
	{
		foreach (var (file, text) in files)
		{
			var full = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(full));
			File.WriteAllText(full, text);
		}
		return Path.Combine(root, files[^1].File.Replace('/', Path.DirectorySeparatorChar));
	}

	private static IScriptCompilationResult Compile(string script, bool merging, ScriptCompilationOutput output = ScriptCompilationOutput.InMemory)
	{
		CompiledUnitLoader.MergingOverride = merging;
		try
		{
			var result = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = script,
				CompilationName = Path.GetFileNameWithoutExtension(script),
				Output = output,
				OutputDirectory = Path.GetDirectoryName(script),
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			return result;
		}
		finally { CompiledUnitLoader.MergingOverride = null; }
	}

	// A run from source, as the launcher runs one, with its units merged or each loaded as its own assembly.
	private string Run(string script, bool merging) => Run(script, merging, out _, out _);

	// Also gives the assemblies and the instances the program had loaded when it ended, its run-time imports included.
	private string Run(string script, bool merging, out int assemblies, out int instances)
	{
		var request = new ScriptCompileRequest { ScriptPath = script, CompilationName = Path.GetFileNameWithoutExtension(script), Output = ScriptCompilationOutput.InMemory };
		var previous = (ScriptExecutionState.SourcePath, ScriptExecutionState.CompileRequest);
		// Also for the run's imports, which compile while it runs.
		CompiledUnitLoader.MergingOverride = merging;
		try
		{
			var result = new CompilerComponent().Compile(request);
			Assert.That(result.Success, Is.True, result.ErrorText);
			if (!merging) Assert.That(result.CompiledGraph.Merged, Is.Empty);
			ScriptExecutionState.SourcePath = script;
			ScriptExecutionState.CompileRequest = request;
			var entry = CompiledUnitLoader.Load(result.CompiledGraph, isCompiled: false);
			var output = Execute(entry);
			var loaded = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(entry)).LoadedInstances;
			instances = loaded.Length;
			assemblies = loaded.Select(instance => instance.Assembly).Distinct().Count();
			return output;
		}
		finally
		{
			CompiledUnitLoader.MergingOverride = null;
			(ScriptExecutionState.SourcePath, ScriptExecutionState.CompileRequest) = previous;
		}
	}

	private string Execute(System.Reflection.Assembly entry)
	{
		using var output = new StringWriter();
		var previous = Console.Out;
		try
		{
			Console.SetOut(output);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				var status = StaTask.RunSync(() => CompiledUnitLoader.Execute(entry, System.Array.Empty<string>()));
#else
				var status = CompiledUnitLoader.Execute(entry, System.Array.Empty<string>());
#endif
				Assert.That(status, Is.EqualTo(0), output.ToString());
			});
			return output.ToString();
		}
		finally { Console.SetOut(previous); }
	}
}
