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
	public void EveryCompileLowersAndEmitsEveryUnit()
	{
		var entry = WriteGraph(root, Synthetic);
		IScriptCompilationResult CompileAll(string step)
		{
			var result = Compile(entry);
			var report = result.UnitReuseReport;
			Assert.That(report.Instances, Has.Length.EqualTo(10), step);
			Assert.That(report.Instances.All(instance => instance.Lowered), Is.True, step);
			Assert.That(report.Images.Select(image => (image.CodeId, image.Status, image.Origin)),
				Is.EqualTo(report.Instances.Select(instance => (instance.CodeId, "emit", "emitted"))), step);
			return result;
		}

		var first = CompileAll("first");
		var again = CompileAll("unchanged");
		Assert.That(CompiledUnitFormat.Pack(again.CompiledGraph), Is.EqualTo(CompiledUnitFormat.Pack(first.CompiledGraph)),
			"compiling again gives the same bytes");
		Assert.That(again.WarningText, Does.Contain("unit-cache-warning").And.EqualTo(first.WarningText));

		File.AppendAllText(entry, "edited := 1\n");
		_ = CompileAll("main edited");
	}

	[Test]
	public void EqualContentImagesAndState()
	{
		var entry = WriteGraph(root, Synthetic);
		var result = Compile(entry);
		var report = result.UnitReuseReport;
		var units = Instances(report, root);
		AssertEqualContent(report);
		// Shared and Dep have one interface, so all four twins have one CodeId and the graph stores their image once.
		var twin = units[SharedTwin1].CodeId;
		Assert.That(units[IndepTwinA].CodeId, Is.EqualTo(twin));
		Assert.That(report.Images.Where(image => image.CodeId == twin).Select(image => image.CodeImageHash).Distinct().Count(), Is.EqualTo(1),
			"each emission of one CodeId gives the same image");
		Assert.That(result.CompiledGraph.Units.Count(unit => unit.Descriptor.CodeId == twin), Is.EqualTo(1));
		// Aliases share the one Shared instance; independent twins bind separate equal-content Dep instances.
		Assert.That(units[SharedTwin1].Instance.Bindings, Is.EqualTo(units[SharedTwin2].Instance.Bindings));
		Assert.That(units[IndepTwinA].Instance.Bindings, Is.Not.EqualTo(units[IndepTwinB].Instance.Bindings));
		Assert.That(units[IndepDepA].Instance.InstanceIndex, Is.Not.EqualTo(units[IndepDepB].Instance.InstanceIndex));
		Assert.That(Execute(result.CompiledGraph), Does.StartWith("PASS "), "equal-content instances keep separate state, aliases share it");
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
			helper.CompileCodeToByteArray(Directives + source, "ownership", sourceIsFile: false, emitArtifact: false, reportUnitReuse: true);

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
			string codeId = null;
			byte[] image = null;
			for (var entry = 0; entry < edges.Length; entry++)
			{
				var main = WriteGraph(root, [($"main-{folder}{entry}.ahk", Directives + "#Import \"unrelated/Types.ahk\" as Unrelated\n"
					+ $"#Import \"{folder}{entry}/Types.ahk\" as M\nFileAppend(M.Who() M.LeftWho() M.RightWho() Unrelated.Value(), \"*\")\n")]);
				var result = Compile(main);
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
		var a = Compile(WriteGraph(root, [("a.ahk", Directives + "#Import \"a0/Types.ahk\" as M\n")]));
		var b = Compile(WriteGraph(root, [("b.ahk", Directives + "#Import \"b0/Types.ahk\" as M\n")]));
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
		var source = Compile(entry);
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
			var compiled = Compile(entry);
			Assert.That(CycleId(compiled), Is.EqualTo(codeId), member);
			Assert.That(compiled.CompiledGraph.GetUnit(codeId).CodeImage, Is.EqualTo(image), member);
			Assert.That(Execute(compiled.CompiledGraph), Is.EqualTo((member == "A" ? "1|2|7|11|" : "2|1|7|11|") + literal));
		}
	}

	[Test]
	public void DependencySharingIsValidatedBeforeStartup()
	{
		var graph = Compile(WriteGraph(root, Synthetic)).CompiledGraph;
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
			var directory = Path.Combine(root, "policy" + warnings.Count);
			var main = WriteGraph(directory, [("main.ahk", "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#Warn LocalSameAsGlobal, Off\n#Import \"Lib.ahk\" as Lib\n"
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

	private IScriptCompilationResult Compile(string entry)
	{
		var result = compiler.Compile(new ScriptCompileRequest
		{
			ScriptPath = entry,
			CompilationName = Path.GetFileNameWithoutExtension(entry),
			Output = ScriptCompilationOutput.InMemory,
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
