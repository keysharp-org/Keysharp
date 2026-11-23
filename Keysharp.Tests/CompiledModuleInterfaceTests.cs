using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Keysharp.Tests;

/// <summary>
/// The interface a compiled unit's descriptor carries for its modules, extracted by the real parser and lowerer from a
/// library graph, then read back without source, syntax trees or library types.
/// </summary>
[TestFixture, Category("Internal"), Category("Curated"), NonParallelizable]
public class CompiledModuleInterfaceTests : TestRunner
{
	private const string Root = "module-interface.ahk";
	private const string Library = "module_interface_lib.ahk";
	private const string Dependency = "module_interface_other.ahk";
	private const string SideEffectFile = "module_interface_side_effect.txt";
	// A shape inline C# declares is unset until emission, which only a default-skipping serializer can write.
	private static readonly JsonSerializerOptions json = new() { MaxDepth = 64, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault };

	private sealed record InterfaceFixture(UnitDescriptor Descriptor, ImmutableArray<CompiledModuleInterface> Modules);

	[Test]
	public void ArtifactInterfaces()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unit-interface-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		var sourcePath = Path.Combine(directory, "main.ks");
		var markerPath = Path.Combine(directory, "executed.txt");
		File.WriteAllText(sourcePath, $$"""
			#NoTrayIcon
			#ErrorStdOut
			#Warn All, StdOut
			#Warn StdOut
			#Import Library { Sum }
			#Startup FileAppend("startup", "{{markerPath.Replace('\\', '/')}}")
			#Module Library
			global DeclaredUnset
			Sum(Left, Right := DefaultValue()) => Left + Right
			DefaultValue() {
			    FileAppend("default", "{{markerPath.Replace('\\', '/')}}")
			    return 2
			}
			class Box {
			    __New(Value := 1) => this.Value := Value
			    Read() => this.Value
			}
			""");

		try
		{
			var result = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = sourcePath,
				CompilationName = "UnitInterfaceArtifact",
				Output = ScriptCompilationOutput.Assembly,
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			var unit = result.CompiledGraph.EntryUnit;
			var artifact = result.AssemblyBytes;
			File.Delete(sourcePath);
			Assert.That(result.CompiledGraph.EntryInstance.Source.Files.All(file => file.Text == null), Is.True);

			using var stream = new MemoryStream(artifact, writable: false);
			var payload = CompiledArtifactReader.Read(stream, "interface artifact", artifact.Length, artifact.Length);
			Assert.That(payload, Is.Not.Null);
			var decodedGraph = CompiledUnitFormat.Unpack(payload.Payload);
			Assert.That(CompiledUnitFormat.Pack(decodedGraph), Is.EqualTo(payload.Payload));
			var decoded = decodedGraph.EntryUnit;
			Assert.That(decoded.IsCarrier, Is.True, "the program's own unit is the assembly carrying the graph");
			Assert.That(decoded.Descriptor.ModuleTypeNames,
				Is.EqualTo(decoded.Descriptor.Modules.Select(module => module.Address.TypeName)));

			var library = decoded.Descriptor.Modules.Single(module => module.Name == "Library");
			Assert.That(library.Find("declaredunset").CanReference, Is.True);
			Assert.That(library.Find("SUM").Callable.Parameters.Select(parameter => (parameter.Name, parameter.IsOptional)),
				Is.EqualTo(new[] { ("Left", false), ("Right", true) }));
			Assert.That(library.Find("Box").Class.Constructor.Parameters.Single().IsOptional, Is.True);
			Assert.That(library.TryFind("Missing", out _), Is.False);
			Assert.That(File.Exists(markerPath), Is.False);

			using var pe = new PEReader(new MemoryStream(artifact, writable: false));
			var metadata = pe.GetMetadataReader();
			var imageName = metadata.GetString(metadata.GetAssemblyDefinition().Name);
			Assert.That(AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == imageName), Is.False);

			var descriptorJson = JsonSerializer.Serialize(decoded.Descriptor);
			Assert.That(descriptorJson, Does.Not.Contain("\"ModuleTypeNames\""));
			Assert.That(descriptorJson, Does.Not.Contain("\"WildcardNames\""));
			Assert.That(descriptorJson, Does.Not.Contain("\"NamedParameters\""));

			Assert.That(() => CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(decodedGraph with { Units = [decoded with { Descriptor = decoded.Descriptor with { Modules = [] } }] })),
				Throws.InstanceOf<InvalidDataException>());
			Assert.That(() => CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(decodedGraph with { Units = [decoded with
			{
				Descriptor = decoded.Descriptor with { SlotCount = -1 }
			}] })), Throws.InstanceOf<InvalidDataException>());

			var unsupportedSchema = (byte[])payload.Payload.Clone();
			BinaryPrimitives.WriteInt32LittleEndian(unsupportedSchema.AsSpan(4), CompiledUnitFormat.Version - 1);
			Assert.That(() => CompiledUnitFormat.Unpack(unsupportedSchema), Throws.InstanceOf<InvalidDataException>());
		}
		finally
		{
			Directory.Delete(directory, recursive: true);
		}
	}

	[Test]
	public void LibraryBindings()
	{
		var (modules, names) = Describe(path + Root);
		Assert.That(() => CompiledModuleInterfaces.Validate(modules, []), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("incomplete"),
			"what inline C# declares is unset until the compilation that emits it is read");
		var library = Declaring(modules, "Sum");
		var other = Declaring(modules, "WildOnly");
		Assert.That(modules.Single(module => module.Address.TypeName.EndsWith("+__Main", StringComparison.Ordinal)).Name, Is.Null,
			"the application's file is named by source metadata, as an imported file is");
		Assert.That(library.Name, Is.Null, "a file's module is named by source metadata");
		Assert.That(library.Compatibility, Is.Not.Empty);
		Assert.That(library.Names.Select(binding => binding.Name), Is.Ordered.Using((IComparer<string>)StringComparer.OrdinalIgnoreCase));

		var unset = library.Find("declaredunset");
		Assert.That((unset.Name, unset.Provenance, unset.Kind, unset.Storage, unset.IsWritable, unset.CanReference, unset.IsWildcardExport),
			Is.EqualTo(("DeclaredUnset", CompiledNameProvenance.Declared, CompiledNameKind.Variable, CompiledBindingStorage.Field, true, true, true)));
		Assert.That(library.Find("Counter").Target.Script, Is.EqualTo(new CompiledScriptMember(-1, library.Address.ModuleSlot, "", "counter", "Counter")));
		Assert.That(library.Find("_Hidden").IsWildcardExport, Is.False, "an underscore name is explicit only");
		Assert.That(library.Find("Introduced").Provenance, Is.EqualTo(CompiledNameProvenance.Synthetic), "storage a source importer introduced");

		var before = JsonSerializer.Serialize(library, json);
		Assert.That(library.TryFind("NotExported", out _), Is.False);
		Assert.That(() => library.Find("NotExported"), Throws.InstanceOf<KeyNotFoundException>().With.Message.Contains("NotExported"));
		Assert.That(JsonSerializer.Serialize(library, json), Is.EqualTo(before), "a failed lookup leaves the interface unchanged");

		var sum = library.Find("Sum");
		Assert.That((sum.Kind, sum.Storage, sum.ReadOnlyKind, sum.IsWritable), Is.EqualTo((CompiledNameKind.Function, CompiledBindingStorage.Field, "Func", false)));
		Assert.That(sum.Callable.Parameters, Is.EqualTo(new[]
		{
			new CompiledParameter("first"), new CompiledParameter("second", IsOptional: true),
			new CompiledParameter("total", IsOptional: true, IsByRef: true), new CompiledParameter("rest", IsVariadic: true)
		}));
		Assert.That(sum.Callable.NamedParameters, Is.Null, "a variadic callee takes any name");
		Assert.That(library.Find("Pick").Callable.NamedParameters, Is.EqualTo(new[] { "name", "value" }));

		var shape = library.Find("Shape");
		Assert.That((shape.Kind, shape.Storage, shape.ReadOnlyKind), Is.EqualTo((CompiledNameKind.Class, CompiledBindingStorage.Property, "Class")));
		Assert.That(shape.Class.Base, Is.Null);
		Assert.That(shape.Class.Constructor.NamedParameters, Is.EqualTo(new[] { "width", "height" }));
		Assert.That(shape.Class.Members.Select(member => (member.Name, member.IsStatic, member.Call != null, member.Get != null, member.Set != null)),
			Is.EqualTo(new[] { ("__New", false, true, false, false), ("Area", false, true, false, false), ("Make", true, true, false, false), ("Scale", false, false, true, true) }));
		Assert.That(shape.Class.Members.Single(member => member.Name == "Scale").Get.NamedParameters, Is.EqualTo(new[] { "factor" }));
		Assert.That(shape.Class.Members.Single(member => member.Name == "Scale").Set.NamedParameters, Is.EqualTo(new[] { "factor", "value" }));
		var corner = shape.Class.NestedClasses.Single();
		Assert.That((corner.Name, corner.TypePath), Is.EqualTo(("Corner", shape.Class.TypePath + "+" + corner.TypePath.Split('+')[^1])));

		Assert.That(library.Find("Square").Class.Base.Script, Is.EqualTo(new CompiledScriptMember(-1, library.Address.ModuleSlot, shape.Class.TypePath, null, "Shape")));
		Assert.That(library.Find("Square").Class.Constructor, Is.Null, "an inherited __New is not the class's own");
		Assert.That(library.Find("Marker").Class.Base.Script.TypePath, Is.EqualTo(corner.TypePath), "a nested base keeps its path");
		var linked = library.Find("Linked").Class.Base.Script;
		Assert.That((linked.ModuleSlot, linked.Name), Is.EqualTo((other.Address.ModuleSlot, "OtherBase")), "a base imported from another module");
		var failure = library.Find("Failure").Class.Base.External;
		Assert.That((failure.TypeName, failure.MemberName, failure.AssemblyName), Is.EqualTo(("Keysharp.Builtins.Error", (string)null, typeof(Keysharp.Builtins.Error).Assembly.GetName().FullName)));

		// Aliases keep their final owner and their own visibility, and never become fields of the importer.
		var otherFunction = other.Find("Other").Target;
		var renamed = library.Find("RenamedOther");
		Assert.That((renamed.Provenance, renamed.IsWildcardExport, renamed.Target.Script, renamed.Callable),
			Is.EqualTo((CompiledNameProvenance.Imported, false, otherFunction.Script, (CompiledCallable)null)));
		Assert.That(library.Find("ReOther").IsWildcardExport, Is.True, "a renamed re-export");
		Assert.That(library.Find("ReOther").Target.Script, Is.EqualTo(otherFunction.Script));
		var live = library.Find("LiveValue");
		Assert.That((live.IsWritable, live.CanReference, live.IsWildcardExport, live.Target.Script), Is.EqualTo((true, true, false, other.Find("OtherValue").Target.Script)));
		Assert.That(library.Find("ExportedValue").IsWildcardExport, Is.True);
		Assert.That((library.Find("WildOnly").Provenance, library.Find("WildOnly").IsWildcardExport), Is.EqualTo((CompiledNameProvenance.Wildcard, true)));
		Assert.That(library.TryFind("_OtherPrivate", out _), Is.False, "a wildcard import excludes underscore names");

		var module = library.Find("OtherModule");
		Assert.That((module.Kind, module.ReadOnlyKind, module.IsWildcardExport), Is.EqualTo((CompiledNameKind.Module, "Module", false)));
		Assert.That(module.ModuleValue.Script, Is.EqualTo(new CompiledScriptMember(-1, other.Address.ModuleSlot, "", null, null)));
		Assert.That(module.Target.Script.ModuleSlot, Is.EqualTo(library.Address.ModuleSlot), "the importer's own field holds the module object");

		var length = library.Find("Length");
		Assert.That((length.IsWildcardExport, length.Target.External?.MemberName, length.Target.External?.TypeName),
			Is.EqualTo((true, "StrLen", typeof(Keysharp.Builtins.Strings).FullName)), "a built-in re-export keeps its CLR owner");

		var nativeCount = other.Find("NativeCount");
		Assert.That((nativeCount.Provenance, nativeCount.Kind, nativeCount.IsWritable), Is.EqualTo((CompiledNameProvenance.Inline, CompiledNameKind.Variable, true)));
		var nativeCall = other.Find("NativeCall");
		Assert.That((nativeCall.Callable.ImplementationMethodName, nativeCall.Callable.Parameters.IsDefault), Is.EqualTo(("NativeCall", true)));
		Assert.That(() => nativeCall.Callable.NamedParameters, Throws.InvalidOperationException);
		var nativeKind = other.Find("NativeKind");
		Assert.That((nativeKind.Storage, nativeKind.Class.IsInlineCSharp, nativeKind.Class.Members.IsDefault), Is.EqualTo((CompiledBindingStorage.Class, true, true)));
		var mixed = library.Find("Mixed").Class;
		Assert.That(mixed.IsInlineCSharp, Is.False, "the class retains its source provenance");
		Assert.That(mixed.Base, Is.EqualTo(library.Find("Square").Class.Base));
		Assert.That(mixed.Members.Select(member => member.Name), Is.EqualTo(new[] { "Source" }));
		var echo = library.Find("Echo").Class;
		Assert.That(echo.Members.Select(member => member.Call.ImplementationMethodName), Is.EqualTo(new[] { "Echo_KSm", "Nested_KSm" }));
		var item = library.Find("VariadicProperty").Class.Members.Single();
		Assert.That(item.Set.Parameters, Is.EqualTo(new[] { new CompiledParameter("keys", IsVariadic: true), new CompiledParameter("value") }));
		Assert.That(File.Exists(path + SideEffectFile), Is.False, "describing evaluates no default");
	}

	[Test]
	public void InlineAndPartialMetadata()
	{
		var (image, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(path + Root, "module-interface-metadata", sourceIsFile: true, emitArtifact: false);
		Assert.That(image, Is.Not.Null, diagnostics);
		// The interfaces the descriptor of the unit holding the inline C# carries, under its unit-local names.
		var holder = UnitDeclaring(compilation.CompiledGraph, "NativeKind");
		var modules = holder.Descriptor.Modules;
		using var pe = new PEReader(ImmutableArray.Create(holder.CodeImage));
		var metadata = new ImageMembers(pe.GetMetadataReader());
		var other = modules.Single(module => module.TryFind("NativeKind", out var name) && name.Provenance == CompiledNameProvenance.Inline);
		var nativeShape = other.Find("NativeKind").Class;
		// The descriptor records what the emitting compilation declares: script methods without their receiver, and nested classes.
		Assert.That(nativeShape.Members.Select(member => (member.Name, member.IsStatic)), Is.EqualTo(new[] { ("Tag", true), ("Receiver", true), ("Plain", false) }));
		Assert.That(nativeShape.Members.Single(member => member.Name == "Receiver").Call.Parameters, Is.EqualTo(new[] { new CompiledParameter("argument") }));
		Assert.That(nativeShape.NestedClasses.Select(nested => (nested.Name, nested.IsInlineCSharp)), Is.EqualTo(new[] { ("Nested", true) }));
		Assert.That(other.Find("NativeCall").Callable.Parameters, Is.EqualTo(new[] { new CompiledParameter("first"), new CompiledParameter("rest", IsVariadic: true) }));
		CompiledModuleInterfaces.Validate(modules, [.. Enumerable.Range(0, holder.Descriptor.SlotCount)]);
		var native = metadata.Type(other.Address.TypeName, nativeShape.TypePath);
		Assert.That(metadata.BaseName(native), Is.EqualTo(typeof(Keysharp.Builtins.Any).FullName));
		Assert.That(metadata.Parameters(native, "Tag"), Is.EqualTo(new[] { "this" }));
		Assert.That(metadata.Parameters(native, "Receiver"), Is.EqualTo(new[] { "this", "argument" }));
		Assert.That(metadata.IsStatic(native, "Receiver"), Is.True);
		Assert.That(metadata.HasMethodAttribute(native, "Receiver", "StaticAttribute"), Is.False, "CLR static alone is an instance script member");
		Assert.That(metadata.HasMethodAttribute(native, "Tag", "StaticAttribute"), Is.True);
		Assert.That(metadata.IsStatic(native, "Plain"), Is.False);
		Assert.That(metadata.Has(native, "get_Data") && metadata.Has(native, "set_Data"), Is.True);
		Assert.That(metadata.Has(native, "get_Item") && metadata.Has(native, "set_Item"), Is.True);
		var nested = metadata.Type(other.Address.TypeName, nativeShape.TypePath + "+Nested");
		Assert.That(metadata.BaseName(nested), Is.EqualTo(other.Address.TypeName + "+" + nativeShape.TypePath));
		Assert.That(metadata.HasVariadicParameter(metadata.Type(other.Address.TypeName, ""), "NativeCall"), Is.True);

		var mixedUnit = UnitDeclaring(compilation.CompiledGraph, "Mixed");
		metadata = new ImageMembers(new PEReader(ImmutableArray.Create(mixedUnit.CodeImage)).GetMetadataReader());
		var library = Declaring(mixedUnit.Descriptor.Modules, "Mixed");
		var shape = library.Find("Mixed").Class;
		Assert.That(shape.Members.Select(member => member.Name), Is.EqualTo(new[] { "Source", "Added", "staticget_Extra" }));
		Assert.That(shape.NestedClasses.Select(nested => nested.Name), Is.EqualTo(new[] { "InlineNested" }));
		var mixed = metadata.Type(library.Address.TypeName, shape.TypePath);
		Assert.That(metadata.Has(mixed, "Added"), Is.True);
		Assert.That(metadata.Has(mixed, "staticget_Extra"), Is.True);
		_ = metadata.Type(library.Address.TypeName, shape.TypePath + "+InlineNested");
		Assert.That(metadata.BaseName(mixed), Is.EqualTo(library.Address.TypeName + "+" + library.Find("Shape").Class.TypePath));
	}

	[Test]
	public void EmittedImageInterface()
	{
		var directory = CopyFixtures(Path.Combine(Path.GetTempPath(), "ks-module-interface-" + Guid.NewGuid().ToString("N")));

		try
		{
			var root = Path.Combine(directory, Root);
			var described = Describe(root).Modules;
			var (image, _, compilation) = new CompilerHelper().CompileCodeToByteArray(root, "module-interface", sourceIsFile: true, emitArtifact: false);
			Assert.That(image, Is.Not.Null);
			var graph = compilation.CompiledGraph;
			Assert.That(graph.Instances.Sum(instance => graph.GetUnit(instance.CodeId).Descriptor.Modules.Length), Is.EqualTo(described.Length));
			var fixtures = graph.Units.Select(unit => JsonSerializer.Serialize(new InterfaceFixture(unit.Descriptor, unit.Descriptor.Modules), json)).ToArray();
			foreach (var file in Directory.GetFiles(directory)) File.Delete(file);

			// Every owner and implementation the interfaces name is in the metadata of the image that holds it, the unit's own or a
			// slot's; no library type is loaded.
			var images = graph.Units.ToDictionary(unit => unit.Descriptor.CodeId, unit => new ImageMembers(new PEReader(ImmutableArray.Create(unit.CodeImage)).GetMetadataReader()));
			var checkedOwners = 0;
			foreach (var instance in graph.Instances)
			{
				var unit = graph.GetUnit(instance.CodeId);
				var fixture = JsonSerializer.Deserialize<InterfaceFixture>(fixtures[System.Array.IndexOf(graph.Units, unit)], json);
				CompiledModuleInterfaces.Validate(fixture.Modules, [.. Enumerable.Range(0, fixture.Descriptor.SlotCount)]);
				Assert.That(JsonSerializer.Serialize(fixture.Modules, json), Is.EqualTo(JsonSerializer.Serialize(unit.Descriptor.Modules, json)));
				var metadata = images[unit.Descriptor.CodeId];
				foreach (var module in fixture.Modules)
					foreach (var binding in module.Names)
					{
						if (binding.Target.Script is { } owner)
						{
							var holder = owner.UnitSlot < 0 ? unit : graph.GetUnit(graph.Instances[instance.Bindings[owner.UnitSlot]].CodeId);
							var holderImage = images[holder.Descriptor.CodeId];
							var type = holderImage.Type(holder.Descriptor.Modules.Single(candidate => candidate.Address.ModuleSlot == owner.ModuleSlot).Address.TypeName, owner.TypePath);
							Assert.That(owner.MemberName == null || holderImage.Has(type, owner.MemberName), $"{module.Address.TypeName} {binding.Name}");
							checkedOwners++;
						}

						if (binding.Callable is { } callable && binding.Target.Script is { } function && binding.Provenance == CompiledNameProvenance.Declared)
							Assert.That(metadata.Has(metadata.Type(module.Address.TypeName, function.TypePath), callable.ImplementationMethodName), binding.Name);

						if (binding.Class is { IsInlineCSharp: false } shape && binding.Target.Script is { UnitSlot: -1 })
							CheckClass(metadata, module.Address.TypeName, shape);
					}
			}

			Assert.That(checkedOwners, Is.GreaterThan(20));
			Assert.That(AppDomain.CurrentDomain.GetAssemblies().Any(assembly => graph.Units.Any(unit => assembly.GetName().Name.Contains(unit.Descriptor.Vocabulary.ToString()))), Is.False);
			Assert.That(File.Exists(Path.Combine(directory, SideEffectFile)), Is.False);
		}
		finally
		{
			Directory.Delete(directory, true);
		}

		static void CheckClass(ImageMembers metadata, string module, CompiledClass shape)
		{
			var type = metadata.Type(module, shape.TypePath);

			foreach (var member in shape.Members)
				foreach (var callable in new[] { member.Call, member.Get, member.Set })
					if (callable != null)
						Assert.That(metadata.Has(type, callable.ImplementationMethodName), $"{shape.Name}.{member.Name}: {callable.ImplementationMethodName}");

			foreach (var nested in shape.NestedClasses)
				CheckClass(metadata, module, nested);
		}
	}

	[Test]
	public void StableInterface()
	{
		var baseline = Serialized(text => text);
		var edited = Serialized(text => text.Replace("\nCounter := 0\n", "\n\n; a comment where a declaration was\n\nCounter := 0 ; and a trailing one\n\n"));
		Assert.That(edited, Is.EqualTo(baseline), "comments, blank lines and the fixture's directory");
		Assert.That(Serialized(text => text.Replace("Pick(name", "Choose(name")), Is.Not.EqualTo(baseline), "a renamed export");
		Assert.That(Serialized(text => text.Replace("{ Other as ReOther,", "{ WildOnly as ReOther,")), Is.Not.EqualTo(baseline), "a re-export's captured target");
		Assert.That(Serialized(text => text.Replace("value := 2) => value", "value := 3) => value")), Is.EqualTo(baseline), "a default runs in the callee");
		Assert.That(Serialized(text => text.Replace("value := 2) => value", "other := 2) => other")), Is.Not.EqualTo(baseline), "a parameter name");

		string Serialized(Func<string, string> editLibrary)
		{
			var directory = CopyFixtures(Path.Combine(Path.GetTempPath(), "ks-module-interface-" + Guid.NewGuid().ToString("N")), editLibrary);

			try
			{
				return JsonSerializer.Serialize(Describe(Path.Combine(directory, Root)).Modules, json);
			}
			finally
			{
				Directory.Delete(directory, true);
			}
		}
	}

	[Test]
	public void MalformedInterfaces()
	{
		// The emitted unit's interfaces, whose inline C# shapes are recorded.
		var (image, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(path + Root, "module-interface-malformed", sourceIsFile: true, emitArtifact: false);
		Assert.That(image, Is.Not.Null, diagnostics);
		var holder = UnitDeclaring(compilation.CompiledGraph, "Sum");
		var modules = holder.Descriptor.Modules;
		int[] slots = [.. Enumerable.Range(0, holder.Descriptor.SlotCount)];
		CompiledModuleInterfaces.Validate(modules, slots);
		var library = Declaring(modules, "Sum");
		var index = modules.IndexOf(library);
		var sum = library.Find("Sum");
		var shape = library.Find("Shape");

		Rejects(library with { Names = library.Names.Add(library.Names[0]) }, "duplicated or out of order");
		Rejects(library with { Names = [.. library.Names.Reverse()] }, "duplicated or out of order");
		Rejects(library with { Address = library.Address with { UnitSlot = 0 } }, "invalid address");
		Assert.That(() => CompiledModuleInterfaces.Validate([.. modules, library], slots), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("not unique"));
		Rejects(Replace(sum, sum with { Kind = "Method" }), "unknown provenance, kind or storage");
		Rejects(Replace(sum, sum with { Callable = null }), "lacks its callable shape");
		Rejects(Replace(sum, sum with { Callable = sum.Callable with { Parameters = default } }), "incomplete callable");
		Rejects(Replace(sum, sum with { Callable = sum.Callable with { Parameters = sum.Callable.Parameters.Add(new CompiledParameter("after")) } }), "after its variadic");
		Rejects(Replace(sum, sum with { Callable = sum.Callable with { Parameters = [new("same"), new("SAME")] } }), "repeated parameter");
		Rejects(Replace(sum, sum with { Target = new() { Script = sum.Target.Script with { ModuleSlot = 99 } } }), "does not exist");
		Rejects(Replace(sum, sum with { Target = new() { Script = sum.Target.Script with { UnitSlot = slots.Length } } }), "does not exist");
		Rejects(Replace(sum, sum with { Target = new() { Script = sum.Target.Script, External = new("Keysharp.Core", "X", "Y") } }), "exactly one owner");
		Rejects(Replace(sum, sum with { Target = new() { External = new("", "X", "Y") } }), "incomplete CLR owner");
		Rejects(Replace(sum, sum with { ReadOnlyKind = null, CanReference = true, Callable = sum.Callable with { ImplementationMethodName = "" } }), "incomplete callable");
		Rejects(Replace(shape, shape with { Class = null }), "lacks its class shape");
		Rejects(Replace(shape, shape with { Class = shape.Class with { Members = default } }), "incomplete class shape");
		var scale = shape.Class.Members.Single(member => member.Name == "Scale");
		Rejects(Replace(shape, shape with { Class = shape.Class with
		{
			Members = shape.Class.Members.Replace(scale, scale with { Set = scale.Set with { Parameters = scale.Set.Parameters.RemoveAt(scale.Set.Parameters.Length - 1) } })
		} }), "setter lacks its value parameter");
		Rejects(Replace(shape, shape with { Class = shape.Class with { NestedClasses = [shape.Class.NestedClasses[0] with { TypePath = "Elsewhere" }] } }), "malformed nested class");
		Rejects(Replace(shape, shape with { Class = shape.Class with { Members = shape.Class.Members.Add(shape.Class.Members[1]) } }), "repeats class member");
		Rejects(Replace(shape, shape with { Class = shape.Class with { Members = [new() { Name = "Both", Call = sum.Callable, Get = sum.Callable }] } }), "malformed class member");
		Rejects(Replace(shape, shape with { Kind = CompiledNameKind.Variable }), "not a class");
		Rejects(Replace(shape, shape with { ReadOnlyKind = null, CanReference = true, Kind = CompiledNameKind.Variable, Class = null, ModuleValue = new() { External = new("A", "B", null) } }),
			"inconsistent module value");

		// A dependency's owner is valid only where the descriptor declares that slot.
		var dependent = Replace(sum, sum with { Target = new() { Script = sum.Target.Script with { UnitSlot = slots.Length, ModuleSlot = 3 } } });
		Assert.That(() => CompiledModuleInterfaces.Validate([.. modules.SetItem(index, dependent)], [.. slots, slots.Length]), Throws.Nothing);

		void Rejects(CompiledModuleInterface changed, string message) =>
			Assert.That(() => CompiledModuleInterfaces.Validate([.. modules.SetItem(index, changed)], slots),
				Throws.InstanceOf<InvalidDataException>().With.Message.Contains(message));

		CompiledModuleInterface Replace(CompiledModuleName original, CompiledModuleName replacement) =>
			library with { Names = library.Names.Replace(original, replacement) };
	}

	[Test]
	public void UnresolvedInlineShapeIsRejected()
	{
		var (image, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(path + Root, "module-interface-unresolved", sourceIsFile: true, emitArtifact: false);
		Assert.That(image, Is.Not.Null, diagnostics);
		var packed = CompiledUnitFormat.Pack(compilation.CompiledGraph);
		Assert.That(CompiledUnitFormat.Unpack(packed).Units.SelectMany(unit => unit.Descriptor.Modules).SelectMany(module => module.Names)
			.Where(name => name.Provenance == CompiledNameProvenance.Inline)
			.Single(name => name.Name == "NativeCall").Callable.NamedParameters, Is.Null, "the recorded signature is variadic");

		// Without the recorded signature the callable is unresolved, which a reader rejects rather than taking as an empty one.
		var graph = compilation.CompiledGraph;
		var unit = UnitDeclaring(graph, "NativeCall");
		var module = unit.Descriptor.Modules.Single(candidate => candidate.Names.Any(name => name.Name == "NativeCall"));
		var original = module.Names.Single(name => name.Name == "NativeCall");
		var unresolved = original with { Callable = original.Callable with { Parameters = default } };
		var modules = unit.Descriptor.Modules.Replace(module, module with { Names = module.Names.Replace(original, unresolved) });
		var edited = graph with
		{
			Units = [.. graph.Units.Select(candidate => candidate != unit ? candidate : unit with { Descriptor = unit.Descriptor with { Modules = modules } })],
		};
		Assert.That(() => CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(edited)),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("incomplete callable"));
	}

	[Test]
	public void IncompleteAddressMap()
	{
		var lowerer = Lower(path + Root);
		var addresses = Addresses(lowerer);
		var removed = addresses.Keys.First(name => name != "__Main");
		_ = addresses.Remove(removed);
		Assert.That(() => lowerer.DescribeBoundModules([.. lowerer.UnitPlan.ModuleGroups.Keys], name => addresses[name]), Throws.InstanceOf<KeyNotFoundException>().With.Message.Contains(removed));
		Assert.That(() => new Keysharp.Compilation.Syntax.Lowerer().DescribeBoundModules([], name => addresses[name]), Throws.InvalidOperationException);
	}

	private (ImmutableArray<CompiledModuleInterface> Modules, IReadOnlyList<string> Names) Describe(string root)
	{
		var lowerer = Lower(root);
		var addresses = Addresses(lowerer);
		return (lowerer.DescribeBoundModules([.. lowerer.UnitPlan.ModuleGroups.Keys], name => addresses[name]), [.. lowerer.UnitPlan.ModuleGroups.Keys]);
	}

	private static Keysharp.Compilation.Syntax.Lowerer Lower(string root)
	{
		var source = File.ReadAllText(root);
		var directory = Path.GetDirectoryName(root);
		var (program, parseDiagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source, directory, root, null, root, null);
		Assert.That(parseDiagnostics, Is.Empty);
		var lowerer = new Keysharp.Compilation.Syntax.Lowerer { InlineReferenceProvider = _ => CompilerHelper.CompilationReferences(directory, true) };
		var unit = lowerer.Build(program, "module-interface", root, null, directory, source);
		Assert.That(lowerer.Diagnostics, Is.Empty);
		Assert.That(unit, Is.Not.Null);
		return lowerer;
	}

	// The root assigns final addresses; here the module order supplies the slots and the current names the types.
	private static Dictionary<string, CompiledModuleAddress> Addresses(Keysharp.Compilation.Syntax.Lowerer lowerer) => lowerer.UnitPlan.ModuleGroups.Keys
		.Select((name, slot) => (name, slot)).ToDictionary(entry => entry.name,
			entry => new CompiledModuleAddress(-1, entry.slot, "Program+" + entry.name.Replace('.', '+')), StringComparer.Ordinal);

	// The unit of a graph whose modules declare <paramref name="name"/>.
	private static CompiledUnit UnitDeclaring(CompiledUnitGraph graph, string name) => graph.Units.Single(unit =>
		unit.Descriptor.Modules.Any(module => module.TryFind(name, out var binding) && binding.Provenance is CompiledNameProvenance.Declared or CompiledNameProvenance.Inline));

	// File modules' classes are named by slot, so a module is found by a name it declares.
	private static CompiledModuleInterface Declaring(ImmutableArray<CompiledModuleInterface> modules, string name) =>
		modules.Single(module => module.TryFind(name, out var binding) && binding.Provenance == CompiledNameProvenance.Declared);

	private string CopyFixtures(string directory, Func<string, string> editLibrary = null)
	{
		_ = Directory.CreateDirectory(directory);
		foreach (var name in new[] { Root, Library, Dependency })
		{
			var text = File.ReadAllText(path + name).Replace("\r\n", "\n");
			File.WriteAllText(Path.Combine(directory, name), name == Library && editLibrary != null ? editLibrary(text) : text);
		}
		return directory;
	}

	/// <summary>Type and member names from metadata alone.</summary>
	private sealed class ImageMembers
	{
		private readonly MetadataReader reader;
		private readonly Dictionary<string, TypeDefinitionHandle> types = new(StringComparer.Ordinal);

		internal ImageMembers(MetadataReader reader)
		{
			this.reader = reader;
			foreach (var handle in reader.TypeDefinitions)
				types[Name(handle)] = handle;
		}

		internal TypeDefinitionHandle Type(string module, string typePath)
		{
			var name = typePath.Length == 0 ? module : module + "+" + typePath;
			Assert.That(types.TryGetValue(name, out var handle), $"type {name}");
			return handle;
		}

		internal bool Has(TypeDefinitionHandle handle, string member)
		{
			var type = reader.GetTypeDefinition(handle);
			return type.GetFields().Any(field => reader.StringComparer.Equals(reader.GetFieldDefinition(field).Name, member))
				|| type.GetMethods().Any(method => reader.StringComparer.Equals(reader.GetMethodDefinition(method).Name, member))
				|| type.GetProperties().Any(property => reader.StringComparer.Equals(reader.GetPropertyDefinition(property).Name, member));
		}

		private MethodDefinition Method(TypeDefinitionHandle type, string name) => reader.GetTypeDefinition(type).GetMethods()
			.Select(reader.GetMethodDefinition).Single(method => reader.StringComparer.Equals(method.Name, name));

		internal string[] Parameters(TypeDefinitionHandle type, string name) => Method(type, name).GetParameters()
			.Select(reader.GetParameter).Where(parameter => parameter.SequenceNumber > 0).Select(parameter => reader.GetString(parameter.Name)).ToArray();

		internal bool IsStatic(TypeDefinitionHandle type, string name) => (Method(type, name).Attributes & MethodAttributes.Static) != 0;

		internal bool HasMethodAttribute(TypeDefinitionHandle type, string name, string attribute) =>
			Method(type, name).GetCustomAttributes().Any(handle => AttributeName(handle) == attribute);

		internal bool HasVariadicParameter(TypeDefinitionHandle type, string name) => Method(type, name).GetParameters()
			.Any(handle => reader.GetParameter(handle).GetCustomAttributes().Any(attribute => AttributeName(attribute) == "ParamArrayAttribute"));

		private string AttributeName(CustomAttributeHandle handle)
		{
			var constructor = reader.GetCustomAttribute(handle).Constructor;
			var type = constructor.Kind == HandleKind.MemberReference ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent
				: reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
			return type.Kind == HandleKind.TypeReference ? reader.GetString(reader.GetTypeReference((TypeReferenceHandle)type).Name)
				: reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)type).Name);
		}

		internal string BaseName(TypeDefinitionHandle type)
		{
			var baseType = reader.GetTypeDefinition(type).BaseType;
			if (baseType.Kind == HandleKind.TypeDefinition) return Name((TypeDefinitionHandle)baseType);
			var reference = reader.GetTypeReference((TypeReferenceHandle)baseType);
			return reader.GetString(reference.Namespace) + "." + reader.GetString(reference.Name);
		}

		private string Name(TypeDefinitionHandle handle)
		{
			var type = reader.GetTypeDefinition(handle);
			var name = reader.GetString(type.Name);
			var declaring = type.GetDeclaringType();
			// A unit's types are named below its namespace, as its interfaces name them.
			return !declaring.IsNil ? Name(declaring) + "+" + name
				: type.Namespace.IsNil || Keywords.IsProgramNamespace(reader.GetString(type.Namespace)) ? name : reader.GetString(type.Namespace) + "." + name;
		}
	}
}
