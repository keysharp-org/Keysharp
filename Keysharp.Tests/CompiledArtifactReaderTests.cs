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
	private const int Unlimited = int.MaxValue;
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

		Assert.That(Read(Write("last.cks", last)).Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(Read(Write("first.cks", first)).Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(Read(Write("empty.cks", empty)).Payload, Is.Empty);
	}

	[Test]
	public void WholeFileHash()
	{
		var path = Write("hash.cks", wrapper.Value);
		var result = Read(path);

		Assert.That(result.FileHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(wrapper.Value))));
		Assert.That(result.FileHash, Does.Match("^[0-9A-F]{64}$"));
	}

	[Test]
	public void MissingResource()
	{
		Assert.That(Read(Write("none.cks", Emit("ArtifactReaderNone", []))), Is.Null);
		Assert.That(Read(Write("other.cks", Emit("ArtifactReaderOther", [("Alpha", payload), (Name + "s", payload)]))), Is.Null);
		Assert.That(Read(Write("lower.cks", Emit("ArtifactReaderLower", [(Name.ToLowerInvariant(), payload)]))), Is.Null);
		Assert.That(Read(Write("upper.cks", Emit("ArtifactReaderUpper", [(Name.ToUpperInvariant(), payload)]))), Is.Null);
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

		Assert.That(() => Read(Write("linked.cks", linked)), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("links"));
		Assert.That(Read(Write("linked-other.cks", unrelatedLink)).Payload, Is.EqualTo(payload).AsCollection);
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
			Assert.That(() => Read(Write("cut.cks", image[..cut])), Throws.InstanceOf<InvalidDataException>(), $"cut at {cut} of {image.Length}");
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
		var widened = Read(Write("widened.cks", Patch(image, layout.LengthOffset, remaining)));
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
	public void ReadLimits()
	{
		var image = wrapper.Value;
		var path = Write("limits.cks", image);

		Assert.That(CompiledArtifactReader.Read(path, image.Length, payload.Length).Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(() => CompiledArtifactReader.Read(path, image.Length - 1, Unlimited),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("byte limit"));
		Assert.That(() => CompiledArtifactReader.Read(path, Unlimited, payload.Length - 1),
			Throws.InstanceOf<InvalidDataException>().With.Message.Contains("byte limit"));
		Assert.That(() => CompiledArtifactReader.Read(path, -1, Unlimited), Throws.InstanceOf<ArgumentOutOfRangeException>());
		Assert.That(() => CompiledArtifactReader.Read(path, Unlimited, -1), Throws.InstanceOf<ArgumentOutOfRangeException>());
	}

	[Test]
	public void PositionBeyondEnd()
	{
		using var stream = new ReportedLengthStream(wrapper.Value, wrapper.Value.Length);
		stream.Position = stream.Length + 1;
		Assert.That(() => CompiledArtifactReader.Read(stream, "past-end", Unlimited, Unlimited),
			Throws.InstanceOf<IOException>().With.Message.Contains("position beyond its length"));
		Assert.That(stream.BytesRead, Is.Zero);
	}

	[Test]
	public void ChangingAndUnboundedStreams()
	{
		var image = wrapper.Value;
		byte[] grown = [.. image, .. new byte[4096]];

		var growing = new ReportedLengthStream(grown, image.Length);
		Assert.That(() => CompiledArtifactReader.Read(growing, "grow", image.Length, Unlimited), Throws.InstanceOf<IOException>().With.Message.Contains("changed"));
		Assert.That(growing.BytesRead, Is.EqualTo(image.Length + 1));

		var shrinking = new ReportedLengthStream(image[..^100], image.Length);
		Assert.That(() => CompiledArtifactReader.Read(shrinking, "shrink", Unlimited, Unlimited), Throws.InstanceOf<IOException>().With.Message.Contains("changed"));

		var unbounded = new ForwardOnlyStream(grown);
		Assert.That(() => CompiledArtifactReader.Read(unbounded, "pipe", image.Length, Unlimited), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("byte limit"));
		Assert.That(unbounded.BytesRead, Is.EqualTo(image.Length + 1));

		Assert.That(CompiledArtifactReader.Read(new ForwardOnlyStream(image), "pipe", image.Length, Unlimited).Payload, Is.EqualTo(payload).AsCollection);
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
			Assert.That(Read(Write(platform + ".cks", image)).Payload, Is.EqualTo(payload).AsCollection, platform.ToString());
		}
	}

	[Test]
	public void SignedWrappers()
	{
		var keyFile = Path.Combine(root, "fixture.snk");
		using (var rsa = new RSACryptoServiceProvider(1024))
			File.WriteAllBytes(keyFile, rsa.ExportCspBlob(true));

		var unsigned = Emit("ArtifactReaderSigned", [(Name, payload)]);
		var signed = Emit("ArtifactReaderSigned", [(Name, payload)], keyFile: keyFile);
		var headers = Layout(signed).Headers;
		Assert.That(headers.CorHeader.Flags.HasFlag(CorFlags.StrongNameSigned), Is.True);
		Assert.That(headers.CorHeader.StrongNameSignatureDirectory.Size, Is.GreaterThan(0));

		var strongNamed = Read(Write("signed.cks", signed));
		Assert.That(strongNamed.Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(strongNamed.FileHash, Is.Not.EqualTo(Read(Write("unsigned.cks", unsigned)).FileHash));

		// A synthetic certificate table tests the file overlay; its data is not a valid Authenticode signature.
		var certificate = WithCertificateTable(signed);
		Assert.That(Layout(certificate).Headers.PEHeader.CertificateTableDirectory.Size, Is.GreaterThan(0));
		var certificateBearing = Read(Write("certificate.cks", certificate));
		Assert.That(certificateBearing.Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(certificateBearing.FileHash, Is.Not.EqualTo(strongNamed.FileHash));
	}

	[Test]
	public void PathReplacementHash()
	{
		var path = Write("replaced.cks", wrapper.Value);
		var created = File.GetCreationTimeUtc(path);
		var written = File.GetLastWriteTimeUtc(path);
		var before = Read(path);

		var other = Bytes(11, payload.Length);
		var staged = Write("staged.tmp", Emit("ArtifactReaderFixture", [(Name, other)]));
		Assert.That(new FileInfo(staged).Length, Is.EqualTo(wrapper.Value.Length));
		File.Move(staged, path, overwrite: true);
		File.SetCreationTimeUtc(path, created);
		File.SetLastWriteTimeUtc(path, written);
		var after = Read(path);

		Assert.That(after.FileHash, Is.Not.EqualTo(before.FileHash));
		Assert.That(after.Payload, Is.EqualTo(other).AsCollection);
		Assert.That(before.Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(before.FileHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(wrapper.Value))));
	}

	[Test]
	public void AtomicReplacementSnapshot()
	{
		var path = Write("open.cks", wrapper.Value);
		var other = Bytes(12, payload.Length);
		var staged = Write("open.tmp", Emit("ArtifactReaderFixture", [(Name, other)]));

		// File.Replace is ReplaceFile on Windows and rename(2) elsewhere; both need the reader to share deletion.
		CompiledArtifactPayload snapshot;
		using (var stream = CompiledArtifactReader.Open(path))
		{
			File.Replace(staged, path, null);
			snapshot = CompiledArtifactReader.Read(stream, path, Unlimited, Unlimited);
		}

		Assert.That(snapshot.Payload, Is.EqualTo(payload).AsCollection);
		Assert.That(snapshot.FileHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(wrapper.Value))));
		Assert.That(Read(path).Payload, Is.EqualTo(other).AsCollection);
	}

	[Test]
	public void ConcurrentWriters()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Only Windows enforces file sharing modes between processes and handles.");

		var path = Write("writer.cks", wrapper.Value);
		using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
			Assert.That(() => Read(path), Throws.InstanceOf<IOException>());

		using (CompiledArtifactReader.Open(path))
			Assert.That(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), Throws.InstanceOf<IOException>());
	}

	[Test]
	public void RelocatedFileHash()
	{
		var path = Write("moved.cks", wrapper.Value);
		var before = Read(path);
		var target = Path.Combine(root, "elsewhere", "renamed.cks");
		Directory.CreateDirectory(Path.GetDirectoryName(target));
		File.Move(path, target);

		Assert.That(Read(target).FileHash, Is.EqualTo(before.FileHash));
	}

	[Test]
	public void DistinctWrapperHashes()
	{
		var left = Read(Write("left.cks", Emit("ArtifactReaderLeft", [(Name, payload)])));
		var right = Read(Write("right.cks", Emit("ArtifactReaderRight", [(Name, payload)])));

		Assert.That(left.Payload, Is.EqualTo(right.Payload).AsCollection);
		Assert.That(left.FileHash, Is.Not.EqualTo(right.FileHash));
		Assert.That(left.Payload, Is.Not.SameAs(right.Payload));
	}

	[Test]
	public void ReadWithoutLoading()
	{
		var identity = "ArtifactReaderUnloaded" + Guid.NewGuid().ToString("N");
		var marker = "KS_ARTIFACT_READER_" + Guid.NewGuid().ToString("N");
		var image = Emit(identity, [(Name, payload)], marker: marker);
		var path = Write("unloaded.cks", image);
		var loaded = new ConcurrentQueue<string>();
		void Record(object sender, AssemblyLoadEventArgs e) => loaded.Enqueue(e.LoadedAssembly.GetName().Name);
		AppDomain.CurrentDomain.AssemblyLoad += Record;

		try
		{
			Assert.That(Read(path).Payload, Is.EqualTo(payload).AsCollection);
			Assert.That(() => Read(Write("unloaded-bad.cks", Patch(image, Layout(image).LengthOffset, uint.MaxValue))), Throws.InstanceOf<InvalidDataException>());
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

	private string Write(string name, byte[] bytes)
	{
		var path = Path.Combine(root, name);
		File.WriteAllBytes(path, bytes);
		return path;
	}

	private static CompiledArtifactPayload Read(string path) => CompiledArtifactReader.Read(path, Unlimited, Unlimited);

	private void Fails(byte[] image, string message) =>
		Assert.That(() => Read(Write("malformed.cks", image)), Throws.InstanceOf<InvalidDataException>().With.Message.Contains(message));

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

	/// <summary>A seekable stream whose reported length differs from the bytes it yields, as when a file changes during a read.</summary>
	private sealed class ReportedLengthStream(byte[] actual, long reported) : MemoryStream(actual, writable: false)
	{
		internal long BytesRead { get; private set; }
		public override long Length => reported;

		// A MemoryStream subclass routes span reads through this overload, so counting here sees every byte once.
		public override int Read(byte[] buffer, int offset, int count)
		{
			var read = base.Read(buffer, offset, count);
			BytesRead += read;
			return read;
		}

		public override int ReadByte()
		{
			var value = base.ReadByte();
			if (value >= 0) BytesRead++;
			return value;
		}
	}

	private sealed class ForwardOnlyStream(byte[] data) : Stream
	{
		private readonly MemoryStream inner = new(data, writable: false);
		internal long BytesRead { get; private set; }
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		public override int Read(byte[] buffer, int offset, int count)
		{
			var read = inner.Read(buffer, offset, count);
			BytesRead += read;
			return read;
		}
	}
}

/// <summary>A wrapper produced by the real compiler: the payload is byte-for-byte the packed unit it embeds.</summary>
[TestFixture, Category("Internal"), Category("Curated"), NonParallelizable]
public class CompiledArtifactReaderWrapperTests : TestRunner
{
	[Test]
	public void CompiledScriptResource()
	{
		var identity = "ArtifactReaderScript" + Guid.NewGuid().ToString("N");
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#ErrorStdOut\nx := 1\n",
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

		var path = Path.Combine(Path.GetTempPath(), identity + ".cks");
		File.WriteAllBytes(path, bytes);

		try
		{
			var read = CompiledArtifactReader.Read(path, int.MaxValue, int.MaxValue);
			Assert.That(read.Payload, Is.EqualTo(expected).AsCollection);
			foreach (var unit in CompiledUnitFormat.Unpack(read.Payload).Units.Where(unit => !unit.IsCarrier))
				Assert.That(unit.CodeImage, Is.EqualTo(result.CompiledGraph.GetUnit(unit.Descriptor.CodeId).CodeImage));
			Assert.That(read.FileHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(bytes))));
			CompiledArtifactReaderTests.AssertNeverLoaded(identity, []);
		}
		finally
		{
			File.Delete(path);
		}
	}
}
