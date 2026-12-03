using Keysharp.Compilation.Syntax;

namespace Keysharp.Tests;

[Category("Internal"), Category("Curated")]
public class SourceUnitPlanTests : TestRunner
{
	[Test]
	public void DependenciesAndCycles()
	{
		var plan = CreatePlan(
			("main.ks", "#Import \"A\"\n#Import \"CycleLeft\"\nUnused() {\n#Import \"Scoped\"\n}\n"),
			("A.ks", "#Import \"Leaf\"\nValue := 1\n"),
			("Leaf.ks", "Value := 2\n"),
			("CycleLeft.ks", "#Import \"CycleRight\"\nValue := 3\n"),
			("CycleRight.ks", "#Import \"CycleLeft\"\nValue := 4\n"),
			("Scoped.ks", "Value := 5\n"));
		Assert.That(plan.Groups.Length, Is.EqualTo(6));
		// A run's unit is a file, also inside a cycle.
		Assert.That(plan.Units, Has.Length.EqualTo(6));
		Assert.That(plan.ProgramUnit, Is.EqualTo(-1));
		Assert.That(GetUnitIndex(plan, "CycleLeft.ks"), Is.Not.EqualTo(GetUnitIndex(plan, "CycleRight.ks")));
		Assert.That(plan.Groups[GetGroupIndex(plan, "main.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "Scoped.ks")));
		Assert.That(plan.Groups[GetGroupIndex(plan, "A.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "Leaf.ks")));
		Assert.That(plan.Groups[GetGroupIndex(plan, "CycleRight.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "CycleLeft.ks")));
	}

	[TestCase("#Module __Main\nInjected := 1\n")]
	[TestCase("#Import __Main\n")]
	[TestCase("#CSharp\npublic static int NativeValue = 1;\n#EndCSharp\n")]
	public void FilesThatCoupleToMainStayUnitsOfTheirOwn(string leaf)
	{
		var plan = CreatePlan(
			("main.ks", "#Import \"A\"\n#Import \"Independent\"\n"),
			("A.ks", "#Import \"B\"\n"),
			("B.ks", leaf),
			("Independent.ks", "Value := 1\n"));
		Assert.That(plan.Units, Has.Length.EqualTo(4));
		Assert.That(plan.Units.Select(unit => unit.Length), Is.All.EqualTo(1));
	}

	[TestCase("{ F as Renamed }", "Renamed")]
	[TestCase("{ * }", "F")]
	public void ScopedReexportDependencies(string import, string name)
	{
		var plan = CreatePlan(
			("main.ks", $"Unused() {{\n#Import \"Proxy\" {import}\nreturn {name}()\n}}\n"),
			("Proxy.ks", "#Import Export \"Leaf\" { F }\n"),
			("Leaf.ks", "F() => 1\n"));
		// The function's name binds Leaf's function, which main reaches through Proxy.
		Assert.That(plan.Groups[GetGroupIndex(plan, "main.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "Proxy.ks")));
		Assert.That(plan.Groups[GetGroupIndex(plan, "Proxy.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "Leaf.ks")));
		Assert.That(plan.Units, Has.Length.EqualTo(3));
	}

	[Test]
	public void ImportedStorageAndCustomAhk()
	{
		var storage = CreatePlan(
			("main.ks", "#Import \"A\" { Introduced }\n"),
			("A.ks", "Value := 1\n"));
		Assert.That(storage.Units, Has.Length.EqualTo(2));

		var custom = CreatePlan(
			("main.ks", "#Import \"A\"\n#Module AHK\nCustom() => 1\n"),
			("A.ks", "Value := 1\n"));
		Assert.That(custom.Units, Has.Length.EqualTo(2));
		Assert.That(custom.Groups[GetGroupIndex(custom, "A.ks")].Dependencies, Does.Contain(GetGroupIndex(custom, "main.ks")),
			"every module falls back to the custom AHK module's names");
	}

	// D16, B2: in a run, files joined by inheritance through inline C# share a unit.
	[Test]
	public void InheritanceThroughInlineCSharpJoinsFiles()
	{
		const string csharpBase = "class K {\n#CSharp\nprotected const int C = 5;\n#EndCSharp\n}\n";
		var plan = CreatePlan(
			("main.ks", "#Import \"Lib\"\n#Import \"Derived\"\n#Import \"Chain\"\n#Import \"Plain\"\n#Import \"Root\"\n"),
			// C# extending another file's class.
			("Lib.ks", "#Import \"Base\" { K }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => (long)C;\n#EndCSharp\n}\n"),
			("Base.ks", csharpBase),
			// A script class extending a class with C# in another file.
			("Derived.ks", "#Import \"Other\" { K }\nclass D extends K {\n}\n"),
			("Other.ks", csharpBase),
			// A chain through a third file: the C# reaches every level.
			("Chain.ks", "#Import \"Middle\" { M }\nclass Top extends M {\n#CSharp\npublic static object staticV(object @this) => 1L;\n#EndCSharp\n}\n"),
			("Middle.ks", "#Import \"Far\" { P }\nclass M extends P {\n}\n"),
			("Far.ks", "class P {\n}\n"),
			// No C# anywhere along the chain.
			("Plain.ks", "#Import \"PlainBase\" { Q }\nclass R extends Q {\n}\n"),
			("PlainBase.ks", "class Q {\n}\n"),
			// A script class extending a class declared in C#.
			("Root.ks", "#Import \"CsRoot\" { CsBase }\nclass S extends CsBase {\n}\n"),
			("CsRoot.ks", "#CSharp\npublic class CsBase : Keysharp.Builtins.KeysharpObject {\n}\n#EndCSharp\n"));
		Assert.Multiple(() =>
		{
			Assert.That(GetUnitIndex(plan, "Lib.ks"), Is.EqualTo(GetUnitIndex(plan, "Base.ks")));
			Assert.That(GetUnitIndex(plan, "Derived.ks"), Is.EqualTo(GetUnitIndex(plan, "Other.ks")));
			Assert.That(GetUnitIndex(plan, "Chain.ks"), Is.EqualTo(GetUnitIndex(plan, "Middle.ks")));
			Assert.That(GetUnitIndex(plan, "Chain.ks"), Is.EqualTo(GetUnitIndex(plan, "Far.ks")));
			Assert.That(GetUnitIndex(plan, "Root.ks"), Is.EqualTo(GetUnitIndex(plan, "CsRoot.ks")));
			Assert.That(GetUnitIndex(plan, "Lib.ks"), Is.Not.EqualTo(GetUnitIndex(plan, "Derived.ks")));
			Assert.That(GetUnitIndex(plan, "Plain.ks"), Is.Not.EqualTo(GetUnitIndex(plan, "PlainBase.ks")));
		});
	}

	// D16, B2: in a run, a library whose one class holds a class-scope #CSharp block, extends nothing and imports only Ks
	// stays a unit of its own under a plain import, and shares one with a class that extends it.
	[Test]
	public void ClassWithCSharpJoinsOnlyAClassThatExtendsIt()
	{
		var text = new StringBuilder("#Import Ks { A_PeekFrequency }\nclass Matcher {\n#CSharp\n");
		for (var i = 0; i < 40; i++)
			text.Append($"  static long Sum{i}(long[] values) {{ long total = {i}; foreach (var v in values) total += v * {i + 1}; return total; }}\n")
				.Append($"  public static object staticRun{i}(object @this, object n) => Sum{i}(new long[] {{ (long)n, {i} }});\n");
		text.Append("#EndCSharp\n");
		for (var i = 0; i < 40; i++)
			text.Append($"  Find{i}(x, y := {i}) {{\n    found := []\n    loop y\n      found.Push(x * A_Index)\n    return Matcher.Run{i}(found.Length)\n  }}\n");
		text.Append("}\n");
		var library = text.ToString();
		var plain = CreatePlan(("Matcher.ks", library), ("main.ks", "#Import \"Matcher.ks\" { Matcher }\nx := Matcher\n"));
		Assert.That(GetUnitIndex(plain, "main.ks"), Is.Not.EqualTo(GetUnitIndex(plain, "Matcher.ks")));
		var extended = CreatePlan(("Matcher.ks", library), ("main.ks", "#Import \"Matcher.ks\" { Matcher }\nclass Mine extends Matcher {\n}\n"));
		Assert.That(GetUnitIndex(extended, "main.ks"), Is.EqualTo(GetUnitIndex(extended, "Matcher.ks")));
		Assert.That(extended.Units, Has.Length.EqualTo(1));
	}

	// D18: a .cks, .dll, executable or transpiled project is one unit of every file, its program unit, also of a file with
	// inline C#, of a file it imports with inline C# and of files inheritance through inline C# joins.
	[TestCase(ScriptCompilationOutput.Assembly)]
	[TestCase(ScriptCompilationOutput.Executable)]
	[TestCase(ScriptCompilationOutput.CSharpProject)]
	public void ProgramOutputsAreOneUnit(ScriptCompilationOutput output)
	{
		const string inline = "#CSharp\npublic static int NativeValue = 1;\n#EndCSharp\n";
		(string File, string Source)[][] programs =
		[
			[("main.ks", inline)],
			[("main.ks", "#Import \"Inline\"\n"), ("Inline.ks", inline)],
			[("main.ks", "#Import \"Base\" { K }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => (long)C;\n#EndCSharp\n}\n"),
				("Base.ks", "class K {\n#CSharp\nprotected const int C = 5;\n#EndCSharp\n}\n")],
			[("main.ks", "#Import \"A\"\n#Import \"B\"\n#Import \"Inline\"\n"), ("A.ks", "#Import \"B\"\nValue := 1\n"), ("B.ks", "#Import \"A\"\nValue := 2\n"),
				("Inline.ks", inline)],
		];
		foreach (var files in programs)
		{
			var plan = CreatePlan(output, files);
			var described = string.Join(", ", files.Select(file => file.File));
			Assert.That(plan.Groups, Has.Length.EqualTo(files.Length), described);
			Assert.That(plan.Units, Is.EqualTo(new[] { plan.Groups.Select(group => group.Index).ToArray() }), described);
			Assert.That(plan.ProgramUnit, Is.EqualTo(0), described);
			Assert.That(plan.Merging, Is.Empty, described);
		}
	}

	private SourceUnitPlan CreatePlan(params (string File, string Source)[] files) => CreatePlan(ScriptCompilationOutput.InMemory, files);

	private SourceUnitPlan CreatePlan(ScriptCompilationOutput output, params (string File, string Source)[] files)
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unit-plan-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		foreach (var (file, source) in files)
			File.WriteAllText(Path.Combine(directory, file), "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n" + source);
		var result = new CompilerHelper().CreateCompilationUnitFromFile(Path.Combine(directory, "main.ks"), output: output, sourceIsFile: true);
		Assert.That(result.Errors.HasErrors, Is.False, string.Join(Environment.NewLine, result.Errors.Cast<CompilerError>().Select(error => error.ErrorText)));
		Assert.That(result.UnitPlan, Is.Not.Null);
		return result.UnitPlan;
	}

	private static int GetGroupIndex(SourceUnitPlan plan, string file) => plan.Groups.Single(group => Path.GetFileName(group.Path) == file).Index;
	private static int GetUnitIndex(SourceUnitPlan plan, string file) => System.Array.FindIndex(plan.Units, unit => unit.Contains(GetGroupIndex(plan, file)));
}
