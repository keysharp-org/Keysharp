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
		Assert.That(plan.Partition.Units.Length, Is.EqualTo(5));
		Assert.That(GetUnitIndex(plan, "CycleLeft.ks"), Is.EqualTo(GetUnitIndex(plan, "CycleRight.ks")));
		Assert.That(GetUnitIndex(plan, "A.ks"), Is.Not.EqualTo(GetUnitIndex(plan, "Leaf.ks")));
		Assert.That(plan.Groups[GetGroupIndex(plan, "main.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "Scoped.ks")));
		Assert.That(plan.Groups[GetGroupIndex(plan, "A.ks")].Dependencies, Does.Contain(GetGroupIndex(plan, "Leaf.ks")));
		Assert.That(plan.Groups.All(group => !group.MustMergeWithMain), Is.True);
	}

	[TestCase("#Module __Main\nInjected := 1\n", "ReopensMainModule")]
	[TestCase("#Import __Main\n", "ImportsMainModule")]
	[TestCase("#CSharp\npublic static int NativeValue = 1;\n#EndCSharp\n", "InlineCSharp")]
	public void SourceCoupling(string leaf, string reason)
	{
		var plan = CreatePlan(
			("main.ks", "#Import \"A\"\n#Import \"Independent\"\n"),
			("A.ks", "#Import \"B\"\n"),
			("B.ks", leaf),
			("Independent.ks", "Value := 1\n"));
		Assert.That(GetUnitIndex(plan, "A.ks"), Is.EqualTo(plan.Partition.RootUnit));
		Assert.That(GetUnitIndex(plan, "B.ks"), Is.EqualTo(plan.Partition.RootUnit));
		Assert.That(GetUnitIndex(plan, "Independent.ks"), Is.Not.EqualTo(plan.Partition.RootUnit));
		Assert.That(plan.Groups[GetGroupIndex(plan, "B.ks")].MainMergeReasons, Does.Contain(reason));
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
		Assert.That(plan.Partition.Units.Length, Is.EqualTo(3));
	}

	[Test]
	public void ImportedStorageAndCustomAhk()
	{
		var storage = CreatePlan(
			("main.ks", "#Import \"A\" { Introduced }\n"),
			("A.ks", "Value := 1\n"));
		Assert.That(storage.Groups[GetGroupIndex(storage, "A.ks")].MainMergeReasons, Does.Contain("ImporterCreatedStorage"));
		Assert.That(storage.Partition.Units.Length, Is.EqualTo(1));

		var custom = CreatePlan(
			("main.ks", "#Import \"A\"\n#Module AHK\nCustom() => 1\n"),
			("A.ks", "Value := 1\n"));
		Assert.That(custom.Partition.Units.Length, Is.EqualTo(1));
		Assert.That(custom.Groups.All(group => group.MainMergeReasons.Contains("CustomAhk")), Is.True);
	}

	[Test]
	public void MainInlineCSharp()
	{
		var plan = CreatePlan(
			("main.ks", "#Import \"A\"\n#CSharp\npublic static int NativeValue = 1;\n#EndCSharp\n"),
			("A.ks", "Value := 1\n"));
		Assert.That(plan.Partition.Units.Length, Is.EqualTo(2));
		Assert.That(plan.Groups[GetGroupIndex(plan, "main.ks")].MainMergeReasons, Does.Contain("InlineCSharp"));
		Assert.That(plan.Groups[GetGroupIndex(plan, "A.ks")].MustMergeWithMain, Is.False);
	}

	private SourceUnitPlan CreatePlan(params (string File, string Source)[] files)
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unit-plan-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			foreach (var (file, source) in files)
				File.WriteAllText(Path.Combine(directory, file), "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n" + source);
			var result = new CompilerHelper().CreateCompilationUnitFromFile(Path.Combine(directory, "main.ks"), sourceIsFile: true);
			Assert.That(result.Errors.HasErrors, Is.False, string.Join(Environment.NewLine, result.Errors.Cast<CompilerError>().Select(error => error.ErrorText)));
			Assert.That(result.UnitPlan, Is.Not.Null);
			return result.UnitPlan;
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	private static int GetGroupIndex(SourceUnitPlan plan, string file) => plan.Groups.Single(group => Path.GetFileName(group.Path) == file).Index;
	private static int GetUnitIndex(SourceUnitPlan plan, string file) => plan.Partition.GroupUnits[GetGroupIndex(plan, file)];
}
