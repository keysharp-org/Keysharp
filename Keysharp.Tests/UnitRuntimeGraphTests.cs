using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Keysharp.Compilation;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Module")]
public class UnitRuntimeGraphTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";
	private string directory;

	[SetUp]
	public void CreateRuntimeFixture()
	{
		directory = Path.Combine(Path.GetTempPath(), "ks-runtime-graph-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
	}

	[TearDown]
	public void RemoveRuntimeFixture()
	{
		Directory.Delete(directory, recursive: true);
	}

	[Test]
	public void MainEditsKeepCanonicalDependencyImages()
	{
		Write("Lib.ahk", "Value() => 42\n");
		var main = Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		var first = Compile(main);
		var library = first.CompiledGraph.Units.Single(unit => unit.Descriptor.CodeId != first.CompiledGraph.EntryInstance.CodeId);
		File.AppendAllText(main, "y := 2\n");
		UseNewStore();
		var edited = Compile(main);
		Assert.That(edited.CompiledGraph.GetUnit(library.Descriptor.CodeId).CodeImage, Is.EqualTo(library.CodeImage));
		var bytes = Transport(edited);
		Assert.That(Transport(edited), Is.EqualTo(bytes), "transport does not bind or rewrite images");
	}

	[Test]
	public void UnrelatedImportsKeepCanonicalDependencyImages()
	{
		Write("Lib.ahk", "Value() => 42\n");
		Write("Other.ahk", "Other() => 7\n");
		var main = Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		var first = Compile(main);
		var library = first.CompiledGraph.Units.Single(unit => unit.Descriptor.CodeId != first.CompiledGraph.EntryInstance.CodeId);
		File.WriteAllText(main, Directives + "#Import \"Other.ahk\" as Other\n#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		UseNewStore();
		var added = Compile(main);
		Assert.That(added.CompiledGraph.GetUnit(library.Descriptor.CodeId).CodeImage, Is.EqualTo(library.CodeImage));
	}

	[Test]
	public void FormattingAndMovingSourceRefreshOnlyMetadata()
	{
		var library = Write("before/Lib.ahk", "Value() => A_LineNumber\n");
		var main = Write("before/main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		var first = Compile(main);
		var before = CompiledUnitFormat.Read(new MemoryStream(Transport(first)));
		File.WriteAllText(library, "; heading\n\n\nValue() => A_LineNumber\n");
		UseNewStore();
		var edited = Compile(main);
		var after = CompiledUnitFormat.Read(new MemoryStream(Transport(edited)));
		Assert.That(edited.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(first.CompiledGraph.EntryUnit.CodeImage));
		var libraryId = first.CompiledGraph.Instances.Single(instance => instance != first.CompiledGraph.EntryInstance).CodeId;
		var editedId = edited.CompiledGraph.Instances.Single(instance => instance != edited.CompiledGraph.EntryInstance).CodeId;
		Assert.That(editedId, Is.EqualTo(libraryId), "formatting keeps the code");
		Assert.That(after.GetUnit(editedId).CodeImage, Is.EqualTo(before.GetUnit(libraryId).CodeImage));
		var beforeSource = before.Instances.Single(instance => instance.CodeId == libraryId).Source;
		var afterSource = after.Instances.Single(instance => instance.CodeId == editedId).Source;
		Assert.That(afterSource.Sites.Max(site => site.Line), Is.GreaterThan(beforeSource.Sites.Max(site => site.Line)));
		// A #Warning that appears compiles its module (D16), and the warning is reported.
		File.WriteAllText(library, "; heading\n\n#Warning current warning\nValue() => A_LineNumber\n");
		var warned = Compile(main);
		Assert.That(warned.WarningText, Does.Contain("current warning"));
		Assert.That(warned.CompiledGraph.Instances.Single(instance => instance != warned.CompiledGraph.EntryInstance).CodeId, Is.Not.EqualTo(libraryId));
		File.WriteAllText(library, "; heading\n\n\nValue() => A_LineNumber\n");
		Directory.Move(Path.Combine(directory, "before"), Path.Combine(directory, "elsewhere"));
		UseNewStore();
		var relocated = Compile(Path.Combine(directory, "elsewhere", "main.ahk"));
		var moved = CompiledUnitFormat.Read(new MemoryStream(Transport(relocated)));
		Assert.That(moved.GetUnit(editedId).CodeImage, Is.EqualTo(after.GetUnit(editedId).CodeImage), "relocation keeps the code");
		Assert.That(relocated.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(first.CompiledGraph.EntryUnit.CodeImage));
		Assert.That(moved.Instances.SelectMany(instance => instance.Source.Files).Any(file => file.Name.Contains("elsewhere")), Is.True);
	}

	[Test]
	public void SharedIncludesResolveToOneDebuggerFile()
	{
		var common = Write("common.ahk", "Shared() => 42\n");
		Write("Lib.ahk", Directives + "#Include common.ahk\n");
		var main = Write("main.ahk", Directives + "#Include common.ahk\n#Import \"Lib.ahk\" as Lib\nx := Shared() + Lib.Shared()\n");
		var compiled = Compile(main);
		var assembly = CompiledUnitLoader.Load(compiled.CompiledGraph, isCompiled: false);
		var units = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(assembly));
		var copies = units.LoadedInstances.Where(instance => instance.Source.Files.Any(file => file.Name == common)).ToArray();
		Assert.That(copies, Has.Length.GreaterThanOrEqualTo(2), "the include occurs in independent instances");
		int[] Locations(IEnumerable<ScriptUnits.Instance> instances) => [.. instances.SelectMany(instance => instance.Source.Sites.Select((site, index) => (site, index))
			.Where(entry => entry.index > 0 && instance.Source.Files[entry.site.FileIndex].Name == common)
			.Select(entry => instance.SiteBase + entry.index))];
		var locations = Locations(copies);
		Assert.That(locations, Has.Length.GreaterThanOrEqualTo(2), "each include copy has code sites");
		Assert.That(locations.Select(location => units.Resolve(location).FileIndex).Distinct().Count(), Is.EqualTo(copies.Length));
		Assert.That(locations.Select(location => units.CanonicalFileIndex(units.Resolve(location).FileIndex)).Distinct().Count(), Is.EqualTo(1));
		Assert.That(locations.Select(location => units.Resolve(location).File).Distinct(), Is.EqualTo(new[] { common }));

		using var host = new Script(units.EntryProgram) { ErrorStdOut = true };
		File.WriteAllText(common, "Shared() => 43\n");
		Write("New.ahk", Directives + "#Include common.ahk\n");
		var imported = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			IncludeDirectory = directory,
			Import = new ScriptImportRequest { ModuleName = "New", Importer = main, ScriptPath = main, Host = compiled.CompiledGraph },
		});
		Assert.That(imported.Success, Is.True, imported.ErrorText);
		var added = CompiledUnitLoader.LoadImport(units, imported.CompiledGraph, out var error, out _);
		Assert.That(added, Is.Not.Null, error);
		var current = Locations(added.Instances).First();
		Assert.That(units.CanonicalFileIndex(units.Resolve(current).FileIndex), Is.EqualTo(units.CanonicalFileIndex(units.Resolve(locations[0]).FileIndex)));
		Assert.That(units.GetSourceLines(locations[0]), Does.Contain("Shared() => 42"));
		Assert.That(units.GetSourceLines(current), Does.Contain("Shared() => 43"));
	}

	[Test]
	public void RuntimeCarrierKeepsCanonicalImagesPresentationAndExports()
	{
		Write("Lib.ahk", "Value(X := 1) => X\nclass Box {\n Method(Arg) => Arg\n}\n");
		var result = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n"));
		var runtime = Transport(result);
		var view = CompiledUnitFormat.Read(new MemoryStream(runtime, writable: false));
		Assert.That(view.Units.Length, Is.EqualTo(result.CompiledGraph.Units.Length));
		foreach (var unit in view.Units)
			AssertTransported(view, result.CompiledGraph, unit.Descriptor.CodeId);
		Assert.That(view.Units.SelectMany(unit => unit.Descriptor.Modules).All(module => !module.Names.IsDefault), Is.True);
		Assert.That(view.Units.SelectMany(unit => unit.Descriptor.Modules).SelectMany(module => module.Names).Select(name => name.Name),
			Is.EqualTo(result.CompiledGraph.Units.SelectMany(unit => unit.Descriptor.Modules).SelectMany(module => module.Names).Select(name => name.Name)));
		Assert.That(view.Instances.SelectMany(instance => instance.Source.Files).Select(file => (file.Name, file.LineFile, file.LookupPath, file.Text)),
			Is.EqualTo(result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Files).Select(file => (file.Name, file.LineFile, file.LookupPath, file.Text))));
		Assert.That(view.Instances.SelectMany(instance => instance.Source.Sites), Is.EqualTo(result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Sites)));
		using var forwarded = new MemoryStream();
		CompiledUnitLoader.Snapshot.Read(new MemoryStream(runtime, writable: false)).Write(forwarded);
		Assert.That(forwarded.ToArray(), Is.EqualTo(runtime), "forwarding a validated carrier preserves its complete representation");
		Assert.That(CompiledUnitFormat.Pack(view), Is.EqualTo(CompiledUnitFormat.Pack(result.CompiledGraph)), "callable and class interfaces round-trip with the running program");
	}

	[Test]
	public void DynamicModuleImportsUseCompiledInterfaces()
	{
		Write("Lib.ahk", Directives + "Value := 1\nRead() => Value\nclass Box {\n}\n");
		var main = Write("main.ahk", Directives + """
			#Import "Lib.ahk" as Library
			#Import "Lib.ahk" { Value as Alias, Read as Callback, Box, * }
			#Import Ks { A_ProcessArch as Architecture, Cosh as Hyperbolic }
			#Import __Main as Main
			Check(Main)
			FileAppend("pass", "*")
			Check(Current) {
			    if Current.Alias != 1 || Current.Value != 1 || Current.Callback() != 1
			        throw Error("Imported values did not resolve from their compiled bindings")
			    if Current.Box != Library.Box || Current.Library != Library || Current.Architecture != Architecture || Current.Hyperbolic(0) != 1
			        throw Error("Imported owners did not retain their classes, aliases or builtins")
			    Current.Alias := 2
			    if Library.Value != 2
			        throw Error("An imported alias did not write to its source variable")
			}
			""");
		Assert.That(Execute(Transport(Compile(main))), Is.EqualTo("pass"));
	}

	[TestCase(false), TestCase(true)]
	public void InvalidReopenedModuleTargetIsRejectedBeforeLoading(bool missingSlot)
	{
		Write("Lib.ahk", "Value() => 42\n");
		var graph = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n")).CompiledGraph;
		var unit = graph.EntryUnit;
		var dependency = graph.GetUnit(graph.Instances[graph.EntryInstance.Bindings[0]].CodeId).Descriptor.Modules[0].Address;
		var extended = dependency with
		{
			UnitSlot = 0,
			ModuleSlot = missingSlot ? int.MaxValue : dependency.ModuleSlot,
			TypeName = missingSlot ? dependency.TypeName : dependency.TypeName + ".Missing",
		};
		var descriptor = unit.Descriptor with { Modules = unit.Descriptor.Modules.SetItem(0, unit.Descriptor.Modules[0] with { Extends = extended }) };
		var forged = graph with { Units = graph.Units.Select(candidate => candidate == unit ? unit with { Descriptor = descriptor } : candidate).ToArray() };
		Assert.That(() => CompiledUnitFormat.Validate(forged), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("reopens a module"));
	}

	[Test]
	public void ImpossibleDependencySlotCountIsRejected()
	{
		var unit = Compile(Write("main.ahk", Directives + "x := 1\n")).CompiledGraph.EntryUnit;
		unit = unit with { Descriptor = unit.Descriptor with { SlotCount = int.MaxValue } };
		Assert.That(() => CompiledUnitFormat.Validate(unit), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("descriptor"));
	}

	[Test]
	public void ReopenedModuleCyclesAreRejected()
	{
		Write("Lib.ahk", "Value() => 42\n");
		var graph = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n")).CompiledGraph;
		var entry = graph.Schedule.Entry.InstanceIndex;
		var library = graph.EntryInstance.Bindings[0];
		var rootUnit = graph.EntryUnit;
		var libraryUnit = graph.GetUnit(graph.Instances[library].CodeId);
		var rootModule = rootUnit.Descriptor.Modules[0];
		var libraryModule = libraryUnit.Descriptor.Modules[0];
		var instances = graph.Instances.ToArray();
		instances[library] = instances[library] with { Bindings = [entry] };
		libraryUnit = libraryUnit with { Descriptor = libraryUnit.Descriptor with { SlotCount = 1 } };
		graph = graph with
		{
			Instances = instances,
			Units = [.. graph.Units.Select(unit => unit.Descriptor.CodeId == libraryUnit.Descriptor.CodeId ? libraryUnit : unit)],
		};
		Assert.That(() => CompiledUnitFormat.Validate(graph), Throws.Nothing, "ordinary import cycles remain valid");
		libraryUnit = libraryUnit with { Descriptor = libraryUnit.Descriptor with
		{
			Modules = libraryUnit.Descriptor.Modules.SetItem(0, libraryModule with { Extends = rootModule.Address with { UnitSlot = 0 } }),
		} };
		graph = graph with { Units = [.. graph.Units.Select(unit => unit.Descriptor.CodeId == libraryUnit.Descriptor.CodeId ? libraryUnit : unit)] };
		Assert.That(() => CompiledUnitFormat.Validate(graph), Throws.Nothing, "a one-way reopening has a canonical owner");
		rootUnit = rootUnit with { Descriptor = rootUnit.Descriptor with
		{
			Modules = rootUnit.Descriptor.Modules.SetItem(0, rootModule with { Extends = libraryModule.Address with { UnitSlot = 0 } }),
		} };
		graph = graph with { Units = [.. graph.Units.Select(unit => unit.Descriptor.CodeId == rootUnit.Descriptor.CodeId ? rootUnit : unit)] };
		Assert.That(() => CompiledUnitFormat.Validate(graph), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("reopens modules in a cycle"));
	}

	[Test]
	public void OutputStreamsCannotModifyCachedImageArrays()
	{
		var result = Compile(Write("main.ahk", Directives + "x := 1\n"));
		var before = result.CompiledGraph.EntryUnit.CodeImage.ToArray();
		using (var stream = new MutatingStream()) result.WriteRuntimeGraph(stream);
		Assert.That(result.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(before));
		Assert.That(() => CompiledUnitLoader.Snapshot.Read(new MemoryStream(Transport(result))), Throws.Nothing);
	}

	private sealed class MutatingStream : Stream
	{
		public override bool CanRead => false;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => 0;
		public override long Position { get => 0; set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override void Write(byte[] buffer, int offset, int count) => buffer.AsSpan(offset, count).Clear();
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
	}

	[Test]
	public void RuntimeCarrierValidation()
	{
		var result = Compile(Write("main.ahk", Directives + "x := 1\n"));
		var view = CompiledUnitFormat.Read(new MemoryStream(Transport(result)));
		var original = view.Instances[0];
		view.Instances[0] = original with { Source = original.Source with { CodeId = new string('A', 64) } };
		using var invalid = new MemoryStream();
		CompiledUnitFormat.Write(invalid, view);
		invalid.Position = 0;
		Assert.That(() => CompiledUnitLoader.Snapshot.Read(invalid), Throws.InstanceOf<InvalidDataException>());
	}

	// A run reads its modules' export names only when Module.Import first binds against them: a graph read without them
	// writes the bytes it was read from, and a damaged block fails that import as an error the script can catch, while the
	// launch and the rest of the run go on.
	[Test]
	public void ExportNamesAreReadAtTheFirstImport()
	{
		Write("Lib.ahk", "Value() => 42\n");
		var main = Write("main.ahk", Directives + "FileAppend(\"start`n\", \"*\")\ntry {\n FileAppend(Module.Import(\"Lib.ahk\").Value() \"`n\", \"*\")\n} catch Error as e {\n"
			+ " FileAppend(e.Message \"`n\", \"*\")\n}\n");
		var bytes = Transport(Compile(main));
		Assert.That(CompiledUnitFormat.Pack(CompiledUnitFormat.Read(new MemoryStream(bytes), skipInterfaces: true)), Is.EqualTo(bytes));
		Assert.That(Execute(bytes).ReplaceLineEndings("\n"), Is.EqualTo("start\n42\n"));
		// The names block follows the creator's version and the header block, each a length and its bytes.
		var names = 8 + 4 + BitConverter.ToInt32(bytes, 8);
		names += 4 + BitConverter.ToInt32(bytes, names) + 4;
		var damaged = (byte[])bytes.Clone();
		BitConverter.TryWriteBytes(damaged.AsSpan(names), int.MaxValue);
		Assert.That(Execute(damaged).ReplaceLineEndings("\n"),
			Is.EqualTo("start\nModule.Import: Invalid compiled-graph length.\n"));
	}

	[Test]
	public void EqualContentCopiesTransportOneImageAndKeepTheirStateAndTypes()
	{
		const string counter = "Count := 0\nNext() {\nglobal Count\nreturn ++Count\n}\nclass Box {\n}\n";
		Write("Left/Counter.ahk", counter);
		Write("Right/Counter.ahk", counter);
		var main = Write("main.ahk", Directives + "#Import \"Left/Counter.ahk\" as Left\n#Import \"Left/./Counter.ahk\" as Alias\n#Import \"Right/Counter.ahk\" as Right\n"
			+ "FileAppend((Left.Next() = 1 && Alias.Next() = 2 && Right.Next() = 1 && Left.Box != Right.Box && Left = Alias) ? \"PASS\" : \"FAIL\", \"*\")\n");
		var result = Compile(main);
		var bytes = Transport(result);
		var view = CompiledUnitFormat.Read(new MemoryStream(bytes));
		var copies = view.Instances.GroupBy(instance => instance.CodeId).Single(group => group.Count() == 2);
		Assert.That(view.Units.Count(unit => unit.Descriptor.CodeId == copies.Key), Is.EqualTo(1));
		AssertTransported(view, result.CompiledGraph, copies.Key);
		Assert.That(Execute(bytes), Is.EqualTo("PASS"));
		Assert.That(Execute(Transport(Compile(main))), Is.EqualTo("PASS"), "a repeated execution gets fresh state from equal canonical bytes");
	}

	[Test]
	public void UnchangedImporterLoadsBodyEditWithStableAssemblyName()
	{
		var library = Write("Lib.ahk", Directives + "Value() => 11\n");
		var main = Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nFileAppend(Lib.Value(), \"*\")\n");
		var first = Compile(main);
		var original = first.CompiledGraph.Units.Single(unit => unit.Descriptor.CodeId != first.CompiledGraph.EntryInstance.CodeId);
		Assert.That(Execute(Transport(first)), Is.EqualTo("11"));
		File.WriteAllText(library, Directives + "Value() => 29\n");
		var edited = Compile(main);
		var replacement = edited.CompiledGraph.Units.Single(unit => unit.Descriptor.CodeId != edited.CompiledGraph.EntryInstance.CodeId);
		Assert.Multiple(() =>
		{
			Assert.That(edited.CompiledGraph.EntryUnit.Descriptor.CodeId, Is.EqualTo(first.CompiledGraph.EntryUnit.Descriptor.CodeId));
			Assert.That(edited.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(first.CompiledGraph.EntryUnit.CodeImage));
			Assert.That(replacement.Descriptor.CodeId, Is.Not.EqualTo(original.Descriptor.CodeId));
			Assert.That(edited.CompiledGraph.Units.Any(unit => unit.Descriptor.CodeId == original.Descriptor.CodeId), Is.False);
		});
		Assert.That(Execute(Transport(edited)), Is.EqualTo("29"));
	}

	[Test]
	public void SameInterfaceImplementationsKeepSelectedBehaviorAndIndependentState()
	{
		const string counter = "Count := 0\nValue() => VALUE\nNext() {\nglobal Count\nreturn ++Count\n}\nclass Box {\n}\n";
		Write("Left/Counter.ahk", Directives + counter.Replace("VALUE", "11"));
		Write("Right/Counter.ahk", Directives + counter.Replace("VALUE", "29"));
		var main = Write("main.ahk", Directives + "#Import \"Left/Counter.ahk\" as Left\n#Import \"Left/./Counter.ahk\" as Alias\n#Import \"Right/Counter.ahk\" as Right\n"
			+ "FileAppend((Left.Value() = 11 && Alias.Value() = 11 && Right.Value() = 29 && Left.Next() = 1 && Alias.Next() = 2 && Right.Next() = 1 && Left.Box != Right.Box && Left = Alias) ? \"PASS\" : \"FAIL\", \"*\")\n");
		var result = Compile(main);
		var graph = result.CompiledGraph;
		var libraries = graph.Units.Where(unit => unit.Descriptor.CodeId != graph.EntryInstance.CodeId).ToArray();
		Assert.That(libraries, Has.Length.EqualTo(2));
		Assert.That(graph.Instances, Has.Length.EqualTo(3));
		Assert.Multiple(() =>
		{
			Assert.That(libraries.Select(unit => unit.Descriptor.CodeId).Distinct().Count(), Is.EqualTo(2));
			Assert.That(libraries[0].CodeImage, Is.Not.EqualTo(libraries[1].CodeImage));
			Assert.That(ImageIdentity(libraries[0]).Mvid, Is.Not.EqualTo(ImageIdentity(libraries[1]).Mvid));
		});
		var bytes = Transport(result);
		var view = CompiledUnitFormat.Read(new MemoryStream(bytes));
		foreach (var library in libraries)
			AssertTransported(view, graph, library.Descriptor.CodeId);
		Assert.That(Execute(bytes), Is.EqualTo("PASS"));
		Assert.That(Execute(Transport(Compile(main))), Is.EqualTo("PASS"), "both selected implementations load with fresh state again");
	}

	// A run's graph carries a unit's code once: a unit that loads from a merged image comes without its own (D18).
	private static void AssertTransported(CompiledUnitGraph view, CompiledUnitGraph original, string codeId)
	{
		var unit = view.GetUnit(codeId);
		if (!unit.InMergedImage)
		{
			Assert.That(unit.CodeImage, Is.EqualTo(original.GetUnit(codeId).CodeImage));
			return;
		}
		Assert.That(unit.CodeImage, Is.Empty);
		var held = view.Instances.Select((instance, index) => (instance, index)).Where(entry => entry.instance.CodeId == codeId).Select(entry => entry.index);
		Assert.That(held.All(index => view.Merged.Any(image => image.Instances.Contains(index))), Is.True);
		Assert.That(view.Merged.Select(image => image.CodeImage), Is.EqualTo(original.Merged.Select(image => image.CodeImage)));
	}

	private string Write(string relative, string text)
	{
		var file = Path.Combine(directory, relative);
		Directory.CreateDirectory(Path.GetDirectoryName(file));
		File.WriteAllText(file, text);
		return file;
	}

	private static IScriptCompilationResult Compile(string file)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = file, Output = ScriptCompilationOutput.InMemory });
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result;
	}

	private static byte[] Transport(IScriptCompilationResult result)
	{
		using var stream = new MemoryStream();
		result.WriteRuntimeGraph(stream);
		return stream.ToArray();
	}

	private static (string Name, Guid Mvid) ImageIdentity(CompiledUnit unit)
	{
		using var pe = new PEReader(new MemoryStream(unit.CodeImage, writable: false));
		var metadata = pe.GetMetadataReader();
		return (metadata.GetString(metadata.GetAssemblyDefinition().Name), metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
	}

	private string Execute(byte[] bytes)
	{
		var snapshot = CompiledUnitLoader.Snapshot.Read(new MemoryStream(bytes));
		return RunAssembly(snapshot.Load(isCompiled: false));
	}
}
