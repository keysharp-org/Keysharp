using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Keysharp.Tests;

public partial class UnitMergeTests
{
	private const ulong FirstVocabulary = 11, SecondVocabulary = 22, MergedVocabulary = 33;

	private const string PlainPart = "namespace NS { public class Program { public static int F() => G(); static int G() => 1; public static int X; } }";

	// Two parts as the merger takes them: each its own vocabulary, the first part at slot 1 and the second at slot 2.
	private static byte[] MergeParts(byte[] first, byte[] second) => UnitMerger.Merge(
		[new UnitMerger.Part(first, FirstVocabulary, 1, []), new UnitMerger.Part(second, SecondVocabulary, 2, [])], MergedVocabulary);

	private static byte[] Part(ulong vocabulary, string code, OutputKind kind = OutputKind.DynamicallyLinkedLibrary, string name = null,
		EmitOptions emit = null, IEnumerable<ResourceDescription> resources = null, Stream win32 = null)
	{
		var tree = CSharpSyntaxTree.ParseText(code.Replace("NS", UnitNames.NamespacePlaceholder(vocabulary, 0)));
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
			.Where(path => Path.GetFileName(path) is "System.Private.CoreLib.dll" or "System.Runtime.dll" or "System.Runtime.InteropServices.dll")
			.Select(path => MetadataReference.CreateFromFile(path));
		var compilation = CSharpCompilation.Create(name ?? UnitNames.AssemblyPlaceholder(vocabulary, 0), [tree], references,
			new CSharpCompilationOptions(kind).WithDeterministic(true).WithOptimizationLevel(OptimizationLevel.Release));
		using var stream = new MemoryStream();
		using var pdb = emit?.DebugInformationFormat == DebugInformationFormat.Embedded ? null : new MemoryStream();
		var result = compilation.Emit(stream, emit == null ? null : pdb, manifestResources: resources, win32Resources: win32, options: emit);
		Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
		return stream.ToArray();
	}

	[Test]
	public void MergerTakesPlainParts()
	{
		var merged = MergeParts(Part(FirstVocabulary, PlainPart), Part(SecondVocabulary, PlainPart));
		using var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(merged));
		Assert.That(pe.PEHeaders.CorHeader.StrongNameSignatureDirectory.Size, Is.Zero);
		var reader = pe.GetMetadataReader();
		Assert.That(reader.GetString(reader.GetAssemblyDefinition().Name), Is.EqualTo(UnitNames.AssemblyPlaceholder(MergedVocabulary, 0)));
		Assert.That(reader.TypeDefinitions.Select(handle => reader.GetString(reader.GetTypeDefinition(handle).Namespace)).Where(ns => ns.Length != 0).Distinct(),
			Is.EquivalentTo(new[] { UnitNames.NamespacePlaceholder(MergedVocabulary, 1), UnitNames.NamespacePlaceholder(MergedVocabulary, 2) }),
			"each part's types, the compiler's own included, are in that part's namespace");
		Assert.That(MergeParts(Part(FirstVocabulary, PlainPart), Part(SecondVocabulary, PlainPart)), Is.EqualTo(merged), "the same input gives the same bytes");
	}

	[Test]
	public void MergerPreservesGenericOwnersFromBothParts()
	{
		const string code = "namespace NS { public class Box<T> where T : class, new() { public U Keep<U>(U value) where U : struct => value; } }";
		var merged = MergeParts(Part(FirstVocabulary, code), Part(SecondVocabulary, code));
		var assembly = Assembly.Load(merged);
		for (var slot = 1; slot <= 2; slot++)
		{
			var type = assembly.GetType(UnitNames.NamespacePlaceholder(MergedVocabulary, slot) + ".Box`1", throwOnError: true);
			var parameter = type.GetGenericArguments().Single();
			Assert.That(parameter.DeclaringType, Is.SameAs(type));
			Assert.That(parameter.GenericParameterAttributes, Is.EqualTo(GenericParameterAttributes.ReferenceTypeConstraint | GenericParameterAttributes.DefaultConstructorConstraint));
			var closed = type.MakeGenericType(typeof(object));
			var method = closed.GetMethod("Keep");
			Assert.That(method.GetGenericArguments().Single().DeclaringMethod, Is.EqualTo(type.GetMethod("Keep")));
			Assert.That(method.MakeGenericMethod(typeof(int)).Invoke(Activator.CreateInstance(closed), [42]), Is.EqualTo(42));
		}
	}

	[TestCase(false), TestCase(true)]
	public void MergerRefusesDeepSignatures(bool functionPointers)
	{
		var signature = new List<byte> { 0x06 };
		for (var index = 0; index < 512; index++)
			if (functionPointers) signature.AddRange([0x1B, 0x00, 0x00]);
			else signature.Add(0x1D);
		signature.Add(0x08);
		Assert.That(() => MergeParts(PartWithFieldSignature(FirstVocabulary, [0x06, 0x08]), PartWithFieldSignature(SecondVocabulary, [.. signature])),
			Throws.TypeOf<UnsupportedUnitMergeException>().With.Message.Contain("signature nested too deeply"));
	}

	[TestCase(new byte[] { 0x06, 0x14, 0x08, 0x00, 0x00, 0x00 }, "array signature with no rank")]
	[TestCase(new byte[] { 0x06, 0x14, 0x08, 0x01, 0x02, 0x01, 0x01, 0x00 }, "more array sizes than dimensions")]
	[TestCase(new byte[] { 0x06, 0x14, 0x08, 0x01, 0x00, 0x02, 0x00, 0x00 }, "more array bounds than dimensions")]
	[TestCase(new byte[] { 0x06, 0x15, 0x12, 0x08, 0x00 }, "empty generic type instantiation")]
	public void MergerRefusesInvalidSignatureShapes(byte[] signature, string reason) =>
		Assert.That(() => MergeParts(PartWithFieldSignature(FirstVocabulary, [0x06, 0x08]), PartWithFieldSignature(SecondVocabulary, signature)),
			Throws.TypeOf<UnitMergeException>().With.Message.Contain(reason));

	[Test]
	public void MergerRefusesDeepTypeReferences() =>
		Assert.That(() => MergeParts(PartWithFieldSignature(FirstVocabulary, [0x06, 0x08]), PartWithFieldSignature(SecondVocabulary, [0x06, 0x08], nestedReferences: 512)),
			Throws.TypeOf<UnsupportedUnitMergeException>().With.Message.Contain("type reference nested too deeply"));

	private static byte[] PartWithFieldSignature(ulong vocabulary, byte[] signature, int nestedReferences = 0)
	{
		var metadata = new MetadataBuilder();
		var name = UnitNames.AssemblyPlaceholder(vocabulary, 0);
		metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
		metadata.AddAssembly(metadata.GetOrAddString(name), new Version(0, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
		if (nestedReferences > 0)
		{
			var scope = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(4, 0, 0, 0), default, default, default, default);
			for (var index = 1; index <= nestedReferences; index++)
				metadata.AddTypeReference(index == nestedReferences ? (EntityHandle)scope : MetadataTokens.TypeReferenceHandle(index + 1), default, metadata.GetOrAddString("Nested" + index));
		}
		metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default,
			MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
		metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString(UnitNames.NamespacePlaceholder(vocabulary, 0)), metadata.GetOrAddString("Program"), default,
			MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
		metadata.AddFieldDefinition(FieldAttributes.Public | FieldAttributes.Static, metadata.GetOrAddString("X"), metadata.GetOrAddBlob(signature));
		var image = new BlobBuilder();
		new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder(), strongNameSignatureSize: 0, flags: CorFlags.ILOnly).Serialize(image);
		return image.ToArray();
	}

	[Test]
	public void MergerPreservesStackAllocationAndExceptionRegions()
	{
		const string code = """
			namespace NS
			{
				public class Program
				{
					public static int State;
					public static int F(int value)
					{
						System.Span<int> values = stackalloc int[2];
						values[0] = 40;
						try
						{
							if (value == 0) throw new System.ArgumentException("handled");
							return values[0] + value;
						}
						catch (System.ArgumentException error) when (error.Message.Length > 0)
						{
							return values[0] + 2;
						}
						finally { State++; }
					}
				}
			}
			""";
		var merged = MergeParts(Part(FirstVocabulary, code), Part(SecondVocabulary, code));
		var assembly = Assembly.Load(merged);
		for (var slot = 1; slot <= 2; slot++)
		{
			var type = assembly.GetType(UnitNames.NamespacePlaceholder(MergedVocabulary, slot) + ".Program", throwOnError: true);
			var method = type.GetMethod("F");
			Assert.That(method.Invoke(null, [0]), Is.EqualTo(42));
			Assert.That(method.Invoke(null, [3]), Is.EqualTo(43));
			Assert.That(type.GetField("State").GetValue(null), Is.EqualTo(2));
		}
	}

	[Test]
	public void MergerKeepsChainedExceptionSectionsInTheirOriginalImage()
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public static int F(int value) { try { return 10 / value; } catch (System.Exception) { return 1; } } } }");
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			var method = reader.MethodDefinitions.Select(reader.GetMethodDefinition).Single(definition => reader.GetString(definition.Name) == "F");
			var section = pe.PEHeaders.SectionHeaders.Single(header => method.RelativeVirtualAddress >= header.VirtualAddress
				&& method.RelativeVirtualAddress < header.VirtualAddress + header.VirtualSize);
			var offset = method.RelativeVirtualAddress - section.VirtualAddress + section.PointerToRawData;
			var body = pe.GetMethodBody(method.RelativeVirtualAddress);
			part[offset + ((12 + body.GetILBytes().Length + 3) & ~3)] |= 0x80;
		}
		AssertUnsupported(part, "chained method data sections");
	}

	[Test]
	public void MergerPreservesUnmanagedFunctionPointers() => AssertFunctionPointerPreserved(0x09);

	[Test]
	public void MergerPreservesExplicitThisFunctionPointers() => AssertFunctionPointerPreserved(0x60);

	private static void AssertFunctionPointerPreserved(byte header)
	{
		var part = PartWithFunctionPointerHeader(header);
		Check(part, SecondVocabulary, 0);
		Check(MergeParts(Part(FirstVocabulary, PlainPart), part), MergedVocabulary, 2);

		void Check(byte[] image, ulong vocabulary, int slot)
		{
			using var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(image));
			var reader = pe.GetMetadataReader();
			var field = reader.FieldDefinitions.Select(reader.GetFieldDefinition).Single(definition => reader.GetString(definition.Name) == "Pointer");
			Assert.That(reader.GetBlobBytes(field.Signature), Is.EqualTo(new byte[] { 0x06, 0x1B, header, 0x01, 0x08, header == 0x09 ? (byte)0x08 : (byte)0x1C }),
				"the function pointer's calling convention and parameter survive the merge");
			var type = Assembly.Load(image).GetType(UnitNames.NamespacePlaceholder(vocabulary, slot) + ".Program", throwOnError: true);
			Assert.That(type.GetField("Pointer").FieldType.IsFunctionPointer, Is.True);
			Assert.That(type.GetMethod("F").Invoke(null, null), Is.EqualTo(7));
		}
	}

	[Test]
	public void MergerRefusesExplicitThisWithoutAnInstance() =>
		AssertRefused(PartWithFunctionPointerHeader(0x40), "signature of kind 0x40");

	private static byte[] PartWithFunctionPointerHeader(byte header)
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public static int[][][][] Pointer; public static int F() => 7; } }");
		using var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part));
		var reader = pe.GetMetadataReader();
		var field = reader.FieldDefinitions.Select(reader.GetFieldDefinition).Single(definition => reader.GetString(definition.Name) == "Pointer");
		Assert.That(reader.GetBlobBytes(field.Signature), Is.EqualTo(new byte[] { 0x06, 0x1D, 0x1D, 0x1D, 0x1D, 0x08 }),
			"the array field reserves six signature bytes without unsafe compilation's declarative security");
		var at = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.Blob) + reader.GetHeapOffset(field.Signature);
		Assert.That(part[at], Is.EqualTo(6), "the field signature uses a one-byte blob length");
		// Equal-length signatures leave the image's metadata offsets intact. Explicit-this takes the instance as its first parameter.
		new byte[] { 0x06, 0x1B, header, 0x01, 0x08, header == 0x09 ? (byte)0x08 : (byte)0x1C }.CopyTo(part, at + 1);
		return part;
	}

	[TestCase((byte)0x1F), TestCase((byte)0x20)]
	public void MergerKeepsTypeSpecificationModifiersInTheirOriginalImage(byte modifier)
	{
		var part = PartWithTypeSpecificationModifier(modifier);
		var type = Assembly.Load(part).GetType(UnitNames.NamespacePlaceholder(SecondVocabulary, 0) + ".Program", throwOnError: true);
		var field = type.GetField("Pointer");
		Assert.That(field.FieldType, Is.EqualTo(typeof(int)));
		Assert.That(modifier == 0x1F ? field.GetRequiredCustomModifiers() : field.GetOptionalCustomModifiers(), Is.EqualTo(new[] { typeof(int?) }));
		Assert.That(type.GetMethod("F").Invoke(null, null), Is.EqualTo(7));
		AssertUnsupported(part, "custom modifier naming a TypeSpecification");
	}

	[TestCase(0), TestCase(2)]
	public void MergerRefusesAnInvalidTypeSpecificationModifier(int row) =>
		AssertRefused(PartWithTypeSpecificationModifier(0x1F, row), row == 0 ? "nil signature type" : "invalid TypeSpecification row");

	private static byte[] PartWithTypeSpecificationModifier(byte modifier, int row = 1)
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public static int[][] Pointer; public static int F() => 7; public static int Value(int? value) => value.GetValueOrDefault(); } }");
		using var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part));
		var reader = pe.GetMetadataReader();
		Assert.That(reader.GetTableRowCount(TableIndex.TypeSpec), Is.EqualTo(1), "Nullable<int> supplies the modifier's type specification");
		var nullable = reader.TypeReferences.Single(handle => reader.GetString(reader.GetTypeReference(handle).Name) == "Nullable`1");
		var nullableCode = CodedIndex.TypeDefOrRefOrSpec(nullable);
		Assert.That(nullableCode, Is.LessThan(0x80));
		Assert.That(reader.GetBlobBytes(reader.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(1)).Signature),
			Is.EqualTo(new byte[] { 0x15, 0x11, (byte)nullableCode, 0x01, 0x08 }));
		var field = reader.FieldDefinitions.Select(reader.GetFieldDefinition).Single(definition => reader.GetString(definition.Name) == "Pointer");
		Assert.That(reader.GetBlobBytes(field.Signature), Is.EqualTo(new byte[] { 0x06, 0x1D, 0x1D, 0x08 }));
		var at = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.Blob) + reader.GetHeapOffset(field.Signature);
		Assert.That(part[at], Is.EqualTo(4), "the field signature uses a one-byte blob length");
		var coded = CodedIndex.TypeDefOrRefOrSpec(MetadataTokens.TypeSpecificationHandle(row));
		Assert.That(coded, Is.LessThan(0x80));
		new byte[] { 0x06, modifier, (byte)coded, 0x08 }.CopyTo(part, at + 1);
		return part;
	}

	[Test]
	public void MergerPreservesNullAndStringConstants()
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public const object Nothing = null; public const string Text = \"kept\"; public const long Number = 7; } }");
		var type = Assembly.Load(MergeParts(Part(FirstVocabulary, PlainPart), part)).GetType(UnitNames.NamespacePlaceholder(MergedVocabulary, 2) + ".Program", throwOnError: true);
		Assert.That(type.GetField("Nothing").GetRawConstantValue(), Is.Null);
		Assert.That(type.GetField("Text").GetRawConstantValue(), Is.EqualTo("kept"));
		Assert.That(type.GetField("Number").GetRawConstantValue(), Is.EqualTo(7L));
	}

	[Test]
	public void MergerRefusesAConstantWithTrailingData()
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public const long Number = 7; } }");
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			Assert.That(reader.GetTableRowCount(TableIndex.Constant), Is.EqualTo(1));
			var constant = reader.GetConstant(MetadataTokens.ConstantHandle(1));
			Assert.That(constant.TypeCode, Is.EqualTo(ConstantTypeCode.Int64));
			Assert.That(reader.GetBlobBytes(constant.Value), Has.Length.EqualTo(8));
			part[pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.Constant)] = (byte)ConstantTypeCode.Int32;
		}
		AssertRefused(part, "constant with trailing data");
	}

	private static void AssertRefused(byte[] part, string reason) =>
		Assert.That(() => MergeParts(Part(FirstVocabulary, PlainPart), part), Throws.TypeOf<UnitMergeException>().With.Message.Contain(reason));

	private static void AssertUnsupported(byte[] part, string reason) =>
		Assert.That(() => MergeParts(Part(FirstVocabulary, PlainPart), part), Throws.TypeOf<UnsupportedUnitMergeException>().With.Message.Contain(reason));

	[TestCase(0), TestCase(-1), TestCase(-2), TestCase(0xFFFFFF)]
	public void MergerRefusesInvalidStringTokens(int offset)
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public static string F() => \"retained\"; } }");
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			var method = reader.MethodDefinitions.Select(reader.GetMethodDefinition).Single(method => reader.GetString(method.Name) == "F");
			var section = pe.PEHeaders.SectionHeaders.Single(section => method.RelativeVirtualAddress >= section.VirtualAddress
				&& method.RelativeVirtualAddress < section.VirtualAddress + section.VirtualSize);
			var body = method.RelativeVirtualAddress - section.VirtualAddress + section.PointerToRawData;
			Assert.That(pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()[0], Is.EqualTo(0x72));
			var header = (part[body] & 3) == 2 ? 1 : 12;
			if (offset < 0) offset += reader.GetHeapSize(HeapIndex.UserString) + 1;
			BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(body + header + 1), 0x70000000 | offset);
		}
		AssertRefused(part, "invalid string token");
	}

	[TestCase(false), TestCase(true)]
	public void MergerChecksFieldDataBounds(bool virtualTail)
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public static int[] Data = new int[] { 1, 2, 3, 4, 5, 6, 7, 8 }; } }");
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			Assert.That(reader.GetTableRowCount(TableIndex.FieldRva), Is.EqualTo(1));
			var field = reader.FieldDefinitions.Select(reader.GetFieldDefinition).Single(field => field.GetRelativeVirtualAddress() != 0);
			var rva = field.GetRelativeVirtualAddress();
			var sectionIndex = pe.PEHeaders.GetContainingSectionIndex(rva);
			var section = pe.PEHeaders.SectionHeaders[sectionIndex];
			var end = virtualTail ? section.SizeOfRawData : section.VirtualSize;
			if (virtualTail)
			{
				var headers = BinaryPrimitives.ReadInt32LittleEndian(part.AsSpan(0x3C)) + 4 + 20 + pe.PEHeaders.CoffHeader.SizeOfOptionalHeader;
				BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(headers + sectionIndex * 40 + 8), end + 32);
			}
			var table = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.FieldRva);
			BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(table), section.VirtualAddress + end - 1);
		}
		if (virtualTail) AssertUnsupported(part, "data in a zero-filled section range");
		else AssertRefused(part, "data outside its image section");
	}

	[TestCase(false, false), TestCase(true, false), TestCase(false, true), TestCase(true, true)]
	public void MergerRefusesInvalidMemberMaps(bool events, bool unowned)
	{
		var part = Part(SecondVocabulary, "namespace NS { public class Program { public int First { get; set; } public event System.Action Event; }"
			+ " public class Other { public int Second { get; set; } public event System.Action Event; } }");
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			var table = events ? TableIndex.EventMap : TableIndex.PropertyMap;
			Assert.That(reader.GetTableRowCount(table), Is.EqualTo(2));
			Assert.That(reader.GetTableRowSize(table), Is.EqualTo(4));
			var at = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(table);
			if (unowned)
			{
				BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(at), 0);
				BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(at + 4), 0);
			}
			else BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(at + 2), 2);
		}
		AssertRefused(part, unowned ? "unowned property or event rows" : events ? "invalid event map" : "invalid property map");
	}

	[Test]
	public void MergerRefusesAnEntryPoint() =>
		AssertRefused(Part(SecondVocabulary, "namespace NS { public class Program { static void Main() { } } }", OutputKind.ConsoleApplication), "without an entry point");

	[Test]
	public void MergerRefusesManagedResources() =>
		AssertUnsupported(Part(SecondVocabulary, PlainPart, resources: [new ResourceDescription("data", () => new MemoryStream([1, 2, 3]), true)]), "ManifestResource table");

	[Test]
	public void MergerRefusesPlatformInvoke() =>
		AssertUnsupported(Part(SecondVocabulary, "namespace NS { public class Program { [System.Runtime.InteropServices.DllImport(\"x\")] static extern void F(); } }"),
			"ModuleRef table");

	[Test]
	public void MergerRefusesMarshalling() =>
		AssertUnsupported(Part(SecondVocabulary, "namespace NS { public struct Program { [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] public string S; } }"),
			"FieldMarshal table");

	private const string TypeForwarder = "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(System.Exception))] ";

	[Test]
	public void MergerKeepsTypeForwardersInTheirOriginalImage()
	{
		var part = Part(SecondVocabulary, TypeForwarder + PlainPart);
		AssertUnsupported(part, "ExportedType table");
		Assert.That(Assembly.Load(part).GetType(typeof(Exception).FullName, throwOnError: true), Is.EqualTo(typeof(Exception)));
	}

	[Test]
	public void UnsupportedMetadataDoesNotHideAMalformedPart()
	{
		var forwarder = Part(FirstVocabulary, TypeForwarder + PlainPart);
		var malformed = PartWithResourceDirectorySize(SecondVocabulary, 8);
		Assert.That(() => MergeParts(forwarder, malformed), Throws.TypeOf<UnitMergeException>().With.Message.Contain("resource directory outside its image"));
	}

	[TestCase(false), TestCase(true)]
	public void CanonicalTypePreflight(bool earlierCollision)
	{
		var forwarder = Part(FirstVocabulary, TypeForwarder + PlainPart);
		var collision = earlierCollision ? " namespace X { class Twice { } } namespace Y { class Twice { } }" : "";
		var malformed = Part(SecondVocabulary, PlainPart + collision + " public class Outside { }");
		Assert.That(() => MergeParts(forwarder, malformed), Throws.TypeOf<UnitMergeException>().With.Message.Contain("outside its unit's namespace"));
	}

	[Test]
	public void MergerRefusesAReservedMetadataTable()
	{
		var part = Part(SecondVocabulary, PlainPart);
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			var tables = Enum.GetValues<TableIndex>().Count(table => reader.GetTableRowCount(table) != 0);
			// The Module table follows the 24-byte table header and the row count of each present table.
			var present = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.Module) - 16 - tables * 4;
			var mask = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(part.AsSpan(present));
			System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(part.AsSpan(present), mask | (1UL << 45));
		}
		AssertRefused(part, "malformed");
	}

	[Test]
	public void MergerRefusesAPublicTypeOutsideItsNamespace() =>
		AssertRefused(Part(SecondVocabulary, PlainPart + " public class Outside { }"), "outside its unit's namespace");

	[Test]
	public void MergerRefusesTwoTypesOfOneNameOutsideItsNamespace() =>
		AssertUnsupported(Part(SecondVocabulary, PlainPart + " namespace X { class Twice { } } namespace Y { class Twice { } }"), "two top-level types named Twice");

	// The type takes the part's namespace, which the name serialized in the attribute value would not follow.
	[TestCase(6), TestCase(43), TestCase(46)]
	public void MergerRefusesAnAttributeNamingAMovedType(int length)
	{
		var name = "Helper" + new string('x', length - 6);
		var part = Part(SecondVocabulary, $"namespace NS {{ [Mark(typeof({name}))] public class Program {{ }} "
			+ $"public class MarkAttribute : System.Attribute {{ public MarkAttribute(System.Type type) {{ }} }} }} class {name} {{ }}");
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			var program = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(type => reader.GetString(type.Name) == "Program");
			var attribute = reader.GetCustomAttribute(program.GetCustomAttributes().Single());
			var value = reader.GetBlobReader(attribute.Value);
			Assert.That(value.ReadUInt16(), Is.EqualTo(1), "custom attribute prolog");
			Assert.That(value.ReadByte(), Is.EqualTo(length), "the SerString length byte can also spell + or .");
			Assert.That(System.Text.Encoding.UTF8.GetString(value.ReadBytes(length)), Is.EqualTo(name));
		}
		AssertUnsupported(part, "names its type " + name);
	}

	[Test]
	public void MergerRefusesOtherAssemblyAttributes() =>
		AssertUnsupported(Part(SecondVocabulary, "[assembly: System.Reflection.AssemblyTitle(\"other\")] " + PlainPart), "other assembly attributes");

	[Test]
	public void MergerRefusesAnotherAssemblyVersion() =>
		AssertRefused(Part(SecondVocabulary, "[assembly: System.Reflection.AssemblyVersion(\"1.2.3.4\")] " + PlainPart), "version");

	[Test]
	public void MergerRefusesGlobalMethods() =>
		AssertUnsupported(Part(SecondVocabulary, "namespace NS { public class Program { [System.Runtime.CompilerServices.ModuleInitializer] internal static void Init() { } } }"),
			"global fields or methods");

	[Test]
	public void MergerRefusesDebugInformation() =>
		AssertUnsupported(Part(SecondVocabulary, PlainPart, emit: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded)), "debug directory entry");

	[Test]
	public void MergerRefusesWin32ResourcesBesideTheVersion()
	{
		var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
		var compilation = CSharpCompilation.Create(UnitNames.AssemblyPlaceholder(SecondVocabulary, 0), [], references);
		using var icon = new MemoryStream(File.ReadAllBytes(Path.Combine(RepositoryRoot, "assets", "Keysharp.ico")));
		using var win32 = compilation.CreateDefaultWin32Resources(versionResource: true, noManifest: true, manifestContents: null, iconInIcoFormat: icon);
		AssertUnsupported(Part(SecondVocabulary, PlainPart, win32: win32), "Win32 resources other than its version");
	}

	[TestCase(8), TestCase(int.MaxValue)]
	public void MergerRefusesATruncatedResourceDirectory(int size) =>
		AssertRefused(PartWithResourceDirectorySize(SecondVocabulary, size), "resource directory outside its image");

	private static byte[] PartWithResourceDirectorySize(ulong vocabulary, int size)
	{
		var compilation = CSharpCompilation.Create(UnitNames.AssemblyPlaceholder(vocabulary, 0));
		using var win32 = compilation.CreateDefaultWin32Resources(versionResource: true, noManifest: true, manifestContents: null, iconInIcoFormat: null);
		var part = Part(vocabulary, PlainPart, win32: win32);
		var peOffset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(part.AsSpan(0x3C));
		var optionalHeader = peOffset + 24;
		var magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(part.AsSpan(optionalHeader));
		var resources = optionalHeader + (magic == 0x20B ? 112 : 96) + 2 * 8;
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(resources + 4), size);
		return part;
	}

	[Test]
	public void MergerRefusesAPartNamedOtherwise() =>
		AssertRefused(Part(SecondVocabulary, PlainPart, name: "Other"), "not named by its vocabulary");

	[Test]
	public void UnsupportedMergeGroupRunsAlongsideMergedUnits()
	{
		var main = Write(("five.ahk", "#CSharp\npublic static object Five() => 5L;\n#EndCSharp\n"),
			("seven.ahk", "#CSharp\n[return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Struct)]\npublic static object Seven() => 7L;\n#EndCSharp\n"),
			("six.ahk", "Six() => 6\n"),
			("main.ahk", Directives + "#Import \"five.ahk\" {Five}\n#Import \"six.ahk\" {Six}\n#Import \"seven.ahk\" {Seven}\nFileAppend(Five() + Six() + Seven(), \"*\")\n"));
		CompiledUnitLoader.MergingOverride = true;
		var (bytes, diagnostics, result) = new CompilerHelper().CompileCodeToByteArray(main, "main", sourceIsFile: true);
		Assert.That(bytes, Is.Not.Null, diagnostics);
		var graph = result.RuntimeGraph;
		var merged = graph.Merged.Single();
		// Inline C# gives the planner real Roslyn images with a metadata form ordinary lowering does not emit today.
		var separate = Enumerable.Range(0, graph.Instances.Length).Except(merged.Instances).ToArray();
		Assert.That(separate.Select(index => Path.GetFileName(InstanceFile(graph, index))), Is.EquivalentTo(new[] { "five.ahk", "seven.ahk" }));
		result.UnitPlan = result.UnitPlan with { Merging = separate };
		var reports = CompilerHelper.MergeUnits(result);
		Assert.That(reports.Select(report => report.CodeId), Is.EqualTo(new[] { merged.CodeId }));
		using var written = new MemoryStream();
		CompiledUnitLoader.WriteRuntimeGraph(written, result.RuntimeGraph);
		written.Position = 0;
		var loading = CompiledUnitFormat.Read(written);
		Assert.That(loading.Merged.Single().Instances, Is.EqualTo(merged.Instances));
		Assert.That(RunAssembly(CompiledUnitLoader.Load(loading, isCompiled: false)), Is.EqualTo("18"));

		var unit = graph.GetUnit(graph.Instances[separate[0]].CodeId);
		var other = graph.GetUnit(graph.Instances[separate[1]].CodeId);
		result.RuntimeGraph = graph with { Units = [.. graph.Units.Select(item => item == unit
			? item with { CodeImage = other.CodeImage } : item)] };
		Assert.That(() => CompilerHelper.MergeUnits(result), Throws.TypeOf<UnitMergeException>().With.Message.Contain("not named by its vocabulary"));
	}

	// Program.F is `call G; ret`, a tiny body: its header byte, the call and its token, then ret.
	private static int FBody(byte[] image)
	{
		using var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(image));
		var reader = pe.GetMetadataReader();
		var method = reader.MethodDefinitions.Select(reader.GetMethodDefinition).Single(definition => reader.GetString(definition.Name) == "F");
		var section = pe.PEHeaders.SectionHeaders.Single(header => method.RelativeVirtualAddress >= header.VirtualAddress
			&& method.RelativeVirtualAddress < header.VirtualAddress + header.VirtualSize);
		var at = method.RelativeVirtualAddress - section.VirtualAddress + section.PointerToRawData;
		Assert.That((image[at] & 3, image[at + 1], image[at + 6]), Is.EqualTo((2, 0x28, 0x2A)), "F is call G; ret");
		return at;
	}

	[Test]
	public void MergerRefusesAnUnknownOpcode()
	{
		var part = Part(SecondVocabulary, PlainPart);
		part[FBody(part) + 6] = 0xA6;
		AssertRefused(part, "opcode the merger does not know: 0xA6");
	}

	[TestCase(-1), TestCase(int.MaxValue)]
	public void MergerRefusesAnInvalidSwitchCount(int count)
	{
		var part = Part(SecondVocabulary, PlainPart);
		var at = FBody(part);
		part[at + 1] = 0x45;
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(at + 2), count);
		AssertRefused(part, "malformed switch instruction");
	}

	[Test]
	public void MergerRefusesATokenOfAnotherKind()
	{
		var part = Part(SecondVocabulary, PlainPart);
		part[FBody(part) + 5] = 0x1A;
		AssertRefused(part, "IL token of kind ModuleReference");
	}

	[TestCase(0x04000001, "token of the wrong kind for its opcode"), TestCase(0x06000000, "nil IL token")]
	public void MergerRefusesAnInvalidCallToken(int token, string reason)
	{
		var part = Part(SecondVocabulary, PlainPart);
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(FBody(part) + 2), token);
		AssertRefused(part, reason);
	}

	[Test]
	public void DefinitionRowBounds()
	{
		var part = Part(FirstVocabulary, PlainPart);
		int methods;
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
			methods = pe.GetMetadataReader().MethodDefinitions.Count;
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(FBody(part) + 2), 0x06000000 | (methods + 1));
		Assert.That(() => MergeParts(part, Part(SecondVocabulary, PlainPart)),
			Throws.TypeOf<UnitMergeException>().With.Message.Contain("invalid MethodDefinition row"));
	}

	[Test]
	public void TypeReferenceCycle()
	{
		var part = Part(SecondVocabulary, PlainPart);
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			Assert.That(reader.GetTableRowSize(TableIndex.TypeRef), Is.EqualTo(6), "the fixture uses narrow metadata indices");
			var at = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.TypeRef);
			System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(part.AsSpan(at),
				(ushort)CodedIndex.ResolutionScope(MetadataTokens.TypeReferenceHandle(1)));
		}
		AssertRefused(part, "cycle in its type references");
	}

	[Test]
	public void MergerRefusesAnUnknownSignatureElement()
	{
		var part = Part(SecondVocabulary, PlainPart);
		using (var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(part)))
		{
			var reader = pe.GetMetadataReader();
			var field = reader.FieldDefinitions.Select(reader.GetFieldDefinition).Single(definition => reader.GetString(definition.Name) == "X");
			var at = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.Blob) + reader.GetHeapOffset(field.Signature);
			Assert.That((part[at], part[at + 1], part[at + 2]), Is.EqualTo((2, 0x06, 0x08)), "X is an int field");
			part[at + 2] = 0x17;
		}
		AssertRefused(part, "signature element of type 0x17");
	}
}
