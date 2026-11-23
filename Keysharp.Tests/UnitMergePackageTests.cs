using Keysharp.Compilation.Syntax;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>A merged run whose inline C# uses a package (D18, stage E2). It restores the package, so it is not curated.</summary>
[TestFixture, Category("NuGet")]
public class UnitMergePackageTests : TestRunner
{
	[Test, NonParallelizable]
	public void MergedRunWithAPackage()
	{
		var root = Directory.CreateTempSubdirectory("ks-unit-merge-package-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(root, "json.ahk"), "#Package Newtonsoft.Json 13.0.3\n#CSharp\nusing Newtonsoft.Json;\n"
				+ "public static object Ser(object o) => JsonConvert.SerializeObject(new long[] { (long)o, 2 });\n#EndCSharp\n");
			File.WriteAllText(Path.Combine(root, "plain.ahk"), "#Import \"json.ahk\" {Ser}\nTwoOf(x) => Ser(x)\n");
			File.WriteAllText(Path.Combine(root, "other.ahk"), "Other() => \"other\"\n");
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(main, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n#Import \"plain.ahk\" {TwoOf}\n#Import \"other.ahk\" {Other}\n"
				+ "FileAppend(TwoOf(1) Other(), \"*\")\n");
			string RunMerged(bool merging)
			{
				CompiledUnitLoader.MergingOverride = merging;
				try
				{
					var graph = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory }).CompiledGraph;
					Assert.That(graph, Is.Not.Null);
					Assert.That(graph.Merged.Length, Is.EqualTo(merging ? 1 : 0));
					return RunScript(main, "merged-package", true, false);
				}
				finally { CompiledUnitLoader.MergingOverride = null; }
			}
			Assert.That(RunMerged(false), Is.EqualTo("[1,2]other"));
			Assert.That(RunMerged(true), Is.EqualTo("[1,2]other"));
		}
		finally
		{
			try { Directory.Delete(root, true); } catch { }
		}
	}
}
