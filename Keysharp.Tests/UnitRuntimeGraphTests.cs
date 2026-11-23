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
		var added = Compile(main);
		Assert.That(added.CompiledGraph.GetUnit(library.Descriptor.CodeId).CodeImage, Is.EqualTo(library.CodeImage));
	}

	[Test]
	public void CommentsWarningsAndMovingSourceRefreshOnlyMetadata()
	{
		var library = Write("before/Lib.ahk", "Value() => A_LineNumber\n");
		var main = Write("before/main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		var first = Compile(main);
		var before = CompiledUnitFormat.Read(new MemoryStream(Transport(first)));
		File.WriteAllText(library, "; heading\n\n\nValue() => A_LineNumber\n");
		var edited = Compile(main);
		var after = CompiledUnitFormat.Read(new MemoryStream(Transport(edited)));
		Assert.That(edited.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(first.CompiledGraph.EntryUnit.CodeImage));
		var libraryId = first.CompiledGraph.Instances.Single(instance => instance != first.CompiledGraph.EntryInstance).CodeId;
		var beforeSource = before.Instances.Single(instance => instance.CodeId == libraryId).Source;
		var afterSource = after.Instances.Single(instance => instance.CodeId == libraryId).Source;
		Assert.That(afterSource.Sites.Max(site => site.Line), Is.GreaterThan(beforeSource.Sites.Max(site => site.Line)));
		Assert.That(after.GetUnit(libraryId).CodeImage, Is.EqualTo(before.GetUnit(libraryId).CodeImage));
		// A #Warning that appears compiles its module (D16), and the warning is reported.
		File.WriteAllText(library, "; heading\n\n#Warning current warning\nValue() => A_LineNumber\n");
		var warned = Compile(main);
		Assert.That(warned.WarningText, Does.Contain("current warning"));
		File.WriteAllText(library, "; heading\n\n\nValue() => A_LineNumber\n");
		Directory.Move(Path.Combine(directory, "before"), Path.Combine(directory, "elsewhere"));
		var relocated = Compile(Path.Combine(directory, "elsewhere", "main.ahk"));
		var moved = CompiledUnitFormat.Read(new MemoryStream(Transport(relocated)));
		Assert.That(moved.GetUnit(libraryId).CodeImage, Is.EqualTo(before.GetUnit(libraryId).CodeImage), "relocation keeps the code");
		Assert.That(relocated.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(first.CompiledGraph.EntryUnit.CodeImage));
		Assert.That(moved.Instances.SelectMany(instance => instance.Source.Files).Any(file => file.Name.Contains("elsewhere")), Is.True);
	}

	[Test]
	public void RuntimeCarrierKeepsCanonicalImagesAndPresentationButOmitsExports()
	{
		Write("Lib.ahk", "Value(X := 1) => X\nclass Box {\n Method(Arg) => Arg\n}\n");
		var result = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n"));
		var runtime = Transport(result);
		var view = CompiledUnitFormat.Read(new MemoryStream(runtime, writable: false));
		Assert.That(view.Units.Length, Is.EqualTo(result.CompiledGraph.Units.Length));
		foreach (var unit in view.Units)
			AssertTransported(view, result.CompiledGraph, unit.Descriptor.CodeId);
		Assert.That(view.Units.SelectMany(unit => unit.Descriptor.Modules).All(module => module.Names.IsDefault), Is.True);
		Assert.That(view.Instances.SelectMany(instance => instance.Source.Files).Select(file => (file.Name, file.LineFile, file.Text)),
			Is.EqualTo(result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Files).Select(file => (file.Name, file.LineFile, file.Text))));
		Assert.That(view.Instances.SelectMany(instance => instance.Source.Sites), Is.EqualTo(result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Sites)));
		using var forwarded = new MemoryStream();
		CompiledUnitLoader.Snapshot.Read(new MemoryStream(runtime, writable: false)).Write(forwarded);
		Assert.That(forwarded.ToArray(), Is.EqualTo(runtime), "forwarding a validated carrier preserves its compact representation");
		var canonical = CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(result.CompiledGraph));
		Assert.That(canonical.Units.SelectMany(unit => unit.Descriptor.Modules).Any(module => !module.Names.IsEmpty), Is.True);
		using var canonicalStream = new MemoryStream(CompiledUnitFormat.Pack(result.CompiledGraph));
		var executionView = CompiledUnitFormat.Read(canonicalStream, skipInterfaces: true);
		Assert.That(executionView.Units.SelectMany(unit => unit.Descriptor.Modules).All(module => module.Names.IsDefault), Is.True);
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
		CompiledUnitFormat.Write(invalid, view, interfaces: false);
		invalid.Position = 0;
		Assert.That(() => CompiledUnitLoader.Snapshot.Read(invalid), Throws.InstanceOf<InvalidDataException>());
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
		var assembly = snapshot.Load(isCompiled: false);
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
}
