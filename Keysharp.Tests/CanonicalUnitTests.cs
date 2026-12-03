using System.Security.Cryptography;
using Keysharp.Compilation;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// Canonical units through the production compiler: their code, the instances that bind them and what a request
/// reports of compiling them.
/// </summary>
[TestFixture, Category("Internal"), Category("Curated")]
public class CanonicalUnitTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";
	private const string Twin = "Calls := 0\nBump() {\n\tglobal Calls\n\tCalls += 1\n\treturn Dependency.Bump()\n}\nDependencyCount() => Dependency.Count\n";
	private const string Counter = "Count := 0\nBump() {\n\tglobal Count\n\tCount += 1\n\treturn Count\n}\n";

	// The benchmark harness's synthetic graph.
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

	private const string SharedTwin1 = "shared-twins/s1/twin.ahk", SharedTwin2 = "shared-twins/s2/twin.ahk";
	private const string IndepTwinA = "indep-twins/a/twin.ahk", IndepTwinB = "indep-twins/b/twin.ahk";
	private const string IndepDepA = "indep-twins/a/dep.ahk", IndepDepB = "indep-twins/b/dep.ahk";

	private string root;
	private readonly CompilerComponent compiler = new();

	[SetUp]
	public void CreateRoot()
	{
		root = Path.Combine(Path.GetTempPath(), "ks-canonical-units-" + Guid.NewGuid().ToString("N"));
	}

	[TearDown]
	public void DeleteRoot()
	{
		try { Directory.Delete(root, true); } catch { }
	}

	[Test]
	public void UnchangedUnitsComeFromTheStore()
	{
		var entry = WriteGraph(root, Synthetic);
		var first = Compile(entry);
		Assert.That(first.UnitReuseReport.Instances, Has.Length.EqualTo(11));
		Assert.That(first.UnitReuseReport.Instances.All(instance => instance.Lowered && !instance.Reused), Is.True, "first");
		Assert.That(first.UnitReuseReport.Instances.Count(instance => instance.Emitted), Is.EqualTo(first.CompiledGraph.Units.Length), "one emission per canonical image");
		var again = Compile(entry);
		Assert.That(again.UnitReuseReport.Instances.All(instance => !instance.Lowered && !instance.Emitted && instance.Reused), Is.True, "unchanged");
		Assert.That(again.UnitReuseReport.Images.All(image => image.Status == "hit" && image.Origin == "store"), Is.True, "unchanged");
		Assert.That(CompiledUnitFormat.Pack(again.CompiledGraph), Is.EqualTo(CompiledUnitFormat.Pack(first.CompiledGraph)),
			"the kept units give the graph a compile gives");
		Assert.That(again.WarningText, Does.Contain("unit-cache-warning").And.EqualTo(first.WarningText));

		File.AppendAllText(entry, "edited := 1\n");
		var edited = Compile(entry).UnitReuseReport;
		Assert.That(Instances(edited, root).Where(entry => entry.Value.Instance.Lowered).Select(entry => entry.Key), Is.EqualTo(new[] { "main.ahk" }), "main edited");
	}

	[TestCase(false), TestCase(true)]
	public void EqualContentImagesAndState(bool printsCode)
	{
		var entry = WriteGraph(root, Synthetic);
		var result = Compile(entry, printsCode);
		var report = result.UnitReuseReport;
		var units = Instances(report, root);
		AssertEqualContent(report);
		// Twins of one text have one CodeId, and the graph stores their image once. The shared and the independent twins
		// import by different paths, which are tokens of their files, so the two pairs are keyed apart (D16).
		var twin = units[SharedTwin1].CodeId;
		Assert.That(units[SharedTwin2].CodeId, Is.EqualTo(twin));
		Assert.That(units[IndepTwinA].CodeId, Is.Not.EqualTo(twin));
		Assert.That(result.CompiledGraph.Units.Count(unit => unit.Descriptor.CodeId == twin), Is.EqualTo(1));
		Assert.That(report.Images.Where(image => image.CodeId == twin).Select(image => image.Status), Is.EqualTo(new[] { "emit", "hit" }));
		Assert.That(report.Images.Where(image => image.CodeId == twin).All(image => image.Origin == "emitted"), Is.True);
		var twinInstances = report.Instances.Where(instance => instance.CodeId == twin).ToArray();
		Assert.That(twinInstances.Select(instance => instance.Emitted), Is.EqualTo(new[] { true, false }));
		Assert.That(twinInstances.All(instance => instance.Lowered && !instance.Reused), Is.True);
		if (printsCode)
			Assert.That(result.CompiledCode.Split("// Unit ").Length - 1, Is.EqualTo(report.Instances.Length), "each instance keeps its generated code");
		// Aliases share the one Shared instance; independent twins bind separate equal-content Dep instances.
		Assert.That(units[SharedTwin1].Instance.Bindings, Is.EqualTo(units[SharedTwin2].Instance.Bindings));
		Assert.That(units[IndepTwinA].Instance.Bindings, Is.Not.EqualTo(units[IndepTwinB].Instance.Bindings));
		Assert.That(units[IndepDepA].Instance.InstanceIndex, Is.Not.EqualTo(units[IndepDepB].Instance.InstanceIndex));
		Assert.That(RunGraph(result.CompiledGraph), Does.StartWith("PASS "), "equal-content instances keep separate state, aliases share it");
	}

	[Test]
	public void InlineCSharpWarnings()
	{
		var entry = WriteGraph(root, Synthetic);
		File.AppendAllText(entry, "#CSharp\npublic static void Unused() { int unused; }\n#EndCSharp\n");
		Assert.That(Compile(entry).WarningText, Does.Contain("The variable 'unused' is declared but never used").And.Contain("unit-cache-warning"));
	}

	[Test]
	public void CompilationOwnership()
	{
		var helper = new CompilerHelper();
		(byte[] Bytes, string Text, ScriptCompilationResult Compilation) CompileSource(string source) =>
			helper.CompileCodeToByteArray(Directives + source, "ownership", sourceIsFile: false, reportUnitReuse: true);

		var first = CompileSource("Value() => 42\n");
		Assert.That(first.Bytes, Is.Not.Null, first.Text);
		Assert.That(first.Compilation.DescribeModules, Is.Null, "completed results release the lowerer");
		Assert.That(first.Compilation.UnitReuseReport.Images.Single().Status, Is.EqualTo("emit"));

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
			// Each member is a unit of its own, whose code is the same whichever member a run enters through.
			var codeIds = new string[edges.Length];
			for (var entry = 0; entry < edges.Length; entry++)
			{
				var main = WriteGraph(root, [($"main-{folder}{entry}.ahk", Directives + "#Import \"unrelated/Types.ahk\" as Unrelated\n"
					+ $"#Import \"{folder}{entry}/Types.ahk\" as M\nFileAppend(M.Who() M.LeftWho() M.RightWho() Unrelated.Value(), \"*\")\n")]);
				var result = Compile(main);
				var members = Instances(result.UnitReuseReport, root);
				for (var member = 0; member < edges.Length; member++)
				{
					var codeId = members[$"{folder}{member}/types.ahk"].CodeId;
					codeIds[member] ??= codeId;
					Assert.That(codeId, Is.EqualTo(codeIds[member]), $"{folder}{member}: entered through member {entry}");
				}
				// The entry module and each member's own instance metadata stay the importer's.
				Assert.That(RunGraph(result.CompiledGraph), Is.EqualTo($"{entry}{edges[entry].Item1}{edges[entry].Item2}9"), $"{folder}{entry}");
			}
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
		// A #Warn line is a token of the library's, so each policy compiles it (D16): the code it lowers to is the same.
		string code = null;
		var warnings = new List<int>();
		foreach (var policy in policies)
		{
			var directory = Path.Combine(root, "policy" + warnings.Count);
			var main = WriteGraph(directory, [("main.ahk", "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#Warn LocalSameAsGlobal, Off\n#Import \"Lib.ahk\" as Lib\n"
				+ "FileAppend(\"line=\" Lib.Fails(), \"*\")\n"), ("Lib.ahk", policy + body), ("Lib.inc.ahk", "Included := Missing\n")]);
			var (bytes, text, result) = new CompilerHelper().CompileCodeToByteArray(main, "main", reportUnitReuse: true);
			Assert.That(bytes, Is.Not.Null, text);
			var lowered = result.LoweringInputs.Single(input => Path.GetFileName(input.File) == "Lib.ahk").Code;
			var libCode = string.Join("\n", lowered.Modules.Select(module => Microsoft.CodeAnalysis.SyntaxNodeExtensions.NormalizeWhitespace(module.Class).ToFullString()));
			code ??= libCode;
			Assert.That(libCode, Is.EqualTo(code), policy);
			var output = RunGraph(result.CompiledGraph);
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

	private IScriptCompilationResult Compile(string entry, bool printsCode = false)
	{
		var result = compiler.Compile(new ScriptCompileRequest
		{
			ScriptPath = entry,
			CompilationName = Path.GetFileNameWithoutExtension(entry),
			Output = ScriptCompilationOutput.InMemory,
			ReportUnitReuse = true,
			EmitGeneratedCode = printsCode,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		Assert.That(result.UnitReuseReport, Is.Not.Null);
		return result;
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

	/// <summary>Instances by the harness's unit key: member files relative to <paramref name="directory"/>, lowercase, '/', joined by '+'.</summary>
	private static Dictionary<string, (string CodeId, UnitInstanceReport Instance)> Instances(UnitReuseReport report, string directory) =>
		report.Instances.ToDictionary(
			instance => string.Join("+", instance.Files
				.Select(file => Path.GetRelativePath(directory, Path.GetFullPath(Path.Combine(directory, file))).Replace('\\', '/').ToLowerInvariant())
				.Order(StringComparer.Ordinal)),
			instance => (instance.CodeId, instance));

	private static void AssertEqualContent(UnitReuseReport report)
	{
		var byKey = report.Instances.GroupBy(instance => instance.CodeId).Where(group => group.Count() > 1).ToArray();
		string[][] groups = [[SharedTwin1, SharedTwin2], [IndepTwinA, IndepTwinB], [IndepDepA, IndepDepB]];
		foreach (var group in groups)
			Assert.That(byKey.Any(shared => group.All(member => shared.Any(instance =>
				instance.Files.Any(file => file.Replace('\\', '/').EndsWith(member, StringComparison.OrdinalIgnoreCase))))),
				Is.True, $"{string.Join(" and ", group)} bind one CodeId");
	}
}
