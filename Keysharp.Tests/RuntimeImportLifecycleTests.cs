namespace Keysharp.Tests;

[TestFixture, Category("Module")]
public class RuntimeImportLifecycleTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#SingleInstance Off\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";
	private string directory;

	[SetUp]
	public void CreateRoot()
	{
		directory = Path.Combine(Path.GetTempPath(), "ks-runtime-import-lifecycle-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
	}

	[TearDown]
	public void RemoveRoot()
	{
		try { Directory.Delete(directory, recursive: true); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
	}

	[Test]
	public void ContinuedRequirementErrorStopsImportedStartup()
	{
		Write("Lib.ahk", Directives + "#Requires capability NotARealCapability\nFileAppend(\"fail body ran\", \"*\")\n");
		var main = Write("main.ahk", Directives + "OnError((err, mode) => -1)\nModule.Import(\"Lib\")\nFileAppend(\"pass\", \"*\")\n");
		Assert.That(RunScript(main, "runtime_import_continued_requirement", true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Internal")]
	public void ImportPreservesHostPackageRestoreRequirement()
	{
		var feed = Path.Combine(directory, "feed");
		Directory.CreateDirectory(feed);
		OwnedPackageFeed.Configure(directory, feed, Path.Combine(directory, "cache"));
		var main = Write("main.ahk", Directives + OwnedPackageFeed.Directive);
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			AllowPackageRestore = false,
			Output = ScriptCompilationOutput.InMemory,
			Import = new ScriptImportRequest
			{
				ModuleName = "New",
				Application = new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory },
			},
		});
		Assert.That(result.Success, Is.False);
		Assert.That(result.PackageRestoreNeeded, Is.True, result.ErrorText);
		Assert.That(result.ErrorText, Does.StartWith("Module.Import could not compile the running script again."));
	}

	[Test]
	public void ImportedPackagesAreReadyBeforeStartup()
	{
		var feed = Path.Combine(directory, "feed");
		var cache = Path.Combine(directory, "cache");
		var libraryDirectory = Path.Combine(directory, "lib");
		OwnedPackageFeed.WritePackage(feed, "runtime-import");
		OwnedPackageFeed.Configure(libraryDirectory, feed, cache);
		var library = Write("lib/B.ahk", Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue
			+ "#Startup CheckPackage()\nCheckPackage() {\nif PackageValue() != \"runtime-import\"\nFileAppend(\"fail startup\", \"*\")\n}\nValue() => PackageValue()\n");
		var built = Launch("--compile", library);
		Assert.That(built.ExitCode, Is.Zero, built.Error);
		Assert.That(File.Exists(Path.ChangeExtension(library, ".cks")), Is.True, built.Error);
		File.Delete(library);
		Directory.Delete(feed, recursive: true);
		Directory.Delete(cache, recursive: true);
		var main = Write("main.ahk", Directives
			+ "lib := Module.Import(\"lib/B.cks\")\nFileAppend(lib.Value() == \"runtime-import\" ? \"pass\" : \"fail value\", \"*\")\n");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[Test, Category("Internal")]
	public void ImportRejectsAConflictingPinnedPackage()
	{
		NuGetPackageLoader.ResetForTests();
		try
		{
			Assert.That(Load("1.0.0"), Is.Null);
			Assert.That(Load("2.0.0"), Does.Contain("uses as 1.0.0"));
			Assert.That(Load("1.0.0"), Is.Null);
		}
		finally { NuGetPackageLoader.ResetForTests(); }

		static string Load(string version)
		{
			var manifest = new PackageManifest
			{
				Packages = [new PackageManifest.Entry { Id = "Owned.Empty", Requested = version, Resolved = version, Direct = true }],
			};
			return NuGetPackageLoader.Load(new MemoryStream(Encoding.UTF8.GetBytes(manifest.Write())), null);
		}
	}

	[TestCase("source"), TestCase("cks"), TestCase("exe")]
	public void ImportsUseHostPackages(string mode)
	{
		var feed = Path.Combine(directory, "feed");
		var cache = Path.Combine(directory, "cache");
		OwnedPackageFeed.WritePackage(feed, "host-package");
		OwnedPackageFeed.Configure(directory, feed, cache);
		Write("Plugin.ahk", Directives + OwnedPackageFeed.InlineValue + "Value() => PackageValue()\n");
		// A console script, which is a bare executable on macOS too rather than an application bundle.
		var main = Write("main.ahk", Directives + "#App { ConsoleApp: true }\n" + OwnedPackageFeed.Directive
			+ "lib := Module.Import(\"Plugin\")\nFileAppend(lib.Value() == \"host-package\" ? \"pass\" : \"fail value\", \"*\")\n");
		(int ExitCode, string Output, string Error) result;
		if (mode == "source")
			result = Launch(main);
		else
		{
			var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "host.exe" : "host");
			var built = mode == "cks" ? Launch("--compile", main)
				: Launch("--compile:exe", "--dest", executable, main);
			Assert.That(built.ExitCode, Is.Zero, built.Error);
			File.Delete(main);
			Directory.Delete(feed, recursive: true);
			Directory.Delete(cache, recursive: true);
			result = mode == "cks" ? Launch(Path.ChangeExtension(main, ".cks")) : LaunchExecutable(executable);
		}
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	/// <summary>One executable runs its import, installed file, package and RunScript with nothing else in its folder.</summary>
	[Test, Category("Curated")]
	public void StandaloneExecutable()
	{
		var build = Path.Combine(directory, "build");
		var feed = Path.Combine(directory, "feed");
		var cache = Path.Combine(directory, "cache");
		OwnedPackageFeed.WritePackage(feed, "packaged");
		OwnedPackageFeed.Configure(build, feed, cache);
		Write("build/payload.txt", "installed");
		Write("build/Lib.ahk", Directives + "Value() => \"imported\"\n");
		var main = Write("build/main.ahk", Directives + "#App { ConsoleApp: true, Files: [\"payload.txt\"] }\n"
			+ OwnedPackageFeed.Directive + "#Import Lib { Value }\n#Import \"Ks\" { RunScript }\n" + OwnedPackageFeed.InlineValue
			+ "FileInstall(\"payload.txt\", A_ScriptDir \"/installed.txt\", 1)\n"
			+ "info := RunScript(\"#NoTrayIcon`n#ErrorStdOut`nFileAppend('nested', '*')`nExitApp(0)\")\n"
			+ "FileAppend(Value() \"|\" PackageValue() \"|\" FileRead(A_ScriptDir \"/installed.txt\") \"|\" info.StdOut.Read(64), \"*\")\n");
		var alone = Directory.CreateDirectory(Path.Combine(directory, "alone")).FullName;
		var executable = Path.Combine(alone, OperatingSystem.IsWindows() ? "alone.exe" : "alone");
		var built = Launch("--errorstdout", "--compile:exe", "--dest", executable, main);
		Assert.That(built.ExitCode, Is.Zero, built.Error);
		Assert.That(Directory.GetFileSystemEntries(alone), Is.EqualTo(new[] { executable }));

		foreach (var folder in new[] { build, feed, cache })
			Directory.Delete(folder, recursive: true);

		var result = LaunchExecutable(executable);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("imported|packaged|installed|nested"), result.Error);
	}

	[Test, Category("Internal")]
	public void ReopenedSectionsHaveTheirOwnerBeforeStartup()
	{
		var main = Write("main.ahk", Directives);
		Write("New.ahk", Directives + "#Module __Main\n#CSharp\n"
			+ "public static object Owner() => global::Keysharp.Runtime.Script.TheScript.CurrentModuleType;\n#EndCSharp\n");
		var compiler = new CompilerComponent();
		var application = compiler.Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory });
		Assert.That(application.Success, Is.True, application.ErrorText);
		var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
		var registry = CompiledUnitLoader.ForProgram(assembly.GetType(application.CompiledGraph.EntryUnit.Descriptor.ProgramTypeName));
		using var host = new Script(registry.EntryProgram);
		var imported = compiler.Compile(new ScriptCompileRequest
		{
			IncludeDirectory = directory,
			Output = ScriptCompilationOutput.InMemory,
			Import = new ScriptImportRequest
			{
				ModuleName = "New",
				Importer = main,
				ScriptPath = main,
				Host = application.CompiledGraph,
			},
		});
		Assert.That(imported.Success, Is.True, imported.ErrorText);
		Assert.DoesNotThrow(() => CompiledUnitFormat.Validate(imported.CompiledGraph));
		var added = CompiledUnitLoader.LoadImport(registry, imported.CompiledGraph, out var error);
		var method = added.Instances.SelectMany(instance => instance.ModuleTypes)
			.SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
			.Single(candidate => candidate.Name == "Owner");
		var extension = method.DeclaringType;
		var owner = registry.EntryModuleType;
		var cached = ModuleData.GetOrCreate(extension);
		Assert.That(cached.ModuleType, Is.SameAs(owner));
		var callback = Functions.MethodFunction(method);
		// Inline C# returns a Type through the ordinary CLR-to-script wrapper.
		Assert.That(((Ks.Clr.Type)callback.Call())._type, Is.SameAs(owner));

		registry.Start(added);

		Assert.That(ModuleData.GetOrCreate(extension), Is.SameAs(cached));
		Assert.That(((Ks.Clr.Type)callback.Call())._type, Is.SameAs(owner));
	}

	[Test, Category("Internal")]
	public void VisibleImportedModulesAreRegisteredWithTheRunningScript()
	{
		var main = Write("main.ahk", Directives);
		var compiler = new CompilerComponent();
		var application = compiler.Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory });
		Assert.That(application.Success, Is.True, application.ErrorText);
		var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
		var registry = CompiledUnitLoader.ForProgram(assembly.GetType(application.CompiledGraph.EntryUnit.Descriptor.ProgramTypeName));
		using var host = new Script(registry.EntryProgram);
		var imports = new StringBuilder(Directives);
		for (var i = 0; i < 32; i++)
		{
			Write($"Parts/Part{i}.ahk", Directives + $"Value() => {i}\n");
			imports.AppendLine($"#Import \"Parts/Part{i}.ahk\"");
		}
		Write("New.ahk", imports.ToString());
		var imported = compiler.Compile(new ScriptCompileRequest
		{
			IncludeDirectory = directory,
			Output = ScriptCompilationOutput.InMemory,
			Import = new ScriptImportRequest
			{
				ModuleName = "New",
				Importer = main,
				ScriptPath = main,
				Host = application.CompiledGraph,
			},
		});
		Assert.That(imported.Success, Is.True, imported.ErrorText);
		using var ready = new ManualResetEventSlim();
		using var stopped = new ManualResetEventSlim();
		var unregistered = 0;
		var reader = Task.Factory.StartNew(() =>
		{
			ready.Set();
			while (!stopped.IsSet)
				foreach (var module in registry.ModuleTypes)
					if (CompiledUnitLoader.ForProgram(module) == null)
						Interlocked.Increment(ref unregistered);
		}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
		try
		{
			Assert.That(ready.Wait(TimeSpan.FromSeconds(5)), Is.True);
			var added = CompiledUnitLoader.LoadImport(registry, imported.CompiledGraph, out var error);
			Assert.That(added, Is.Not.Null);
			foreach (var instance in added.Instances)
				Assert.That(Script.ForProgram(instance.Program), Is.SameAs(host));
		}
		finally
		{
			stopped.Set();
			Assert.That(reader.Wait(TimeSpan.FromSeconds(5)), Is.True);
		}
		Assert.That(unregistered, Is.Zero, "a module was visible before its assembly belonged to the running script");
	}

	private string Write(string relative, string text)
	{
		var file = Path.Combine(directory, relative);
		Directory.CreateDirectory(Path.GetDirectoryName(file));
		File.WriteAllText(file, text);
		return file;
	}

	private static (int ExitCode, string Output, string Error) Launch(params string[] arguments)
		=> LaunchExecutable(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp"), arguments);

	private static (int ExitCode, string Output, string Error) LaunchExecutable(string executable, params string[] arguments)
	{
		var start = new ProcessStartInfo(executable)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
		};
		start.Environment["KEYSHARP_DAEMON"] = "0";
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);
		using var process = Process.Start(start);
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		if (!process.WaitForExit(120_000))
		{
			process.Kill(entireProcessTree: true);
			Assert.Fail("Owned runtime-import process exceeded its deadline.");
		}
		return (process.ExitCode, output.Result, error.Result);
	}
}
