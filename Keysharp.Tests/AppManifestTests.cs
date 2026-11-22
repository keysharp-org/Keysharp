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
				ConsoleApp = true, HookMutexName = "RoundTripMutex", ApplicationId = "org.keysharp.roundtrip", Files = ["assets/a.txt"]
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

	[TestCase("keysharp", true), TestCase("com.example.My-Tool2", true), TestCase("io.github.foo_bar.App", true), TestCase("org.7zip.App", true)]
	[TestCase(".example", false), TestCase("example.", false), TestCase("example..tool", false), TestCase("example tool", false)]
	[TestCase("exämple.tool", false), TestCase("example.tool.desktop", false), TestCase("example.tool.DESKTOP", false)]
	[TestCase("a.bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", true)]
	[TestCase("a.bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", false)]
	public void ApplicationIdValidation(string id, bool valid)
	{
		Assert.That(AppManifest.IsValidApplicationId(id), Is.EqualTo(valid));
		var manifest = new AppManifest { ApplicationId = id };

		if (valid)
			Assert.That(RoundTrip(manifest).ApplicationId, Is.EqualTo(id));
		else
			Assert.That(Assert.Throws<InvalidDataException>(() => RoundTrip(manifest)).Message, Does.Contain("'applicationId' must be an application identifier"));
	}

	[TestCase(null, "declared.product", "declared.product")]
	[TestCase(" ", "declared.product", "declared.product")]
	[TestCase(" environment.product ", "declared.product", "environment.product")]
	[TestCase("environment.product.desktop", "declared.product", "declared.product")]
	[TestCase("environment product", "declared.product", "declared.product")]
	[TestCase(null, null, "keysharp")]
	public void ResolveApplicationId(string environmentValue, string declaredValue, string expected) =>
		Assert.That(AppManifest.ResolveApplicationId(environmentValue, declaredValue), Is.EqualTo(expected));

	[Test]
	public void TrayDefaults()
	{
		var manifest = new AppManifest { TrayIcon = "assets/tray.png", TrayIconNumber = -12 };
		using var script = new Script(LoadProgram(manifest.WriteBinary(), (AppManifest.TrayIconResourceName, MinimalIcon())));
		Assert.That(Accessors.A_IconFile, Is.Empty);
		Assert.That(Accessors.A_IconNumber, Is.EqualTo(1L));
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
		return CompiledUnitLoader.Load(graph, isCompiled: false).GetType(graph.EntryUnit.Descriptor.ProgramTypeName, throwOnError: true);
	}

	private static byte[] MinimalIcon() =>
		[0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1, 0, 32, 0, 1, 0, 0, 0, 22, 0, 0, 0, 0];
}
