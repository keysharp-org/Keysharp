using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// Separate unit emission and graph loading through the production compiler and loader: which files become which
/// units, what their CodeIds and canonical images depend on, and what the loader rejects before any code runs.
/// </summary>
public class CompiledUnitGraphTests : TestRunner
{
	private static readonly string[] fixtureFiles = ["unit-graph.ahk", "unit_graph_a.ahk", "unit_graph_b.ahk", "unit_graph_c.ahk",
		"unit_graph_d.ahk", "unit_graph_log.ahk", "unit_graph_unused.ahk", "unit_graph_left/Types.ahk", "unit_graph_right/Types.ahk"];

	[Test, Category("Module")]
	public void UnitGraph() => Assert.IsTrue(TestScript("unit-graph", false));

	[Test, Category("Module"), Category("Internal")]
	public void ReadableProjectNamesMatchTheirRuntimeMetadata()
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(Path.Combine(root, "left"));
			Directory.CreateDirectory(Path.Combine(root, "right"));
			const string directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n";
			File.WriteAllText(Path.Combine(root, "left", "Library.ahk"), directives + "Next() => 1\nclass Module_Library {\n}\n");
			File.WriteAllText(Path.Combine(root, "right", "Library.ahk"), directives + "Next() => 2\n");
			var main = Path.Combine(root, "Readable example.ahk");
			File.WriteAllText(main, directives + "#Import \"left/Library.ahk\" as Left\n#Import \"right/Library.ahk\" as Right\nValue := Left.Next() + Right.Next()\n");
			var result = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = main, CompilationName = "readable", Output = ScriptCompilationOutput.CSharpProject, EmitGeneratedCode = true,
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			Assert.That(result.CompiledCode, Does.Contain("class Module_Readable_example").And.Contain("using KS_Module_Left =")
				.And.Contain("using KS_Module_Right =").And.Not.Contain("KS_File_").And.Not.Contain("namespace N"));
			var roots = result.CompiledGraph.EntryUnit.Descriptor.Modules.Where(module => module.Name == null).Select(module => module.Address.TypeName).ToArray();
			Assert.That(roots, Does.Contain("Program+Module_Readable_example").And.Contain("Program+Module_Library_2").And.Contain("Program+Module_Library"));
			Assert.That(roots.Distinct().Count(), Is.EqualTo(3));
			Assert.That(result.ProjectFiles.Count(file => file.RelativePath.StartsWith("Modules/", StringComparison.Ordinal)), Is.EqualTo(3));
			Assert.That(result.CompiledGraph.EntryInstance.Source.ModuleNames.Select(module => module.TypeName), Is.SupersetOf(roots));
		}
		finally { try { Directory.Delete(root, true); } catch (IOException) { } }
	}

	[Test, Category("Module"), Category("Internal")]
	public void GraphShape()
	{
		var graph = Compile(Path.Combine(path, "unit-graph.ahk")).CompiledGraph;
		Assert.DoesNotThrow(() => CompiledUnitFormat.Validate(graph));
		var instances = Instances(graph);
		// A run's unit is a file, also in a cycle.
		Assert.That(instances.Keys, Is.EquivalentTo(new[] { "unit-graph.ahk", "unit_graph_a.ahk", "unit_graph_b.ahk", "unit_graph_c.ahk", "unit_graph_d.ahk",
			"unit_graph_log.ahk", "unit_graph_unused.ahk", "unit_graph_left/Types.ahk", "unit_graph_right/Types.ahk" }));
		Assert.That(graph.EntryInstance, Is.SameAs(instances["unit-graph.ahk"]));
		Assert.That(graph.Units.Length, Is.EqualTo(graph.Instances.Length));
		// Each member of a cycle binds the other.
		var c = System.Array.IndexOf(graph.Instances, instances["unit_graph_c.ahk"]);
		var d = System.Array.IndexOf(graph.Instances, instances["unit_graph_d.ahk"]);
		Assert.That(instances["unit_graph_c.ahk"].Bindings, Does.Contain(d));
		Assert.That(instances["unit_graph_d.ahk"].Bindings, Does.Contain(c));

		// A library's own modules use unit-local names and slots, never program-wide numbers or namespaces.
		foreach (var (name, instance) in instances.Where(entry => entry.Key != "unit-graph.ahk"))
		{
			var descriptor = graph.GetUnit(instance.CodeId).Descriptor;
			Assert.That(descriptor.Modules.Select(module => module.Address.TypeName), Is.EqualTo(Enumerable.Range(0, instance.Source.GroupFiles.Length)
				.Select(index => $"Program+KS_File_{index}")), name);
			Assert.That(descriptor.Modules.Select(module => module.Address.ModuleSlot), Is.EqualTo(Enumerable.Range(0, descriptor.Modules.Length)), name);
		}

		// A importing B and re-exporting from it binds B's instance in a slot, and B's own dependency through it.
		var a = instances["unit_graph_a.ahk"];
		var b = System.Array.IndexOf(graph.Instances, instances["unit_graph_b.ahk"]);
		var log = System.Array.IndexOf(graph.Instances, instances["unit_graph_log.ahk"]);
		Assert.That(a.Bindings, Is.EquivalentTo(new[] { b, log }));
		var relayed = graph.GetUnit(a.CodeId).Descriptor.Modules.Single().Find("Relayed");
		Assert.That(relayed.Target.Script.UnitSlot, Is.EqualTo(System.Array.IndexOf(a.Bindings, b)), "the alias names its final owner's slot");
	}

	[Test, Category("Module"), Category("Internal")]
	public void LibraryCodeIdentity()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		var first = Path.Combine(root, "first");
		CopyFixtures(first);
		var main = Path.Combine(first, "main.ahk");
		const string imports = "#Import \"unit_graph_a\" as A\n#Import \"unit_graph_c\" as C\n#Import \"unit_graph_left/Types.ahk\" as T\n";
		File.WriteAllText(main, "#ErrorStdOut\n" + imports + "x := A.BNext()\n");
		var baselineGraph = Compile(main).CompiledGraph;
		var baseline = Units(baselineGraph);

		// Editing only the main body leaves every library unit unchanged, image bytes included.
		File.WriteAllText(main, "#ErrorStdOut\n" + imports + "x := A.BNext() + C.FromD().Length\ny := 2\n");
		var edited = Units(Compile(main).CompiledGraph);
		AssertLibrariesEqual(baseline, edited, "main body edit");
		Assert.That(edited["main.ahk"].Descriptor.CodeId, Is.Not.EqualTo(baseline["main.ahk"].Descriptor.CodeId));

		// Inline C# and application metadata belong to the root alone.
		File.WriteAllText(main, "#ErrorStdOut\n#App { Description: \"unit graph\" }\n" + imports + "x := A.BNext() + One()\n#CSharp\npublic static object One() => 1L;\n#EndCSharp\n");
		AssertLibrariesEqual(baseline, Units(Compile(main).CompiledGraph), "inline C# and #App in main");

		// Formatting and an unrelated import order leave library code unchanged.
		var b = Path.Combine(first, "unit_graph_b.ahk");
		File.WriteAllText(b, "; a comment\n\n" + File.ReadAllText(b).Replace("Count := 0", "Count := 0 ; trailing"));
		File.WriteAllText(main, "; heading\n#ErrorStdOut\n\n" + string.Join("\n", imports.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse()) + "\nx := A.BNext()\n");
		var formattedGraph = Compile(main).CompiledGraph;
		var formatted = Units(formattedGraph);
		AssertLibrariesEqual(baseline, formatted, "comment, blank line and import order edit");
		Assert.That(Instances(formattedGraph)["unit_graph_b.ahk"].Source.Sites.Where(site => site.Line > 0).Select(site => site.Line),
			Is.EqualTo(Instances(baselineGraph)["unit_graph_b.ahk"].Source.Sites.Where(site => site.Line > 0).Select(site => site.Line + 2)));

		// So does moving the whole program elsewhere.
		var second = Path.Combine(root, "elsewhere", "second");
		CopyFixtures(second);
		File.WriteAllText(Path.Combine(second, "main.ahk"), "#ErrorStdOut\n" + imports + "x := A.BNext()\n");
		var moved = Units(Compile(Path.Combine(second, "main.ahk")).CompiledGraph);
		AssertLibrariesEqual(baseline, moved, "relocation");
		Assert.That(moved["main.ahk"].Descriptor.CodeId, Is.EqualTo(baseline["main.ahk"].Descriptor.CodeId), "relocated root");

		// Reaching the import cycle through its other member keeps its layout.
		File.WriteAllText(Path.Combine(second, "main.ahk"), "#ErrorStdOut\n#Import \"unit_graph_d\" as D\n#Import \"unit_graph_right/Types.ahk\" as T\nx := D.FromC()\n");
		var otherEntry = Units(Compile(Path.Combine(second, "main.ahk")).CompiledGraph);
		foreach (var cycle in new[] { "unit_graph_c.ahk", "unit_graph_d.ahk", "unit_graph_left/Types.ahk", "unit_graph_right/Types.ahk", "unit_graph_log.ahk" })
		{
			Assert.That(otherEntry[cycle].Descriptor.CodeId, Is.EqualTo(baseline[cycle].Descriptor.CodeId), cycle);
			Assert.That(otherEntry[cycle].CodeImage, Is.EqualTo(baseline[cycle].CodeImage), cycle);
		}

		// An edit an importer cannot observe changes that unit alone.
		File.WriteAllText(b, File.ReadAllText(b).Replace("Kind() => \"base\"", "Kind() => \"BASE\""));
		var changed = Units(Compile(main).CompiledGraph);
		Assert.That(changed["unit_graph_b.ahk"].Descriptor.CodeId, Is.Not.EqualTo(formatted["unit_graph_b.ahk"].Descriptor.CodeId));
		foreach (var name in new[] { "unit_graph_a.ahk", "main.ahk", "unit_graph_c.ahk", "unit_graph_d.ahk", "unit_graph_log.ahk", "unit_graph_left/Types.ahk", "unit_graph_right/Types.ahk" })
			Assert.That(changed[name].Descriptor.CodeId, Is.EqualTo(formatted[name].Descriptor.CodeId), name);

		// A new export changes its interface, and with it that unit's importers, and nothing else.
		File.AppendAllText(b, "\nAddedByEdit() => 7\n");
		var exported = Units(Compile(main).CompiledGraph);
		foreach (var name in new[] { "unit_graph_b.ahk", "unit_graph_a.ahk" })
			Assert.That(exported[name].Descriptor.CodeId, Is.Not.EqualTo(changed[name].Descriptor.CodeId), name);
		foreach (var name in new[] { "unit_graph_c.ahk", "unit_graph_d.ahk", "unit_graph_log.ahk", "unit_graph_left/Types.ahk", "unit_graph_right/Types.ahk" })
			Assert.That(exported[name].Descriptor.CodeId, Is.EqualTo(changed[name].Descriptor.CodeId), name);
	}

	private static readonly (string File, string Text)[] RoleLibrary =
	[
		("Dep.ahk", Directives + "DepValue() => 41\nclass Money {\n\t__New(Value) => this.Value := Value\n\t+(Right) => Money(this.Value + Right)\n}\n"),
		("Lib.ahk", Directives + "#Import \"Dep\" as Dep\n#Import \"Dep\" { Money }\n#Startup FileAppend(\"startup-lib,\", \"*\")\nFileAppend(\"auto-lib,\", \"*\")\n"
			+ "Value() => Dep.DepValue() + 1\nIsEntry() => A_LineFile = A_ScriptFullPath\nclass Coin extends Money {\n}\n#Module Inner\nInnerValue() => 7\n"),
		("CycA.ahk", Directives + "#Import \"CycB\" as CycB\nPair() => Letter() CycB.Letter()\nLetter() => \"a\"\n"),
		("CycB.ahk", Directives + "#Import \"CycA\" as CycA\nLetter() => \"b\"\nEcho() => CycA.Letter()\n"),
		("Other.ahk", Directives + "Unrelated() => 3\n"),
	];

	// A file's unit is the same code whether the file is the application or an import, so one CodeId, image and
	// descriptor serve both; the role is the graph's: its schedule's entry and the module's display name.
	[Test, Category("Module"), Category("Internal")]
	public void RootAndImportIdentity()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		foreach (var (file, text) in RoleLibrary) File.WriteAllText(Path.Combine(root, file), text);
		var host = Path.Combine(root, "host.ahk");
		const string body = "#Import \"Lib\" { Coin, Value, IsEntry }\n#Import \"Lib:Inner\" { InnerValue }\nclass Cash extends Coin {\n}\n"
			+ "FileAppend(\"host:\" Value() InnerValue() (Cash(1) + 2).Value (IsEntry() ? \"entry\" : \"import\"), \"*\")\n";
		File.WriteAllText(host, Directives + body);
		var standalone = Compile(Path.Combine(root, "Lib.ahk")).CompiledGraph;
		UseNewStore();
		var imported = Compile(host).CompiledGraph;
		// An unrelated module and other application metadata in the host change nothing of Lib's.
		File.WriteAllText(host, Directives + "#App { Title: \"Role host\", Version: \"1.2.3\" }\n#Import \"Other\" as Other\n" + body + "x := Other.Unrelated()\n");
		UseNewStore();
		var unrelated = Compile(host).CompiledGraph;

		foreach (var name in new[] { "Lib.ahk", "Dep.ahk" })
		{
			var expected = Units(standalone)[name];
			foreach (var (role, graph) in new[] { ("imported", imported), ("imported beside an unrelated module", unrelated) })
			{
				var actual = Units(graph)[name];
				Assert.That(actual.Descriptor.CodeId, Is.EqualTo(expected.Descriptor.CodeId), $"{name} {role}");
				Assert.That(actual.CodeImage, Is.EqualTo(expected.CodeImage), $"{name} {role}");
				Assert.That(DescriptorJson(actual), Is.EqualTo(DescriptorJson(expected)), $"{name} {role}: interface and intrinsic facts");
			}
		}
		var lib = Units(standalone)["Lib.ahk"].Descriptor;
		Assert.That((lib.IsPersistent, lib.HasOperators, lib.Modules.Single(module => module.Name == null).HasStartup), Is.EqualTo((false, true, true)),
			"Coin derives Money's operators, and the file has a #Startup section");
		Assert.That(Units(standalone)["Dep.ahk"].Descriptor.HasOperators, Is.True);

		// Which module a run enters is the graph's fact, and so is the name the file's module is shown under.
		var libInstance = Instances(standalone)["Lib.ahk"];
		Assert.That(standalone.EntryInstance, Is.SameAs(libInstance));
		Assert.That(Instances(imported)["Lib.ahk"].Source.ModuleNames.Select(module => module.Name), Does.Contain("Lib").And.Not.Contain("__Main"));
		Assert.That(libInstance.Source.ModuleNames.Select(module => module.Name), Does.Contain("__Main"));
		Assert.That(RunGraph(standalone), Is.EqualTo("startup-lib,auto-lib,"));
		Assert.That(RunGraph(imported), Is.EqualTo("startup-lib,auto-lib,host:4273import"));

		// Each member of a cycle is a unit whose code is the same whichever member is the application or reached first.
		File.WriteAllText(host, Directives + "#Import \"CycA\" as CycA\nx := CycA.Pair()\n");
		UseNewStore();
		var viaA = Units(Compile(host).CompiledGraph);
		File.WriteAllText(host, Directives + "#Import \"CycB\" as CycB\nx := CycB.Echo()\n");
		UseNewStore();
		var viaB = Units(Compile(host).CompiledGraph);
		foreach (var (role, file) in new[] { ("entered at A", "CycA.ahk"), ("entered at B", "CycB.ahk") })
		{
			UseNewStore();
			var graph = Compile(Path.Combine(root, file)).CompiledGraph;
			Assert.That(graph.Instances, Has.Length.EqualTo(2), role);
			foreach (var member in new[] { "CycA.ahk", "CycB.ahk" })
				foreach (var other in new[] { viaA, viaB })
				{
					Assert.That(Units(graph)[member].Descriptor.CodeId, Is.EqualTo(other[member].Descriptor.CodeId), $"{member} {role}");
					Assert.That(Units(graph)[member].CodeImage, Is.EqualTo(other[member].CodeImage), $"{member} {role}");
				}
		}
		var enteredAtB = Compile(Path.Combine(root, "CycB.ahk")).CompiledGraph;
		var entry = enteredAtB.GetUnit(enteredAtB.EntryInstance.CodeId).Descriptor.Modules.Single(module => module.Address.ModuleSlot == enteredAtB.Schedule.Entry.ModuleSlot);
		Assert.That(enteredAtB.EntryInstance.Source.ModuleNames.Single(name => name.TypeName == entry.Address.TypeName).Name, Is.EqualTo("__Main"),
			"the entry is named by the schedule, not by its place in the unit");
	}

	// A unit's code depends only on its own files: not on what the modules lowered before it boxed, nor on whether a
	// base class's file was lowered before a derived class in another file.
	[Test, Category("Module"), Category("Internal")]
	public void LoweringOrderLeavesCodeUnchanged()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		File.WriteAllText(Path.Combine(root, "Base.ahk"), Directives + "class Root {\n\tKind() => \"root\"\n}\n");
		File.WriteAllText(Path.Combine(root, "Derived.ahk"), Directives + "#Import \"Base\" { Root }\nlimit := 5\n"
			+ "class Leaf extends Root {\n\tLimit() => limit\n}\nCounter() {\n\tn := 0\n\tBump() => ++n\n\treturn Bump()\n}\n");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Base\" as B\n#Import \"Derived\" as D\nx := B.Root().Kind() D.Leaf().Limit() D.Counter()\n");
		var baseFirst = Units(Compile(main).CompiledGraph);
		File.WriteAllText(main, Directives + "#Import \"Derived\" as D\nTwice() {\n\tm := 1\n\tAdd() => m += 1\n\treturn Add()\n}\nx := D.Leaf().Limit() D.Counter() Twice()\n");
		UseNewStore();
		AssertLibrariesEqual(baseFirst, Units(Compile(main).CompiledGraph), "base discovered later, boxed local in main");
	}

	private static string DescriptorJson(CompiledUnit unit) => System.Text.Json.JsonSerializer.Serialize(unit.Descriptor);

	// An application artifact carries its source imports and installed resources after their source files are gone.
	[Test, Category("Module"), Category("Internal")]
	public void ArtifactExecutionKeepsPhasesAndResources()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		File.WriteAllText(Path.Combine(root, "Dep.ahk"), Directives + "DepValue() => 41\n");
		File.WriteAllText(Path.Combine(root, "payload.txt"), "payload-text");
		var lib = Path.Combine(root, "Lib.ahk");
		File.WriteAllText(lib, Directives + "#App { Files: [\"payload.txt\"] }\n#Import \"Dep\" as Dep\n#Startup FileAppend(\"startup-lib,\", \"*\")\nFileAppend(\"auto-lib,\", \"*\")\n"
			+ "if IsEntry() {\n\tFileInstall(\"payload.txt\", A_Args[1], 1)\n\tFileAppend(\"entry:\" A_Args.Length \":\" FileRead(A_Args[1]) \",\", \"*\")\n}\n"
			+ "Value() => Dep.DepValue() + 1\nIsEntry() => A_LineFile = A_ScriptFullPath\n");
		var libArtifact = Path.ChangeExtension(lib, ".cks");
		File.WriteAllBytes(libArtifact, Compile(lib, ScriptCompilationOutput.Assembly, root).AssemblyBytes);
		foreach (var file in new[] { "Dep.ahk", "Lib.ahk", "payload.txt" }) File.Delete(Path.Combine(root, file));

		var installed = Path.Combine(root, "installed.txt");
		Assert.That(Launch(libArtifact, installed), Is.EqualTo("startup-lib,auto-lib,entry:1:payload-text,"), "launched, it is the application");
	}

	// Runs an artifact through its bootstrap, as the launcher does.
	private string Launch(string artifact, params string[] args)
	{
		var owner = new ProgramLoadContext().LoadFromStream(new MemoryStream(File.ReadAllBytes(artifact)));
		var previous = ScriptExecutionState.SourcePath;
		try
		{
			ScriptExecutionState.SourcePath = artifact;
			return RunAssembly(CompiledUnitLoader.LoadCompiled(owner, false), args);
		}
		finally { ScriptExecutionState.SourcePath = previous; }
	}

	[Test, Category("Module"), Category("Internal")]
	public void CurrentSourceLocations()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		CopyFixtures(root);
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#Import \"unit_graph_b\" as B\nFileAppend B.WhereLine() \"|\" B.DefaultLine() \"|\" B.UntilLine() \"|\" B.WhereFile(), \"*\"\n");
		var before = Compile(main);
		var b = Path.Combine(root, "unit_graph_b.ahk");
		File.WriteAllText(b, "; moved down\n\n\n" + File.ReadAllText(b) + "Unused() => UnitGraphUnsetMarker\n");
		var after = Compile(main);
		var library = (Func<IScriptCompilationResult, CompiledUnit>)(result => Units(result.CompiledGraph)["unit_graph_b.ahk"]);
		Assert.That(library(after).Descriptor.CodeId, Is.Not.EqualTo(library(before).Descriptor.CodeId), "a new function is a code change");
		Assert.That(RunGraph(before.CompiledGraph), Is.EqualTo($"22|24|27|{b}"));
		var output = RunGraph(after.CompiledGraph);
		Assert.That(output, Does.EndWith($"25|27|30|{b}"));
		// The library's #Warn output names its own file and current line.
		Assert.That(output, Does.Contain($"{b} (36) : ==> Warning:"));
	}

	[Test, Category("Module"), Category("Internal")]
	public void EqualContentInstances()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		const string counter = "#ErrorStdOut\n#Import \"Shared.ks\" as Shared\nValue := 0\nInc() {\nglobal Value\nreturn ++Value\n}\nSharedNext() => Shared.Next()\nclass Box {\n}\n";
		const string shared = "#ErrorStdOut\nValue := 0\nNext() {\nglobal Value\nreturn ++Value\n}\n";
		const string main = "#NoTrayIcon\n#ErrorStdOut\n#Import \"L/Counter.ks\" as Left\n#Import \"L/./Counter.ks\" as LeftAlias\n#Import \"R/Counter.ks\" as Right\n"
			+ "FileAppend Left.Inc() Left.Inc() LeftAlias.Inc() Right.Inc() \"|\" Left.SharedNext() Right.SharedNext() \"|\" (Left.Box == Right.Box ? 1 : 0) (Left == LeftAlias ? 1 : 0), \"*\"\n";
		string Scenario(string name, bool independent)
		{
			var directory = Path.Combine(root, name);
			foreach (var side in new[] { "L", "R" })
			{
				_ = Directory.CreateDirectory(Path.Combine(directory, side));
				File.WriteAllText(Path.Combine(directory, side, "Counter.ks"), independent ? counter : counter.Replace("\"Shared.ks\"", "\"../Shared.ks\""));
				if (independent) File.WriteAllText(Path.Combine(directory, side, "Shared.ks"), shared);
			}
			if (!independent) File.WriteAllText(Path.Combine(directory, "Shared.ks"), shared);
			File.WriteAllText(Path.Combine(directory, "main.ks"), main);
			return Path.Combine(directory, "main.ks");
		}

		var sharedGraph = Compile(Scenario("shared", false)).CompiledGraph;
		var independentGraph = Compile(Scenario("independent", true)).CompiledGraph;
		// Two Counter instances of one canonical unit; Shared is one instance or two of one canonical unit.
		Assert.That(sharedGraph.Instances.Length, Is.EqualTo(4));
		Assert.That(sharedGraph.Units.Length, Is.EqualTo(3));
		Assert.That(independentGraph.Instances.Length, Is.EqualTo(5));
		Assert.That(independentGraph.Units.Length, Is.EqualTo(3));
		var counters = independentGraph.Instances.Where(instance => instance.Source.ModuleNames.Any(module => module.Name.EndsWith("Counter.ks"))).ToArray();
		Assert.That(counters, Has.Length.EqualTo(2));
		Assert.That(counters[0].CodeId, Is.EqualTo(counters[1].CodeId));
		Assert.That(counters[0].Bindings, Is.Not.EqualTo(counters[1].Bindings));
		// The scenarios' Counter files differ in the text of their import, which their keys hold (D16).
		Assert.That(sharedGraph.Units.Any(unit => unit.Descriptor.CodeId == counters[0].CodeId), Is.False);
		// Which instances share is link data: the root's code is the same, its bindings are not.
		Assert.That(independentGraph.EntryInstance.CodeId, Is.EqualTo(sharedGraph.EntryInstance.CodeId));

		Assert.That(RunGraph(sharedGraph), Is.EqualTo("1231|12|01"));
		Assert.That(RunGraph(independentGraph), Is.EqualTo("1231|11|01"));
	}

	[Test, Category("Module"), Category("Internal")]
	public void UnchangedArtifactImages()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		CopyFixtures(root);
		var main = Path.Combine(root, "unit-graph.ahk");
		var memory = Compile(main);
		var artifact = Compile(main, ScriptCompilationOutput.Assembly, root);
		var payload = CompiledArtifactReader.Read(artifact.AssemblyBytes, "unit graph");
		var packed = CompiledUnitFormat.Unpack(payload.Payload);
		Assert.That(packed.Instances.Select(instance => instance.CodeId), Is.EqualTo(artifact.CompiledGraph.Instances.Select(instance => instance.CodeId)));
		// The program is one unit, the assembly carrying the graph.
		Assert.That(packed.Units.Select(unit => unit.IsCarrier), Is.EqualTo(new[] { true }));
		Assert.That(packed.Units[0].Descriptor.CodeId, Is.EqualTo(artifact.CompiledGraph.EntryUnit.Descriptor.CodeId));
		Assert.That(memory.CompiledGraph.Instances, Has.Length.GreaterThan(packed.Instances.Length), "a run's units are its files");
		Assert.That(packed.Instances.SelectMany(instance => instance.Source.Files).All(file => file.Text == null), Is.True);
	}

	[Test, Category("Module"), Category("Internal")]
	public void InvalidGraphStartup()
	{
		var graph = Compile(Path.Combine(path, "unit-graph.ahk")).CompiledGraph;
		var original = Script.TheScript;
		var root = graph.EntryInstance;
		var library = graph.Instances[0];
		var other = graph.Instances.First(instance => instance.CodeId != library.CodeId && instance != root);
		void Rejects(CompiledUnitGraph invalid, string expected)
		{
			var error = Assert.Throws<InvalidDataException>(() => CompiledUnitLoader.Load(invalid, isCompiled: false));
			Assert.That(error.Message, Does.Contain(expected));
			Assert.That(Script.TheScript, Is.SameAs(original));
		}

		Rejects(graph with { Instances = graph.Instances[1..] }, "bind");
		Rejects(graph with { Units = [.. graph.Units.Where(unit => unit.Descriptor.CodeId != library.CodeId)] }, "names missing unit");
		Rejects(graph with { Instances = [.. graph.Instances[..^1], root with { Bindings = [.. root.Bindings[..^1], graph.Instances.Length - 1] }] }, "binds invalid");
		Rejects(graph with { Instances = [library with { Source = library.Source with { Sites = library.Source.Sites[..^1] } }, .. graph.Instances[1..]] }, "layout");
		Rejects(graph with { Instances = [library with { Source = library.Source with { CodeId = other.CodeId } }, .. graph.Instances[1..]] }, "another compiled unit");
		foreach (var scope in new[] { -2, graph.Instances.Length, 0 })
			Rejects(graph with { Instances = [.. graph.Instances.Select(instance => instance == root ? root with { ImportScope = scope } : instance)] }, "invalid import scope");
		void RejectsSourceGroups(int[] groups) => Rejects(graph with
		{
			Instances = [.. graph.Instances.Select(instance => instance == root ? root with { Source = root.Source with { GroupFiles = groups } } : instance)],
		}, "source groups");
		RejectsSourceGroups(root.Source.GroupFiles[..^1]);
		RejectsSourceGroups([.. root.Source.GroupFiles, root.Source.GroupFiles[0]]);
		var rootUnit = graph.GetUnit(root.CodeId);
		void RejectsFileModule(CompiledModuleAddress module, string expected) => Rejects(graph with
		{
			Instances = [.. graph.Instances.Select(instance => instance == root ? root with { Source = root.Source with
				{ Files = [root.Source.Files[0] with { FileModule = module }, .. root.Source.Files[1..]] } } : instance)],
		}, expected);
		RejectsFileModule(root.Source.Files[0].FileModule with { UnitSlot = rootUnit.Descriptor.SlotCount }, "source file");
		RejectsFileModule(rootUnit.Descriptor.Modules.First(module => module.Name != null).Address, "initial module");
		var unit = graph.GetUnit(library.CodeId);
		var creator = Version.Parse(unit.Descriptor.CreatorVersion);
		Rejects(graph with { Units = [.. graph.Units.Select(candidate => candidate == unit
			? unit with { Descriptor = unit.Descriptor with { CreatorVersion = $"{creator.Major + 1}.0.0.0" } } : candidate)] }, "newer than this runtime");

		// The schedule names an entry and phase methods that exist, before any script or module runs.
		var schedule = graph.Schedule;
		Rejects(graph with { Schedule = schedule with { Entry = null } }, "entry names a module that does not exist");
		Rejects(graph with { Schedule = schedule with { Entry = new GraphModuleReference(graph.Instances.Length, 0) } }, "entry names a module that does not exist");
		Rejects(graph with { Schedule = schedule with { AutoExecute = [.. schedule.AutoExecute, new GraphModuleReference(0, 99)] } }, "auto-execute schedule names a module");
		Rejects(graph with { Schedule = schedule with { Declarations = [.. schedule.Declarations, schedule.Declarations[0]] } }, "repeats a module");
		Rejects(graph with { Schedule = schedule with { Declarations = schedule.Declarations[1..] } }, "declaration schedule omits a module");
		Rejects(graph with { Schedule = schedule with { AutoExecute = schedule.AutoExecute[1..] } }, "auto-execute schedule omits a module");
		Rejects(graph with { Schedule = schedule with { Startup = schedule.Startup[1..] } }, "startup schedule omits a #Startup section");
		var withoutStartup = schedule.AutoExecute.First(module => !schedule.Startup.Contains(module));
		Rejects(graph with { Schedule = schedule with { Startup = [.. schedule.Startup, withoutStartup] } }, "without a #Startup section");
		Rejects(graph with { Schedule = null }, "no schedule");
		Rejects(graph with { Application = null }, "no application metadata");

		// A reader rejects a carrier in another format by naming both releases, which the fixed preamble gives it.
		var packed = CompiledUnitFormat.Pack(graph);
		BitConverter.GetBytes(CompiledUnitFormat.Version + 1).CopyTo(packed, 4);
		Assert.That(Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Unpack(packed)).Message,
			Does.Contain($"written by Keysharp {CompiledUnitFormat.CreatorVersion} in format {CompiledUnitFormat.Version + 1}")
			.And.Contain($"this runtime, Keysharp {CompiledUnitFormat.CreatorVersion}, reads format {CompiledUnitFormat.Version}"));
	}

	// A .cks runs only on its own build; a transpiled project's metadata, from 0.1.0, also on later releases of its major.minor.
	[TestCase("0.0.0.19", "0.0.0.19", false, null)]
	[TestCase("0.0.0.18", "0.0.0.19", false, "runs only programs it compiled itself")]
	[TestCase("0.1.3.0", "0.1.3.0", false, null)]
	[TestCase("0.1.0.0", "0.1.3.0", false, "runs only programs it compiled itself")]
	[TestCase("0.1.4.0", "0.1.3.0", false, "was made by Keysharp 0.1.4.0, which is newer than this runtime, Keysharp 0.1.3.0")]
	[TestCase("0.0.0.19", "0.0.0.19", true, null)]
	[TestCase("0.0.0.18", "0.0.0.19", true, "runs only projects transpiled by itself")]
	[TestCase("0.0.0.20", "0.0.0.19", true, "newer than this runtime")]
	[TestCase("0.0.0.19", "0.1.0.0", true, "made by Keysharp 0.0.0.19, and this runtime, Keysharp 0.1.0.0, runs only projects transpiled by Keysharp 0.1 releases up to its own")]
	[TestCase("0.1.0.0", "0.1.3.0", true, null)]
	[TestCase("0.1.2.5", "0.1.3.0", true, null)]
	[TestCase("0.1.0", "0.1.0.0", true, null)]
	[TestCase("0.1.3.1", "0.1.3.0", true, "was made by Keysharp 0.1.3.1, which is newer than this runtime, Keysharp 0.1.3.0")]
	[TestCase("0.2.0.0", "0.1.3.0", true, "newer than this runtime")]
	[TestCase("0.1.3.0", "0.2.0.0", true, "transpiled by Keysharp 0.2 releases up to its own")]
	[TestCase("1.4.0.0", "2.4.0.0", true, "transpiled by Keysharp 2.4 releases up to its own")]
	[TestCase("2.4.0.0", "2.4.7.0", true, null)]
	[TestCase("not a version", "0.1.0.0", true, "names no valid Keysharp version")]
	[Category("Module"), Category("Internal")]
	public void CreatorRule(string creator, string runtime, bool transpiled, string problem)
	{
		var found = CompiledUnitFormat.CreatorProblem(creator, Version.Parse(runtime), transpiled);
		if (problem == null)
			Assert.That(found, Is.Null);
		else
			Assert.That(found, Does.Contain(problem));
	}

	private const string Directives = "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";

	[Test, Category("Module"), Category("Internal")]
	public void SourceImportsIgnoreCompiledSibling()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		var library = Path.Combine(root, "Lib.ahk");
		var artifact = Path.Combine(root, "Lib.cks");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(library, Directives + "Value() => 1\n");
		File.WriteAllBytes(artifact, Compile(library, ScriptCompilationOutput.Assembly, root).AssemblyBytes);

		// Compilation and execution use source even with a compiled sibling present.
		void Check(string imports, string value, string expected, params string[] origins)
		{
			File.WriteAllText(main, Directives + imports + $"FileAppend({value}, \"*\")\n");
			foreach (var output in new[] { ScriptCompilationOutput.InMemory, ScriptCompilationOutput.Assembly })
			{
				var result = new CompilerComponent().Compile(new ScriptCompileRequest
				{
					ScriptPath = main,
					CompilationName = "main",
					Output = output,
					OutputDirectory = root,
					ReportUnitReuse = true,
				});
				Assert.That(result.Success, Is.True, result.ErrorText);
				var report = result.UnitReuseReport;
				// A program's files are its one unit (D18). A unit compiled from source is emitted here or taken
				// from the store, which an earlier step's compile of the same file fills.
				string[] expectedOrigins = output == ScriptCompilationOutput.InMemory ? origins : [.. origins.Where(origin => origin != "emitted"), "emitted"];
				Assert.That(report.Images.Select(image => image.Origin == "store" ? "emitted" : image.Origin), Is.EqualTo(expectedOrigins), $"{output}: {imports}");
				Assert.That(report.Instances.Select(instance => instance.Lowered || instance.Reused), Is.EqualTo(expectedOrigins.Select(origin => origin == "emitted")), imports);
				if (output == ScriptCompilationOutput.InMemory)
					Assert.That(RunGraph(result.CompiledGraph), Is.EqualTo(expected), imports);
			}
		}

		const string byName = "#Import \"Lib\" as Lib\n", bySource = "#Import \"Lib.ahk\" as Lib\n", byArtifact = "#Import \"Lib.cks\" as Lib\n";

		// With source, a .cks beside it is ignored, also one that was just compiled from that very source.
		Check(byName, "Lib.Value()", "1", "emitted", "emitted");
		Check(bySource, "Lib.Value()", "1", "emitted", "emitted");
		File.WriteAllText(library, Directives + "Value() => 2\n");
		Check(byName, "Lib.Value()", "2", "emitted", "emitted");
		Check(byArtifact, "Lib.Value()", "1", "sealed", "emitted");
		File.Delete(library);
		Check(byName, "Lib.Value()", "1", "sealed", "emitted");
		File.WriteAllText(main, Directives + bySource);
		Assert.That(Fail(main), Does.Contain("module not found: Lib.ahk"));
	}

	[Test, Category("Module")]
	public void SourcelessImport()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		File.WriteAllText(Path.Combine(root, "C.ahk"), Directives + "#Startup FileAppend(\"startup-c,\", \"*\")\n"
			+ "FileAppend(\"auto-c,\", \"*\")\nCount := 0\nBump() {\nglobal Count\nreturn ++Count\n}\nclass Shape {\nKind() => \"shape\"\n}\n");
		File.WriteAllText(Path.Combine(root, "Unused.ahk"), Directives + "#Startup FileAppend(\"startup-u,\", \"*\")\nFileAppend(\"auto-u,\", \"*\")\n");
		var library = Path.Combine(root, "B.ahk");
		File.WriteAllText(library, Directives + "#Import \"C\" { Shape, Bump }\n#Import Export \"C\" { Count as Counted }\n"
			+ "#Import Export \"C\" as Dependency\n#Startup FileAppend(\"startup-b,\", \"*\")\nFileAppend(\"auto-b,\", \"*\")\n"
			+ "FileAppend(\"initialized\", A_ScriptDir \"/initialized.txt\")\n"
			+ "Greet(Name, Punct := \"!\") => \"hi \" Name Punct\nclass Square extends Shape {\n__New(Side) => this.Side := Side\nArea() => this.Side * this.Side\n}\n"
			+ "Unused() {\n#Import \"Unused\" as Hidden\nreturn Hidden\n}\n#Module Inner\nInnerValue() => 7\n");
		var libraryArtifact = WriteArtifact(library);
		var libraryPayload = ArtifactPayload(libraryArtifact);
		var libraryUnit = CompiledUnitFormat.Unpack(libraryPayload).EntryInstance.CodeId;
		File.Delete(Path.Combine(root, "C.ahk"));
		File.Delete(Path.Combine(root, "Unused.ahk"));
		var main = Path.Combine(root, "A.ahk");
		File.WriteAllText(main, Directives + "#Import \"B.cks\" as B\n#Import \"B\" { * }\n#Import \"B.cks:Inner\" { InnerValue }\n"
			+ "class Cube extends Square {\nVolume() => this.Area() * this.Side\n}\n"
			+ "FileAppend(Greet(Punct: \"?\", Name: \"x\") \"|\" Cube(2).Volume() \"|\" Cube(2).Kind() \"|\" (Cube(2) is B.Square)"
			+ " \"|\" Dependency.Bump() \"|\" Counted \"|\" InnerValue() \"|\", \"*\")\n");
		var imported = Compile(main);
		Assert.That(imported.CompiledGraph.GetUnit(libraryUnit).CodeImage.AsSpan().IndexOf(libraryPayload), Is.EqualTo(-1),
			"a unit carries its executable code, without recursively embedding its original graph");
		Assert.That(File.Exists(Path.Combine(root, "initialized.txt")), Is.False);
		const string expected = "startup-c,startup-u,startup-b,auto-c,auto-u,auto-b,hi x?|8|shape|1|1|1|7|";
		Assert.That(RunGraph(imported.CompiledGraph), Is.EqualTo(expected));
		Assert.That(File.ReadAllText(Path.Combine(root, "initialized.txt")), Is.EqualTo("initialized"));
		var deployed = Directory.CreateDirectory(Path.Combine(root, "deployed")).FullName;
		var bundled = Path.Combine(deployed, "A.cks");
		File.WriteAllBytes(bundled, Compile(main, ScriptCompilationOutput.Assembly, deployed).AssemblyBytes);
		File.Delete(Path.Combine(root, "B.cks"));
		File.Delete(main);
		Assert.That(Launch(bundled), Is.EqualTo(expected), "the host carries the closed artifact graph");
		var host = Path.Combine(root, "H.ahk");
		File.WriteAllText(host, Directives + "#Import \"deployed/A.cks\" { Cube }\nFileAppend(Cube(3).Volume(), \"*\")\n");
		var nested = Compile(host, ScriptCompilationOutput.Assembly, deployed);
		foreach (var payload in new[] { libraryPayload, ArtifactPayload(bundled) })
			Assert.That(nested.CompiledGraph.Units.All(unit => unit.CodeImage.AsSpan().IndexOf(payload) < 0), Is.True,
				"rebundling does not retain an earlier complete graph payload");
		var nestedArtifact = Path.Combine(deployed, "H.cks");
		File.WriteAllBytes(nestedArtifact, nested.AssemblyBytes);
		File.Delete(bundled);
		Assert.That(Launch(nestedArtifact), Is.EqualTo(expected + "27"));
	}

	[Test, Category("Module")]
	public void ArtifactCyclesAndNames()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		CopyFixtures(root);
		WriteArtifact(Path.Combine(root, "unit-graph.ahk"));
		foreach (var file in fixtureFiles.Skip(1)) File.Delete(Path.Combine(root, file));
		var host = Path.Combine(root, "host.ahk");
		File.WriteAllText(host, Directives + "#Import \"unit-graph\" as Graph\nFileAppend(\"|host\", \"*\")\n");
		Assert.That(RunGraph(Compile(host).CompiledGraph), Does.EndWith("pass|host"));
	}

	[TestCase(".cks"), TestCase(".dll"), Category("Module")]
	public void ArtifactImportInstances(string copyExtension)
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		var counter = Path.Combine(root, "Counter.ahk");
		File.WriteAllText(counter, Directives + "Value := 0\nInc() {\nglobal Value\nstatic Calls := 0\nCalls++\nValue++\nreturn Calls\n}\nclass Box {\n}\n");
		var artifact = WriteArtifact(counter);
		File.Copy(artifact, Path.Combine(root, "Copy" + copyExtension));
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Counter.cks\" as X\n#Import \"Counter\" as Alias\n"
			+ $"#Import \"Copy{copyExtension}\" as Y\n"
			+ "X.Inc(), Alias.Inc(), Y.Inc()\nFileAppend(X.Value Alias.Value Y.Value \"|\" Alias.Inc() Y.Inc() \"|\" (X.Box == Alias.Box) (X.Box == Y.Box), \"*\")\n");
		Assert.That(RunGraph(Compile(main).CompiledGraph), Is.EqualTo("221|32|10"));
	}

	[Test, Category("Module"), Category("Internal")]
	public void SealedImportDiagnostics()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		var library = Path.Combine(root, "Library.ahk");
		File.WriteAllText(library, Directives + "Value() => 1\n");
		var artifact = WriteArtifact(library);
		var valid = File.ReadAllBytes(artifact);
		File.WriteAllText(library, Directives + "Value() => 2\n");
		var main = Path.Combine(root, "main.ahk");
		foreach (var import in new[] { "#Import \"Library.cks\" { Absent }\n", "Unused() {\n#Import \"Library.cks\" { Absent }\nreturn Absent\n}\n" })
		{
			File.WriteAllText(main, Directives + import);
			Assert.That(Fail(main), Does.Contain("has no exported member named 'Absent'"));
		}
		foreach (var name in new[] { "AHK", "Ks", "__Main", "__Init" })
		{
			File.WriteAllText(main, Directives + $"#Import \"Library.cks:{name}\" as Missing\n");
			Assert.That(Fail(main), Does.Contain("module not found"), "an artifact's nested lookup stays inside its graph");
		}
		File.WriteAllText(main, Directives + "#Import \"Library.cks\" as Library\n");
		foreach (var malformed in new[] { valid[..64], "not an artifact"u8.ToArray(), File.ReadAllBytes(typeof(Script).Assembly.Location) })
		{
			File.WriteAllBytes(artifact, malformed);
			Assert.That(Fail(main), Does.Contain("cannot use compiled module 'Library.cks'"));
		}
		using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(valid)))
		{
			var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
			var resource = metadata.ManifestResources.Select(metadata.GetManifestResource)
				.Single(entry => metadata.GetString(entry.Name) == CompiledUnitFormat.ResourceName);
			Assert.That(pe.PEHeaders.TryGetDirectoryOffset(pe.PEHeaders.CorHeader.ResourcesDirectory, out var offset), Is.True);
			BitConverter.GetBytes(CompiledUnitFormat.Version + 1).CopyTo(valid, offset + checked((int)resource.Offset) + 8);
		}
		File.WriteAllBytes(artifact, valid);
		Assert.That(Fail(main), Does.Contain($"reads format {CompiledUnitFormat.Version}"));
	}

	[Test, Category("Module")]
	public void EmbeddedFilesBelongToTheirArtifact()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		foreach (var name in new[] { "left", "right" })
		{
			var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
			File.WriteAllText(Path.Combine(directory, "payload.txt"), name);
			var source = Path.Combine(directory, "Library.ahk");
			File.WriteAllText(source, Directives + "#App { Files: [\"payload.txt\"] }\n"
				+ "Install(To, Name := \"payload.txt\") => (FileInstall(Name, To, 1), FileRead(To))\n");
			WriteArtifact(source);
		}
		File.WriteAllText(Path.Combine(root, "payload.txt"), "host");
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#App { Files: [\"payload.txt\"] }\n#Import \"left/Library.cks\" as Left\n#Import \"right/Library.cks\" as Right\n"
			+ "Name := \"payload.txt\"\nFileAppend(Left.Install(A_ScriptDir \"/left.txt\", Name) \"|\" Right.Install(A_ScriptDir \"/right.txt\")"
			+ " \"|\" (FileInstall(Name, A_ScriptDir \"/host.txt\", 1), FileRead(A_ScriptDir \"/host.txt\")), \"*\")\n");
		Assert.That(RunGraph(Compile(main).CompiledGraph), Is.EqualTo("left|right|host"));
		var deployed = Directory.CreateDirectory(Path.Combine(root, "deployed")).FullName;
		var bundle = Path.Combine(deployed, "main.cks");
		File.WriteAllBytes(bundle, Compile(main, ScriptCompilationOutput.Assembly, deployed).AssemblyBytes);
		foreach (var name in new[] { "left", "right" }) Directory.Delete(Path.Combine(root, name), true);
		File.Delete(Path.Combine(root, "payload.txt"));
		Assert.That(Launch(bundle), Is.EqualTo("left|right|host"));
	}

	[Test, Category("Module")]
	public void ImportedPackagesTravelWithTheArtifact()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		var libraryDirectory = Path.Combine(root, "lib");
		var feed = Path.Combine(root, "feed");
		var cache = Path.Combine(root, "cache");
		OwnedPackageFeed.WritePackage(feed, "packaged");
		OwnedPackageFeed.Configure(libraryDirectory, feed, cache);
		var library = Path.Combine(libraryDirectory, "Library.ahk");
		File.WriteAllText(library, Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue + "Value() => PackageValue()\n");
		var built = TestProcess.Run(TestProcess.Launcher, null, ["--errorstdout", "--compile", library]);
		Assert.That(built.ExitCode, Is.Zero, built.Error);
		File.Delete(library);
		Directory.Delete(feed, true);
		Directory.Delete(cache, true);
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"lib/Library.cks\" as Library\nFileAppend(Library.Value(), \"*\")\n");
		var deployed = Directory.CreateDirectory(Path.Combine(root, "deployed")).FullName;
		var result = Compile(main, ScriptCompilationOutput.Assembly, deployed);
		var bundle = Path.Combine(deployed, "main.cks");
		File.WriteAllBytes(bundle, result.AssemblyBytes);
		Assert.That(CompiledScriptDeployment.Copy(() => result.SupportFiles, deployed), Is.Null);
		Directory.Delete(libraryDirectory, true);
		Assert.That(Directory.GetFiles(Path.Combine(deployed, ".keysharp"), "owned-native.dat", SearchOption.AllDirectories), Has.Length.EqualTo(1));
		var launched = TestProcess.Run(TestProcess.Launcher, null, ["--errorstdout", bundle]);
		Assert.That(launched.ExitCode, Is.Zero, launched.Error);
		Assert.That(launched.Output, Is.EqualTo("packaged"), launched.Error);
	}

	[TestCase(ScriptCompilationOutput.Assembly, 0), TestCase(ScriptCompilationOutput.Executable, 1), Category("Module"), Category("Internal")]
	public void ImportedRequirementsAreDeployed(ScriptCompilationOutput output, int providers)
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		var library = Path.Combine(root, "Library.ahk");
		File.WriteAllText(library, Directives + "#Import Ks { ValidateScript, RunScript, Clr }\n"
			+ "Check() => ValidateScript(\"x := 1\")\nRun() => RunScript(\"x := 1\")\nLoad(Name) => Clr.LoadPackage(Name)\n");
		WriteArtifact(library);
		var artifact = CompiledUnitFormat.Unpack(ArtifactPayload(Path.ChangeExtension(library, ".cks")));
		Assert.That(artifact.Units.SelectMany(unit => unit.Descriptor.RequiredProviders), Does.Contain("nuget"));
		var main = Path.Combine(root, "main.ahk");
		File.WriteAllText(main, Directives + "#Import \"Library.cks\" as Library\nFileAppend(\"pass\", \"*\")\n");
		var deployed = Directory.CreateDirectory(Path.Combine(root, "deployed")).FullName;
		var result = Compile(main, output, deployed);
		Assert.That(result.RequiredComponents, Is.EquivalentTo(new[] { "parser", "compiler" }));
		Assert.That(CompiledScriptDeployment.Copy(() => result.SupportFiles, deployed), Is.Null);
		foreach (var component in new[] { "parser", "compiler" })
			Assert.That(File.Exists(Path.Combine(deployed, "components", "scripting", component, "component.json")), Is.True, component);
		Assert.That(Directory.GetFiles(deployed, "Keysharp.Components.Packages.NuGet.dll", SearchOption.AllDirectories), Has.Length.EqualTo(providers));
	}

	private static string WriteArtifact(string source)
	{
		var artifact = Path.ChangeExtension(source, ".cks");
		File.WriteAllBytes(artifact, Compile(source, ScriptCompilationOutput.Assembly, Path.GetDirectoryName(source)).AssemblyBytes);
		File.Delete(source);
		return artifact;
	}

	[Test, Category("Module"), Category("Internal")]
	public void SourceMapRoundTrip()
	{
		var root = NewRoot();
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		var script = Path.Combine(root, "main.ahk");
		File.WriteAllText(script, Directives + "#Include \"mapped.ahk\"\nValue := 600\n");
		File.WriteAllText(Path.Combine(root, "mapped.ahk"),
			string.Concat(Enumerable.Range(0, 600).Select(index => $"Value := {index}\n")));
		var graph = Compile(script).CompiledGraph;
		var source = graph.EntryInstance.Source;
		Assert.That(source.Sites.Length, Is.GreaterThan(512));
		Assert.That(source.Sites.Length % 256, Is.Not.Zero, "the source map also has a partial transport chunk");
		var restored = CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(graph)).EntryInstance.Source;
		Assert.That(restored.Sites, Is.EqualTo(source.Sites));
		Assert.That(restored.Files, Is.EqualTo(source.Files));
	}

	// A member of a function is the function object's, also where the function's module exports a name of its own that
	// equals it.
	[Test, Category("Module"), Category("Internal")]
	public void ImportedFunctionMembersAreTheFunctions()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		Directory.CreateDirectory(root);
		var main = Path.Combine(root, "main.ahk");
		const string library = Directives + "#Import Export AHK { StrUpper as Call }\nF() => \"f\"\nName() => \"lib-name\"\n";
		const string use = "FileAppend(L.F.Name \"|\" L.F.Call(), \"*\")\n";
		File.WriteAllText(Path.Combine(root, "L.ahk"), library);
		File.WriteAllText(main, Directives + "#Import \"L\" as L\n" + use);
		Assert.That(RunGraph(Compile(main).CompiledGraph), Is.EqualTo("F|f"), "from source");
		WriteArtifact(Path.Combine(root, "L.ahk"));
		File.WriteAllText(main, Directives + "#Import \"L.cks\" as L\n" + use);
		Assert.That(RunGraph(Compile(main).CompiledGraph), Is.EqualTo("F|f"), "from a closed artifact");
	}

	[Test, Category("Module"), Category("Internal")]
	public void KeywordAndUnicodeNamesBindAsEmitted()
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		_ = Directory.CreateDirectory(root);
		var library = ("B.ahk", Directives + "Where() => \"w\"\nfrom := \"f\"\nAsync() => from\nGröße() => \"g\"\nclass Select {\n\tstatic Where() => \"s\"\n"
			+ "\tclass Var {\n\t\tstatic Get() => \"v\"\n\t}\n}\n");
		File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
		var host = Path.Combine(root, "H.ahk");
		string Host(string from) => Directives + $"#Import \"{from}\" {{ Where, from, Async, Größe, Select }}\n"
			+ "FileAppend(Where() from Async() Größe() Select.Where() Select.Var.Get(), \"*\")\n";
		File.WriteAllText(host, Host("B.ahk"));
		var fromSource = RunGraph(Compile(host).CompiledGraph);
		Assert.That(fromSource, Is.EqualTo("wffgsv"));
		var artifact = Path.Combine(root, "B.cks");
		File.WriteAllBytes(artifact, Compile(Path.Combine(root, library.Item1), ScriptCompilationOutput.Assembly, root).AssemblyBytes);
		// The interface names the members the image declares.
		var unit = CompiledUnitFormat.Unpack(ArtifactPayload(artifact)).EntryUnit;
		var members = unit.Descriptor.Modules.SelectMany(module => module.Names).Select(name => name.Target.Script?.MemberName).Where(member => member != null).ToArray();
		Assert.That(members, Has.None.StartsWith("@"));
		Assert.That(members, Does.Contain("where").And.Contain("from"));
		File.Delete(Path.Combine(root, library.Item1));
		File.WriteAllText(host, Host("B.cks"));
		Assert.That(RunGraph(Compile(host).CompiledGraph), Is.EqualTo(fromSource));
	}

	[TestCase(false), TestCase(true), Category("Module"), Category("Internal")]
	public void InlineShapesBindFromSourceAndArtifacts(bool compiled)
	{
		var root = NewRoot();
		var marker = Path.Combine(root, "initialized.txt");
		using var cleanup = new TestDirectory(root);
		_ = Directory.CreateDirectory(root);
		// The inline classes derive from Object so they can be constructed; one deriving from Any has no Call, as in AutoHotkey.
		var library = ("Lib.ahk", "#NoTrayIcon\nclass Shape {\n\t__New(Width) => this.Width := Width\n\t#CSharp\n\tpublic class Inner : Keysharp.Builtins.KeysharpObject { }\n\t#EndCSharp\n}\n"
			+ "#CSharp\npublic static object Area(object Width, object Height = null) => Width;\n"
			+ "public static object Spread(object First, params object[] Rest) => First;\n"
			+ "public static object Receiver(object @this, object X) => @this + \",\" + X;\n"
			+ "public class StaticNew : Keysharp.Builtins.KeysharpObject\n{\n\tpublic object Got { get; set; }\n"
			+ "\tpublic static object __New(object @this, object A) { ((StaticNew)@this).Got = A; return null; }\n}\n"
			+ "public static readonly object Initialized = Mark();\n"
			+ $"private static object Mark() {{ System.IO.File.WriteAllText(@\"{marker}\", \"ran\"); return 1L; }}\n"
			+ "public class Native : Keysharp.Builtins.KeysharpObject\n{\n\tpublic class Nested : Native { }\n}\n#EndCSharp\n");
		File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
		var host = Path.Combine(root, "H.ahk");
		string Host(string from) => Directives + $"#Import \"{from}\" {{ Shape, Native, Area, Spread, Receiver, StaticNew }}\n"
			+ "class Sub extends Shape.Inner {\n}\nclass Leaf extends Native.Nested {\n}\n"
			+ "UnusedArea() => Area(Wdth: 1)\nUnusedShape() => Shape(Wdth: 1)\nUnusedSpread() => Spread(First: 1, Other: 2)\n"
			+ "UnusedStaticNew() => StaticNew(B: 1)\n"
			+ "FileAppend(Type(Sub()) \"|\" Type(Leaf()) \"|\" HasBase(Sub(), Shape.Inner.Prototype) \"|\" HasBase(Leaf(), Native.Prototype) \"|\" Area(Height: 3, Width: 2)"
			+ " \"|\" Receiver(1, X: 2) \"|\" StaticNew(A: 3).Got, \"*\")\n";
		if (compiled) WriteArtifact(Path.Combine(root, library.Item1));
		File.WriteAllText(host, Host(compiled ? "Lib.cks" : "Lib.ahk"));
		var graph = Compile(host).CompiledGraph;
		var fromSource = RunGraph(graph);
		// A function's leading `object @this` is its first argument, so a name after it is no second one, and a static
		// __New's is the new object, so a call's arguments start after it.
		Assert.That(fromSource, Does.EndWith("Sub|Leaf|1|1|2|1,2|3"));
		Assert.That(System.Text.RegularExpressions.Regex.Matches(fromSource, "Warning:").Count, Is.EqualTo(3),
			"Area, Shape and StaticNew's B warn; Spread is variadic");
		var lib = graph.Units.SelectMany(unit => unit.Descriptor.Modules).Single(module => module.TryFind("Receiver", out var name) && name.Provenance == CompiledNameProvenance.Inline);
		Assert.That(lib.Find("Receiver").Callable.NamedParameters, Is.EqualTo(new[] { "this", "X" }));
		Assert.That(lib.Find("StaticNew").Class.Constructor.NamedParameters, Is.EqualTo(new[] { "A" }));
		Assert.That(lib.Find("Native").Class.NestedClasses.Select(nested => nested.Name), Is.EqualTo(new[] { "Nested" }));
		Assert.That(lib.Find("Shape").Class.NestedClasses.Select(nested => (nested.Name, nested.IsInlineCSharp)), Is.EqualTo(new[] { ("Inner", true) }));
	}

	[TestCase(false), TestCase(true), Category("Module"), Category("Internal")]
	public void CallablesKeepNamedArgumentWarnings(bool compiled)
	{
		var root = NewRoot();
		using var cleanup = new TestDirectory(root);
		_ = Directory.CreateDirectory(root);
		var library = ("B.ahk", Directives + "F(Good) => Good\nclass Box {\n\t__New(Good) => this.Value := Good\n}\nOpt(A, B?, &C := 0) => A\n");
		File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
		var host = Path.Combine(root, "H.ahk");
		string Host(string from) => Directives + $"#Import \"{from}\" {{ F, Box, Opt }}\nUnused() => F(Bad: 1)\nOther() => Box(Bad: 1)\n"
			+ "Fine() => Opt(1, b: 2) Opt(A: 1) F(good: 1)\nFileAppend(\"ran\", \"*\")\n";
		if (compiled) WriteArtifact(Path.Combine(root, library.Item1));
		var source = Host(compiled ? "B.cks" : "B.ahk");
		File.WriteAllText(host, source);
		var fromSource = RunGraph(Compile(host).CompiledGraph);
		var lines = source.Split('\n');
		int Line(string text) => System.Array.FindIndex(lines, line => line.StartsWith(text, StringComparison.Ordinal)) + 1;
		Assert.That(fromSource, Does.Contain($"({Line("Unused()")}) : ==> Warning:").And.Contain($"({Line("Other()")}) : ==> Warning:"));
		Assert.That(System.Text.RegularExpressions.Regex.Matches(fromSource, "Warning:").Count, Is.EqualTo(2));
	}

	private static byte[] ArtifactPayload(string file) => CompiledArtifactReader.Read(File.ReadAllBytes(file), file).Payload;

	private static string Fail(string script)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = script, CompilationName = Path.GetFileNameWithoutExtension(script) });
		Assert.That(result.Success, Is.False);
		return result.ErrorText;
	}

	private static IScriptCompilationResult Compile(string script, ScriptCompilationOutput output = ScriptCompilationOutput.InMemory, string outputDirectory = null)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = script,
			CompilationName = Path.GetFileNameWithoutExtension(script),
			Output = output,
			OutputDirectory = outputDirectory,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result;
	}

	/// <summary>Instances by the file names of their source groups.</summary>
	// A unit by its files' names, with their folder where two units have files of one name.
	private static Dictionary<string, UnitInstance> Instances(CompiledUnitGraph graph)
	{
		string[] Files(UnitInstance instance) => [.. instance.Source.GroupFiles.Select(file => instance.Source.Files[file].Name.Replace('\\', '/'))];
		var names = graph.Instances.SelectMany(Files).GroupBy(Path.GetFileName).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
		string Key(string file) => names.Contains(Path.GetFileName(file)) ? Path.GetFileName(Path.GetDirectoryName(file)) + "/" + Path.GetFileName(file) : Path.GetFileName(file);
		return graph.Instances.ToDictionary(instance => string.Join("+", Files(instance).Select(Key).Order(StringComparer.Ordinal)));
	}

	private static Dictionary<string, CompiledUnit> Units(CompiledUnitGraph graph) =>
		Instances(graph).ToDictionary(entry => entry.Key, entry => graph.GetUnit(entry.Value.CodeId));

	private static void AssertLibrariesEqual(Dictionary<string, CompiledUnit> expected, Dictionary<string, CompiledUnit> actual, string change,
		string edited = "main.ahk")
	{
		Assert.That(actual.Keys, Is.EquivalentTo(expected.Keys), change);
		foreach (var (name, unit) in expected.Where(entry => entry.Key != "main.ahk" && entry.Key != edited))
		{
			Assert.That(actual[name].Descriptor.CodeId, Is.EqualTo(unit.Descriptor.CodeId), $"{change}: {name}");
			Assert.That(actual[name].CodeImage, Is.EqualTo(unit.CodeImage), $"{change}: {name}");
		}
	}

	private void CopyFixtures(string destination)
	{
		foreach (var file in fixtureFiles)
		{
			var target = Path.Combine(destination, file);
			_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.Copy(Path.Combine(path, file), target);
		}
		_ = Directory.CreateDirectory(Path.Combine(destination, "Lib"));
		File.Copy(Path.Combine(path, "Lib", "assert.ahk"), Path.Combine(destination, "Lib", "assert.ahk"));
	}

	[TestCase(false), TestCase(true), Category("Module"), Category("Internal")]
	public void OversizedGraphListsAreRejectedBeforeTheirEntries(bool instances)
	{
		const int count = 4097;
		using var stream = GraphHeader(header =>
		{
			if (instances)
			{
				header.Write(1);
				header.Write(false);
			}
			header.Write(count);
			// Enough bytes remain for every entry, so the collection limit must reject this count.
			header.Write(new byte[count]);
			if (!instances) header.Write(0);
			header.Write(false);
			header.Write(false);
		});
		Assert.That(() => CompiledUnitFormat.Decode(stream),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("length"));
	}

	[Test, Category("Module"), Category("Internal")]
	public void MalformedUtf8IsRejected()
	{
		using var stream = GraphHeader(header =>
		{
			header.Write(1);
			header.Write(true);
			header.Write(2);
			header.Write(new byte[] { 0xC3, 0x28 });
		});
		Assert.That(() => CompiledUnitFormat.Decode(stream),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("UTF-8"));
	}

	[Test, Category("Module"), Category("Internal")]
	public void OversizedRecordArraysAreRejectedBeforeAllocation()
	{
		const int metadataBytes = 128 << 20;
		var count = metadataBytes / IntPtr.Size + 1;
		var bytes = new byte[sizeof(int) + count];
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, count);
		using var stream = new MemoryStream(bytes);
		using var reader = new BinaryReader(stream);
		var before = GC.GetAllocatedBytesForCurrentThread();
		Assert.That(() => CompiledUnitFormat.ReadList<object>(reader, _ => null),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("collection size"));
		Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(1 << 20));
	}

	[Test, Category("Module"), Category("Internal")]
	public void NullableRecordEntriesRoundTrip()
	{
		var graph = new CompiledUnitGraph
		{
			Units = [new() { Descriptor = new() { Modules = [] }, CodeImage = [] }],
			Instances = [new() { Source = new() { Files = [null, null], Warnings = [null] } }],
		};
		using var stream = new MemoryStream(CompiledUnitFormat.Pack(graph));
		var source = CompiledUnitFormat.Decode(stream).Instances[0].Source;
		Assert.That(source.Files, Is.EqualTo(new SourceFile[] { null, null }));
		Assert.That(source.Warnings, Is.EqualTo(new SourceWarning[] { null }));
	}

	[Test, Category("Module"), Category("Internal")]
	public void ExcessiveClassNestingIsRejected()
	{
		var shape = new CompiledClass { NestedClasses = [] };
		for (var depth = 0; depth < 65; depth++)
			shape = new() { NestedClasses = [shape] };
		var graph = new CompiledUnitGraph
		{
			Units = [new() { Descriptor = new() { Modules = [new() { Names = [new() { Class = shape }] }] }, CodeImage = [] }],
			Instances = [new()],
		};
		using var stream = new MemoryStream(CompiledUnitFormat.Pack(graph));
		Assert.That(() => CompiledUnitFormat.Decode(stream),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("nested too deeply"));
	}

	// Source texts travel apart from the metadata a load reads, so a graph reads without decoding them, and a damaged text
	// block costs only the texts.
	[Test, Category("Module"), Category("Internal")]
	public void SourceTextsDecodeWhenRead()
	{
		CompiledUnitGraph Graph(string text) => new()
		{
			Units = [new() { Descriptor = new() { Modules = [new() { Name = "", Names = [] }] }, CodeImage = [] }],
			Instances = [new() { Bindings = [], Source = new() { Files = [new() { Name = "main", Text = text }, new() { Name = "lib" }] } }],
			Application = new(),
		};
		var text = string.Concat(Enumerable.Repeat("MsgBox(\"source\")\n", 64));
		var packed = CompiledUnitFormat.Pack(Graph(text));
		using (var stream = new MemoryStream(packed))
		{
			var files = CompiledUnitFormat.Decode(stream).Instances[0].Source.Files;
			Assert.That((files[0].Text, files[1].Text, files[1].HasText), Is.EqualTo((text, (string)null, false)));
		}
		var block = packed.Length - CompiledUnitFormat.Pack(Graph(null)).Length;
		Assert.That(block, Is.GreaterThan(0));
		packed.AsSpan(packed.Length - block).Fill(0xFF);
		using (var stream = new MemoryStream(packed))
		{
			var file = CompiledUnitFormat.Decode(stream).Instances[0].Source.Files[0];
			Assert.That((file.HasText, file.Text), Is.EqualTo((true, (string)null)));
		}
	}

	[TestCase(false), TestCase(true), Category("Module"), Category("Internal")]
	public void EmptyAndMissingValuesRoundTrip(bool missing)
	{
		var graph = new CompiledUnitGraph
		{
			Units = [new() { Descriptor = new() { Modules = [new() { Name = missing ? null : "", Names = missing ? default : [] }] }, CodeImage = [] }],
			Instances = [new() { Bindings = missing ? null : [], Source = new() { Files = missing ? null : [] } }],
			Application = new() { Manifest = missing ? null : [] },
		};
		using var stream = new MemoryStream(CompiledUnitFormat.Pack(graph));
		var decoded = CompiledUnitFormat.Decode(stream);
		var module = decoded.Units[0].Descriptor.Modules[0];
		Assert.That(module.Name, Is.EqualTo(graph.Units[0].Descriptor.Modules[0].Name));
		Assert.That(module.Names.IsDefault, Is.EqualTo(missing));
		if (!missing) Assert.That(module.Names, Is.Empty);
		Assert.That(decoded.Instances[0].Bindings, Is.EqualTo(graph.Instances[0].Bindings));
		Assert.That(decoded.Instances[0].Source.Files, Is.EqualTo(graph.Instances[0].Source.Files));
		Assert.That(decoded.Application.Manifest, Is.EqualTo(graph.Application.Manifest));
	}

	private static MemoryStream GraphHeader(Action<BinaryWriter> write)
	{
		using var header = new MemoryStream();
		using (var writer = new BinaryWriter(header, Encoding.UTF8, leaveOpen: true))
			write(writer);
		var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(0x3355534b);
			writer.Write(CompiledUnitFormat.Version);
			var creator = Encoding.UTF8.GetBytes(CompiledUnitFormat.CreatorVersion);
			writer.Write(creator.Length);
			writer.Write(creator);
			writer.Write((int)header.Length);
			writer.Write(header.ToArray());
		}
		stream.Position = 0;
		return stream;
	}

	// A field a graph record gains needs a line in the format's writer and reader; this fails until both have it.
	[Test, Category("Module"), Category("Internal")]
	public void EveryRecordFieldRoundTrips()
	{
		var next = 0;
		var graph = (CompiledUnitGraph)Fill(typeof(CompiledUnitGraph), 0);
		using var stream = new MemoryStream(CompiledUnitFormat.Pack(graph));
		AssertSame(graph, CompiledUnitFormat.Decode(stream), "graph");
		Assert.That(stream.Position, Is.EqualTo(stream.Length));

		// Depth counts enclosing class shapes, the one recursive record.
		object Fill(Type type, int depth)
		{
			if (type == typeof(string)) return "text" + ++next;
			if (type == typeof(int)) return ++next;
			// Alternating values catch two flags read in the wrong order.
			if (type == typeof(bool)) return ++next % 2 == 0;
			if (type == typeof(byte[])) return new byte[] { 1, 2, (byte)++next };
			if (type == typeof(IReadOnlyDictionary<string, byte[]>)) return new Dictionary<string, byte[]> { ["resource" + ++next] = [3, 4] };
			if (type == typeof(IReadOnlyList<IReadOnlyDictionary<string, byte[]>>))
				return new IReadOnlyDictionary<string, byte[]>[] { (IReadOnlyDictionary<string, byte[]>)Fill(typeof(IReadOnlyDictionary<string, byte[]>), depth) };
			if (type.IsArray)
			{
				var array = System.Array.CreateInstance(type.GetElementType()!, 1);
				array.SetValue(Fill(type.GetElementType()!, depth), 0);
				return array;
			}
			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
			{
				// A class nested in a class keeps its lists unset, which ends the recursion and covers unset lists.
				if (depth > 1) return Activator.CreateInstance(type)!;
				var element = type.GetGenericArguments()[0];
				var items = System.Array.CreateInstance(element, 1);
				items.SetValue(Fill(element, depth), 0);
				return typeof(ImmutableCollectionsMarshal).GetMethod(nameof(ImmutableCollectionsMarshal.AsImmutableArray))!
					.MakeGenericMethod(element).Invoke(null, [items])!;
			}
			if (type.Namespace != typeof(CompiledUnitGraph).Namespace)
				throw new NotSupportedException($"Teach this test to fill a {type}.");
			var value = RuntimeHelpers.GetUninitializedObject(type);
			var inner = type == typeof(CompiledClass) ? depth + 1 : depth;
			foreach (var property in Settable(type))
				property.SetValue(value, Fill(property.PropertyType, inner));
			return value;
		}

		static IEnumerable<PropertyInfo> Settable(Type type) =>
			type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.SetMethod is { IsPublic: true });

		static void AssertSame(object expected, object actual, string path)
		{
			if (expected == null || actual == null || expected is string or int or bool or byte)
			{
				Assert.That(actual, Is.EqualTo(expected), path);
				return;
			}
			var type = expected.GetType();
			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>)
				&& (bool)type.GetProperty(nameof(ImmutableArray<int>.IsDefault))!.GetValue(expected)!)
			{
				Assert.That((bool)type.GetProperty(nameof(ImmutableArray<int>.IsDefault))!.GetValue(actual)!, Is.True, path);
				return;
			}
			if (expected is IReadOnlyDictionary<string, byte[]> resources)
			{
				Assert.That(((IReadOnlyDictionary<string, byte[]>)actual).OrderBy(pair => pair.Key),
					Is.EqualTo(resources.OrderBy(pair => pair.Key)), path);
				return;
			}
			if (expected is IEnumerable items)
			{
				var left = items.Cast<object>().ToArray();
				var right = ((IEnumerable)actual).Cast<object>().ToArray();
				Assert.That(right.Length, Is.EqualTo(left.Length), path);
				for (var i = 0; i < left.Length; i++)
					AssertSame(left[i], right[i], $"{path}[{i}]");
				return;
			}
			foreach (var property in Settable(type))
				AssertSame(property.GetValue(expected), property.GetValue(actual), $"{path}.{property.Name}");
		}
	}

	private static string NewRoot() => Path.Combine(Path.GetTempPath(), "ks-unit-graph-" + Guid.NewGuid().ToString("N"));
}
