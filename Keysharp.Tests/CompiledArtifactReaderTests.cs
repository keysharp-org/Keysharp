using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Tests;

/// <summary>
/// Reading the compiled-unit resource of an artifact from its file bytes. Fixtures are managed wrappers built
/// with Roslyn and patched where a malformed layout is needed; none of them is loaded or executed.
/// </summary>
[TestFixture, Category("Internal"), Category("Curated"), NonParallelizable]
public class CompiledArtifactReaderTests
{
	private const string Name = CompiledUnitFormat.ResourceName;
	private static readonly byte[] payload = Bytes(1, 3001);

	private static readonly Lazy<byte[]> wrapper = new(() => Emit("ArtifactReaderFixture", [(Name, payload)]));

	private string root;

	[SetUp]
	public void CreateRoot()
	{
		root = Path.Combine(Path.GetTempPath(), "ks-artifact-reader-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
	}

	[TearDown]
	public void DeleteRoot()
	{
		try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
	}

	[Test]
	public void UnrelatedResources()
	{
		var last = Emit("ArtifactReaderUnrelated", [("Alpha", Bytes(2, 17)), (Name + ".Extra", Bytes(3, 40)), ("Keysharp.CompiledUni", Bytes(4, 9)),
			("keysharp.compiledunit", Bytes(5, 12)), (Name, payload)]);
		var first = Emit("ArtifactReaderUnrelatedFirst", [(Name, payload), ("Zeta", Bytes(6, 4096))]);
		var empty = Emit("ArtifactReaderEmpty", [("Alpha", Bytes(7, 3)), (Name, [])]);

		Assert.That(Read(last).Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(Read(first).Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(Read(empty).Payload, Is.Empty);
		var requested = CompiledArtifactReader.Read(last, "fixture", name => name == "Alpha");
		Assert.That(requested.Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(requested.Resources.Keys, Is.EqualTo(new[] { "Alpha" }));
		Assert.That(requested.Resources["Alpha"], Is.EqualTo(Bytes(2, 17)).AsCollection);
	}

	[Test]
	public void MissingResource()
	{
		Assert.That(Read(Emit("ArtifactReaderNone", [])), Is.Null);
		Assert.That(Read(Emit("ArtifactReaderOther", [("Alpha", payload), (Name + "s", payload)])), Is.Null);
		Assert.That(Read(Emit("ArtifactReaderLower", [(Name.ToLowerInvariant(), payload)])), Is.Null);
		Assert.That(Read(Emit("ArtifactReaderUpper", [(Name.ToUpperInvariant(), payload)])), Is.Null);
	}

	[Test]
	public void DuplicateResources()
	{
		// Compilers refuse duplicate names, so emit a same-length sibling and rename it in the string heap.
		const string sibling = "Keysharp.CompiledPrograX";
		var image = Emit("ArtifactReaderDuplicate", [(Name, payload), (sibling, Bytes(8, 20))]);
		var at = SingleIndex(image, Encoding.UTF8.GetBytes(sibling + "\0"));
		Encoding.UTF8.GetBytes(Name).CopyTo(image, at);

		using (var pe = new PEReader(new MemoryStream(image)))
		{
			var metadata = pe.GetMetadataReader();
			Assert.That(metadata.ManifestResources.Count(h => metadata.GetString(metadata.GetManifestResource(h).Name) == Name), Is.EqualTo(2));
		}

		Fails(image, "more than one");
	}

	[Test]
	public void LinkedResources()
	{
		File.WriteAllBytes(Path.Combine(root, "linked.bin"), payload);
		var linked = Emit("ArtifactReaderLinked", [("Alpha", Bytes(9, 5))], linked: [(Name, "linked.bin", payload)]);
		var unrelatedLink = Emit("ArtifactReaderLinkedOther", [(Name, payload)], linked: [("Other", "linked.bin", payload)]);

		using (var pe = new PEReader(new MemoryStream(linked)))
		{
			var metadata = pe.GetMetadataReader();
			var resource = metadata.ManifestResources.Select(metadata.GetManifestResource).Single(r => metadata.GetString(r.Name) == Name);
			Assert.That(resource.Implementation.Kind, Is.EqualTo(HandleKind.AssemblyFile));
		}

		Assert.That(() => Read(linked), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("links"));
		Assert.That(Read(unrelatedLink).Payload, Is.EqualTo(payload).AsCollection);
	}

	[Test]
	public void TruncatedInput()
	{
		var image = wrapper.Value;
		var layout = Layout(image);
		var cuts = new[]
		{
			0, 1, 2, 0x3C, 0x40, layout.Headers.PEHeaderStartOffset + 4, layout.Headers.PEHeader.SizeOfHeaders - 1,
			layout.Headers.MetadataStartOffset + layout.Headers.MetadataSize / 2, layout.LengthOffset + 2,
			layout.LengthOffset + 4 + payload.Length / 2, layout.LengthOffset + 4 + payload.Length, image.Length - 1,
		};

		foreach (var cut in cuts)
			Assert.That(() => Read(image[..cut]), Throws.InstanceOf<InvalidDataException>(), $"cut at {cut} of {image.Length}");
	}

	[Test]
	public void MalformedResourceRanges()
	{
		var image = wrapper.Value;
		var layout = Layout(image);
		var directorySize = layout.Headers.CorHeader.ResourcesDirectory.Size;
		var corResources = layout.Headers.CorHeaderStartOffset + 24;
		var remaining = (uint)(directorySize - layout.ResourceOffset - 4);

		Fails(Patch(image, layout.LengthOffset, uint.MaxValue), "extending beyond the CLR resources directory");
		Fails(Patch(image, layout.LengthOffset, remaining + 1), "extending beyond the CLR resources directory");
		Fails(Patch(image, layout.RowOffset, uint.MaxValue), "outside the");
		Fails(Patch(image, layout.RowOffset, uint.MaxValue - 2), "outside the");
		Fails(Patch(image, layout.RowOffset, (uint)directorySize - 3), "outside the");
		Fails(Patch(image, layout.RowOffset, (uint)directorySize), "outside the");
		Fails(Patch(image, corResources, 0u), "no CLR resources directory");
		Fails(Patch(image, corResources + 4, 0u), "no CLR resources directory");
		Fails(Patch(image, corResources + 4, uint.MaxValue), "no CLR resources directory");
		Fails(Patch(image, corResources + 4, 0x7FFFFFF0u), "beyond the file data");
		Fails(Patch(image, corResources, 0x7FFFFF00u), "outside every section");

		// The directory's own section: present in the file but not mapped past VirtualSize, then not in the file.
		var section = layout.SectionTableOffset + 40 * layout.SectionIndex;
		var relative = (uint)(layout.Headers.CorHeader.ResourcesDirectory.RelativeVirtualAddress - layout.Headers.SectionHeaders[layout.SectionIndex].VirtualAddress);
		Fails(Patch(image, section + 8, relative + 1), "beyond the file data");
		Fails(Patch(image, section + 16, 0x7FFFFE00u), "beyond the end of the file");

		// An exactly fitting length is valid and returns the padding after the payload as part of it.
		var widened = Read(Patch(image, layout.LengthOffset, remaining));
		Assert.That(widened.Payload[..payload.Length], Is.EqualTo(payload).AsCollection);
		Assert.That(widened.Payload, Has.Length.EqualTo(remaining));
	}

	[Test]
	public void UnsupportedImageKinds()
	{
		var image = (byte[])wrapper.Value.Clone();
		var headers = Layout(image).Headers;
		// Zero the CLI header directory entry (index 14) so the PE no longer describes managed code.
		var cliDirectory = headers.PEHeaderStartOffset + (headers.PEHeader.Magic == PEMagic.PE32Plus ? 112 : 96) + 14 * 8;
		Fails(Patch(Patch(image, cliDirectory, 0u), cliDirectory + 4, 0u), "not a managed assembly");

		var module = Emit("ArtifactReaderModule", [(Name, payload)], kind: OutputKind.NetModule);
		Fails(module, "without an assembly manifest");
		Fails(Encoding.ASCII.GetBytes("MZ not really a portable executable"), "not a valid managed assembly");
	}

	[Test]
	public void Pe32AndPe32Plus()
	{
		foreach (var (platform, magic) in new[]
		{
			(Microsoft.CodeAnalysis.Platform.AnyCpu, PEMagic.PE32),
			(Microsoft.CodeAnalysis.Platform.X86, PEMagic.PE32),
			(Microsoft.CodeAnalysis.Platform.X64, PEMagic.PE32Plus),
			(Microsoft.CodeAnalysis.Platform.Arm64, PEMagic.PE32Plus),
		})
		{
			var image = Emit("ArtifactReader" + platform, [("Alpha", Bytes(10, 33)), (Name, payload)], platform: platform);
			Assert.That(Layout(image).Headers.PEHeader.Magic, Is.EqualTo(magic), platform.ToString());
			Assert.That(Read(image).Payload, Is.EqualTo(payload).AsCollection, platform.ToString());
		}
	}

	[Test]
	public void SignedWrappers()
	{
		var keyFile = Path.Combine(root, "fixture.snk");
		using (var rsa = new RSACryptoServiceProvider(1024))
			File.WriteAllBytes(keyFile, rsa.ExportCspBlob(true));

		var signed = Emit("ArtifactReaderSigned", [(Name, payload)], keyFile: keyFile);
		var headers = Layout(signed).Headers;
		Assert.That(headers.CorHeader.Flags.HasFlag(CorFlags.StrongNameSigned), Is.True);
		Assert.That(headers.CorHeader.StrongNameSignatureDirectory.Size, Is.GreaterThan(0));

		Assert.That(Read(signed).Payload, Is.EqualTo(payload).AsCollection);

		// A synthetic certificate table tests the file overlay; its data is not a valid Authenticode signature.
		var certificate = WithCertificateTable(signed);
		Assert.That(Layout(certificate).Headers.PEHeader.CertificateTableDirectory.Size, Is.GreaterThan(0));
		Assert.That(Read(certificate).Payload, Is.EqualTo(payload).AsCollection);
	}

	[Test]
	public void PayloadIsIndependentOfInput()
	{
		var image = (byte[])wrapper.Value.Clone();
		var before = Read(image);
		var offset = Layout(image).LengthOffset + 4;
		var other = Bytes(11, payload.Length);
		other.CopyTo(image, offset);
		Assert.That(Read(image).Payload, Is.EqualTo(other).AsCollection);
		Assert.That(before.Payload, Is.EqualTo(payload).AsCollection);
	}

	[Test]
	public void ReadWithoutLoading()
	{
		var identity = "ArtifactReaderUnloaded" + Guid.NewGuid().ToString("N");
		var marker = "KS_ARTIFACT_READER_" + Guid.NewGuid().ToString("N");
		var image = Emit(identity, [(Name, payload)], marker: marker);
		var loaded = new ConcurrentQueue<string>();
		void Record(object sender, AssemblyLoadEventArgs e) => loaded.Enqueue(e.LoadedAssembly.GetName().Name);
		AppDomain.CurrentDomain.AssemblyLoad += Record;

		try
		{
			Assert.That(Read(image).Payload, Is.EqualTo(payload).AsCollection);
			Assert.That(() => Read(Patch(image, Layout(image).LengthOffset, uint.MaxValue)), Throws.InstanceOf<InvalidDataException>());
		}
		finally
		{
			AppDomain.CurrentDomain.AssemblyLoad -= Record;
		}

		AssertNeverLoaded(identity, loaded);
		Assert.That(Environment.GetEnvironmentVariable(marker), Is.Null, "the module initializer or entry point ran");
	}

	internal static void AssertNeverLoaded(string identity, IEnumerable<string> loadEvents)
	{
		Assert.That(loadEvents, Has.None.EqualTo(identity));
		Assert.That(AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name), Has.None.EqualTo(identity));
		Assert.That(AssemblyLoadContext.All.SelectMany(context => context.Assemblies).Select(a => a.GetName().Name), Has.None.EqualTo(identity));
	}

	private static CompiledArtifactPayload Read(byte[] image) => CompiledArtifactReader.Read(image, "fixture");

	private void Fails(byte[] image, string message) =>
		Assert.That(() => Read(image), Throws.InstanceOf<InvalidDataException>().With.Message.Contains(message));

	private static byte[] Bytes(int seed, int length)
	{
		var bytes = new byte[length];
		new System.Random(seed).NextBytes(bytes);
		return bytes;
	}

	private static byte[] Patch(byte[] image, int offset, uint value)
	{
		var copy = (byte[])image.Clone();
		BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
		return copy;
	}

	private static int SingleIndex(byte[] haystack, byte[] needle)
	{
		var at = haystack.AsSpan().IndexOf(needle);
		Assert.That(at, Is.GreaterThanOrEqualTo(0));
		Assert.That(haystack.AsSpan(at + 1).IndexOf(needle), Is.LessThan(0));
		return at;
	}

	private sealed record FixtureLayout(PEHeaders Headers, int SectionIndex, int SectionTableOffset, int RowOffset, long ResourceOffset, int LengthOffset);

	/// <summary>Locates the matching resource's table row and data through System.Reflection.Metadata, independently of the reader.</summary>
	private static FixtureLayout Layout(byte[] image)
	{
		using var pe = new PEReader(new MemoryStream(image));
		var headers = pe.PEHeaders;
		var metadata = pe.GetMetadataReader();
		var handle = metadata.ManifestResources.Single(h => metadata.GetString(metadata.GetManifestResource(h).Name) == Name);
		var resource = metadata.GetManifestResource(handle);
		var row = headers.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.ManifestResource)
			+ (MetadataTokens.GetRowNumber(handle) - 1) * metadata.GetTableRowSize(TableIndex.ManifestResource);
		Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(row)), Is.EqualTo(resource.Offset));
		var directory = headers.CorHeader.ResourcesDirectory;
		Assert.That(headers.TryGetDirectoryOffset(directory, out var directoryOffset), Is.True);
		return new FixtureLayout(headers, headers.GetContainingSectionIndex(directory.RelativeVirtualAddress),
			headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader, row, resource.Offset, directoryOffset + (int)resource.Offset);
	}

	private static byte[] WithCertificateTable(byte[] image)
	{
		var headers = Layout(image).Headers;
		var start = (image.Length + 7) & ~7;
		var certificate = new byte[24];
		BinaryPrimitives.WriteUInt32LittleEndian(certificate, (uint)certificate.Length);
		BinaryPrimitives.WriteUInt16LittleEndian(certificate.AsSpan(4), 0x0200); // WIN_CERT_REVISION_2_0
		BinaryPrimitives.WriteUInt16LittleEndian(certificate.AsSpan(6), 0x0002); // WIN_CERT_TYPE_PKCS_SIGNED_DATA
		Bytes(13, 16).CopyTo(certificate, 8);
		var result = new byte[start + certificate.Length];
		image.CopyTo(result, 0);
		certificate.CopyTo(result, start);
		var entry = headers.PEHeaderStartOffset + (headers.PEHeader.Magic == PEMagic.PE32Plus ? 112 : 96) + 4 * 8;
		BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(entry), (uint)start);
		BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(entry + 4), (uint)certificate.Length);
		return result;
	}

	private static readonly Lazy<MetadataReference[]> frameworkReferences = new(() =>
	{
		var names = new HashSet<string>(["System.Private.CoreLib", "System.Runtime"], StringComparer.OrdinalIgnoreCase);
		return [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
			.Where(path => names.Contains(Path.GetFileNameWithoutExtension(path))).Select(path => MetadataReference.CreateFromFile(path))];
	});

	/// <summary>
	/// A bootstrap-shaped wrapper whose module initializer, entry point and type initializer each leave evidence
	/// if anything executes them.
	/// </summary>
	private static byte[] Emit(string assemblyName, (string Name, byte[] Data)[] resources, (string Name, string File, byte[] Data)[] linked = null,
		Microsoft.CodeAnalysis.Platform platform = Microsoft.CodeAnalysis.Platform.AnyCpu, string keyFile = null, string marker = null,
		OutputKind kind = OutputKind.ConsoleApplication)
	{
		marker ??= "KS_ARTIFACT_READER_FIXTURE";
		var source = $$"""
			namespace ArtifactReaderFixture
			{
				public static class Program
				{
					public static int Main()
					{
						System.Environment.SetEnvironmentVariable("{{marker}}", "main");
						return Probe.Value;
					}
				}

				public static class Probe
				{
					public static int Value;
					static Probe() => throw new System.InvalidOperationException("The fixture's type initializer ran.");
				}

				internal static class Initializer
				{
					[System.Runtime.CompilerServices.ModuleInitializer]
					internal static void Run() => System.Environment.SetEnvironmentVariable("{{marker}}", "initializer");
				}
			}
			""";
		var options = new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release, deterministic: true, platform: platform);
		if (keyFile != null)
			options = options.WithCryptoKeyFile(keyFile).WithStrongNameProvider(new DesktopStrongNameProvider());
		var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
			frameworkReferences.Value, options);
		var descriptions = resources.Select(r => new ResourceDescription(r.Name, () => new MemoryStream(r.Data, writable: false), true))
			.Concat((linked ?? []).Select(r => new ResourceDescription(r.Name, r.File, () => new MemoryStream(r.Data, writable: false), true)));
		using var stream = new MemoryStream();
		var result = compilation.Emit(stream, manifestResources: descriptions);

		if (!result.Success)
			Assert.Fail(string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

		return stream.ToArray();
	}
}

/// <summary>A wrapper produced by the real compiler: the payload is byte-for-byte the packed unit it embeds.</summary>
[TestFixture, Category("Internal"), Category("Curated"), NonParallelizable]
public class CompiledArtifactReaderWrapperTests : TestRunner
{
	// With inline C# too, the program is one unit, whose interfaces the graph it carries completes from that C#.
	[TestCase("x := 1\n")]
	[TestCase("#CSharp\npublic static object Native(object Value) => Value;\npublic class Shape : Keysharp.Builtins.KeysharpObject { }\n#EndCSharp\nx := Native(1)\n")]
	public void CompiledScriptResource(string body)
	{
		var identity = "ArtifactReaderScript" + Guid.NewGuid().ToString("N");
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#ErrorStdOut\n" + body,
			CompilationName = identity,
			Output = ScriptCompilationOutput.Assembly,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		var resources = result.CompiledGraph.Application.Resources;
		var bytes = result.AssemblyBytes;
		// The program's own unit is the file that carries the graph, under the program's name, so the graph holds no image of it.
		bool IsProgram(CompiledUnit unit) => UnitLinker.WriteName(unit.CodeImage, identity).AsSpan().SequenceEqual(bytes);
		Assert.That(result.CompiledGraph.Units.Count(IsProgram), Is.EqualTo(1));
		var expected = CompiledUnitFormat.Pack(result.CompiledGraph with
		{
			Units = [.. result.CompiledGraph.Units.Select(unit => IsProgram(unit) ? new CompiledUnit { Descriptor = unit.Descriptor } : unit)],
			Application = result.CompiledGraph.Application with { Resources = new Dictionary<string, byte[]>(StringComparer.Ordinal) },
		});
		Assert.That(result.CompiledGraph.Application.Resources, Is.SameAs(resources));

		using (var pe = new PEReader(new MemoryStream(bytes)))
			Assert.That(pe.GetMetadataReader().GetString(pe.GetMetadataReader().GetAssemblyDefinition().Name), Is.EqualTo(identity));

		var read = CompiledArtifactReader.Read(bytes, "compiled script");
		Assert.That(read.Payload, Is.EqualTo(expected).AsCollection);
		Assert.That(CompiledUnitFormat.Unpack(read.Payload).Units.Select(unit => unit.IsCarrier), Is.EqualTo(new[] { true }));
		CompiledArtifactReaderTests.AssertNeverLoaded(identity, []);
	}
}
