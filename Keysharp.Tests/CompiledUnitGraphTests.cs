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
			Assert.That(descriptor.ModuleTypeNames, Is.EqualTo(Enumerable.Range(0, instance.Source.GroupFiles.Length)
				.Select(index => $"Program+__KSFile_{index}")), name);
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
		try
		{
			var first = Path.Combine(root, "first");
			CopyFixtures(first);
			var main = Path.Combine(first, "main.ahk");
			const string imports = "#Import \"unit_graph_a\" as A\n#Import \"unit_graph_c\" as C\n#Import \"unit_graph_left/Types.ahk\" as T\n";
			File.WriteAllText(main, "#ErrorStdOut\n" + imports + "x := A.BNext()\n");
			var baseline = Units(Compile(main).CompiledGraph);

			// Editing only the main body leaves every library unit unchanged, image bytes included.
			File.WriteAllText(main, "#ErrorStdOut\n" + imports + "x := A.BNext() + C.FromD().Length\ny := 2\n");
			var edited = Units(Compile(main).CompiledGraph);
			AssertLibrariesEqual(baseline, edited, "main body edit");
			Assert.That(edited["main.ahk"].Descriptor.CodeId, Is.Not.EqualTo(baseline["main.ahk"].Descriptor.CodeId));

			// Inline C# and application metadata belong to the root alone.
			File.WriteAllText(main, "#ErrorStdOut\n#App { Description: \"unit graph\" }\n" + imports + "x := A.BNext() + One()\n#CSharp\npublic static object One() => 1L;\n#EndCSharp\n");
			AssertLibrariesEqual(baseline, Units(Compile(main).CompiledGraph), "inline C# and #App in main");

			// Comments, blank lines and an unrelated import order change no unit's code.
			var b = Path.Combine(first, "unit_graph_b.ahk");
			File.WriteAllText(b, "; a comment\n\n" + File.ReadAllText(b).Replace("Count := 0", "Count := 0 ; trailing"));
			File.WriteAllText(main, "; heading\n#ErrorStdOut\n\n" + string.Join("\n", imports.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse()) + "\nx := A.BNext()\n");
			var formatted = Units(Compile(main).CompiledGraph);
			AssertLibrariesEqual(baseline, formatted, "comment, blank line and import order edit");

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
		finally { Directory.Delete(root, true); }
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
		try
		{
			Directory.CreateDirectory(root);
			foreach (var (file, text) in RoleLibrary) File.WriteAllText(Path.Combine(root, file), text);
			var host = Path.Combine(root, "host.ahk");
			const string body = "#Import \"Lib\" { Coin, Value, IsEntry }\n#Import \"Lib:Inner\" { InnerValue }\nclass Cash extends Coin {\n}\n"
				+ "FileAppend(\"host:\" Value() InnerValue() (Cash(1) + 2).Value (IsEntry() ? \"entry\" : \"import\"), \"*\")\n";
			File.WriteAllText(host, Directives + body);
			var standalone = Compile(Path.Combine(root, "Lib.ahk")).CompiledGraph;
			var imported = Compile(host).CompiledGraph;
			// An unrelated module and other application metadata in the host change nothing of Lib's.
			File.WriteAllText(host, Directives + "#App { Title: \"Role host\", Version: \"1.2.3\" }\n#Import \"Other\" as Other\n" + body + "x := Other.Unrelated()\n");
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
			Assert.That(Execute(standalone), Is.EqualTo("startup-lib,auto-lib,"));
			Assert.That(Execute(imported), Is.EqualTo("startup-lib,auto-lib,host:4273import"));

			// Each member of a cycle is a unit whose code is the same whichever member is the application or reached first.
			File.WriteAllText(host, Directives + "#Import \"CycA\" as CycA\nx := CycA.Pair()\n");
			var viaA = Units(Compile(host).CompiledGraph);
			File.WriteAllText(host, Directives + "#Import \"CycB\" as CycB\nx := CycB.Echo()\n");
			var viaB = Units(Compile(host).CompiledGraph);
			foreach (var (role, graph) in new[] { ("entered at A", Compile(Path.Combine(root, "CycA.ahk")).CompiledGraph), ("entered at B", Compile(Path.Combine(root, "CycB.ahk")).CompiledGraph) })
			{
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
		finally { Directory.Delete(root, true); }
	}

	// A unit's code depends only on its own files: not on what the modules lowered before it boxed, nor on whether a
	// base class's file was lowered before a derived class in another file.
	[Test, Category("Module"), Category("Internal")]
	public void LoweringOrderLeavesCodeUnchanged()
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(root);
			File.WriteAllText(Path.Combine(root, "Base.ahk"), Directives + "class Root {\n\tKind() => \"root\"\n}\n");
			File.WriteAllText(Path.Combine(root, "Derived.ahk"), Directives + "#Import \"Base\" { Root }\nlimit := 5\n"
				+ "class Leaf extends Root {\n\tLimit() => limit\n}\nCounter() {\n\tn := 0\n\tBump() => ++n\n\treturn Bump()\n}\n");
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(main, Directives + "#Import \"Base\" as B\n#Import \"Derived\" as D\nx := B.Root().Kind() D.Leaf().Limit() D.Counter()\n");
			var baseFirst = Units(Compile(main).CompiledGraph);
			File.WriteAllText(main, Directives + "#Import \"Derived\" as D\nTwice() {\n\tm := 1\n\tAdd() => m += 1\n\treturn Add()\n}\nx := D.Leaf().Limit() D.Counter() Twice()\n");
			AssertLibrariesEqual(baseFirst, Units(Compile(main).CompiledGraph), "base discovered later, boxed local in main");
		}
		finally { Directory.Delete(root, true); }
	}

	private static string DescriptorJson(CompiledUnit unit) => System.Text.Json.JsonSerializer.Serialize(unit.Descriptor);

	// One artifact is the application when launched and a library when imported, its sources gone in both cases; a host
	// bundling it is an application of its own. Each startup phase runs once, in one script.
	[Test, Category("Module"), Category("Internal")]
	public void ArtifactExecutionAndImport()
	{
		var root = NewRoot();
		try
		{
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

			var host = Path.Combine(root, "H.ahk");
			File.WriteAllText(host, Directives + "#Import \"Lib\" { Value, IsEntry }\nFileAppend(\"host:\" Value() (IsEntry() ? \"entry\" : \"import\") A_Args.Length \",\" A_ScriptName, \"*\")\n");
			var hosted = Compile(host).CompiledGraph;
			Assert.That(hosted.GetUnit(hosted.Instances[0].CodeId).CodeImage, Is.Not.Empty);
			Assert.That(Execute(hosted), Is.EqualTo("startup-lib,auto-lib,host:42import0,H.ahk"), "imported, its phases run once in the host's script");

			var bundle = Path.ChangeExtension(host, ".cks");
			File.WriteAllBytes(bundle, Compile(host, ScriptCompilationOutput.Assembly, root).AssemblyBytes);
			File.Delete(host);
			File.Delete(libArtifact);
			Assert.That(Launch(bundle, "x"), Is.EqualTo("startup-lib,auto-lib,host:42import1,H.cks"), "the bundle carries Lib's pinned graph");
		}
		finally { Directory.Delete(root, true); }
	}

	// Runs an artifact through its bootstrap, as the launcher does.
	private string Launch(string artifact, params string[] args)
	{
		var owner = new ProgramLoadContext().LoadFromStream(new MemoryStream(File.ReadAllBytes(artifact)));
		var previous = (ScriptExecutionState.SourcePath, Console.Out);
		using var output = new StringWriter();
		try
		{
			ScriptExecutionState.SourcePath = artifact;
			Console.SetOut(output);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				var status = StaTask.RunSync(() => CompiledUnitLoader.Execute(CompiledUnitLoader.LoadCompiled(owner, false), args));
#else
				var status = CompiledUnitLoader.Execute(CompiledUnitLoader.LoadCompiled(owner, false), args);
#endif
				Assert.That(status, Is.EqualTo(0), output.ToString());
			});
			return output.ToString();
		}
		finally
		{
			Console.SetOut(previous.Out);
			ScriptExecutionState.SourcePath = previous.SourcePath;
		}
	}

	[Test, Category("Module"), Category("Internal")]
	public void CurrentSourceLocations()
	{
		var root = NewRoot();
		try
		{
			CopyFixtures(root);
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(main, "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#Import \"unit_graph_b\" as B\nFileAppend B.WhereLine() \"|\" B.DefaultLine() \"|\" B.UntilLine() \"|\" B.WhereFile(), \"*\"\n");
			var before = Compile(main);
			var b = Path.Combine(root, "unit_graph_b.ahk");
			File.WriteAllText(b, "; moved down\n\n\n" + File.ReadAllText(b) + "Unused() => UnitGraphUnsetMarker\n");
			var after = Compile(main);
			var library = (Func<IScriptCompilationResult, CompiledUnit>)(result => Units(result.CompiledGraph)["unit_graph_b.ahk"]);
			Assert.That(library(after).Descriptor.CodeId, Is.Not.EqualTo(library(before).Descriptor.CodeId), "a new function is a code change");
			Assert.That(Execute(before.CompiledGraph), Is.EqualTo($"22|24|27|{b}"));
			var output = Execute(after.CompiledGraph);
			Assert.That(output, Does.EndWith($"25|27|30|{b}"));
			// The library's #Warn output names its own file and current line.
			Assert.That(output, Does.Contain($"{b} (36) : ==> Warning:"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void EqualContentInstances()
	{
		var root = NewRoot();
		try
		{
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

			Assert.That(Execute(sharedGraph), Is.EqualTo("1231|12|01"));
			Assert.That(Execute(independentGraph), Is.EqualTo("1231|11|01"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void UnchangedArtifactImages()
	{
		var root = NewRoot();
		try
		{
			CopyFixtures(root);
			var main = Path.Combine(root, "unit-graph.ahk");
			var memory = Compile(main);
			var artifact = Compile(main, ScriptCompilationOutput.Assembly, root);
			using var stream = new MemoryStream(artifact.AssemblyBytes, writable: false);
			var payload = CompiledArtifactReader.Read(stream, "unit graph", artifact.AssemblyBytes.Length, artifact.AssemblyBytes.Length);
			var packed = CompiledUnitFormat.Unpack(payload.Payload);
			Assert.That(packed.Instances.Select(instance => instance.CodeId), Is.EqualTo(artifact.CompiledGraph.Instances.Select(instance => instance.CodeId)));
			// The program's own unit is the assembly carrying the graph; any other keeps its image.
			foreach (var unit in packed.Units.Where(unit => !unit.IsCarrier))
				Assert.That(unit.CodeImage, Is.EqualTo(artifact.CompiledGraph.GetUnit(unit.Descriptor.CodeId).CodeImage));
			Assert.That(packed.Units.Single(unit => unit.IsCarrier).Descriptor.CodeId, Is.EqualTo(artifact.CompiledGraph.EntryUnit.Descriptor.CodeId));
			Assert.That(memory.CompiledGraph.Instances, Has.Length.GreaterThan(packed.Instances.Length), "a run's units are its files");
			Assert.That(packed.Instances.SelectMany(instance => instance.Source.Files).All(file => file.Text == null), Is.True);
		}
		finally { Directory.Delete(root, true); }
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

	// C is a plain library; B imports it, re-exports one of its globals and extends its class, imports U only inside an
	// unused function, declares an operator and module-local hotstring options, and records its own role.
	private static readonly (string File, string Text)[] SealedLibrary =
	[
		("C.ahk", Directives + "#Startup Log(\"startup-c\")\nLog(\"auto-c\")\nCCount := 0\nBump(By := 1) {\n\tglobal CCount\n\tCCount += By\n\treturn CCount\n}\n"
			+ "Log(Text) => FileAppend(Text \",\", \"*\")\nclass Shape {\n\tKind() => \"shape\"\n}\n"),
		("U.ahk", Directives + "#Import \"C\" { Log }\n#Startup Log(\"startup-u\")\nLog(\"auto-u\")\n"),
		("B.ahk", Directives + "#Import \"C\" { Bump, Shape, Log }\n#Import Export \"C\" { CCount as Counted }\n#Import Ks { A_DefaultHotstringCaseSensitive }\n"
			+ "#Startup Log(\"startup-b\")\nLog(\"auto-b\")\nMutable := 10\nGreet(Name, Punct := \"!\") => \"hi \" Name Punct\n"
			+ "class Square extends Shape {\n\tstatic Made := Marker()\n\t__New(Side) => this.Side := Side\n\tArea() => this.Side * this.Side\n}\n"
			+ "class Money {\n\t__New(Value) => this.Value := Value\n\t+(Right) => Money(this.Value + Right)\n}\n"
			+ "Marker() => FileAppend(\"initialized\", A_LineFile \".marker\")\nIsMain() => A_LineFile = A_ScriptFullPath\nNextC() => Bump(2)\n"
			+ "#Import Export \"C\" as CMod\nWhereLine() => Error(\"where\").Line\n"
			+ "Unused() {\n\t#Import \"U\" as U\n\treturn U\n}\n#Hotstring C\nCaseSensitive() => A_DefaultHotstringCaseSensitive\n#DllLoad \"*i ks-missing-library.dll\"\n"
			+ "#Module Inner\nInnerValue() => 7\n"),
	];

	[Test, Category("Module"), Category("Internal")]
	public void SourcelessImport()
	{
		var root = NewRoot();
		try
		{
			var b = WriteSealedLibrary(root);
			var marker = Path.ChangeExtension(b, ".cks") + ".marker";
			// An error raised in the sealed code reports its own line.
			var whereLine = System.Array.IndexOf(SealedLibrary.Single(entry => entry.File == "B.ahk").Text.Split('\n'), "WhereLine() => Error(\"where\").Line") + 1;
			var main = Path.Combine(root, "A.ahk");
			File.WriteAllText(main, Directives + "#Include <assert>\n#Import \"B.cks\" as B\n#Import \"B\" { Greet, Square, Mutable, Counted, NextC, Money, Log }\n"
				+ "#Import \"B.cks:Inner\" { InnerValue }\n"
				+ "#Import Ks { A_DefaultHotstringCaseSensitive }\n#Startup Log(\"startup-a\")\nLog(\"auto-a\")\n"
				+ "class Cube extends Square {\n\tVolume() => this.Area() * this.Side\n}\n"
				+ "AssertEq(Greet(\"x\"), \"hi x!\", A_LineNumber)\nAssertEq(Greet(Punct: \"?\", Name: \"y\"), \"hi y?\", A_LineNumber)\n"
				+ "AssertEq(Cube(2).Volume(), 8, A_LineNumber)\nAssert(Cube(2) is B.Square, A_LineNumber)\nAssertEq(Cube(2).Kind(), \"shape\", A_LineNumber)\n"
				+ "B.Mutable := 5\nAssertEq(Mutable, 5, A_LineNumber)\nNextC()\nAssertEq(Counted, 2, A_LineNumber)\nAssertEq((Money(1) + 2).Value, 3, A_LineNumber)\n"
				+ "Assert(!B.IsMain(), A_LineNumber)\nAssert(B.CaseSensitive(), A_LineNumber)\nAssert(!A_DefaultHotstringCaseSensitive, A_LineNumber)\n"
				+ "AssertEq(B.CMod.Bump(0), 2, A_LineNumber)\nAssertEq(InnerValue(), 7, A_LineNumber)\nAssertEq(B.WhereLine(), " + whereLine + ", A_LineNumber)\n"
				+ "FileAppend(\"pass\", \"*\")\n");
			CopyAssert(root);

			var host = Compile(main);
			// Inspecting and binding the artifact ran none of its code.
			Assert.That(File.Exists(marker), Is.False);
			var pinned = CompiledUnitFormat.Unpack(ArtifactPayload(Path.ChangeExtension(b, ".cks")));
			Assert.That(host.CompiledGraph.Instances.Take(pinned.Instances.Length).Select(instance => instance.CodeId),
				Is.EqualTo(pinned.Instances.Select(instance => instance.CodeId)), "the artifact's graph joins unchanged, dependencies first");
			// The artifact's own unit is its file, carried without the data of its resources (D24).
			foreach (var unit in pinned.Units.Where(unit => !unit.IsCarrier))
				Assert.That(host.CompiledGraph.GetUnit(unit.Descriptor.CodeId).CodeImage, Is.EqualTo(unit.CodeImage));
			Assert.That(host.CompiledGraph.GetUnit(pinned.EntryUnit.Descriptor.CodeId).GapLength, Is.GreaterThan(0));

			var output = Execute(host.CompiledGraph);
			Assert.That(output, Does.Contain("startup-c,startup-u,startup-b,startup-a,auto-c,auto-u,auto-b,auto-a,"), "each phase completes across the graph");
			Assert.That(output, Does.EndWith("pass"));
			Assert.That(File.ReadAllText(marker), Is.EqualTo("initialized"));

			// One file holds the host and the pinned closure, with the library images unchanged.
			var packaged = Compile(main, ScriptCompilationOutput.Assembly, root);
			using var stream = new MemoryStream(packaged.AssemblyBytes, writable: false);
			var bundle = CompiledUnitFormat.Unpack(CompiledArtifactReader.Read(stream, "A", packaged.AssemblyBytes.Length, packaged.AssemblyBytes.Length).Payload);
			foreach (var unit in pinned.Units.Where(unit => !unit.IsCarrier))
				Assert.That(bundle.GetUnit(unit.Descriptor.CodeId).CodeImage, Is.EqualTo(unit.CodeImage));
			Assert.That(bundle.Schedule.AutoExecute, Has.Length.EqualTo(5), "C, U, B, Inner and A");

			// The compiled host is itself importable: its root joins another host without starting another script.
			File.WriteAllBytes(Path.Combine(root, "A.cks"), packaged.AssemblyBytes);
			File.Delete(main);
			var other = Path.Combine(root, "H.ahk");
			File.WriteAllText(other, Directives + "#Import \"A\" { Cube }\n#Import \"C.cks\" as Missing\n");
			Assert.That(Fail(other), Does.Contain("module not found: C.cks"));
			File.WriteAllText(other, Directives + "#Import \"A\" { Cube }\nFileAppend(\"h:\" Cube(3).Volume() \"|\" A_ScriptName, \"*\")\n");
			var hosted = Execute(Compile(other).CompiledGraph);
			Assert.That(hosted, Does.Contain("auto-a,").And.EndWith("pass" + "h:27|H.ahk"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void CompiledModuleBesideSource()
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(root);
			var library = Path.Combine(root, "Lib.ahk");
			var artifact = Path.Combine(root, "Lib.cks");
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(library, Directives + "Value() => 1\n");
			File.WriteAllBytes(artifact, Compile(library, ScriptCompilationOutput.Assembly, root).AssemblyBytes);

			// What the program prints, and for each of its units whether it was compiled here or pinned by a .cks.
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
					// A program's files without inline C# are its one unit (D18). A unit compiled from source is emitted here or taken
					// from the store, which an earlier step's compile of the same file fills.
					string[] expectedOrigins = output == ScriptCompilationOutput.InMemory ? origins : [.. origins.Where(origin => origin != "emitted"), "emitted"];
					Assert.That(report.Images.Select(image => image.Origin == "store" ? "emitted" : image.Origin), Is.EqualTo(expectedOrigins), $"{output}: {imports}");
					Assert.That(report.Instances.Select(instance => instance.Lowered || instance.Reused), Is.EqualTo(expectedOrigins.Select(origin => origin == "emitted")), imports);
					if (output == ScriptCompilationOutput.InMemory)
						Assert.That(Execute(result.CompiledGraph), Is.EqualTo(expected), imports);
				}
			}

			const string byName = "#Import \"Lib\" as Lib\n", bySource = "#Import \"Lib.ahk\" as Lib\n", named = "#Import \"Lib.cks\" as Compiled\n";

			// With source, a .cks beside it is ignored, also one that was just compiled from that very source.
			Check(byName, "Lib.Value()", "1", "emitted", "emitted");
			Check(bySource, "Lib.Value()", "1", "emitted", "emitted");
			Check(named + byName, "Compiled.Value() Lib.Value()", "11", "sealed", "emitted", "emitted");
			File.WriteAllText(library, Directives + "Value() => 2\n");
			Check(byName, "Lib.Value()", "2", "emitted", "emitted");
			// An import that names the .cks uses that file.
			Check(named, "Compiled.Value()", "1", "sealed", "emitted");
			Check(named + byName, "Compiled.Value() Lib.Value()", "12", "sealed", "emitted", "emitted");
			// Without source, an import without an extension uses the .cks, and one that names the source finds nothing.
			File.Delete(library);
			Check(byName, "Lib.Value()", "1", "sealed", "emitted");
			File.WriteAllText(main, Directives + bySource);
			Assert.That(Fail(main), Does.Contain("module not found: Lib.ahk"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void SourceMapRoundTrip()
	{
		var root = NewRoot();
		Directory.CreateDirectory(root);
		try
		{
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
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void ArtifactCyclesAndNames()
	{
		var root = NewRoot();
		try
		{
			CopyFixtures(root);
			var graph = Path.Combine(root, "unit-graph.ahk");
			File.WriteAllBytes(Path.ChangeExtension(graph, ".cks"), Compile(graph, ScriptCompilationOutput.Assembly, root).AssemblyBytes);
			foreach (var file in fixtureFiles) File.Delete(Path.Combine(root, file));
			var host = Path.Combine(root, "host.ahk");
			File.WriteAllText(host, Directives + "#Import \"unit-graph\" as Graph\nFileAppend(\"|host\", \"*\")\n");
			var compiled = Compile(host);
			Assert.That(compiled.CompiledGraph.Instances.Count(instance => instance.Source.Files.Any(file => file.Name.EndsWith("Types.ahk"))), Is.EqualTo(1),
				"the two Types.ahk files are one import cycle");
			Assert.That(Execute(compiled.CompiledGraph), Does.EndWith("pass|host"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void ArtifactImportInstances()
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(root);
			var counter = Path.Combine(root, "Counter.ahk");
			File.WriteAllText(counter, Directives + "Value := 0\nInc() {\n\tglobal Value\n\tstatic Calls := 0\n\tCalls++\n\tValue++\n\treturn Calls\n}\nclass Box {\n}\n");
			File.WriteAllBytes(Path.Combine(root, "Counter.cks"), Compile(counter, ScriptCompilationOutput.Assembly, root).AssemblyBytes);
			File.Copy(Path.Combine(root, "Counter.cks"), Path.Combine(root, "Copy.cks"));
			File.Delete(counter);
			var main = Path.Combine(root, "main.ahk");
			// Two specifiers of one file share its instances; an identical copy is another artifact with state of its own.
			File.WriteAllText(main, Directives + "#Import \"Counter.cks\" as X\n#Import \"Counter\" as Alias\n#Import \"Copy.cks\" as Y\n"
				+ "X.Inc(), Alias.Inc(), Y.Inc()\nFileAppend(X.Value Alias.Value Y.Value \"|\" Alias.Inc() Y.Inc() \"|\" (X.Box == Alias.Box) (X.Box == Y.Box), \"*\")\n");
			var host = Compile(main);
			Assert.That(host.CompiledGraph.Instances, Has.Length.EqualTo(3));
			Assert.That(host.CompiledGraph.Units, Has.Length.EqualTo(2), "equal code is stored once");
			Assert.That(Execute(host.CompiledGraph), Does.EndWith("221|32|10"));
		}
		finally { Directory.Delete(root, true); }
	}

	// A member of a function is the function object's, also where the function's module exports a name of its own that
	// equals it, whether the module is imported from source or from a .cks.
	[Test, Category("Module"), Category("Internal")]
	public void ImportedFunctionMembersAreTheFunctions()
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(root);
			var main = Path.Combine(root, "main.ahk");
			const string library = Directives + "#Import Export AHK { StrUpper as Call }\nF() => \"f\"\nName() => \"lib-name\"\n";
			const string use = "FileAppend(L.F.Name \"|\" L.F.Call(), \"*\")\n";
			File.WriteAllText(Path.Combine(root, "L.ahk"), library);
			File.WriteAllText(main, Directives + "#Import \"L\" as L\n" + use);
			Assert.That(Execute(Compile(main).CompiledGraph), Is.EqualTo("F|f"), "from source");
			WriteArtifacts(root, ("L.ahk", library));
			File.WriteAllText(main, Directives + "#Import \"L.cks\" as L\n" + use);
			Assert.That(Execute(Compile(main).CompiledGraph), Is.EqualTo("F|f"), "from a .cks");
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void SealedImportDiagnostics()
	{
		var root = NewRoot();
		try
		{
			var b = WriteSealedLibrary(root);
			var artifact = Path.ChangeExtension(b, ".cks");
			var main = Path.Combine(root, "main.ahk");
			// A sealed module cannot gain an export its importer names.
			File.WriteAllText(main, Directives + "#Import \"B.cks\" { Greet, NoSuchName }\n");
			Assert.That(Fail(main), Does.Contain("compiled module 'B.cks' has no exported member named 'NoSuchName'"));
			File.WriteAllText(main, Directives + "Use() {\n\t#Import \"B.cks\" { Absent }\n\treturn Absent\n}\n");
			Assert.That(Fail(main), Does.Contain("has no exported member named 'Absent'"));

			// An explicitly selected artifact that cannot be used is reported, never replaced by neighboring source.
			File.WriteAllText(main, Directives + "#Import \"B.cks\" as B\n");
			File.WriteAllBytes(artifact, [.. File.ReadAllBytes(artifact).Take(4096)]);
			Assert.That(Fail(main), Does.Contain("cannot use compiled module 'B.cks'"));
			File.WriteAllText(artifact, "not an artifact");
			Assert.That(Fail(main), Does.Contain("cannot use compiled module 'B.cks'"));
		}
		finally { Directory.Delete(root, true); }
	}

	/// <summary>Writes the sealed library's sources, compiles B.cks beside them and removes the sources it was built from.</summary>
	// Compiles each (file, text) under root to its .cks beside it and deletes its source, as a library delivered compiled.
	private static void WriteArtifacts(string root, params (string File, string Text)[] libraries)
	{
		foreach (var (file, text) in libraries)
		{
			var source = Path.Combine(root, file);
			_ = Directory.CreateDirectory(Path.GetDirectoryName(source));
			File.WriteAllText(source, text);
		}
		foreach (var (file, _) in libraries)
		{
			var source = Path.Combine(root, file);
			File.WriteAllBytes(Path.ChangeExtension(source, ".cks"), Compile(source, ScriptCompilationOutput.Assembly, Path.GetDirectoryName(source)).AssemblyBytes);
		}
		foreach (var (file, _) in libraries) File.Delete(Path.Combine(root, file));
	}

	[Test, Category("Module"), Category("Internal")]
	public void CustomAhkStaysWithItsCompilation()
	{
		var root = NewRoot();
		try
		{
			static string Library(string marker) => Directives + "#Import AHK\nLibDirect() => Marker()\nLibDynamic(Name) => %Name%()\nLibAhk() => AHK\n"
				+ "#Module AHK\nMarker() => \"" + marker + "\"\n";
			WriteArtifacts(root, ("L1.ahk", Library("lib1")), ("L2.ahk", Library("lib2")));
			var host = Path.Combine(root, "H.ahk");
			File.WriteAllText(host, Directives + "#Import AHK\n#Import \"L1.cks\" as L1\n#Import \"L2.cks\" as L2\nHostDirect() => Marker()\nHostDynamic(Name) => %Name%()\n"
				+ "saved := L2.LibAhk()\nFileAppend(HostDirect() \"|\" HostDynamic(\"Marker\") \"|\" L1.LibDirect() \"|\" L1.LibDynamic(\"Marker\")"
				+ " \"|\" L2.LibDirect() \"|\" L2.LibDynamic(\"Marker\") \"|\" AHK.Marker() \"|\" L1.LibAhk().Marker() \"|\" saved.Marker(), \"*\")\n"
				+ "#Module AHK\nMarker() => \"host\"\n");
			// Each compilation's direct and dynamic lookups agree, and a library's AHK object keeps its own owner in the host.
			Assert.That(Execute(Compile(host).CompiledGraph), Is.EqualTo("host|host|lib1|lib1|lib2|lib2|host|lib1|lib2"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void ImportedModulesKeepTheirSourceOwners()
	{
		var root = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(root);
			// B and C form one unit; C's group-level Child is not B's, Parent:Child and Outer:Only are nested only.
			var library = new[]
			{
				("B.ahk", Directives + "#Import \"C\" as C\nValue() => \"file\"\n#Module Parent:Child\nValue() => \"nested\"\n#Module Child\nValue() => \"top\"\n"
					+ "#Module Outer:Only\nValue() => \"only\"\n#Module Deep:Mid:Leaf\nValue() => \"deep\"\n"),
				("C.ahk", Directives + "#Import \"B\" as B\nCValue() => B.Value()\n#Module Child\nValue() => \"c-child\"\n"),
			};
			foreach (var (file, text) in library) File.WriteAllText(Path.Combine(root, file), text);
			var host = Path.Combine(root, "H.ahk");
			string Host(string from) => Directives + $"#Import \"{from}:Child\" {{ Value }}\n#Import \"{from}:Parent:Child\" {{ Value as NestedValue }}\n"
				+ $"#Import \"{from}:Deep:Mid:Leaf\" {{ Value as DeepValue }}\nFileAppend(Value() \"|\" NestedValue() \"|\" DeepValue(), \"*\")\n";
			File.WriteAllText(host, Host("B.ahk"));
			var fromSource = Execute(Compile(host).CompiledGraph);
			File.WriteAllText(host, Directives + "#Import \"B.ahk:Only\" { Value }\n");
			var sourceRejects = Fail(host);

			WriteArtifacts(root, library[0]);
			File.Delete(Path.Combine(root, "C.ahk"));
			File.WriteAllText(host, Host("B.cks"));
			Assert.That(Execute(Compile(host).CompiledGraph), Is.EqualTo(fromSource).And.EqualTo("top|nested|deep"));
			File.WriteAllText(host, Directives + "#Import \"B.cks:Only\" { Value }\n");
			Assert.That(Fail(host), Does.Contain("module not found"), "a nested-only module is not a name of its file");
			Assert.That(sourceRejects, Does.Contain("module not found"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void EmbeddedFilesBelongToTheCompilationThatEmbeddedThem()
	{
		var root = NewRoot();
		try
		{
			static string Library(string name) => Directives + "#App { Files: [\"payload.txt\"] }\n"
				+ $"Install(To, Name := \"payload.txt\") => (FileInstall(Name, To, 1), FileRead(To))\n";
			foreach (var (dir, text) in new[] { ("lib1", "lib1"), ("lib2", "lib2") })
			{
				_ = Directory.CreateDirectory(Path.Combine(root, dir));
				File.WriteAllText(Path.Combine(root, dir, "payload.txt"), text);
			}
			WriteArtifacts(root, (Path.Combine("lib1", "B.ahk"), Library("lib1")), (Path.Combine("lib2", "B.ahk"), Library("lib2")));
			File.WriteAllText(Path.Combine(root, "payload.txt"), "host");
			const string calls = "name := \"payload.txt\"\nFileAppend(L1.Install(A_ScriptDir \"\\o1.txt\", name) \"|\" L2.Install(A_ScriptDir \"\\o2.txt\") \"|\"";
			var first = Path.Combine(root, "First.ahk");
			File.WriteAllText(first, Directives + "#App { Files: [\"payload.txt\"] }\n#Import \"lib1/B.cks\" as L1\n#Import \"lib2/B.cks\" as L2\n"
				+ calls + " (FileInstall(\"payload.txt\", A_ScriptDir \"\\o3.txt\", 1), FileRead(A_ScriptDir \"\\o3.txt\")), \"*\")\n");
			var second = Path.Combine(root, "Second.ahk");
			File.WriteAllText(second, Directives + "#Import \"lib2/B.cks\" as L2\n#Import \"lib1/B.cks\" as L1\n" + calls + ", \"*\")\n");
			Assert.That(Execute(Compile(first).CompiledGraph), Is.EqualTo("lib1|lib2|host"), "each scope, the host's included");
			Assert.That(Execute(Compile(second).CompiledGraph), Is.EqualTo("lib1|lib2|"), "import order and an absent host resource change nothing");

			// One bundle holds every scope; neither the libraries nor any payload file is needed beside it.
			var deployed = Path.Combine(root, "deployed");
			_ = Directory.CreateDirectory(deployed);
			File.WriteAllBytes(Path.Combine(deployed, "First.cks"), Compile(first, ScriptCompilationOutput.Assembly, root).AssemblyBytes);
			foreach (var dir in new[] { "lib1", "lib2" }) Directory.Delete(Path.Combine(root, dir), true);
			File.Delete(Path.Combine(root, "payload.txt"));
			Assert.That(Launch(Path.Combine(deployed, "First.cks")), Is.EqualTo("lib1|lib2|host"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void ImportedPackagesTravelWithTheArtifact()
	{
		var root = NewRoot();
		try
		{
			var lib = Path.Combine(root, "lib");
			OwnedPackageFeed.WritePackage(Path.Combine(root, "feed"), "packaged");
			OwnedPackageFeed.Configure(lib, Path.Combine(root, "feed"), Path.Combine(root, "cache"));
			var library = Path.Combine(lib, "B.ahk");
			File.WriteAllText(library, Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue + "Value() => PackageValue()\n");
			// Built as a user builds it, by the launcher, which deploys the package beside B.cks and leaves no file of the
			// cache mapped in this process.
			var launcher = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp"))
			{
				ArgumentList = { "--compile", library },
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				Environment = { ["KEYSHARP_DAEMON"] = "0" },
			};
			using (var build = System.Diagnostics.Process.Start(launcher))
			{
				var errors = build.StandardError.ReadToEndAsync();
				_ = build.StandardOutput.ReadToEnd();
				Assert.That(build.WaitForExit(120_000), Is.True);
				Assert.That(build.ExitCode, Is.Zero, errors.Result);
			}
			// From here on neither the feed nor the cache the library was built with exists; the host never names the package.
			File.Delete(library);
			Directory.Delete(Path.Combine(root, "feed"), true);
			Directory.Delete(Path.Combine(root, "cache"), true);
			var host = Path.Combine(root, "A.ahk");
			File.WriteAllText(host, Directives + "#Import \"lib/B.cks\" as B\nFileAppend(B.Value(), \"*\")\n");
			var manifest = System.Text.Encoding.UTF8.GetString(Compile(host).CompiledGraph.Application.Resources["Keysharp.Packages.json"]);
			Assert.That(manifest, Does.Contain("Owned.Fixture").And.Not.Contain("cache"), "the dependency's package is the application's, found beside B.cks");

			var deployed = Path.Combine(root, "deployed");
			_ = Directory.CreateDirectory(deployed);
			var bundle = Compile(host, ScriptCompilationOutput.Assembly, deployed);
			File.WriteAllBytes(Path.Combine(deployed, "A.cks"), bundle.AssemblyBytes);
			Assert.That(CompiledScriptDeployment.Copy(() => bundle.SupportFiles, deployed), Is.Null);
			Directory.Delete(lib, true);
			Assert.That(Directory.GetFiles(Path.Combine(deployed, ".keysharp"), "owned-native.dat", SearchOption.AllDirectories), Has.Length.EqualTo(1),
				"the dependency's native asset is deployed with the application");
			Assert.That(Launch(Path.Combine(deployed, "A.cks")), Is.EqualTo("packaged"));
		}
		// The deployed package assembly stays loaded, and so locked, for the life of this process.
		finally { try { Directory.Delete(root, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
	}

	[Test, Category("Module"), Category("Internal")]
	public void ImportedRequirementsAreDeployed()
	{
		var root = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(root);
			var library = ("B.ahk", Directives + "#Import Ks { ValidateScript, RunScript }\n#Import Ks { Clr }\nCheck() => ValidateScript(\"x := 1\")\n"
				+ "Run() => RunScript(\"x := 1\")\nLoad(Name) => Clr.LoadPackage(Name)\n");
			File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
			var host = Path.Combine(root, "A.ahk");
			string[] Deployed(string import)
			{
				File.WriteAllText(host, Directives + $"#Import \"{import}\" as B\nFileAppend(\"done\", \"*\")\n");
				var output = Path.Combine(root, "out-" + Path.GetExtension(import).TrimStart('.'));
				var result = Compile(host, ScriptCompilationOutput.Executable, output);
				Assert.That(CompiledScriptDeployment.Copy(() => result.SupportFiles, output), Is.Null, import);
				Assert.That(result.RequiredComponents, Is.EquivalentTo(new[] { "parser", "compiler" }), import);
				return [.. new[] { "parser", "compiler" }.Where(component => File.Exists(Path.Combine(output, "components", "scripting", component, "component.json")))];
			}
			var fromSource = Deployed("B.ahk");
			WriteArtifacts(root, library);
			var artifact = CompiledUnitFormat.Unpack(ArtifactPayload(Path.Combine(root, "B.cks")));
			Assert.That(artifact.EntryUnit.Descriptor.RequiredComponents, Is.EquivalentTo(new[] { "parser", "compiler" }));
			Assert.That(artifact.EntryUnit.Descriptor.RequiredProviders, Is.EqualTo(new[] { "nuget" }));
			Assert.That(Deployed("B.cks"), Is.EqualTo(fromSource).And.EquivalentTo(new[] { "parser", "compiler" }));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void ImportedOriginsFollowTheDeployment()
	{
		var root = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(Path.Combine(root, "lib"));
			File.WriteAllText(Path.Combine(root, "lib", "inc.ahk"), "IncOrigin() => A_LineFile\n");
			WriteArtifacts(root, (Path.Combine("lib", "B.ahk"), Directives + "#Include \"inc.ahk\"\nGetOrigin() => A_LineFile\nIsMain() => A_LineFile = A_ScriptFullPath\n"
				+ "#DllLoad \"*i %A_LineFile%\\..\\ks-missing-library.dll\"\n"));
			File.Delete(Path.Combine(root, "lib", "inc.ahk"));
			var host = Path.Combine(root, "A.ahk");
			File.WriteAllText(host, Directives + "#Import \"lib/B.cks\" as B\nFileAppend(B.GetOrigin() \"|\" B.IncOrigin() \"|\" B.IsMain(), \"*\")\n");
			var lib = Path.Combine(root, "lib");
			Assert.That(Execute(Compile(host).CompiledGraph), Is.EqualTo($"{lib}\\B.cks|{lib}\\inc.ahk|0".Replace('\\', Path.DirectorySeparatorChar)),
				"a run from source presents the files where they are");

			var bundle = Compile(host, ScriptCompilationOutput.Assembly, root).AssemblyBytes;
			using (var stream = new MemoryStream(bundle, writable: false))
			{
				var graph = CompiledUnitFormat.Unpack(CompiledArtifactReader.Read(stream, "A", bundle.Length, bundle.Length).Payload);
				Assert.That(graph.Instances.SelectMany(instance => instance.Source.Files).Where(file => Path.IsPathRooted(file.LineFile)), Is.Empty,
					"a persisted bundle records no build-machine path");
			}
			var deployed = Path.Combine(root, "deployed");
			_ = Directory.CreateDirectory(deployed);
			File.WriteAllBytes(Path.Combine(deployed, "A.cks"), bundle);
			Directory.Delete(lib, true);
			var origin = Path.Combine(deployed, "lib");
			Assert.That(Launch(Path.Combine(deployed, "A.cks")), Is.EqualTo($"{origin}\\B.cks|{origin}\\inc.ahk|0".Replace('\\', Path.DirectorySeparatorChar)));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void KeywordAndUnicodeNamesBindAsEmitted()
	{
		var root = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(root);
			var library = ("B.ahk", Directives + "Where() => \"w\"\nfrom := \"f\"\nAsync() => from\nGröße() => \"g\"\nclass Select {\n\tstatic Where() => \"s\"\n"
				+ "\tclass Var {\n\t\tstatic Get() => \"v\"\n\t}\n}\n");
			File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
			var host = Path.Combine(root, "H.ahk");
			string Host(string from) => Directives + $"#Import \"{from}\" {{ Where, from, Async, Größe, Select }}\n"
				+ "FileAppend(Where() from Async() Größe() Select.Where() Select.Var.Get(), \"*\")\n";
			File.WriteAllText(host, Host("B.ahk"));
			var fromSource = Execute(Compile(host).CompiledGraph);
			WriteArtifacts(root, library);
			File.WriteAllText(host, Host("B.cks"));
			Assert.That(Execute(Compile(host).CompiledGraph), Is.EqualTo(fromSource).And.EqualTo("wffgsv"));
			// The interface names the members the image declares.
			var unit = CompiledUnitFormat.Unpack(ArtifactPayload(Path.Combine(root, "B.cks"))).EntryUnit;
			var members = unit.Descriptor.Modules.SelectMany(module => module.Names).Select(name => name.Target.Script?.MemberName).Where(member => member != null).ToArray();
			Assert.That(members, Has.None.StartsWith("@"));
			Assert.That(members, Does.Contain("where").And.Contain("from"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void InlineShapesBindFromPinnedMetadata()
	{
		var root = NewRoot();
		var marker = Path.Combine(root, "initialized.txt");
		try
		{
			_ = Directory.CreateDirectory(root);
			// The inline classes derive from Object so they can be constructed; one deriving from Any has no Call, as in AutoHotkey.
			var library = ("Lib.ahk", "#NoTrayIcon\nclass Shape {\n\t__New(Width) => this.Width := Width\n\t#CSharp\n\tpublic class Inner : Keysharp.Builtins.KeysharpObject { }\n\t#EndCSharp\n}\n"
				+ "#CSharp\npublic static object Area(object Width, object Height = null) => Width;\n"
				+ "public static object Spread(object First, params object[] Rest) => First;\n"
				+ "public static readonly object Initialized = Mark();\n"
				+ $"private static object Mark() {{ System.IO.File.WriteAllText(@\"{marker}\", \"ran\"); return 1L; }}\n"
				+ "public class Native : Keysharp.Builtins.KeysharpObject\n{\n\tpublic class Nested : Native { }\n}\n#EndCSharp\n");
			File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
			var host = Path.Combine(root, "H.ahk");
			string Host(string from) => Directives + $"#Import \"{from}\" {{ Shape, Native, Area, Spread }}\n"
				+ "class Sub extends Shape.Inner {\n}\nclass Leaf extends Native.Nested {\n}\n"
				+ "UnusedArea() => Area(Wdth: 1)\nUnusedShape() => Shape(Wdth: 1)\nUnusedSpread() => Spread(First: 1, Other: 2)\n"
				+ "FileAppend(Type(Sub()) \"|\" Type(Leaf()) \"|\" HasBase(Sub(), Shape.Inner.Prototype) \"|\" HasBase(Leaf(), Native.Prototype) \"|\" Area(Height: 3, Width: 2), \"*\")\n";
			File.WriteAllText(host, Host("Lib.ahk"));
			var fromSource = Execute(Compile(host).CompiledGraph);
			File.Delete(marker);
			WriteArtifacts(root, library);

			File.WriteAllText(host, Host("Lib.cks"));
			var binary = Compile(host);
			Assert.That(File.Exists(marker), Is.False, "binding read metadata and ran nothing");
			Assert.That(Execute(binary.CompiledGraph), Is.EqualTo(fromSource));
			Assert.That(fromSource, Does.EndWith("Sub|Leaf|1|1|2"));
			Assert.That(System.Text.RegularExpressions.Regex.Matches(fromSource, "Warning:").Count, Is.EqualTo(2), "Area and Shape warn; Spread is variadic");
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module"), Category("Internal")]
	public void CompiledCallablesKeepNamedArgumentWarnings()
	{
		var root = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(root);
			var library = ("B.ahk", Directives + "F(Good) => Good\nclass Box {\n\t__New(Good) => this.Value := Good\n}\nOpt(A, B?, &C := 0) => A\n");
			File.WriteAllText(Path.Combine(root, library.Item1), library.Item2);
			var host = Path.Combine(root, "H.ahk");
			string Host(string from) => Directives + $"#Import \"{from}\" {{ F, Box, Opt }}\nUnused() => F(Bad: 1)\nOther() => Box(Bad: 1)\n"
				+ "Fine() => Opt(1, b: 2) Opt(A: 1) F(good: 1)\nFileAppend(\"ran\", \"*\")\n";
			File.WriteAllText(host, Host("B.ahk"));
			var fromSource = Execute(Compile(host).CompiledGraph);
			WriteArtifacts(root, library);
			File.WriteAllText(host, Host("B.cks"));
			Assert.That(Execute(Compile(host).CompiledGraph), Is.EqualTo(fromSource));
			var lines = Host("B.cks").Split('\n');
			int Line(string text) => System.Array.FindIndex(lines, line => line.StartsWith(text, StringComparison.Ordinal)) + 1;
			Assert.That(fromSource, Does.Contain($"({Line("Unused()")}) : ==> Warning:").And.Contain($"({Line("Other()")}) : ==> Warning:"));
			Assert.That(System.Text.RegularExpressions.Regex.Matches(fromSource, "Warning:").Count, Is.EqualTo(2));
		}
		finally { Directory.Delete(root, true); }
	}

	private static string WriteSealedLibrary(string root)
	{
		Directory.CreateDirectory(root);
		foreach (var (file, text) in SealedLibrary) File.WriteAllText(Path.Combine(root, file), text);
		var b = Path.Combine(root, "B.ahk");
		File.WriteAllBytes(Path.ChangeExtension(b, ".cks"), Compile(b, ScriptCompilationOutput.Assembly, root).AssemblyBytes);
		foreach (var (file, _) in SealedLibrary) File.Delete(Path.Combine(root, file));
		return b;
	}

	private static byte[] ArtifactPayload(string file) => CompiledArtifactReader.Read(file, 64 << 20, 64 << 20).Payload;

	private void CopyAssert(string destination)
	{
		_ = Directory.CreateDirectory(Path.Combine(destination, "Lib"));
		File.Copy(Path.Combine(path, "Lib", "assert.ahk"), Path.Combine(destination, "Lib", "assert.ahk"));
	}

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

	private static void AssertLibrariesEqual(Dictionary<string, CompiledUnit> expected, Dictionary<string, CompiledUnit> actual, string change)
	{
		Assert.That(actual.Keys, Is.EquivalentTo(expected.Keys), change);
		foreach (var (name, unit) in expected.Where(entry => entry.Key != "main.ahk"))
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

	[TestCase(false), TestCase(true), Category("Module"), Category("Internal")]
	public void OversizedGraphListsAreRejectedBeforeTheirEntries(bool instances)
	{
		const int count = 4097;
		using var stream = GraphHeader(header =>
		{
			header.Write(false);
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
			header.Write(false);
			header.Write(1);
			header.Write(true);
			header.Write(2);
			header.Write(new byte[] { 0xC3, 0x28 });
		});
		Assert.That(() => CompiledUnitFormat.Decode(stream),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("UTF-8"));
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
