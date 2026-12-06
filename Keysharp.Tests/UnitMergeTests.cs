using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Keysharp.Compilation;
using Keysharp.Compilation.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// A run's units merged into one assembly before they load: the planner's rule, the merger's refusals,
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
	public void NestedAssemblyAttributes()
	{
		var first = Part(FirstVocabulary, "[assembly: NS.First.Container.Marker] namespace NS { public class First { public class Container { public class Marker : System.Attribute { } } } }");
		var second = Part(SecondVocabulary, "[assembly: NS.Second.Container.Marker] namespace NS { public class Second { public class Container { public class Marker : System.Attribute { } } } }");
		Assert.That(Assembly.Load(first).GetCustomAttributesData().Any(attribute => attribute.AttributeType.FullName ==
			UnitNames.NamespacePlaceholder(FirstVocabulary, 0) + ".First+Container+Marker"), Is.True);
		Assert.That(Assembly.Load(second).GetCustomAttributesData().Any(attribute => attribute.AttributeType.FullName ==
			UnitNames.NamespacePlaceholder(SecondVocabulary, 0) + ".Second+Container+Marker"), Is.True);
		Assert.That(() => MergeParts(first, second), Throws.TypeOf<UnsupportedUnitMergeException>().With.Message.Contain("other assembly attributes"));
	}

	[Test]
	public void CrossFileScriptGivesOneOutputMergedAndPerFile()
	{
		var main = CopyFixture("cross");
		var perFile = Run(main, merging: false, out _, out _, out var separate);
		Assert.That(separate.Merged, Is.Empty);
		Assert.That(perFile, Does.Contain("kind | derived>a.base"));
		Assert.That(Run(main, merging: true, out _, out _, out var merged), Is.EqualTo(perFile));
		Assert.That(merged.Merged, Has.Length.EqualTo(1));
		Assert.That(merged.Merged[0].Instances, Is.EquivalentTo(Enumerable.Range(0, merged.Instances.Length)),
			"main-script class derivation uses the complete frontend and whole-program merge");
		Assert.That(AssertMergedImagesAreEquivalent(merged), Is.GreaterThan(1000));
	}

	// Source runs keep the entry separate and merge two or more libraries without inline C#. A .cks is one unit already.
	[Test]
	public void PlannerMergesTwoOrMoreUnitsWithoutInlineCSharp()
	{
		var single = Write(("single.ahk", Directives + "FileAppend(1, \"*\")\n"));
		Assert.That(Compile(single, merging: true).CompiledGraph.Merged, Is.Empty, "one unit has nothing to merge with");
		var pair = Write(("lib.ahk", "#Import \"inline.ahk\" {Twice}\nValue() => Twice(1)\n"),
			("other.ahk", "Identity(x) => x\n"), ("inline.ahk", "#CSharp\npublic static object Twice(object x) => (long)x * 2;\n#EndCSharp\n"),
			("pair.ahk", Directives + "#Import \"inline.ahk\" {Twice}\n#Import \"lib.ahk\" {Value}\n#Import \"other.ahk\" {Identity}\nFileAppend(Identity(Twice(Value())), \"*\")\n"));
		var graph = Compile(pair, merging: true).CompiledGraph;
		Assert.That(graph.Merged, Has.Length.EqualTo(1));
		Assert.That(graph.Merged[0].Instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Is.EquivalentTo(new[] { "other.ahk", "lib.ahk" }));
		Assert.That(graph.Merged[0].Instances, Does.Not.Contain(graph.Schedule.Entry.InstanceIndex));
		Assert.That(graph.Merged[0].Dependencies.Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Is.EqualTo(new[] { "inline.ahk" }));
		var payload = CompiledUnitFormat.Pack(graph);
		var written = CompiledUnitFormat.Unpack(payload);
		var codeBytes = written.Units.Sum(unit => (long)unit.CodeImage.Length) + written.Merged.Sum(image => (long)image.CodeImage.Length);
		using var stream = new MemoryStream(payload);
		Assert.That(CompiledUnitLoader.Snapshot.Read(stream).CodeBytes, Is.EqualTo(codeBytes), "received images include the merged code");
		Assert.That(CompiledUnitLoader.Snapshot.FromGraph(graph).CodeBytes, Is.EqualTo(codeBytes), "merged code replaces the original images on the wire");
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

	// These module fixtures have separate source units; the other fixtures run through ModuleTests.
	[TestCase("module-import-file"), TestCase("module-scoped-import"), TestCase("module-startup-state")]
	public void ModuleScriptGivesOneOutputWithMergingEnabledAndDisabled(string name)
	{
		var script = CopyModuleFixture(name, root);
		var perFile = Run(script, merging: false);
		Assert.That(HasPassed(perFile), Is.True, perFile);
		Assert.That(Run(script, merging: true, out _, out _, out var graph), Is.EqualTo(perFile));
		_ = AssertMergedImagesAreEquivalent(graph);
	}

	// S0/selfbind, a cycle with bases both ways, typed fields, operators and statics, identical copies, a diamond and two
	// source versions of one library, merged and per file.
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
		var main = Write(("main.ahk", Directives + "#Requires AutoHotkey v2.1-alpha\n#Import \"a/Step.ahk\" {Get}\n#Import \"c.ahk\" {CC, CFromD, Line, Num}\n"
			+ "#Import \"d.ahk\" {DFromC, Num2}\n#Import \"L/Counter.ahk\" as L\n#Import \"R/Counter.ahk\" as R\n#Import \"A.ahk\" { NextA }\n#Import \"B.ahk\" { NextB }\n"
			+ "#Import \"v1/lib.ahk\" as One\n#Import \"v2/lib.ahk\" as Two\n"
			+ "t := Num2.Of(2) + Num2.Of(3)\n"
			+ "FileAppend(\"chain=\" Get(0) \" \" CFromD().Who() \" \" DFromC().Who() \" \" CC.Init \" \" CC.Call2() \" \" Line().Size \" \" t.v \" \" Type(t)"
			+ " \" \" L.Next() L.Next() R.Next() \"|\" NextA() NextB() NextA() \" \" One.Version() Two.Version() One.Next() One.Next() Two.Next(), \"*\")\n"));
		const string expected = "chain=D>E>F CFromD>DD DFromC>CC c-static dd-static 16 5 Num 121|123 12121";
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true, out var assemblies, out var instances, out var graph), Is.EqualTo(expected));
		Assert.That(assemblies, Is.LessThan(instances), "the source units load as one assembly");
		Assert.That(graph.Merged, Has.Length.EqualTo(1));
		Assert.That(graph.Merged[0].Dependencies, Is.Empty, "the source libraries join the merged image");
		_ = AssertMergedImagesAreEquivalent(graph);
	}

	// A run-time import into a merged program adds its own units, which merge as a run's do, and binds the loaded ones. Its
	// class extends one the merged image holds, which binds a unit of its own, also when the program was loaded from a
	// written graph or its launch record, which carry no image of the units a merged image holds.
	[Test]
	public void ModuleImportIntoMergedProgram()
	{
		var main = Write(("seven.ahk", "#CSharp\npublic static object Seven() => 7L;\n#EndCSharp\n"),
			("shared.ahk", "#Import \"seven.ahk\" {Seven}\nclass Shape {\n  Name() => \"shape\" Seven()\n  Kind() => \"kind\"\n}\nCount := 0\nBump() {\nglobal Count\nreturn ++Count\n}\n"),
			("helper.ahk", "#Import \"shared.ahk\" {Bump}\nHelp() => \"help\" Bump()\n"),
			("more.ahk", "Extra() => \"more\"\n"),
			("extra.ahk", "#Import \"shared.ahk\" {Shape, Bump}\n#Import \"more.ahk\" {Extra}\nclass Circle extends Shape {\n  Name() => \"circle>\" super.Name()\n}\n"
				+ "Make() => Circle()\nUse() => Extra() Bump()\n"),
			("main.ahk", Directives + "#Import \"shared.ahk\" {Shape, Bump}\n#Import \"helper.ahk\" {Help}\n"
				+ "x := Help()\nm := Module.Import(\"extra.ahk\")\nc := m.Make()\n"
				+ "FileAppend(x \" \" c.Name() \" \" c.Kind() \" \" (c is Shape) \" \" m.Use() \" \" Bump(), \"*\")\n"));
		const string expected = "help1 circle>shape7 kind 1 more2 3";
		Assert.That(Run(main, merging: true, LoadFrom.Written), Is.EqualTo(expected), "a written graph");
		Assert.That(Run(main, merging: true, LoadFrom.Record), Is.EqualTo(expected), "a launch record");
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true, out var assemblies, out var instances, out var graph), Is.EqualTo(expected));
		Assert.That(instances, Is.EqualTo(6));
		Assert.That(graph.Merged, Has.Length.EqualTo(1));
		Assert.That(graph.Merged[0].Instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))),
			Is.EquivalentTo(new[] { "shared.ahk", "helper.ahk" }));
		Assert.That(graph.Merged[0].Instances, Does.Not.Contain(graph.Schedule.Entry.InstanceIndex));
		var initialAssemblies = graph.Instances.Length - graph.Merged.Sum(image => image.Instances.Length - 1);
		Assert.That(assemblies, Is.EqualTo(initialAssemblies + 1), "the imported closure adds one assembly and binds the loaded libraries");
	}

	// An imported class's base can be one of two libraries the program's merged image holds, which share its assembly
	// while each keeps its own namespace.
	[Test]
	public void ModuleImportBindsTwoLibrariesOfOneMergedImage()
	{
		var main = Write(("seven.ahk", "class Base7 {\n  Who() => \"seven\"\n}\n"),
			("shared.ahk", "#Import \"seven.ahk\" {Base7}\nclass Shape extends Base7 {\n}\n"),
			("more.ahk", "Extra() => \"more\"\n"),
			("extra.ahk", "#Import \"shared.ahk\" {Shape}\n#Import \"seven.ahk\" {Base7}\n#Import \"more.ahk\" {Extra}\n"
				+ "class Circle extends Shape {\n}\nclass Seg extends Base7 {\n}\nMake() => Seg().Who() Circle().Who() Extra()\n"),
			("main.ahk", Directives + "#Import \"shared.ahk\" {Shape}\nm := Module.Import(\"extra.ahk\")\nFileAppend(m.Make(), \"*\")\n"));
		Assert.That(Run(main, merging: false), Is.EqualTo("sevensevenmore"));
		Assert.That(Run(main, merging: true), Is.EqualTo("sevensevenmore"));
	}

	// Units with inline C# keep their assemblies beside the merged one, and code binds across both ways.
	[Test]
	public void InlineCSharpUnitsBindTheMergedOneBothWays()
	{
		var main = Write(("plain.ahk", "#Import \"inline.ahk\" {Twice}\nQuad(x) => Twice(Twice(x))\nBase() => 5\nclass Animal {\n  Sound() => \"...\"\n}\n"),
			("inline.ahk", "#Import \"plain.ahk\" {Base, Animal}\n#Import \"extra.ahk\" {Suffix}\n#CSharp\npublic static object Twice(object x) => (long)x * 2;\n#EndCSharp\n"
				+ "FromPlain() => Twice(Base())\nclass Dog extends Animal {\n#CSharp\n  public static object Bark(object @this) => \"woof\";\n#EndCSharp\n  Sound() => this.Bark() super.Sound() Suffix()\n}\n"),
			("other.ahk", "#Import \"plain.ahk\" {Quad}\nOther() => Quad(1)\n"),
			("extra.ahk", "Suffix() => \"\"\n"),
			("main.ahk", Directives + "#Import \"inline.ahk\" {FromPlain, Dog}\n#Import \"other.ahk\" {Other}\n"
				+ "FileAppend(FromPlain() \" \" Other() \" \" Dog().Sound(), \"*\")\n"));
		const string expected = "10 4 woof...";
		Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true, out _, out _, out var graph), Is.EqualTo(expected));
		var merged = graph.Merged.Single();
		Assert.That(merged.Instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))), Is.EquivalentTo(new[] { "extra.ahk", "other.ahk" }),
			"inheritance through inline C# joins plain.ahk to inline.ahk's unit (B2)");
		Assert.That(merged.Instances, Does.Not.Contain(graph.Schedule.Entry.InstanceIndex));
		Assert.That(merged.Dependencies.SelectMany(instance => graph.Instances[instance].Source.GroupFiles
			.Select(file => Path.GetFileName(graph.Instances[instance].Source.Files[file].Name))), Is.EquivalentTo(new[] { "plain.ahk", "inline.ahk" }));
		Assert.That(merged.Dependencies.SelectMany(instance => graph.Instances[instance].Bindings).Any(instance => merged.Instances.Contains(instance)), Is.True,
			"the inline unit also calls into the merged library image");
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
	// other as units do, across a cycle and a base class. A compile copies a literal at every stage, so the first case
	// lowers the limit in proportion to its text instead of writing 24 MB of it.
	[TestCase(30_000), TestCase(FullLiteral, Category = "Stress")]
	public void LiteralsBeyondOneAssemblyRunFromSeveralMergedAssemblies(int length)
	{
		if (length == FullLiteral && Environment.GetEnvironmentVariable("KEYSHARP_TEST_LARGE") != "1")
			Assert.Ignore("Set KEYSHARP_TEST_LARGE=1 to run the large literal stress case, which takes about 1 GB of memory.");
		string Big(char c) => "Text() => \"" + new string(c, length) + "\"\n";
		var main = Write(("a.ahk", "#Import \"d.ahk\" {DText}\n" + Big('a') + "class Base {\n  Who() => \"base\"\n}\nFromD() => SubStr(DText(), 1, 1)\n"),
			("b.ahk", Big('b')), ("c.ahk", Big('c')),
			("d.ahk", "#Import \"a.ahk\" {Base}\n" + Big('d').Replace("Text()", "DText()") + "class Derived extends Base {\n  Who() => \"derived>\" super.Who()\n}\n"),
			("main.ahk", Directives + "#Import \"a.ahk\" as A\n#Import \"b.ahk\" as B\n#Import \"c.ahk\" as C\n#Import \"d.ahk\" as D\n"
				+ "FileAppend(StrLen(A.Text()) StrLen(B.Text()) StrLen(C.Text()) StrLen(D.DText()) \" \" D.Derived().Who() \" \" A.FromD(), \"*\")\n"));
		var expected = $"{length}{length}{length}{length} derived>base d";
		var limit = Lowerer.AssemblyLimit;
		Lowerer.AssemblyLimit = (int)((long)limit * length / FullLiteral);
		try
		{
			Assert.That(Run(main, merging: true, out _, out _, out var graph), Is.EqualTo(expected));
			Assert.That(graph.Merged, Has.Length.EqualTo(2), "two merged assemblies, each below the limit");
			Assert.That(graph.Merged.SelectMany(image => image.Instances), Is.EquivalentTo(Enumerable.Range(0, graph.Instances.Length)
				.Where(instance => instance != graph.Schedule.Entry.InstanceIndex)), "the library images cover every non-entry unit exactly once");
			_ = AssertMergedImagesAreEquivalent(graph);
			CompiledStore.ClearMemory();
			Assert.That(Layout(new CompilerComponent(), main).Statuses, Is.EqualTo(new[] { "kept", "kept" }), "both stored groups are retained");
			File.Delete(Path.Combine(CompiledStore.Folder, graph.Merged[0].CodeId));
			CompiledStore.ClearMemory();
			Assert.That(Layout(new CompilerComponent(), main).Statuses, Is.EqualTo(new[] { "merge", "kept" }), "a missing group does not discard the other cached image");
			CompiledStore.ClearMemory();
			Assert.That(CompiledStore.Read(graph.Merged[0].CodeId), Is.Not.Null, "the rebuilt group was persisted");
			Assert.That(Run(main, merging: false), Is.EqualTo(expected));
		}
		finally
		{
			Lowerer.AssemblyLimit = limit;
		}
	}

	// A literal of this length is 6 MB in an assembly, so that three of them pass the limit.
	private const int FullLiteral = 3_000_000;

	[Test]
	public void MergedRunWithAPackage()
	{
		var feed = Path.Combine(root, "feed");
		OwnedPackageFeed.WritePackage(feed, "2");
		OwnedPackageFeed.Configure(root, feed, Path.Combine(root, "cache"));
		var main = Write(("package.ahk", OwnedPackageFeed.Directive + "#CSharp\n"
			+ "public static object Ser(object value) => \"[\" + value + \",\" + Owned.Fixture.Value.Get() + \"]\";\n#EndCSharp\n"),
			("plain.ahk", "#Import \"package.ahk\" {Ser}\nTwoOf(x) => Ser(x)\n"),
			("other.ahk", "Other() => \"other\"\n"),
			("main.ahk", Directives + "#Import \"plain.ahk\" {TwoOf}\n#Import \"other.ahk\" {Other}\nFileAppend(TwoOf(1) Other(), \"*\")\n"));
		foreach (var merging in new[] { false, true })
		{
			Assert.That(Run(main, merging, out _, out _, out var graph), Is.EqualTo("[1,2]other"));
			Assert.That(graph.Merged, Has.Length.EqualTo(merging ? 1 : 0));
			Assert.That(graph.Units.Any(unit =>
			{
				using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(unit.CodeImage));
				var metadata = pe.GetMetadataReader();
				return metadata.AssemblyReferences.Any(reference => metadata.GetString(metadata.GetAssemblyReference(reference).Name) == "Owned.Fixture");
			}), Is.True, "the inline unit calls the package assembly at runtime");
			using var manifest = new MemoryStream(graph.Application.Resources[PackageManifest.ResourceName], writable: false);
			var assets = PackageManifest.FromStream(manifest).Packages.Single().Managed;
			Assert.That(assets.Any(asset => asset.AssemblyName == "Owned.Fixture" && asset.Deployed.EndsWith("Owned.Fixture.dll", StringComparison.OrdinalIgnoreCase)), Is.True);
		}
	}

	// The equivalence and the resolution of every reference over a large library, such as a private copy of win32.ahk,
	// named by KEYSHARP_UNIT_LIBRARY_SCRIPT: a script that imports it, loaded merged and never run.
	[Test]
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
		Assert.That(Lowerer.MergedAssemblies([0, 1, 2, 3, 4, 5], unit => sizes[unit]), Is.EqualTo(new[] { new[] { 0, 1 }, new[] { 2, 3 }, new[] { 4, 5 } }));
		Assert.That(Lowerer.MergedAssemblies([0, 1], unit => (Lowerer.AssemblyLimit, [1])), Is.Empty, "a unit alone at the limit merges with nothing");
	}

	// A medium process takes no entry labelled low and replaces it; a low process takes one
	// labelled medium and leaves it.
	[Test]
	public void StoreTrustsOnlyEntriesAtItsLevelOrAbove()
	{
#if WINDOWS
		var previous = (CompiledStore.Folder, CompiledStore.Level);
		const uint low = 0x1000, medium = 0x2000;
		if (previous.Level != medium)
			Assert.Ignore("The expectations are those of a medium process.");
		CompiledStore.Folder = Path.Combine(root, "store");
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

	// Where a run's program is loaded from: the compile's graph, the graph as the daemon writes it, or its launch record.
	private enum LoadFrom { Compile, Written, Record }

	// A run from source, as the launcher runs one, with its units merged or each loaded as its own assembly.
	private string Run(string script, bool merging, LoadFrom from = LoadFrom.Compile) => Run(script, merging, out _, out _, out _, from);

	private string Run(string script, bool merging, out int assemblies, out int instances, out CompiledUnitGraph graph, LoadFrom from = LoadFrom.Compile)
	{
		var request = new ScriptCompileRequest { ScriptPath = script, CompilationName = Path.GetFileNameWithoutExtension(script), Output = ScriptCompilationOutput.InMemory };
		var previous = (ScriptExecutionState.SourcePath, ScriptExecutionState.CompileRequest);
		// Also for the run's imports, which compile while it runs.
		CompiledUnitLoader.MergingOverride = merging;
		try
		{
			var result = new CompilerComponent().Compile(request);
			Assert.That(result.Success, Is.True, result.ErrorText);
			graph = result.CompiledGraph;
			if (!merging) Assert.That(graph.Merged, Is.Empty);
			ScriptExecutionState.SourcePath = script;
			ScriptExecutionState.CompileRequest = request;
			var loading = graph;
			if (from == LoadFrom.Written)
			{
				using var written = new MemoryStream();
				result.WriteRuntimeGraph(written);
				loading = CompiledUnitFormat.Read(new MemoryStream(written.ToArray()));
			}
			else if (from == LoadFrom.Record)
			{
				CompiledStore.ClearMemory();
				loading = LaunchRecord.Find(request)?.Graph;
				Assert.That(loading, Is.Not.Null, "the compile's launch record");
			}
			if (from != LoadFrom.Compile && merging)
				Assert.That(loading.Units.Where(unit => unit.InMergedImage).Select(unit => unit.CodeImage), Is.Not.Empty.And.All.Empty,
					"the units a merged image holds come without their images");
			var entry = CompiledUnitLoader.Load(loading, isCompiled: false);
			var output = RunAssembly(entry);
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

	// A first compile merges every library. An edited library then stays out of the merged image, whose next edit, and
	// alternate edits of two libraries, take the merged image of the rest as kept.
	[Test]
	public void EditedLibraryLayout()
	{
		var compiler = new CompilerComponent();
		var main = WriteLibraries(6);
		AssertLayout(compiler, main, "merge", [], "a first compile merges as before");
		AssertLayout(compiler, main, "kept", [], "an unchanged program keeps its layout");
		EditLibrary(1);
		AssertLayout(compiler, main, "merge", new[] { "lib1.ahk" }, "the first edit merges the rest without it");
		EditLibrary(1);
		AssertLayout(compiler, main, "kept", new[] { "lib1.ahk" }, "a repeated edit merges nothing");
		EditLibrary(2);
		AssertLayout(compiler, main, "merge", new[] { "lib1.ahk", "lib2.ahk" });
		for (var i = 0; i < 2; i++)
		{
			EditLibrary(1);
			AssertLayout(compiler, main, "kept", new[] { "lib1.ahk", "lib2.ahk" }, "alternate edits merge nothing");
			EditLibrary(2);
			AssertLayout(compiler, main, "kept", new[] { "lib1.ahk", "lib2.ahk" });
		}
		// Each image is found by its own key: a layout a new compiler takes from the record loads the same program.
		var expected = string.Concat(Enumerable.Range(1, 6).Select(index => Value(index))) + "\n";
		Assert.That(Run(main, merging: true, LoadFrom.Record).ReplaceLineEndings("\n"), Is.EqualTo(expected));
		Assert.That(Run(main, merging: true).ReplaceLineEndings("\n"), Is.EqualTo(expected));
	}

	// Beyond the most units a compile keeps out, only the one it compiled stays out, and the rest merge again.
	[Test]
	public void LayoutLimit()
	{
		var compiler = new CompilerComponent();
		var count = CompilerHelper.MostApart + 2;
		var main = WriteLibraries(count);
		_ = Layout(compiler, main);
		for (var index = 1; index <= CompilerHelper.MostApart; index++)
		{
			EditLibrary(index);
			Assert.That(Layout(compiler, main).Apart, Is.EqualTo(Enumerable.Range(1, index).Select(Library)));
		}
		EditLibrary(CompilerHelper.MostApart + 1);
		AssertLayout(compiler, main, "merge", new[] { Library(CompilerHelper.MostApart + 1) });
		EditLibrary(CompilerHelper.MostApart + 1);
		AssertLayout(compiler, main, "kept", new[] { Library(CompilerHelper.MostApart + 1) });
		var expected = string.Concat(Enumerable.Range(1, count).Select(index => Value(index))) + "\n";
		Assert.That(Run(main, merging: true, LoadFrom.Record).ReplaceLineEndings("\n"), Is.EqualTo(expected));
	}

	private readonly Dictionary<int, int> edits = [];

	private static string Library(int index) => $"lib{index}.ahk";

	private string Value(int index) => $"{index}.{edits.GetValueOrDefault(index)}";

	// Libraries lib1..libN that main.ahk imports, lib2 also importing lib1, so that a merged image binds lib1 when it is apart.
	private string WriteLibraries(int count)
	{
		for (var index = 1; index <= count; index++)
			WriteLibrary(index);
		return Write(("main.ahk", Directives + string.Concat(Enumerable.Range(1, count).Select(index => $"#Import \"{Library(index)}\" {{L{index}}}\n"))
			+ "FileAppend(" + string.Join(" ", Enumerable.Range(1, count).Select(index => $"L{index}()")) + " \"`n\", \"*\")\n"));
	}

	private void WriteLibrary(int index) => _ = Write((Library(index), (index == 2 ? "#Import \"lib1.ahk\" {L1}\nUnused() => L1()\n" : "")
		+ $"L{index}() => \"{Value(index)}\"\n"));

	// An edit of a library's body, which compiles that library alone.
	private void EditLibrary(int index)
	{
		edits[index] = edits.GetValueOrDefault(index) + 1;
		WriteLibrary(index);
	}

	private void AssertLayout(CompilerComponent compiler, string script, string status, string[] apart, string message = null)
	{
		var (statuses, outside) = Layout(compiler, script);
		Assert.That(statuses, Is.EqualTo(new[] { status }), message);
		Assert.That(outside, Is.EqualTo(apart), message);
	}

	// The merged images' statuses and the libraries outside them after a compile of the script, merging.
	private (string[] Statuses, string[] Apart) Layout(CompilerComponent compiler, string script)
	{
		CompiledUnitLoader.MergingOverride = true;
		try
		{
			var result = compiler.Compile(new ScriptCompileRequest
			{
				ScriptPath = script, CompilationName = Path.GetFileNameWithoutExtension(script), Output = ScriptCompilationOutput.InMemory, ReportUnitReuse = true,
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			var graph = result.CompiledGraph;
			var held = graph.Merged.SelectMany(image => image.Instances).ToHashSet();
			return ([.. result.UnitReuseReport.Merged.Select(image => image.Status)], [.. Enumerable.Range(0, graph.Instances.Length)
				.Where(instance => !held.Contains(instance)).Select(instance => Path.GetFileName(InstanceFile(graph, instance)))
				.Where(name => name != "main.ahk").Order(StringComparer.Ordinal)]);
		}
		finally { CompiledUnitLoader.MergingOverride = null; }
	}
}
