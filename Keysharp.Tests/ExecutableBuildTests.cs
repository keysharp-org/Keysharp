namespace Keysharp.Tests;

/// <summary>The parts of --compile:exe that are decided in this process, which run the same on every platform.</summary>
[TestFixture, Category("Internal"), Category("Curated")]
public class ExecutableBuildTests : TestRunner
{
	/// <summary>The Info.plist of a macOS GUI script's .app takes its identity from the manifest, or a derived one.</summary>
	[TestCase("1.2", "1.2.0"), TestCase("1.2.3", "1.2.3"), TestCase("1.2.3.4", "1.2.3")]
	public void MacBundleInfoPlist(string version, string shortVersion)
	{
		static Dictionary<string, string> Entries(System.Xml.Linq.XDocument plist) => plist.Root.Element("dict").Elements("key")
			.ToDictionary(key => key.Value, key => key.ElementsAfterSelf().First() is var value && value.Name.LocalName == "string" ? value.Value : value.Name.LocalName);

		var declared = Entries(Keysharp.Main.MacAppBundle.InfoPlist(new AppManifest
		{
			Name = "My Tool", ApplicationId = "com.example.MyTool", Version = version, Copyright = "(c) Example",
		}, "mytool", "mytool.icns"));
		Assert.That(declared["CFBundleIdentifier"], Is.EqualTo("com.example.MyTool"));
		Assert.That(declared["CFBundleName"], Is.EqualTo("My Tool"));
		Assert.That(declared["CFBundleDisplayName"], Is.EqualTo("My Tool"));
		Assert.That(declared["CFBundleExecutable"], Is.EqualTo("mytool"));
		Assert.That(declared["CFBundleShortVersionString"], Is.EqualTo(shortVersion));
		Assert.That(declared["CFBundleVersion"], Is.EqualTo(shortVersion));
		Assert.That(declared["NSHumanReadableCopyright"], Is.EqualTo("(c) Example"));
		Assert.That(declared["CFBundlePackageType"], Is.EqualTo("APPL"));
		Assert.That(declared["NSHighResolutionCapable"], Is.EqualTo("true"));
		Assert.That(declared["NSAppleEventsUsageDescription"], Does.Contain("Apple Events"));
		Assert.That(declared["CFBundleIconFile"], Is.EqualTo("mytool.icns"));

		var bare = Entries(Keysharp.Main.MacAppBundle.InfoPlist(null, "probe", null));
		Assert.That(bare["CFBundleIdentifier"], Is.EqualTo("org.keysharp.script.probe"));
		Assert.That(bare["CFBundleName"], Is.EqualTo("probe"));
		Assert.That(bare.Keys, Has.None.AnyOf("CFBundleVersion", "CFBundleShortVersionString", "NSHumanReadableCopyright", "CFBundleIconFile"));

		var underscored = Entries(Keysharp.Main.MacAppBundle.InfoPlist(new AppManifest { ApplicationId = "io.github.foo_bar.App" }, "app", null));
		Assert.That(underscored["CFBundleIdentifier"], Is.EqualTo("io.github.foo-bar.App"));
	}

	/// <summary>A .app is built from what the executable's image carries.</summary>
	[Test]
	public void MacBundleApplication()
	{
		var root = Directory.CreateTempSubdirectory("keysharp-bundle-application-").FullName;
		try
		{
			var icon = Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code", "Gui", "monkey.ico");
			File.Copy(icon, Path.Combine(root, "app.ico"));
			File.WriteAllText(Path.Combine(root, "main.ahk"), "#ErrorStdOut\n#Warn All, StdOut\n"
				+ "#App { Icon: \"app.ico\", ApplicationId: \"com.example.Bundle\" }\n#TrayIcon \"app.ico\"\nx := 1\n");
			var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = Path.Combine(root, "main.ahk"),
				CompilationName = "main",
				Output = ScriptCompilationOutput.Executable,
			});
			Assert.That(compilation.Success, Is.True, compilation.ErrorText);
			var (manifest, bytes) = Keysharp.Main.MacAppBundle.ReadApplication(compilation.AssemblyBytes, "main");
			Assert.That(manifest.ApplicationId, Is.EqualTo("com.example.Bundle"));
			Assert.That(bytes, Is.EqualTo(File.ReadAllBytes(icon)));
		}
		finally { Directory.Delete(root, true); }
	}

	[TestCase("Tool", "org.keysharp.script.Tool")]
	[TestCase("My Tool.v2", "org.keysharp.script.My-Tool-v2")]
	[TestCase("Ünï", "org.keysharp.script.n-216999f2")]
	[TestCase("世界", "org.keysharp.script.app-33650a36")]
	[TestCase("my_tool", "org.keysharp.script.my-tool")]
	[TestCase("...", "org.keysharp.script.app")]
	[TestCase(null, "org.keysharp.script.app")]
	public void DefaultApplicationId(string name, string expected)
	{
		Assert.That(Keysharp.Main.MacAppBundle.DefaultApplicationId(name), Is.EqualTo(expected));
		Assert.That(AppManifest.IsValidApplicationId(expected));
	}

	/// <summary>sips reads only the first image of an .ico, so the .icns is made from an .ico holding only the largest.</summary>
	[Test]
	public void LargestIcon()
	{
		// Two images, 16 and 0 (meaning 256) pixels wide, with three and two bytes of data after the 38-byte directory.
		byte[] ico = [0, 0, 1, 0, 2, 0,
			16, 16, 0, 0, 1, 0, 32, 0, 3, 0, 0, 0, 38, 0, 0, 0,
			0, 0, 0, 0, 1, 0, 32, 0, 2, 0, 0, 0, 41, 0, 0, 0,
			0xA1, 0xA2, 0xA3, 0xB1, 0xB2];
		Assert.That(Keysharp.Main.MacAppBundle.LargestIcon(ico), Is.EqualTo(new byte[] { 0, 0, 1, 0, 1, 0,
			0, 0, 0, 0, 1, 0, 32, 0, 2, 0, 0, 0, 22, 0, 0, 0, 0xB1, 0xB2 }));

		// Images of one size are told apart by color depth, 4 and 32 bits here.
		byte[] depths = [0, 0, 1, 0, 2, 0,
			16, 16, 0, 0, 1, 0, 4, 0, 1, 0, 0, 0, 38, 0, 0, 0,
			16, 16, 0, 0, 1, 0, 32, 0, 1, 0, 0, 0, 39, 0, 0, 0,
			0xA1, 0xB1];
		Assert.That(Keysharp.Main.MacAppBundle.LargestIcon(depths), Is.EqualTo(new byte[] { 0, 0, 1, 0, 1, 0,
			16, 16, 0, 0, 1, 0, 32, 0, 1, 0, 0, 0, 22, 0, 0, 0, 0xB1 }));
	}

	/// <summary>A self-contained Keysharp, such as the MSIX package, refuses to build an executable it could not start.</summary>
	[Test]
	public void SelfContainedRuntimeConfig()
	{
		Assert.That(Keysharp.Main.Program.IsSelfContained(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Keysharp.runtimeconfig.json"))), Is.False);
		Assert.That(Keysharp.Main.Program.IsSelfContained("""
			{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.9"}]}}
			"""), Is.True);
	}

	[Test]
	public void CompileExeDestination()
	{
		var root = Directory.CreateTempSubdirectory("keysharp-dest-").FullName;

		try
		{
			var existing = Directory.CreateDirectory(Path.Combine(root, "existing")).FullName;
			Assert.That(Keysharp.Main.Program.ResolveCompileExeOutput(existing, "script"), Is.EqualTo((existing, "script")));
			// Resolving a destination creates nothing; the build creates a missing folder and removes it if the build fails.
			var created = Path.Combine(root, "created");
			Assert.That(Keysharp.Main.Program.ResolveCompileExeOutput(created + Path.DirectorySeparatorChar, "script"), Is.EqualTo((created, "script")));
			Assert.IsFalse(Directory.Exists(created));
			var nested = Path.Combine(root, "nested");
			// Only the extension the platform gives the output is taken off: .exe on Windows alone.
			Assert.That(Keysharp.Main.Program.ResolveCompileExeOutput(Path.Combine(nested, "Tool.exe"), "script"),
				Is.EqualTo((nested, OperatingSystem.IsWindows() ? "Tool" : "Tool.exe")));
			Assert.That(Keysharp.Main.Program.ResolveCompileExeOutput(Path.Combine(nested, "tool-1.2"), "script"), Is.EqualTo((nested, "tool-1.2")));
			// An extension alone leaves the script's name.
			if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
				Assert.That(Keysharp.Main.Program.ResolveCompileExeOutput(Path.Combine(nested, OperatingSystem.IsWindows() ? ".exe" : ".app"), "script"),
					Is.EqualTo((nested, "script")));
			// On macOS a .app path names the bundle even when it exists; elsewhere an existing folder is one to write in.
			var bundle = Directory.CreateDirectory(Path.Combine(root, "Tool.app")).FullName;
			Assert.That(Keysharp.Main.Program.ResolveCompileExeOutput(bundle, "script"),
				Is.EqualTo(OperatingSystem.IsMacOS() ? (root, "Tool") : (bundle, "script")));
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}

	/// <summary>
	/// Builds a bundle with the installed SDK's own host tools, which also checks that every argument SdkHost names still binds
	/// to their parameters.
	/// </summary>
	[Test]
	public void SdkHostBundles()
	{
		var sdk = installedSdk.Value;

		if (sdk == null)
			Assert.Ignore("no .NET SDK for this runtime is installed");

		var root = Directory.CreateTempSubdirectory("keysharp-bundle-").FullName;

		try
		{
			var hostName = OperatingSystem.IsWindows() ? "app.exe" : "app";
			var host = Path.Combine(root, "host-" + hostName);
			var text = Path.Combine(root, "payload.txt");
			File.WriteAllText(text, "payload");
			var payload = Path.Combine(root, "payload.dll");
			Keysharp.Internals.Os.DeploymentPaths.WritePayload(payload, [new(text, "data\\payload.txt")]);
			sdk.CreateAppHost(host, "app.dll", false, null);
			var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
			// The host would extract a file that is no assembly, so the bundler leaves it out, and Keysharp carries it in the
			// payload assembly, which the host serves from the executable.
			sdk.Bundle(host, hostName, "app", output, [new(text, "data\\payload.txt"), new(payload, "Keysharp.Deployment.dll")]);
			Assert.That(BundledFiles(Path.Combine(output, hostName)), Is.EqualTo(new[] { "Keysharp.Deployment.dll" }));

			var context = new System.Runtime.Loader.AssemblyLoadContext("payload", isCollectible: true);
			try
			{
				// From a stream, so that the file is not held open when the folder is deleted.
				Assembly carried;
				using (var stream = File.OpenRead(payload))
					carried = context.LoadFromStream(stream);
				Assert.That(carried.GetName().Name, Is.EqualTo(Keysharp.Internals.Os.DeploymentPaths.PayloadName));
				using var reader = new StreamReader(carried.GetManifestResourceStream("data/payload.txt"));
				Assert.That(reader.ReadToEnd(), Is.EqualTo("payload"));
			}
			finally { context.Unload(); }
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}

	private static readonly Lazy<Keysharp.Main.SdkHost> installedSdk = new(Keysharp.Main.SdkHost.Find);

	/// <summary>The paths a single-file bundle carries, read from its manifest as the .NET host reads it.</summary>
	internal static string[] BundledFiles(string executable) => [.. BundleEntries(executable).Select(entry => entry.Path)];

	/// <summary>The files an executable built by --compile:exe carries in its payload assembly, by their relative paths.</summary>
	internal static string[] CarriedFiles(string executable)
	{
		var entry = BundleEntries(executable).Single(entry => entry.Path == Keysharp.Internals.Os.DeploymentPaths.PayloadName + ".dll");
		var image = new byte[entry.Size];
		using (var stream = File.OpenRead(executable))
		{
			stream.Position = entry.Offset;
			stream.ReadExactly(image);
		}
		using var pe = new System.Reflection.PortableExecutable.PEReader(System.Collections.Immutable.ImmutableArray.Create(image));
		var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
		return [.. metadata.ManifestResources.Select(handle => metadata.GetString(metadata.GetManifestResource(handle).Name))];
	}

	private static (long Offset, long Size, string Path)[] BundleEntries(string executable)
	{
		var sdk = installedSdk.Value;

		if (sdk == null)
			Assert.Ignore("no .NET SDK for this runtime is installed");

		object[] arguments = [executable, 0L];
		Assert.That((bool)sdk.HostModelType("Bundle.Bundler").GetMethod("IsBundle").Invoke(null, arguments), Is.True, executable);
		using var reader = new BinaryReader(File.OpenRead(executable));
		reader.BaseStream.Position = (long)arguments[1];
		var major = reader.ReadUInt32();
		_ = reader.ReadUInt32();
		var count = reader.ReadInt32();
		_ = reader.ReadString();

		// Version 2 added the deps.json and runtimeconfig.json locations and the flags; version 6 the compressed size.
		if (major >= 2)
			reader.BaseStream.Position += 4 * sizeof(long) + sizeof(ulong);

		return [.. Enumerable.Range(0, count).Select(_ =>
		{
			var offset = reader.ReadInt64();
			var size = reader.ReadInt64();
			reader.BaseStream.Position += (major >= 6 ? 1 : 0) * sizeof(long) + 1;
			return (offset, size, reader.ReadString());
		})];
	}

	[Test]
	public void SdkHostVersions()
	{
		WithSdkRoot(root =>
		{
			_ = WriteSdk(root, $"{Major}.0.99");
			_ = WriteSdk(root, $"{Major}.0.100-preview.9");
			var preview = WriteSdk(root, $"{Major}.0.100-preview.10");
			var candidate = WriteSdk(root, $"{Major}.0.100-rc.1");
			var release = WriteSdk(root, $"{Major}.0.100");
			_ = WriteSdk(root, $"{Major * 10}.0.100");
			_ = WriteSdk(root, $"{Major}.bad");
			File.Delete(Path.Combine(WriteSdk(root, $"{Major}.0.999"), Keysharp.Main.SdkHost.HostModelFileName));
			File.Delete(Path.Combine(WriteSdk(root, $"{Major}.0.998"), "AppHostTemplate", Keysharp.Main.SdkHost.AppHostFileName));

			Assert.That(Keysharp.Main.SdkHost.Find([root])?.Root, Is.EqualTo(release));
			Directory.Delete(release, true);
			Assert.That(Keysharp.Main.SdkHost.Find([root])?.Root, Is.EqualTo(candidate));
			Directory.Delete(candidate, true);
			Assert.That(Keysharp.Main.SdkHost.Find([root])?.Root, Is.EqualTo(preview));
		});
	}

	[Test]
	public void SdkHostMetadata()
	{
		WithSdkRoot(root =>
		{
			var fallback = WriteSdk(root, $"{Major}.0.100");
			var preferred = WriteSdk(root, $"{Major}.0.200");
			var metadata = Path.Combine(preferred, "Microsoft.NETCoreSdk.BundledVersions.props");
			var rid = RuntimeInformation.RuntimeIdentifier;
			var runtimeRid = $"<NETCoreSdkRuntimeIdentifier>{rid}</NETCoreSdkRuntimeIdentifier>";
			var portableRid = $"<NETCoreSdkPortableRuntimeIdentifier>{rid}</NETCoreSdkPortableRuntimeIdentifier>";

			File.Delete(metadata);
			Assert.That(Keysharp.Main.SdkHost.Find([root])?.Root, Is.EqualTo(fallback));

			foreach (var contents in new[] { "<Project>", "<Project />",
				$"<Project><PropertyGroup><NETCoreSdkPortableRuntimeIdentifier>other-rid</NETCoreSdkPortableRuntimeIdentifier>{runtimeRid}</PropertyGroup></Project>" })
			{
				File.WriteAllText(metadata, contents);
				Assert.That(Keysharp.Main.SdkHost.Find([root])?.Root, Is.EqualTo(fallback), contents);
			}

			foreach (var properties in new[] { runtimeRid,
				"<NETCoreSdkPortableRuntimeIdentifier />" + runtimeRid,
				portableRid + "<NETCoreSdkRuntimeIdentifier>other-rid</NETCoreSdkRuntimeIdentifier>" })
			{
				File.WriteAllText(metadata, $"<Project><PropertyGroup>{properties}</PropertyGroup></Project>");
				Assert.That(Keysharp.Main.SdkHost.Find([root])?.Root, Is.EqualTo(preferred), properties);
			}
		});
	}

	[TestCase("ubuntu.24.04-x64", Architecture.X64, "linux-x64")]
	[TestCase("alpine.3.20-arm64", Architecture.Arm64, "linux-musl-arm64")]
	[TestCase("linux-musl-x64", Architecture.X64, "linux-musl-x64")]
	[TestCase("osx.15-arm64", Architecture.Arm64, "osx-arm64")]
	[TestCase("win10-arm64", Architecture.Arm64, "win-arm64")]
	public void SdkHostPortableRuntime(string rid, Architecture architecture, string expected) =>
		Assert.That(Keysharp.Main.SdkHost.PortableRuntimeIdentifier(rid, architecture), Is.EqualTo(expected));

	[Test]
	public void SdkHostRoots()
	{
		WithSdkRoot(root =>
		{
			var first = Path.Combine(root, "first");
			var second = Path.Combine(root, "second");
			_ = WriteSdk(first, $"{Major - 1}.0.100");
			var fallback = WriteSdk(second, $"{Major}.0.200");
			Assert.That(Keysharp.Main.SdkHost.Find([null, "\0", first, second])?.Root, Is.EqualTo(fallback));
			Assert.That(Keysharp.Main.SdkHost.Find([first]), Is.Null);
			var preferred = WriteSdk(first, $"{Major}.0.100");
			Assert.That(Keysharp.Main.SdkHost.Find([first, second])?.Root, Is.EqualTo(preferred));

			var variable = $"DOTNET_ROOT_{RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()}";
			var previous = Environment.GetEnvironmentVariable(variable);
			var previousRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");

			try
			{
				Environment.SetEnvironmentVariable(variable, first);
				Environment.SetEnvironmentVariable("DOTNET_ROOT", second);
				Assert.That(Keysharp.Main.SdkHost.Find()?.Root, Is.EqualTo(preferred));
			}
			finally
			{
				Environment.SetEnvironmentVariable(variable, previous);
				Environment.SetEnvironmentVariable("DOTNET_ROOT", previousRoot);
			}
		});
	}

	private static readonly int Major = int.Parse(Script.dotNetMajorVersion);

	// An SDK directory with the two files SdkHost needs and the metadata naming this runtime's RID.
	private static string WriteSdk(string root, string version)
	{
		var directory = Path.Combine(root, "sdk", version);
		Directory.CreateDirectory(Path.Combine(directory, "AppHostTemplate"));
		File.WriteAllText(Path.Combine(directory, "AppHostTemplate", Keysharp.Main.SdkHost.AppHostFileName), "apphost");
		File.WriteAllText(Path.Combine(directory, Keysharp.Main.SdkHost.HostModelFileName), "hostmodel");
		File.WriteAllText(Path.Combine(directory, "Microsoft.NETCoreSdk.BundledVersions.props"),
			$"<Project><PropertyGroup><NETCoreSdkPortableRuntimeIdentifier>{RuntimeInformation.RuntimeIdentifier}</NETCoreSdkPortableRuntimeIdentifier></PropertyGroup></Project>");
		return directory;
	}

	private static void WithSdkRoot(Action<string> action)
	{
		var root = Directory.CreateTempSubdirectory("keysharp-sdk-").FullName;

		try
		{
			action(root);
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}
}
