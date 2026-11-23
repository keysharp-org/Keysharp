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
		var reader = new PEReader(System.Collections.Immutable.ImmutableArray.Create(merged)).GetMetadataReader();
		Assert.That(reader.GetString(reader.GetAssemblyDefinition().Name), Is.EqualTo(UnitNames.AssemblyPlaceholder(MergedVocabulary, 0)));
		Assert.That(reader.TypeDefinitions.Select(handle => reader.GetString(reader.GetTypeDefinition(handle).Namespace)).Where(ns => ns.Length != 0).Distinct(),
			Is.EquivalentTo(new[] { UnitNames.NamespacePlaceholder(MergedVocabulary, 1), UnitNames.NamespacePlaceholder(MergedVocabulary, 2) }),
			"each part's types, the compiler's own included, are in that part's namespace");
		Assert.That(MergeParts(Part(FirstVocabulary, PlainPart), Part(SecondVocabulary, PlainPart)), Is.EqualTo(merged), "the same input gives the same bytes");
	}

	private static void AssertRefused(byte[] part, string reason) =>
		Assert.That(() => MergeParts(Part(FirstVocabulary, PlainPart), part), Throws.TypeOf<UnitMergeException>().With.Message.Contain(reason));

	[Test]
	public void MergerRefusesAnEntryPoint() =>
		AssertRefused(Part(SecondVocabulary, "namespace NS { public class Program { static void Main() { } } }", OutputKind.ConsoleApplication), "without an entry point");

	[Test]
	public void MergerRefusesManagedResources() =>
		AssertRefused(Part(SecondVocabulary, PlainPart, resources: [new ResourceDescription("data", () => new MemoryStream([1, 2, 3]), true)]), "resources");

	[Test]
	public void MergerRefusesPlatformInvoke() =>
		AssertRefused(Part(SecondVocabulary, "namespace NS { public class Program { [System.Runtime.InteropServices.DllImport(\"x\")] static extern void F(); } }"),
			"ModuleRef table");

	[Test]
	public void MergerRefusesMarshalling() =>
		AssertRefused(Part(SecondVocabulary, "namespace NS { public struct Program { [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] public string S; } }"),
			"FieldMarshal table");

	[Test]
	public void MergerRefusesAPublicTypeOutsideItsNamespace() =>
		AssertRefused(Part(SecondVocabulary, PlainPart + " public class Outside { }"), "outside its unit's namespace");

	[Test]
	public void MergerRefusesTwoTypesOfOneNameOutsideItsNamespace() =>
		AssertRefused(Part(SecondVocabulary, PlainPart + " namespace X { class Twice { } } namespace Y { class Twice { } }"), "two top-level types named Twice");

	[Test]
	public void MergerRefusesOtherAssemblyAttributes() =>
		AssertRefused(Part(SecondVocabulary, "[assembly: System.Reflection.AssemblyTitle(\"other\")] " + PlainPart), "other assembly attributes");

	[Test]
	public void MergerRefusesAnotherAssemblyVersion() =>
		AssertRefused(Part(SecondVocabulary, "[assembly: System.Reflection.AssemblyVersion(\"1.2.3.4\")] " + PlainPart), "version");

	[Test]
	public void MergerRefusesGlobalMethods() =>
		AssertRefused(Part(SecondVocabulary, "namespace NS { public class Program { [System.Runtime.CompilerServices.ModuleInitializer] internal static void Init() { } } }"),
			"global fields or methods");

	[Test]
	public void MergerRefusesDebugInformation() =>
		AssertRefused(Part(SecondVocabulary, PlainPart, emit: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded)), "debug directory entry");

	[Test]
	public void MergerRefusesWin32ResourcesBesideTheVersion()
	{
		var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
		var compilation = CSharpCompilation.Create(UnitNames.AssemblyPlaceholder(SecondVocabulary, 0), [], references);
		using var icon = new MemoryStream(File.ReadAllBytes(Path.Combine(RepositoryRoot, "assets", "Keysharp.ico")));
		using var win32 = compilation.CreateDefaultWin32Resources(versionResource: true, noManifest: true, manifestContents: null, iconInIcoFormat: icon);
		AssertRefused(Part(SecondVocabulary, PlainPart, win32: win32), "Win32 resources other than its version");
	}

	[Test]
	public void MergerRefusesAPartNamedOtherwise() =>
		AssertRefused(Part(SecondVocabulary, PlainPart, name: "Other"), "not named by its vocabulary");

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

	[Test]
	public void MergerRefusesATokenOfAnotherKind()
	{
		var part = Part(SecondVocabulary, PlainPart);
		part[FBody(part) + 5] = 0x1A;
		AssertRefused(part, "IL token of kind ModuleReference");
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
