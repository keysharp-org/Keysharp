using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Keysharp.Components.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated"), NonParallelizable]
public class CompiledUnitIdentityTests
{
	private static readonly Lazy<MetadataReference[]> framework = new(() =>
		((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
			.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray());
	private static readonly string cName = Name("reference-view-C");
	private static readonly string bName = Name("reference-view-B");
	private static readonly string literal = $"N.C, {cName}, Version={CompiledUnitIdentity.SlotVersion(0)}, Culture=neutral, PublicKeyToken={Convert.ToHexString(CompiledUnitIdentity.PublicKeyToken.AsSpan()).ToLowerInvariant()}";
	private sealed record Images(byte[] C, byte[] B)
	{
		internal UnitReferenceImage Context(byte[] image)
		{
			using var pe = new PEReader(new MemoryStream(image, writable: false));
			var reader = pe.GetMetadataReader();
			var dependencies = reader.AssemblyReferences.Select(reader.GetAssemblyReference)
				.Where(reference => CompiledUnitIdentity.HasUnitKey(reader.GetBlobBytes(reference.PublicKeyOrToken)))
				.Select(reference =>
				{
					Assert.That(reader.GetString(reference.Name), Is.EqualTo(cName));
					Assert.That(CompiledUnitIdentity.TryGetSlotVersion(reference.Version, out var slot), Is.True);
					return (slot, Image: new UnitReferenceImage(C, []));
				}).ToArray();
			var slots = new UnitReferenceImage[dependencies.Length];
			foreach (var (slot, dependency) in dependencies) slots[slot] = dependency;
			return new(image, slots);
		}
	}

	private static readonly Lazy<Images> images = new(() =>
	{
		var c = Emit(cName, """
            namespace N {
            public interface IValue<T> { T Value(T item); }
            public delegate T Mapper<T>(T item);
            public enum Kind : byte { First=1, Second=2 }
            public class OwnerAttribute(System.Type type, object value, string text) : System.Attribute {
                public System.Type Type=type; public object Value=value; public string Text=text;
                public System.Type Named {get;set;} public object Boxed {get;set;}
            }
            public class SingleAttribute(System.Type type) : System.Attribute { public System.Type Type=type; }
            public class NoteAttribute(string text) : System.Attribute { public string Text=text; }
            public class C { public virtual C Identity(C item)=>item; }
            }
            """);
		var source = """
            extern alias CDep;
            namespace N { using C=CDep::N.C;
            [CDep::N.Owner(typeof(System.Collections.Generic.Dictionary<C,C[]>),CDep::N.Kind.Second,"LITERAL",Named=typeof(C),Boxed=CDep::N.Kind.First)]
            [CDep::N.Single(typeof(C))] [CDep::N.Note("LITERAL")]
            public class B:C,CDep::N.IValue<C> {
                public C Field; public ref C Ref=>ref Field; public C Property {get;set;}
                public C Value(C item)=>item; public CDep::N.Mapper<C> Delegate=>Value;
                public override C Identity(C item)=>item;
                [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.SafeArray,
                    SafeArraySubType=System.Runtime.InteropServices.VarEnum.VT_RECORD,SafeArrayUserDefinedSubType=typeof(C))]
                public object SafeArray;
                [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.CustomMarshaler,
                    MarshalTypeRef=typeof(C),MarshalCookie="LITERAL")]
                public object Custom;
            } }
            """.Replace("LITERAL", literal);
		var b = Emit(bName, source, UnitReferenceView.Create(c, 0, new Dictionary<int, int>(), "CDep", new UnitReferenceImage(c, [])));
		return new(c, b);
	});
	private static readonly string contextName = Name("same-interface-enum-context");
	private sealed record ContextImages(byte[] Dependency, byte[] Parent);
	private static readonly Lazy<ContextImages> contextImages = new(() =>
	{
		var dependency = Emit(contextName, """
            namespace N {
            public sealed class NoteAttribute:System.Attribute {public NoteAttribute(object value) {}}
            [Note(1)] public static class Counter {
            private enum Hidden:byte {One=1}
            public static int Read()=>11;
            } }
            """);
		var parent = Emit(contextName, """
            extern alias Dependency;
            namespace N {
            public sealed class NoteAttribute:System.Attribute {public NoteAttribute(object value) {}}
            [Note(1)] public static class Counter {
            private enum Hidden:long {One=1}
            public static int Read()=>Dependency::N.Counter.Read();
            } }
            """, UnitReferenceView.Create(dependency, 0, new Dictionary<int, int>(), "Dependency", new(dependency, [])));
		return new(dependency, parent);
	});

	[TestCase(0)]
	[TestCase(1)]
	[TestCase(65535)]
	[TestCase(int.MaxValue)]
	public void DependencyVersionsRoundTrip(int slot)
	{
		var version = CompiledUnitIdentity.SlotVersion(slot);
		Assert.That(CompiledUnitIdentity.TryGetSlotVersion(version, out var actual), Is.True);
		Assert.That(actual, Is.EqualTo(slot));
		Assert.That(CompiledUnitIdentity.TryGetSlotVersion(CompiledUnitIdentity.CanonicalVersion, out _), Is.False);
		Assert.That(CompiledUnitIdentity.CanonicalName(new string('a', 64)), Is.EqualTo("KSU_" + new string('A', 64)));
	}

	[TestCase(true)]
	[TestCase(false)]
	public void SourceLessReferenceViewsBindTransitiveSignatures(bool shared)
	{
		var code = images.Value;
		var rightC = shared ? 1 : 3;
		var left = UnitReferenceView.Create(code.B, 2, new Dictionary<int, int> { [0] = 1 }, "Left", code.Context(code.B));
		var right = UnitReferenceView.Create(code.B, 0, new Dictionary<int, int> { [0] = rightC }, "Right", code.Context(code.B));
		var consumer = Emit(Name("consumer-" + shared), """
            extern alias Left; extern alias Right; extern alias CLeft; extern alias CRight;
            public class Consumer {
                public static object[] Run() {
                    var left=new Left::N.B(); var right=new Right::N.B();
                    CLeft::N.C lc=left; CRight::N.C rc=right;
                    CLeft::N.IValue<CLeft::N.C> li=left; CRight::N.IValue<CRight::N.C> ri=right;
                    left.Ref=lc; right.Ref=rc; left.Property=li.Value(left.Delegate(lc)); right.Property=ri.Value(right.Delegate(rc));
                    return new object[]{left.Identity(lc),right.Identity(rc)};
                }
            }
            """, left, right,
			UnitReferenceView.Create(code.C, 1, new Dictionary<int, int>(), "CLeft", code.Context(code.C)),
			UnitReferenceView.Create(code.C, rightC, new Dictionary<int, int>(), "CRight", code.Context(code.C)));
		using var pe = new PEReader(new MemoryStream(consumer));
		var reader = pe.GetMetadataReader();
		var references = reader.AssemblyReferences.Select(reader.GetAssemblyReference).ToArray();
		Assert.That(references.Where(reference => reader.GetString(reference.Name) == bName).Select(reference => reference.Version),
			Is.EquivalentTo(new[] { CompiledUnitIdentity.SlotVersion(0), CompiledUnitIdentity.SlotVersion(2) }));
		Assert.That(references.Count(reference => reader.GetString(reference.Name) == cName), Is.EqualTo(shared ? 1 : 2));
	}

	[Test]
	public void SerializedTypesUseSlotsWithoutChangingSharedLiteralBlobs()
	{
		var code = images.Value;
		var before = (byte[])code.B.Clone();
		using var canonical = new PEReader(new MemoryStream(code.B));
		var original = canonical.GetMetadataReader();
		var originalAttributes = Attributes(original);
		Assert.That(original.GetCustomAttribute(originalAttributes["SingleAttribute"]).Value, Is.EqualTo(original.GetCustomAttribute(originalAttributes["NoteAttribute"]).Value));
		var image = UnitReferenceView.Image(code.B, 2, new Dictionary<int, int> { [0] = 4 }, code.Context(code.B));
		using var view = new PEReader(new MemoryStream(image));
		var reader = view.GetMetadataReader();
		var attributes = Attributes(reader);
		Assert.That(FirstString(reader, attributes["SingleAttribute"]), Does.Contain("Version=" + CompiledUnitIdentity.SlotVersion(4)));
		Assert.That(FirstString(reader, attributes["NoteAttribute"]), Is.EqualTo(literal));
		var b = reader.TypeDefinitions.Single(handle => reader.GetString(reader.GetTypeDefinition(handle).Name) == "B");
		foreach (var field in reader.GetTypeDefinition(b).GetFields())
		{
			var descriptor = reader.GetFieldDefinition(field).GetMarshallingDescriptor();
			if (descriptor.IsNil)
				continue;
			var text = Encoding.UTF8.GetString(reader.GetBlobBytes(descriptor));
			Assert.That(text, Does.Contain("Version=" + CompiledUnitIdentity.SlotVersion(4)));
			if (reader.GetString(reader.GetFieldDefinition(field).Name) == "Custom")
				Assert.That(text, Does.Contain(literal));
		}

		Assert.That(code.B, Is.EqualTo(before));
		Assert.That(reader.GetGuid(reader.GetModuleDefinition().Mvid), Is.EqualTo(original.GetGuid(original.GetModuleDefinition().Mvid)));
		foreach (var handle in original.MethodDefinitions)
		{
			var method = original.GetMethodDefinition(handle);
			if (method.RelativeVirtualAddress != 0)
				Assert.That(view.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress).GetILBytes(),
					Is.EqualTo(canonical.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()));
		}
	}

	[Test]
	public void MissingTransitiveSlotIsRejected()
	{
		Assert.That(() => UnitReferenceView.Image(images.Value.B, 2, new Dictionary<int, int>(), images.Value.Context(images.Value.B)),
			Throws.TypeOf<InvalidDataException>().With.Message.Contains("dependency slot 0"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ExternalUnitPrefixDoesNotCreateDependencySlots(bool publicSigned)
	{
		var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true);
		if (publicSigned)
			options = options.WithCryptoPublicKey(ImmutableArray.Create(typeof(object).Assembly.GetName().GetPublicKey()))
				.WithPublicSign(true);
		var externalCompilation = CSharpCompilation.Create("KSU_Helper",
			[CSharpSyntaxTree.ParseText($$"""
                [assembly:System.Reflection.AssemblyVersion("{{CompiledUnitIdentity.SlotVersion(0)}}")]
                namespace External {
                    public class T { }
                    public enum Kind : byte { One=1 }
                    public class OwnerAttribute(System.Type type, object value) : System.Attribute { }
                }
                """)], framework.Value, options);
		using var stream = new MemoryStream();
		var emitted = externalCompilation.Emit(stream);
		Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
		var external = MetadataReference.CreateFromImage(ImmutableArray.Create(stream.ToArray()));
		var canonical = Emit(Name("external-prefix-" + publicSigned), """
            [External.Owner(typeof(External.T), External.Kind.One)]
            public class UsesExternal { public External.T Field; }
            """, external);
		var view = UnitReferenceView.Image(canonical, 7, new Dictionary<int, int>(),
			externalReferences: [.. framework.Value, external]);
		using var originalPE = new PEReader(new MemoryStream(canonical));
		using var viewPE = new PEReader(new MemoryStream(view));
		var original = originalPE.GetMetadataReader();
		var rewritten = viewPE.GetMetadataReader();
		var originalReference = original.AssemblyReferences.Single(handle =>
			original.GetString(original.GetAssemblyReference(handle).Name) == "KSU_Helper");
		var before = original.GetAssemblyReference(originalReference);
		var after = rewritten.GetAssemblyReference(originalReference);
		Assert.That(after.Version, Is.EqualTo(before.Version));
		Assert.That(after.Flags, Is.EqualTo(before.Flags));
		Assert.That(rewritten.GetString(after.Name), Is.EqualTo(original.GetString(before.Name)));
		Assert.That(rewritten.GetBlobBytes(after.PublicKeyOrToken), Is.EqualTo(original.GetBlobBytes(before.PublicKeyOrToken)));
		var type = original.TypeDefinitions.Single(handle => original.GetString(original.GetTypeDefinition(handle).Name) == "UsesExternal");
		foreach (var attribute in original.GetTypeDefinition(type).GetCustomAttributes())
			Assert.That(rewritten.GetBlobBytes(rewritten.GetCustomAttribute(attribute).Value),
				Is.EqualTo(original.GetBlobBytes(original.GetCustomAttribute(attribute).Value)));
	}

	[Test]
	public void GrowingBlobHeapKeepsMetadataAndConsumerBindingsValid()
	{
		var code = images.Value;
		using var canonical = new PEReader(new MemoryStream(code.B));
		var reader = canonical.GetMetadataReader();
		var attributes = Attributes(reader);
		var original = reader.GetBlobBytes(reader.GetCustomAttribute(attributes["OwnerAttribute"]).Value);
		var value = reader.GetBlobReader(reader.GetCustomAttribute(attributes["OwnerAttribute"]).Value);
		value.ReadUInt16();
		value.ReadSerializedString();
		value.ReadByte();
		value.ReadSerializedString();
		value.ReadByte();
		var start = value.Offset;
		value.ReadSerializedString();
		var end = value.Offset;
		var large = new BlobBuilder();
		large.WriteBytes(original, 0, start);
		large.WriteSerializedString(new string('x', 70000));
		large.WriteBytes(original, end, original.Length - end);
		var rewritten = UnitMetadataView.Rebuild(code.B, new Dictionary<(TableIndex, int), byte[]>
		{
			[(TableIndex.CustomAttribute, MetadataTokens.GetRowNumber(attributes["OwnerAttribute"]))] = large.ToArray(),
			[(TableIndex.CustomAttribute, MetadataTokens.GetRowNumber(attributes["SingleAttribute"]))] =
				reader.GetBlobBytes(reader.GetCustomAttribute(attributes["SingleAttribute"]).Value),
		}, new Dictionary<(TableIndex, int), Version>());
		using var image = new PEReader(new MemoryStream(rewritten));
		var widened = image.GetMetadataReader();
		Assert.That(reader.GetHeapSize(HeapIndex.Blob), Is.LessThan(65536));
		Assert.That(widened.GetHeapSize(HeapIndex.Blob), Is.GreaterThan(65535));
		Assert.That(MetadataTokens.GetHeapOffset(widened.GetCustomAttribute(attributes["SingleAttribute"]).Value), Is.GreaterThan(65535));
		var largeValue = widened.GetBlobReader(widened.GetCustomAttribute(attributes["OwnerAttribute"]).Value);
		largeValue.ReadUInt16();
		largeValue.ReadSerializedString();
		largeValue.ReadByte();
		largeValue.ReadSerializedString();
		largeValue.ReadByte();
		Assert.That(largeValue.ReadSerializedString().Length, Is.EqualTo(70000));
		foreach (var handle in reader.MethodDefinitions)
			Assert.That(widened.GetBlobBytes(widened.GetMethodDefinition(handle).Signature), Is.EqualTo(reader.GetBlobBytes(reader.GetMethodDefinition(handle).Signature)));
		Emit(Name("wide-consumer"), """
            extern alias Wide; extern alias CDep;
            public class Consumer:Wide::N.B { public override CDep::N.C Identity(CDep::N.C value)=>value; }
            """, UnitReferenceView.Create(rewritten, 0, new Dictionary<int, int> { [0] = 1 }, "Wide", code.Context(rewritten)),
			UnitReferenceView.Create(code.C, 1, new Dictionary<int, int>(), "CDep", code.Context(code.C)));
	}

	[Test]
	public void BoxedEnumUsesDependencyVersionWhenAssemblyNamesMatch()
	{
		var code = contextImages.Value;
		Assert.That(UnderlyingType(code.Dependency), Is.EqualTo(SignatureTypeCode.Byte));
		Assert.That(UnderlyingType(code.Parent), Is.EqualTo(SignatureTypeCode.Int64));
		using var original = new PEReader(new MemoryStream(code.Parent, writable: false));
		var reader = original.GetMetadataReader();
		var counter = reader.TypeDefinitions.Single(handle => reader.GetString(reader.GetTypeDefinition(handle).Name) == "Counter");
		var attribute = reader.GetTypeDefinition(counter).GetCustomAttributes().Single(handle =>
		{
			var constructor = reader.GetCustomAttribute(handle).Constructor;
			return constructor.Kind == HandleKind.MethodDefinition && reader.GetString(reader.GetTypeDefinition(
				reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()).Name) == "NoteAttribute";
		});
		var value = new BlobBuilder();
		value.WriteUInt16(1);
		value.WriteByte(0x55);
		value.WriteSerializedString(EnumIdentity(0));
		value.WriteByte(1);
		value.WriteUInt16(0);
		var canonical = UnitMetadataView.Rebuild(code.Parent,
			new Dictionary<(TableIndex, int), byte[]> { [(TableIndex.CustomAttribute, MetadataTokens.GetRowNumber(attribute))] = value.ToArray() },
			new Dictionary<(TableIndex, int), Version>());
		var retained = canonical.ToArray();
		var dependencyContext = new UnitReferenceImage(code.Dependency, []);
		var context = new UnitReferenceImage(canonical, [dependencyContext]);
		var view = UnitReferenceView.Image(canonical, 2, new Dictionary<int, int> { [0] = 4 }, context);
		using var remapped = new PEReader(new MemoryStream(view, writable: false));
		var metadata = remapped.GetMetadataReader();
		var decoded = metadata.GetBlobReader(metadata.GetCustomAttribute(attribute).Value);
		Assert.That(decoded.ReadUInt16(), Is.EqualTo(1));
		Assert.That(decoded.ReadByte(), Is.EqualTo(0x55));
		Assert.That(decoded.ReadSerializedString(), Is.EqualTo(EnumIdentity(4)));
		Assert.That(decoded.ReadByte(), Is.EqualTo(1));
		Assert.That(decoded.ReadUInt16(), Is.Zero);
		Assert.That(decoded.RemainingBytes, Is.Zero);

		var consumer = Emit("EnumContextConsumer", """
            extern alias Parent;extern alias Dependency;
            public static class Consumer {public static int Read()=>Parent::N.Counter.Read()+Dependency::N.Counter.Read();}
            """, MetadataReference.CreateFromImage(ImmutableArray.Create(view), MetadataReferenceProperties.Assembly.WithAliases(["Parent"])),
			UnitReferenceView.Create(code.Dependency, 4, new Dictionary<int, int>(), "Dependency", dependencyContext));
		using var consumerImage = new PEReader(new MemoryStream(consumer, writable: false));
		var consumerMetadata = consumerImage.GetMetadataReader();
		Assert.That(consumerMetadata.AssemblyReferences.Select(consumerMetadata.GetAssemblyReference)
			.Where(reference => consumerMetadata.GetString(reference.Name) == contextName).Select(reference => reference.Version),
			Is.EquivalentTo(new[] { CompiledUnitIdentity.SlotVersion(2), CompiledUnitIdentity.SlotVersion(4) }));
		Assert.That(canonical, Is.EqualTo(retained));
	}

	[Test]
	public void RejectsContextForDifferentCanonicalImage()
	{
		var code = contextImages.Value;
		Assert.That(() => UnitReferenceView.Image(code.Parent, 2, new Dictionary<int, int> { [0] = 4 }, new(code.Dependency, [])),
			Throws.TypeOf<InvalidDataException>());
	}

	private static string EnumIdentity(int slot) =>
		$"N.Counter+Hidden, {contextName}, Version={CompiledUnitIdentity.SlotVersion(slot)}, Culture=neutral, PublicKeyToken={Convert.ToHexString(CompiledUnitIdentity.PublicKeyToken.AsSpan()).ToLowerInvariant()}";

	private static SignatureTypeCode UnderlyingType(byte[] image)
	{
		using var pe = new PEReader(new MemoryStream(image, writable: false));
		var reader = pe.GetMetadataReader();
		var hidden = reader.TypeDefinitions.Single(handle => reader.GetString(reader.GetTypeDefinition(handle).Name) == "Hidden");
		var field = reader.GetTypeDefinition(hidden).GetFields().Select(reader.GetFieldDefinition)
			.Single(candidate => reader.GetString(candidate.Name) == "value__");
		var signature = reader.GetBlobReader(field.Signature);
		Assert.That(signature.ReadSignatureHeader().Kind, Is.EqualTo(SignatureKind.Field));
		return signature.ReadSignatureTypeCode();
	}

	private static Dictionary<string, CustomAttributeHandle> Attributes(MetadataReader reader)
	{
		var b = reader.TypeDefinitions.Single(handle => reader.GetString(reader.GetTypeDefinition(handle).Name) == "B");
		return reader.GetTypeDefinition(b).GetCustomAttributes().ToDictionary(handle =>
		{
			var constructor = reader.GetMemberReference((MemberReferenceHandle)reader.GetCustomAttribute(handle).Constructor);
			return reader.GetString(reader.GetTypeReference((TypeReferenceHandle)constructor.Parent).Name);
		});
	}

	private static string FirstString(MetadataReader reader, CustomAttributeHandle handle)
	{
		var value = reader.GetBlobReader(reader.GetCustomAttribute(handle).Value);
		Assert.That(value.ReadUInt16(), Is.EqualTo(1));
		return value.ReadSerializedString();
	}

	private static byte[] Emit(string name, string source, params MetadataReference[] dependencies)
	{
		var compilation = CSharpCompilation.Create(name,
			[CSharpSyntaxTree.ParseText($"[assembly:System.Reflection.AssemblyVersion(\"{CompiledUnitIdentity.CanonicalVersion}\")]"), CSharpSyntaxTree.ParseText(source)],
			framework.Value.Concat(dependencies), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
				optimizationLevel: OptimizationLevel.Release, deterministic: true)
				.WithCryptoPublicKey(CompiledUnitIdentity.PublicKey).WithPublicSign(true));
		using var stream = new MemoryStream();
		var result = compilation.Emit(stream);
		Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
		return stream.ToArray();
	}

	private static string Name(string seed) => CompiledUnitIdentity.CanonicalName(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))));
}
