using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Tests;

/// <summary>
/// An offline NuGet feed holding one package, Owned.Fixture 1.0.0, built here: a managed assembly whose
/// <c>Owned.Fixture.Value.Get()</c> returns the given text, and a native asset for this runtime. A script directory is
/// pointed at the feed and a package cache of its own by a nuget.config, so nothing is fetched from the network.
/// </summary>
internal static class OwnedPackageFeed
{
	internal const string Directive = "#Package Owned.Fixture 1.0.0\n";
	internal const string InlineValue = "#CSharp\npublic static object PackageValue() => Owned.Fixture.Value.Get();\n#EndCSharp\n";
	internal static readonly string NativeAsset = $"runtimes/{RuntimeInformation.RuntimeIdentifier}/native/owned-native.dat";

	/// <summary>Writes the package. Its assembly is compiled against the running framework's own assemblies, or with
	/// <paramref name="referenceAssemblies"/> against the SDK's reference assemblies, as a published package is, which a
	/// project built by the SDK needs.</summary>
	internal static void WritePackage(string feed, string value, bool referenceAssemblies = false)
	{
		if (Keysharp.Internals.Os.PackageResolver.Elevated)
			Assert.Ignore("Package restoration requires a process with a trusted user cache.");
		_ = Directory.CreateDirectory(feed);
		var package = Path.Combine(feed, "owned.fixture.1.0.0.nupkg");
		File.Delete(package);
		using var zip = ZipFile.Open(package, ZipArchiveMode.Create);
		Write(zip, "Owned.Fixture.nuspec", System.Text.Encoding.UTF8.GetBytes("""
			<?xml version="1.0" encoding="utf-8"?>
			<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
			  <metadata><id>Owned.Fixture</id><version>1.0.0</version><authors>Keysharp tests</authors><description>Owned fixture.</description></metadata>
			</package>
			"""));
		Write(zip, "lib/netstandard2.0/Owned.Fixture.dll", Assembly(value, referenceAssemblies));
		Write(zip, NativeAsset, System.Text.Encoding.UTF8.GetBytes("native-" + value));
	}

	internal static void Configure(string directory, string feed, string cache)
	{
		_ = Directory.CreateDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "nuget.config"), $"""
			<?xml version="1.0" encoding="utf-8"?>
			<configuration>
			  <config><add key="globalPackagesFolder" value="{cache}" /></config>
			  <packageSources><clear /><add key="owned" value="{feed}" /></packageSources>
			</configuration>
			""");
	}

	private static byte[] Assembly(string value, bool referenceAssemblies)
	{
		var tree = CSharpSyntaxTree.ParseText($"namespace Owned.Fixture {{ public static class Value {{ public static string Get() => \"{value}\"; }} }}");
		var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
		MetadataReference[] references = referenceAssemblies ? [MetadataReference.CreateFromFile(ReferenceAssembly("System.Runtime.dll"))]
			: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location), MetadataReference.CreateFromFile(Path.Combine(runtime, "System.Runtime.dll"))];
		var compilation = CSharpCompilation.Create("Owned.Fixture", [tree], references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
		using var stream = new MemoryStream();
		var result = compilation.Emit(stream);
		Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
		return stream.ToArray();
	}

	// The newest reference pack of the running framework's major version in the installation running the tests.
	private static string ReferenceAssembly(string name)
	{
		var major = Environment.Version.Major;
		var packs = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location), "..", "..", "..", "packs", "Microsoft.NETCore.App.Ref"));
		var pack = (Directory.Exists(packs) ? Directory.GetDirectories(packs) : [])
			.Select(directory => (Directory: directory, Version: Version.TryParse(Path.GetFileName(directory), out var version) ? version : null))
			.Where(candidate => candidate.Version?.Major == major).OrderByDescending(candidate => candidate.Version).FirstOrDefault().Directory;
		if (pack == null)
			Assert.Ignore($"No .NET {major} reference pack is installed beside the running framework.");
		return Path.Combine(pack, "ref", $"net{major}.0", name);
	}

	private static void Write(ZipArchive zip, string name, byte[] bytes)
	{
		using var entry = zip.CreateEntry(name).Open();
		entry.Write(bytes);
	}
}
