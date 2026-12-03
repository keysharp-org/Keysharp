using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class AppManifestTests : TestRunner
{
	[Test]
	public void EmbeddedValidation()
	{
		AppManifest[] samples =
		[
			new() { TrayIcon = "icons/library.dll", TrayIconNumber = 2 },
			new() { Icon = "assets/app.ico" },
		];

		foreach (var sample in samples)
			Assert.That(Assert.Throws<InvalidDataException>(() =>
				AppManifest.FromBinary(sample.WriteBinary(), _ => null, "sample")).Message, Does.Contain("payload is missing"));

		foreach (var (sample, resource) in new[]
		{
			(new AppManifest { Icon = "assets/app.ico" }, AppManifest.IconResourceName),
			(new AppManifest { TrayIcon = "assets/tray.png" }, AppManifest.TrayIconResourceName),
		})
			Assert.That(Assert.Throws<InvalidDataException>(() => AppManifest.FromBinary(sample.WriteBinary(),
				name => name == resource ? new MemoryStream([0, 0, 1, 0, 1, 0]) : null, "sample")).Message,
				Does.Contain("structurally valid ICO"));

		var binary = new AppManifest { Icon = "assets/app.ico" }.WriteBinary();
		Assert.That(Assert.Throws<InvalidDataException>(() => AppManifest.FromBinary(binary,
			_ => throw new IOException("cannot open icon"), "binary manifest")).Message,
			Does.Contain("binary manifest").And.Contain("cannot open icon"));
	}

	[Test]
	public void FailureIsolation()
	{
		var programType = LoadProgram([0xff]);
		var previous = Script.TheScript;
		_ = Assert.Throws<InvalidDataException>(() => new Script(programType));
		Assert.That(Script.TheScript, Is.SameAs(previous));
	}

	[TestCase(" classic ", "Classic")]
	[TestCase("SYSTEM", "System")]
	[TestCase("dark", "Dark")]
	public void GuiTheme(string value, string expected)
	{
		Assert.IsTrue(Script.TryNormalizeGuiTheme(value, out var actual));
		Assert.That(actual, Is.EqualTo(expected));
		Assert.That(Script.TryNormalizeGuiTheme("Neon", out _), Is.False);
	}

	[Test]
	public void ReadContract()
	{
		foreach (var version in new[] { "1", "1.2.3.4.5", "1.65535", "1.-2" })
		{
			Assert.That(AppManifest.IsValidAssemblyVersion(version), Is.False);
			Assert.That(Assert.Throws<InvalidDataException>(() =>
				RoundTrip(new() { Version = version })).Message, Does.Contain("'version'"));
		}

		foreach (var version in new[] { "0.0", "0.65534.2.3" })
		{
			Assert.IsTrue(AppManifest.IsValidAssemblyVersion(version));
			Assert.That(RoundTrip(new() { Version = version }).Version, Is.EqualTo(version));
		}

		var invalid = new (AppManifest Manifest, string Message)[]
		{
			(new() { Files = null }, "file list"),
			(new() { Files = [null] }, "non-empty strings"),
			(new() { Title = "" }, "'title' must not be empty"),
			(new() { DesktopEntry = "" }, "'desktopEntry' must not be empty"),
			(new() { GuiTheme = "Neon" }, "Unknown guiTheme"),
			(new() { SingleInstance = "Maybe" }, "Unknown singleInstance"),
			(new() { Icon = "/assets/app.ico" }, "'icon'"),
			(new() { Icon = "assets\\app.ico" }, "'icon'"),
			(new() { Icon = "assets/app.png" }, "'icon'"),
			(new() { TrayIcon = "./tray.ico" }, "'trayIcon'"),
			(new() { TrayIcon = "icons.dll", TrayIconNumber = 0 }, "'trayIconNumber'"),
			(new() { TrayIcon = "icons.dll", TrayIconNumber = 2, TrayIconResource = "AppIcon" }, "mutually exclusive"),
			(new() { TrayIconNumber = 2 }, "requires a custom"),
			(new() { TrayIcon = "icons.dll", NoTrayIcon = true }, "cannot be true"),
			(new() { TrayIcon = "icons.dll", TrayIconResource = "   " }, "non-empty managed resource"),
			(new() { Files = ["assets\\file.txt"] }, "'files'"),
			(new() { Files = ["assets/*.txt"] }, "wildcards"),
			(new() { Files = ["a.txt", "A.txt"] }, "duplicate"),
		};

		foreach (var (sample, message) in invalid)
			Assert.That(Assert.Throws<InvalidDataException>(() => RoundTrip(sample)).Message,
				Does.Contain("#App manifest").And.Contain(message));

		var manifest = RoundTrip(new() { Icon = "assets/app.ICO", NoTrayIcon = true, Files = ["assets/file.txt"] });
		Assert.That(manifest.Icon, Is.EqualTo("assets/app.ICO"));
		Assert.IsTrue(manifest.TrayIconSuppressed);
		Assert.That(manifest.Files, Is.EqualTo(["assets/file.txt"]).AsCollection);

		foreach (var number in new[] { long.MinValue, -12L, long.MaxValue })
			Assert.That(RoundTrip(new() { TrayIcon = "icons.dll", TrayIconNumber = number }).TrayIconNumber, Is.EqualTo(number));
	}

	[Test]
	public void ReadsEveryWrittenKey()
	{
		AppManifest[] samples =
		[
			new()
			{
				Name = "RoundTrip", Title = "Title", Description = "Description", Configuration = "Release", Company = "Company",
				Product = "Product", Copyright = "Copyright", Trademark = "Trademark", Version = "1.2.3.4", Icon = "assets/app.ico",
				TrayIcon = "icons/library.dll", NoTrayIcon = false, TrayIconNumber = -12, GuiTheme = "Dark", SingleInstance = "Force",
				ConsoleApp = true, HookMutexName = "RoundTripMutex", DesktopEntry = "org.keysharp.roundtrip", Files = ["assets/a.txt"]
			},
			new() { TrayIcon = "icons/library.dll", TrayIconResource = "ApplicationIcon" },
		];

		// The manifest's public properties are its keys.
		var keys = typeof(AppManifest).GetProperties();
		foreach (var key in keys)
			Assert.That(samples.Any(sample => key.GetValue(sample) != null), $"No sample sets '{key.Name}'.");

		foreach (var sample in samples)
		{
			var read = RoundTrip(sample);
			foreach (var key in keys)
				Assert.That(key.GetValue(read), Is.EqualTo(key.GetValue(sample)), key.Name);
		}

		Assert.That(AppManifest.FromBinary(null, _ => null, "none"), Is.Null);
		var truncated = samples[0].WriteBinary()[..^1];
		Assert.That(Assert.Throws<InvalidDataException>(() => AppManifest.FromBinary(truncated, _ => null, "truncated")).Message,
			Does.Contain("truncated is invalid"));
		var invalidUtf8 = samples[0].WriteBinary();
		invalidUtf8[invalidUtf8.AsSpan().IndexOf(Encoding.UTF8.GetBytes(samples[0].Name))] = 0xff;
		Assert.That(Assert.Throws<InvalidDataException>(() => AppManifest.FromBinary(invalidUtf8, _ => null, "manifest sample")).Message,
			Does.Contain("manifest sample is invalid").And.Contain("Invalid UTF-8"));
	}

	[Test]
	public void FileCountBounds()
	{
		var empty = new AppManifest().WriteBinary();
		var forged = new byte[empty.Length + (256 << 10)];
		empty.CopyTo(forged, 0);
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(forged.AsSpan(empty.Length - sizeof(int)), 256 << 10);
		Assert.Throws<InvalidDataException>(() => AppManifest.FromBinary(forged, _ => null, "manifest"));

		var before = GC.GetAllocatedBytesForCurrentThread();
		try
		{
			_ = AppManifest.FromBinary(forged, _ => null, "manifest");
			Assert.Fail("An impossible file count was accepted.");
		}
		catch (InvalidDataException)
		{
		}
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(allocated, Is.LessThan(1L << 20), "an impossible file count is rejected before allocating its array");
	}

	[TestCase("keysharp")]
	[TestCase("com.example.My-Tool2")]
	[TestCase("io.github.foo_bar.App")]
	[TestCase("example.product.desktop")]
	[TestCase("example.product.DESKTOP")]
	[TestCase("exämple.tool")]
	[TestCase(" example.product ")]
	public void DesktopEntryRoundTrip(string entry) =>
		Assert.That(RoundTrip(new() { DesktopEntry = entry }).DesktopEntry, Is.EqualTo(entry));

#if LINUX
	[TestCase(null, "declared.product", "declared.product.desktop")]
	[TestCase("environment.product", "declared.product", "declared.product.desktop")]
	[TestCase(" environment.product ", null, "environment.product.desktop")]
	[TestCase(" ", null, "keysharp.desktop")]
	[TestCase("environment.product.desktop", null, "environment.product.desktop")]
	[TestCase(null, null, "keysharp.desktop")]
	public void ResolveDesktopEntry(string environmentValue, string declaredValue, string expected) =>
		Assert.That(LinuxDesktopIdentity.ResolveDesktopEntryId(environmentValue, declaredValue), Is.EqualTo(expected));
#endif
	[Test]
	public void TrayDefaults()
	{
		var manifest = new AppManifest { TrayIcon = "assets/tray.png", TrayIconNumber = -12 };
		using var script = new Script(LoadProgram(manifest.WriteBinary(), (AppManifest.TrayIconResourceName, MinimalIcon())));
		Assert.That(Accessors.A_IconFile, Is.Empty);
		Assert.That(Accessors.A_IconNumber, Is.EqualTo(1L));
	}

	[TestCase(false), TestCase(true)]
	public void ManagedTrayInputs(bool linked)
	{
		var root = Directory.CreateTempSubdirectory("ks-managed-tray-").FullName;
		using var cleanup = new TestDirectory(root);
		var first = File.ReadAllBytes(Path.Combine(RepositoryRoot, "assets", "Keysharp.ico"));
		var second = File.ReadAllBytes(Path.Combine(RepositoryRoot, "assets", "Keysharp_s.ico"));
		var library = Path.Combine(root, "ManagedTray.dll");
		byte[] ResourceBytes(byte[] icon)
		{
			using var data = new MemoryStream();
			using (var writer = new System.Resources.ResourceWriter(data))
			{
				writer.AddResource("First", icon);
				writer.AddResource("Second:Icon", second);
				writer.Generate();
			}
			return data.ToArray();
		}
		void Emit(string target, byte[] icon, string culture = null)
		{
			var bytes = ResourceBytes(icon);
			var name = culture == null ? "ManagedTray" : "ManagedTray.resources";
			var source = culture == null ? "internal class Marker {}" : $"[assembly: System.Reflection.AssemblyCulture(\"{culture}\")] internal class Marker {{}}";
			var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
				[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
			var resource = culture == null ? "ManagedTray.resources" : $"ManagedTray.{culture}.resources";
			if (linked) File.WriteAllBytes(Path.Combine(root, "icons.resources"), bytes);
			using (var output = File.Create(target + ".new"))
			{
				var description = linked
					? new ResourceDescription(resource, "icons.resources", () => new MemoryStream(bytes), true)
					: new ResourceDescription(resource, () => new MemoryStream(bytes), true);
				var result = compilation.Emit(output, manifestResources: [description]);
				Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
			}
			File.Move(target + ".new", target, overwrite: true);
		}
		Emit(library, first);
		var saved = Script.TheScript;
		var culture = CultureInfo.CurrentUICulture;
		Script.TheScript = null;
		CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
		try
		{
			using var inputs = CompileInputs.Start();
			var manifest = new AppManifest();
			var loaded = LoadManagedTrayIcon(manifest, library, "First", out var error);
			if (linked && !loaded)
			{
				Assert.That(manifest.TrayIconBytes, Is.Null, error);
				Assert.That(inputs.Entries, Is.Empty, "an unsupported linked resource produces no successful input");
				return;
			}
			Assert.That(loaded, Is.True, error);
			var input = inputs.Entries.Single();
			Assert.That(input.Value, Is.EqualTo(CompileInputs.Hash(manifest.TrayIconBytes)));
			Assert.That(HoldsManagedTrayInput(input.Kind, input.Name, input.Value), Is.True, "cold managed validation needs no Script");
			Assert.That(LoadManagedTrayIcon(manifest, library, "Second:Icon", out error), Is.True, error);
			var other = inputs.Entries.Single(entry => entry.Name != input.Name);
			Assert.That(other.Value, Is.Not.EqualTo(input.Value));
			Assert.That(HoldsManagedTrayInput(input.Kind, input.Name, other.Value), Is.False, "selector identity is part of the input");
			if (linked)
			{
				CollectResourceLoaders();
				File.WriteAllBytes(Path.Combine(root, "icons.resources"), ResourceBytes(second));
				Assert.That(HoldsManagedTrayInput(input.Kind, input.Name, input.Value), Is.False);
				return;
			}
			var satellite = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "fr")).FullName, "ManagedTray.resources.dll");
			Emit(satellite, second, "fr");
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
			using var captured = CompileInputs.Start();
			Assert.That(LoadManagedTrayIcon(manifest, library, "First", out error), Is.True, error);
			var transformed = CompileInputs.Hash(manifest.TrayIconBytes);
			var satelliteInput = captured.Entries.Single();
			Assert.That(satelliteInput.Value, Is.EqualTo(transformed));
			Assert.That(transformed, Is.Not.EqualTo(input.Value), "the existing loader resolves the satellite");
			Assert.That(HoldsManagedTrayInput(satelliteInput.Kind, satelliteInput.Name, satelliteInput.Value), Is.True);
			CollectResourceLoaders();
			Emit(satellite, first, "fr");
			Assert.That(HoldsManagedTrayInput(satelliteInput.Kind, satelliteInput.Name, satelliteInput.Value), Is.False, "restoring A cannot validate captured satellite B");
		}
		finally
		{
			Script.TheScript = saved;
			CultureInfo.CurrentUICulture = culture;
			CollectResourceLoaders();
		}
	}

	[Test]
	public void ResourceContextsDoNotEnterTypeIndex()
	{
		var root = Directory.CreateTempSubdirectory("ks-resource-context-").FullName;
		using var cleanup = new TestDirectory(root);
		var name = "IconOwnership_" + Guid.NewGuid().ToString("N");
		var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText($"public class {name} {{}}")],
			[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		using var output = new MemoryStream();
		Assert.That(compilation.Emit(output).Success, Is.True);
		var image = output.ToArray();
		var path = Path.Combine(root, name + ".dll");
		File.WriteAllBytes(path, image);
		var saved = Script.TheScript;
		Script.TheScript = null;
		try
		{
			_ = TypeResolver.Resolve("System.String");
			var resource = LoadResourceTypes(path, image);
			Assert.That(TypeResolver.Resolve(name), Is.Null, "temporary resource types are not script types");
			CollectResourceLoaders();
			Assert.That(resource.IsAlive, Is.False, "the type index does not retain a resource context");
			var user = new AssemblyLoadContext(name, isCollectible: true);
			try
			{
				using var input = new MemoryStream(image, writable: false);
				var assembly = user.LoadFromStream(input);
				Assert.That(TypeResolver.Resolve(name), Is.SameAs(assembly.GetType(name)), "ordinary user collectible contexts remain discoverable");
			}
			finally { user.Unload(); }
		}
		finally { Script.TheScript = saved; }
	}

	// Loader frames must have returned before collection releases their mapped files.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool LoadManagedTrayIcon(AppManifest manifest, string path, object selector, out string error) =>
		manifest.TrySetTrayIcon("ManagedTray.dll", path, selector, out error);

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool HoldsManagedTrayInput(CompileInputs.Kind kind, string name, string value) => CompileInputs.Holds(kind, name, value);

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static WeakReference LoadResourceTypes(string path, byte[] image)
	{
		var context = new UnloadableAssemblyLoadContext(path);
		try
		{
			using var input = new MemoryStream(image, writable: false);
			_ = context.LoadFromStream(input);
			return new WeakReference(context);
		}
		finally { context.Unload(); }
	}

	private static void CollectResourceLoaders()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
	}

	[TestCase(1L), TestCase(-32512L)]
	public void NativeTrayInputs(long selector)
	{
#if WINDOWS
		var root = Directory.CreateTempSubdirectory("ks-native-tray-").FullName;
		using var cleanup = new TestDirectory(root);
		var library = Path.Combine(root, "native.dll");
		var compilation = CSharpCompilation.Create("NativeTray", [CSharpSyntaxTree.ParseText("internal class Marker {}")],
			[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		using var icon = File.OpenRead(Path.Combine(RepositoryRoot, "assets", "Keysharp.ico"));
		using var resources = compilation.CreateDefaultWin32Resources(true, true, null, icon);
		using (var output = File.Create(library))
			Assert.That(compilation.Emit(output, win32Resources: resources).Success, Is.True);
		using var inputs = CompileInputs.Start();
		var manifest = new AppManifest();
		Assert.That(manifest.TrySetTrayIcon("native.dll", library, selector, out var error), Is.True, error);
		var input = inputs.Entries.Single();
		Assert.That(input.Value, Is.EqualTo(CompileInputs.Hash(manifest.TrayIconBytes)));
		Assert.That(CompileInputs.Holds(input.Kind, input.Name, input.Value), Is.True);
#else
		Assert.Ignore("Native module icon selectors require Windows.");
#endif
	}

	private static AppManifest RoundTrip(AppManifest manifest) =>
		AppManifest.FromBinary(manifest.WriteBinary(), _ => new MemoryStream(MinimalIcon()), "The #App manifest");

	private static Type LoadProgram(byte[] manifest, params (string Name, byte[] Bytes)[] resources)
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\nx := 1\n",
			CompilationName = "manifest_program",
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var graph = compilation.CompiledGraph;
		graph = graph with
		{
			Application = graph.Application with
			{
				Manifest = manifest,
				Resources = resources.ToDictionary(resource => resource.Name, resource => resource.Bytes, StringComparer.Ordinal),
			},
		};
		return CompiledUnitLoader.EntryProgram(CompiledUnitLoader.Load(graph, isCompiled: false));
	}

	private static byte[] MinimalIcon() =>
		[0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1, 0, 32, 0, 1, 0, 0, 0, 22, 0, 0, 0, 0];
}
