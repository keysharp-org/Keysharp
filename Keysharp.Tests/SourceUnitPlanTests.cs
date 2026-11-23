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

	// D16, B2: files joined by inheritance through inline C# share a unit, in every grouping.
	[TestCase(ScriptCompilationOutput.InMemory)]
	[TestCase(ScriptCompilationOutput.Assembly)]
	public void InheritanceThroughInlineCSharpJoinsFiles(ScriptCompilationOutput output)
	{
		const string csharpBase = "class K {\n#CSharp\nprotected const int C = 5;\n#EndCSharp\n}\n";
		var plan = CreatePlan(output,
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
			if (output == ScriptCompilationOutput.InMemory)
				Assert.That(GetUnitIndex(plan, "Plain.ks"), Is.Not.EqualTo(GetUnitIndex(plan, "PlainBase.ks")));
			else
			{
				// A program's files without inline C# outside such a join are its own unit.
				Assert.That(plan.ProgramUnit, Is.EqualTo(0));
				Assert.That(GetUnitIndex(plan, "Plain.ks"), Is.EqualTo(0));
				Assert.That(GetUnitIndex(plan, "PlainBase.ks"), Is.EqualTo(0));
				Assert.That(GetUnitIndex(plan, "main.ks"), Is.EqualTo(0));
				Assert.That(GetUnitIndex(plan, "Far.ks"), Is.Not.EqualTo(0));
			}
		});
	}

	// D16, B2: a library whose one class holds a class-scope #CSharp block, extends nothing and imports only Ks stays a
	// unit of its own under a plain import, and shares one with a class that extends it.
	[TestCase(ScriptCompilationOutput.InMemory)]
	[TestCase(ScriptCompilationOutput.Assembly)]
	public void ClassWithCSharpJoinsOnlyAClassThatExtendsIt(ScriptCompilationOutput output)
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
		var plain = CreatePlan(output, ("Matcher.ks", library), ("main.ks", "#Import \"Matcher.ks\" { Matcher }\nx := Matcher\n"));
		Assert.That(GetUnitIndex(plain, "main.ks"), Is.Not.EqualTo(GetUnitIndex(plain, "Matcher.ks")));
		var extended = CreatePlan(output, ("Matcher.ks", library), ("main.ks", "#Import \"Matcher.ks\" { Matcher }\nclass Mine extends Matcher {\n}\n"));
		Assert.That(GetUnitIndex(extended, "main.ks"), Is.EqualTo(GetUnitIndex(extended, "Matcher.ks")));
		Assert.That(extended.Units, Has.Length.EqualTo(output == ScriptCompilationOutput.Assembly ? 2 : 1),
			"a .cks keeps its program unit, here empty");
	}

	[Test]
	public void ProgramOutputsGroupByInlineCSharp()
	{
		var files = new[]
		{
			("main.ks", "#Import \"A\"\n#Import \"B\"\n#Import \"Inline\"\n"),
			("A.ks", "#Import \"B\"\nValue := 1\n"),
			("B.ks", "#Import \"A\"\nValue := 2\n"),
			("Inline.ks", "#CSharp\npublic static int NativeValue = 1;\n#EndCSharp\n"),
		};
		var program = CreatePlan(ScriptCompilationOutput.Assembly, files);
		Assert.That(program.Units, Has.Length.EqualTo(2));
		Assert.That(program.Units[0].Select(group => Path.GetFileName(program.Groups[group].Path)), Is.EquivalentTo(new[] { "main.ks", "A.ks", "B.ks" }));
		Assert.That(program.Units[1].Select(group => Path.GetFileName(program.Groups[group].Path)), Is.EqualTo(new[] { "Inline.ks" }));
		var project = CreatePlan(ScriptCompilationOutput.CSharpProject, files);
		Assert.That(project.Units, Has.Length.EqualTo(1));
		Assert.That(project.Units[0], Has.Length.EqualTo(4));
	}

	[Test]
	public void ProgramOfInlineFilesOnlyHasAnEmptyUnit()
	{
		var plan = CreatePlan(ScriptCompilationOutput.Assembly,
			("main.ks", "#Import \"A\"\n#CSharp\npublic static int NativeValue = 1;\n#EndCSharp\n"),
			("A.ks", "#CSharp\npublic static int Other = 1;\n#EndCSharp\n"));
		Assert.That(plan.Units, Has.Length.EqualTo(3));
		Assert.That(plan.Units[0], Is.Empty);
	}

	private SourceUnitPlan CreatePlan(params (string File, string Source)[] files) => CreatePlan(ScriptCompilationOutput.InMemory, files);

	private SourceUnitPlan CreatePlan(ScriptCompilationOutput output, params (string File, string Source)[] files)
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unit-plan-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			foreach (var (file, source) in files)
				File.WriteAllText(Path.Combine(directory, file), "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n" + source);
			var result = new CompilerHelper().CreateCompilationUnitFromFile(Path.Combine(directory, "main.ks"), output: output, sourceIsFile: true);
			Assert.That(result.Errors.HasErrors, Is.False, string.Join(Environment.NewLine, result.Errors.Cast<CompilerError>().Select(error => error.ErrorText)));
			Assert.That(result.UnitPlan, Is.Not.Null);
			return result.UnitPlan;
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	private static int GetGroupIndex(SourceUnitPlan plan, string file) => plan.Groups.Single(group => Path.GetFileName(group.Path) == file).Index;
	private static int GetUnitIndex(SourceUnitPlan plan, string file) => System.Array.FindIndex(plan.Units, unit => unit.Contains(GetGroupIndex(plan, file)));
}
