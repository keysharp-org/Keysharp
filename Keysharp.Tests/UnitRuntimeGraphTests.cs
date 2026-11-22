using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Keysharp.Compilation;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Module")]
public class UnitRuntimeGraphTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n";
	private string directory;

	[SetUp]
	public void CreateRuntimeFixture()
	{
		directory = Path.Combine(Path.GetTempPath(), "ks-runtime-graph-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		UnitCodeCache.Clear();
	}

	[TearDown]
	public void RemoveRuntimeFixture()
	{
		UnitCodeCache.Clear();
		Directory.Delete(directory, recursive: true);
	}

	[Test]
	public void MainEditsReuseCanonicalDependencyImages()
	{
		Write("Lib.ahk", "Value() => 42\n");
		var main = Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		var first = Compile(main);
		var library = first.CompiledGraph.Units.Single(unit => unit.Descriptor.CodeId != first.CompiledGraph.EntryInstance.CodeId);
		File.AppendAllText(main, "y := 2\n");
		var edited = Compile(main);
		Assert.That(edited.CompiledGraph.GetUnit(library.Descriptor.CodeId).CodeImage, Is.EqualTo(library.CodeImage));
		Assert.That(edited.UnitReuseReport.Images.Single(image => image.CodeId == library.Descriptor.CodeId).Status, Is.EqualTo("hit"));
		Assert.That(edited.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(1));
		var bytes = Transport(edited);
		Assert.That(Transport(edited), Is.EqualTo(bytes), "transport does not bind or rewrite images");
		Assert.That(UnitCodeCache.RetainedBytes, Is.LessThanOrEqualTo(UnitCodeCache.Capacity));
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
		Assert.That(added.UnitReuseReport.Images.Single(image => image.CodeId == library.Descriptor.CodeId).Status, Is.EqualTo("hit"));
		Assert.That(added.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(2));
	}

	[Test]
	public void DependencyChangesEmitOnlyTheirImporters()
	{
		var dependency = Write("B.ahk", "Value() => 1\n");
		Write("A.ahk", "#Import \"B.ahk\" as B\nValue() => B.Value()\n");
		Write("Other.ahk", "Other() => 7\n");
		var main = Write("main.ahk", Directives + "#Import \"A.ahk\" as A\n#Import \"Other.ahk\" as Other\nx := A.Value()\n");
		_ = Compile(main);
		// A body edit leaves B's interface, so only B is emitted. A new export changes it and the name A's metadata
		// references B by, so A's interface changes as well and the main is emitted too.
		File.WriteAllText(dependency, "Value() => 2\n");
		var edited = Compile(main);
		Assert.That(edited.UnitReuseReport.Images.Count(image => image.Status == "hit"), Is.EqualTo(3));
		Assert.That(edited.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(1));
		File.WriteAllText(dependency, "Value() => 2\nAdded() => 3\n");
		var exported = Compile(main);
		Assert.That(exported.UnitReuseReport.Images.Count(image => image.Status == "emit"), Is.EqualTo(3));
	}

	[Test]
	public void CommentsWarningsAndMovingSourceRefreshOnlyMetadata()
	{
		var library = Write("before/Lib.ahk", "Value() => A_LineNumber\n");
		var main = Write("before/main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n");
		var first = Compile(main);
		var before = CompiledUnitFormat.ReadRuntime(new MemoryStream(Transport(first)));
		File.WriteAllText(library, "; heading\n\n#Warning current warning\nValue() => A_LineNumber\n");
		var edited = Compile(main);
		var after = CompiledUnitFormat.ReadRuntime(new MemoryStream(Transport(edited)));
		Assert.That(edited.UnitReuseReport.Images.All(image => image.Status == "hit"), Is.True);
		var libraryId = first.CompiledGraph.Instances.Single(instance => instance != first.CompiledGraph.EntryInstance).CodeId;
		var beforeSource = before.Instances.Single(instance => instance.CodeId == libraryId).Source;
		var afterSource = after.Instances.Single(instance => instance.CodeId == libraryId).Source;
		Assert.That(afterSource.Sites.Max(site => site.Line), Is.GreaterThan(beforeSource.Sites.Max(site => site.Line)));
		Assert.That(edited.WarningText, Does.Contain("current warning"));
		Assert.That(after.GetUnit(libraryId).CodeImage, Is.EqualTo(before.GetUnit(libraryId).CodeImage));
		Directory.Move(Path.Combine(directory, "before"), Path.Combine(directory, "elsewhere"));
		var relocated = Compile(Path.Combine(directory, "elsewhere", "main.ahk"));
		var moved = CompiledUnitFormat.ReadRuntime(new MemoryStream(Transport(relocated)));
		Assert.That(relocated.UnitReuseReport.Images.All(image => image.Status == "hit"), Is.True);
		Assert.That(moved.Instances.SelectMany(instance => instance.Source.Files).Any(file => file.Name.Contains("elsewhere")), Is.True);
	}

	[Test]
	public void RuntimeCarrierKeepsCanonicalImagesAndPresentationButOmitsExports()
	{
		Write("Lib.ahk", "Value(X := 1) => X\nclass Box {\n Method(Arg) => Arg\n}\n");
		var result = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n"));
		var runtime = Transport(result);
		var view = CompiledUnitFormat.ReadRuntime(new MemoryStream(runtime, writable: false));
		Assert.That(view.Units.Length, Is.EqualTo(result.CompiledGraph.Units.Length));
		foreach (var unit in view.Units)
		{
			var original = result.CompiledGraph.GetUnit(unit.Descriptor.CodeId);
			Assert.That(unit.CodeImage, Is.EqualTo(original.CodeImage));
			AssertUnitIdentities(unit, original);
		}
		Assert.That(view.Units.SelectMany(unit => unit.Descriptor.Modules).All(module => module.Names.IsEmpty), Is.True);
		Assert.That(view.Instances.SelectMany(instance => instance.Source.Files).Select(file => (file.Name, file.LineFile, file.Text)),
			Is.EqualTo(result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Files).Select(file => (file.Name, file.LineFile, file.Text))));
		Assert.That(view.Instances.SelectMany(instance => instance.Source.Sites), Is.EqualTo(result.CompiledGraph.Instances.SelectMany(instance => instance.Source.Sites)));
		using var forwarded = new MemoryStream();
		CompiledUnitLoader.Snapshot.Read(new MemoryStream(runtime, writable: false)).Write(forwarded);
		Assert.That(forwarded.ToArray(), Is.EqualTo(runtime), "forwarding a validated carrier preserves its compact representation");
		Assert.That(() => CompiledUnitFormat.Unpack(runtime), Throws.InstanceOf<InvalidDataException>());
		var canonical = CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(result.CompiledGraph));
		Assert.That(canonical.Units.SelectMany(unit => unit.Descriptor.Modules).Any(module => !module.Names.IsEmpty), Is.True);
		foreach (var unit in canonical.Units)
			AssertUnitIdentities(unit, result.CompiledGraph.GetUnit(unit.Descriptor.CodeId));
		using var canonicalStream = new MemoryStream(CompiledUnitFormat.Pack(result.CompiledGraph));
		var executionView = CompiledUnitFormat.ReadRuntime(canonicalStream);
		Assert.That(executionView.Units.SelectMany(unit => unit.Descriptor.Modules).All(module => module.Names.IsEmpty), Is.True);
		foreach (var unit in executionView.Units)
			AssertUnitIdentities(unit, result.CompiledGraph.GetUnit(unit.Descriptor.CodeId));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ForgedAssemblyNameKeysAreRejectedBeforeLoading(bool dependency)
	{
		Write("Lib.ahk", "Value() => 42\n");
		var graph = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n")).CompiledGraph;
		var unit = graph.EntryUnit;
		var originalId = dependency ? unit.Descriptor.Dependencies[0].NameId : unit.Descriptor.NameId;
		var forgedId = new string(originalId[0] == 'A' ? 'B' : 'A', 64);
		var descriptor = dependency ? unit.Descriptor with
		{
			Dependencies = unit.Descriptor.Dependencies.Select((slot, index) => index == 0 ? slot with { NameId = forgedId } : slot).ToArray(),
		} : unit.Descriptor with { NameId = forgedId };
		var forged = graph with { Units = graph.Units.Select(candidate => candidate == unit ? unit with { Descriptor = descriptor } : candidate).ToArray() };
		var script = Script.TheScript;
		Assert.That(() => CompiledUnitFormat.Validate(forged), Throws.InstanceOf<InvalidDataException>());
		Assert.That(Script.TheScript, Is.SameAs(script));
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
	public void WrongInterfaceNamedTargetIsRejectedBeforeLoading()
	{
		Write("Left.ahk", "Value() => 11\n");
		Write("Right.ahk", "Value() => 29\nAdded() => 1\n");
		var graph = Compile(Write("main.ahk", Directives + "#Import \"Left.ahk\" as Left\n#Import \"Right.ahk\" as Right\nx := Left.Value()\n")).CompiledGraph;
		var entry = graph.EntryInstance;
		Assert.That(entry.Bindings, Has.Length.EqualTo(2));
		Assert.That(entry.Bindings.Select(target => graph.GetUnit(graph.Instances[target].CodeId).Descriptor.NameId).Distinct().Count(), Is.EqualTo(2));
		var forged = graph with
		{
			Instances = graph.Instances.Select(instance => instance == entry ? instance with { Bindings = entry.Bindings.Reverse().ToArray() } : instance).ToArray(),
		};
		var script = Script.TheScript;
		Assert.That(() => CompiledUnitFormat.Validate(forged), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("needs interface"));
		Assert.That(Script.TheScript, Is.SameAs(script));
	}

	[Test]
	public void CachedImagesDoNotHideInputMutation()
	{
		Write("Lib.ahk", "Value() => 42\n");
		var result = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n"));
		_ = Transport(result);
		var unit = result.CompiledGraph.EntryUnit;
		unit.CodeImage[0] ^= 1;
		try { Assert.That(() => CompiledUnitLoader.Snapshot.Read(new MemoryStream(Transport(result))), Throws.InstanceOf<InvalidDataException>()); }
		finally { unit.CodeImage[0] ^= 1; }
		var dependency = unit.Descriptor.Dependencies[0];
		unit.Descriptor.Dependencies[0] = dependency with { NameId = new string('A', 64) };
		try { Assert.That(() => CompiledUnitLoader.Snapshot.Read(new MemoryStream(Transport(result))), Throws.InstanceOf<InvalidDataException>()); }
		finally { unit.Descriptor.Dependencies[0] = dependency; }
	}

	[Test]
	public void RehashedInvalidAssemblyReferenceSlotIsRejectedBeforeLoading()
	{
		Write("Lib.ahk", "Value() => 42\n");
		var graph = Compile(Write("main.ahk", Directives + "#Import \"Lib.ahk\" as Lib\nx := Lib.Value()\n")).CompiledGraph;
		var unit = graph.EntryUnit;
		var image = unit.CodeImage.ToArray();
		using (var pe = new PEReader(new MemoryStream(image, writable: false)))
		{
			var metadata = pe.GetMetadataReader();
			var handle = metadata.AssemblyReferences.First(handle =>
				CompiledUnitIdentity.IsUnitName(metadata.GetString(metadata.GetAssemblyReference(handle).Name)));
			var reference = metadata.GetAssemblyReference(handle);
			var offset = pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.AssemblyRef)
				+ (MetadataTokens.GetRowNumber(handle) - 1) * metadata.GetTableRowSize(TableIndex.AssemblyRef);
			Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(offset)), Is.EqualTo(reference.Version.Major));
			BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), 1);
		}
		var invalidUnit = unit with
		{
			CodeImage = image,
			Descriptor = unit.Descriptor with { CodeImageHash = Convert.ToHexString(SHA256.HashData(image)) },
		};
		var invalid = graph with { Units = graph.Units.Select(candidate => candidate == unit ? invalidUnit : candidate).ToArray() };
		var script = Script.TheScript;
		Assert.That(() => CompiledUnitFormat.Validate(invalid), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("dependency-slot binding"));
		Assert.That(Script.TheScript, Is.SameAs(script));
		Assert.That(unit.CodeImage, Is.Not.EqualTo(image), "the canonical original is retained");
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

	[TestCase(false), TestCase(true)]
	public void RuntimeCarrierValidation(bool fromDaemon)
	{
		var result = Compile(Write("main.ahk", Directives + "x := 1\n"));
		var bytes = Transport(result);
		using (var reader = new BinaryReader(new MemoryStream(bytes)))
		{
			reader.BaseStream.Position = 8;
			// The header, then the module interfaces, precede the first image.
			reader.BaseStream.Position += 4 + reader.ReadInt32();
			reader.BaseStream.Position += 4 + reader.ReadInt32();
			_ = reader.ReadInt32();
			bytes[reader.BaseStream.Position + 100] ^= 1;
		}
#if !DEBUG
		if (fromDaemon)
			Assert.That(() => CompiledUnitLoader.Snapshot.Read(new MemoryStream(bytes), fromDaemon: true), Throws.Nothing);
		else
#endif
			Assert.That(() => CompiledUnitLoader.Snapshot.Read(new MemoryStream(bytes), fromDaemon), Throws.InstanceOf<InvalidDataException>());
		var view = CompiledUnitFormat.ReadRuntime(new MemoryStream(Transport(result)));
		var original = view.Instances[0];
		view.Instances[0] = original with { Source = original.Source with { CodeId = new string('A', 64) } };
		using var invalid = new MemoryStream();
		CompiledUnitFormat.WriteRuntime(invalid, view);
		invalid.Position = 0;
		Assert.That(() => CompiledUnitLoader.Snapshot.Read(invalid, fromDaemon), Throws.InstanceOf<InvalidDataException>());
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
		var view = CompiledUnitFormat.ReadRuntime(new MemoryStream(bytes));
		var copies = view.Instances.GroupBy(instance => instance.CodeId).Single(group => group.Count() == 2);
		Assert.That(view.Units.Count(unit => unit.Descriptor.CodeId == copies.Key), Is.EqualTo(1));
		Assert.That(view.GetUnit(copies.Key).CodeImage, Is.EqualTo(result.CompiledGraph.GetUnit(copies.Key).CodeImage));
		Assert.That(Execute(bytes), Is.EqualTo("PASS"));
		Assert.That(Execute(Transport(Compile(main))), Is.EqualTo("PASS"), "a repeated execution gets fresh state from reused canonical bytes");
	}

	[Test]
	public void ReusedImporterLoadsBodyEditWithStableAssemblyName()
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
			Assert.That(edited.CompiledGraph.EntryUnit.CodeImage, Is.SameAs(first.CompiledGraph.EntryUnit.CodeImage));
			Assert.That(replacement.Descriptor.CodeId, Is.Not.EqualTo(original.Descriptor.CodeId));
			Assert.That(replacement.Descriptor.NameId, Is.EqualTo(original.Descriptor.NameId));
			Assert.That(replacement.Descriptor.InterfaceId, Is.EqualTo(original.Descriptor.InterfaceId));
			Assert.That(edited.CompiledGraph.Units.Any(unit => unit.Descriptor.CodeId == original.Descriptor.CodeId), Is.False);
			Assert.That(edited.UnitReuseReport.Images.Single(image => image.CodeId == edited.CompiledGraph.EntryInstance.CodeId).Status, Is.EqualTo("hit"));
			Assert.That(edited.UnitReuseReport.Images.Single(image => image.CodeId == replacement.Descriptor.CodeId).Status, Is.EqualTo("emit"));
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
			Assert.That(libraries.Select(unit => unit.Descriptor.NameId).Distinct().Count(), Is.EqualTo(1));
			Assert.That(libraries.Select(unit => unit.Descriptor.InterfaceId).Distinct().Count(), Is.EqualTo(1));
			Assert.That(libraries[0].CodeImage, Is.Not.EqualTo(libraries[1].CodeImage));
			Assert.That(ImageIdentity(libraries[0]).Name, Is.EqualTo(ImageIdentity(libraries[1]).Name));
			Assert.That(ImageIdentity(libraries[0]).Mvid, Is.Not.EqualTo(ImageIdentity(libraries[1]).Mvid));
		});
		var bytes = Transport(result);
		var view = CompiledUnitFormat.ReadRuntime(new MemoryStream(bytes));
		foreach (var library in libraries)
			Assert.That(view.GetUnit(library.Descriptor.CodeId).CodeImage, Is.EqualTo(library.CodeImage));
		Assert.That(Execute(bytes), Is.EqualTo("PASS"));
		Assert.That(Execute(Transport(Compile(main))), Is.EqualTo("PASS"), "both selected implementations load with fresh state again");
	}

	[Test]
	public void CanonicalCacheUsesOneBudget()
	{
		foreach (var id in new[] { 'A', 'B', 'C' })
		{
			var image = new byte[UnitCodeCache.Capacity / 2 - 512];
			UnitCodeCache.Store(new CompiledUnit { CodeImage = image, Descriptor = new() { CodeId = new string(id, 64), CodeImageHash = Convert.ToHexString(SHA256.HashData(image)) } }, UnitImageOrigin.Memory);
		}
		Assert.That(UnitCodeCache.Find(new string('A', 64), out _), Is.Null, "the oldest canonical entry is evicted");
		Assert.That(UnitCodeCache.Count, Is.EqualTo(2));
		Assert.That(UnitCodeCache.RetainedBytes, Is.LessThanOrEqualTo(UnitCodeCache.Capacity));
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
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = file, Output = ScriptCompilationOutput.InMemory, ReuseUnchangedUnits = true, ReportUnitReuse = true });
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result;
	}

	private static byte[] Transport(IScriptCompilationResult result)
	{
		using var stream = new MemoryStream();
		result.WriteRuntimeGraph(stream);
		return stream.ToArray();
	}

	private static void AssertUnitIdentities(CompiledUnit actual, CompiledUnit expected)
	{
		Assert.That(actual.Descriptor.NameId, Is.EqualTo(expected.Descriptor.NameId));
		Assert.That(actual.Descriptor.InterfaceId, Is.EqualTo(expected.Descriptor.InterfaceId));
		Assert.That(actual.Descriptor.Dependencies.Select(dependency => (dependency.Slot, dependency.NameId, dependency.InterfaceId)),
			Is.EqualTo(expected.Descriptor.Dependencies.Select(dependency => (dependency.Slot, dependency.NameId, dependency.InterfaceId))));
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
