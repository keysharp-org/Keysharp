using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Keysharp.Tests;

[TestFixture, Category("Module")]
public class RuntimeImportLifecycleTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#SingleInstance Off\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";
	private string directory;
	private readonly TestCompileDaemon compiler = new();

	[OneTimeTearDown]
	public void StopCompiler() => compiler.Dispose();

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
		Write("Lib.ahk", Directives + """
			#Requires capability NotARealCapability
			FileAppend("fail body ran,", "*")
			#CSharp
			public static object Marker = Touch();
			private static object Touch() { System.Console.Write("fail constructor ran,"); return ""; }
			#EndCSharp
			#Module Child
			FileAppend("fail child body ran,", "*")
			#CSharp
			public static object Marker = Touch();
			private static object Touch() { System.Console.Write("fail child constructor ran,"); return ""; }
			#EndCSharp
			""");
		var main = Write("main.ahk", Directives + """
			OnError((err, mode) => -1)
			Failed := Module.Import("Lib")
			Module.Import("Lib")
			Module.Import("./Lib.ahk")
			Module.Import("Lib:Child")
			try {
			    Value := Failed.Marker
			    throw Error("A rejected module remained accessible")
			} catch Error as Failure {
			    if Failure.Message != "The module's setup did not complete."
			        throw Failure
			}
			FileAppend("pass", "*")
			""");
		Assert.That(RunScript(main, "runtime_import_continued_requirement", true, false), Is.EqualTo("pass"));
	}

	[Test]
	public void ReopenedAhkModuleIdentity()
	{
		Write("New.ahk", Directives + """
			#Import AHK as Shared
			Read() => Shared
			#Module AHK
			Other := 2
			""");
		var main = Write("main.ahk", Directives + """
			#Import AHK as Before
			lib := Module.Import("New")
			if !(Before == lib.Read() && Before == Module.Import("AHK"))
			    throw Error("Reopening AHK changed its module object")
			FileAppend("pass", "*")
			#Module AHK
			Value := 1
			""");
		Assert.That(RunScript(main, "runtime_import_ahk_identity", true, false), Is.EqualTo("pass"));
	}

	[TestCase("__Main"), TestCase("AHK")]
	public void ReopenedModulesResolveTheirClrTypes(string owner)
	{
		Write("New.ahk", Directives + "#Module " + owner + "\n" + """
			#Import Ks { Clr }
			#CSharp
			public class Shape { }
			public static object ShapeName() => typeof(Shape).FullName;
			#EndCSharp
			Resolve() {
			    Name := ShapeName()
			    Exact := Clr.GetTypeName(Clr.GetType(Name))
			    Generic := Clr.GetTypeName(Clr.System.Collections.Generic.List["Shape"])
			    return Exact = Name && InStr(Generic, Name) ? "pass" : "fail"
			}
			""");
		var main = Write("main.ahk", Directives + "Module.Import(\"New.ahk\")\nApi := Module.Import(\"" + owner + "\")\n"
			+ "FileAppend(Api.Resolve(), \"*\")\n#Module AHK\nExisting() => 1\n");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[Test]
	public void RuntimeAhkImportsKeepBuiltinFallback()
	{
		Write("New.ahk", Directives + "#Import AHK { StrLen as Length, StrUpper as Upper }\n"
			+ "Read() => Length(\"abc\") \"|\" Scoped() \"|\" Upper(\"abc\")\n"
			+ "Scoped() {\n#Import AHK { StrLower as Lower }\nreturn Lower(\"ABC\")\n}\n");
		var main = Write("main.ahk", Directives + "Library := Module.Import(\"New\")\nFileAppend(Library.Read(), \"*\")\n"
			+ "#Module AHK\nStrUpper(Value) => \"host\"\n");
		Assert.That(RunScript(main, "runtime_import_ahk_builtin_fallback", true, false), Is.EqualTo("3|abc|host"));
	}

	[Test]
	public void SavedAhkAliasSeesFirstRuntimeCustomModule()
	{
		Write("New.ahk", Directives + "#Module AHK\nAdded() => 42\n");
		var main = Write("main.ahk", Directives + """
			#Import AHK as Api
			NewModule := Module.Import("New")
			FreshApi := Module.Import("AHK")
			FileAppend((Api == FreshApi) "|" ReadSaved(FreshApi) "|" ReadSaved(Api), "*")
			ReadSaved(Current) => Current.Added()
			""");
		Assert.That(RunScript(main, "runtime_import_first_ahk_alias", true, false), Is.EqualTo("1|42|42"));
	}

	[TestCase(false), TestCase(true), Category("Internal")]
	public void AhkAliasesKeepSealedLibraryOwners(bool hasApplicationAhk)
	{
		var library = Write("Sealed.ahk", Directives + """
			#Import AHK as Api
			Read() => Api
			#Startup AhkRuns := 0
			AhkBodyRuns() => AhkRuns
			#Module AHK
			#Import __Init as Host
			#Startup CheckPending()
			Ready := true
			Host.AhkRuns += 1
			CheckPending(true)
			CheckPending(ExpectedStarted := false) {
			    if IsSet(Ready) != ExpectedStarted
			        throw Error("The library's AHK has the wrong body-start status")
			}
			Added() => 7
			""");
		Write("New.ahk", Directives + "#Module AHK\n" + (hasApplicationAhk ? "Other() => 2\n" : "Added() => 42\n"));
		var main = Write("main.ahk", Directives + """
			#Import AHK as Api
			#Import Ks { A_Modules }
			Sealed := Module.Import("Sealed.cks")
			LibraryApi := Sealed.Read()
			if Api == LibraryApi
			    throw Error("The library's AHK became the application's")
			if !A_Modules.Has(Api) || !A_Modules.Has(LibraryApi)
			    throw Error("A_Modules lost an AHK owner")
			if Sealed.AhkBodyRuns() != 1
			    throw Error("The library's AHK body did not run exactly once")
			Module.Import("New")
			FreshApi := Module.Import("AHK")
			FileAppend((Api == FreshApi) "|" (Api != LibraryApi) "|" ReadSaved(Api) "|" ReadSaved(LibraryApi), "*")
			ReadSaved(Current) => Current.Added()
			""" + (hasApplicationAhk ? "\n#Module AHK\nAdded() => 42\n" : ""));
		var compiler = new CompilerComponent();
		var compiled = compiler.Compile(new ScriptCompileRequest { ScriptPath = library, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory });
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		File.WriteAllBytes(Path.ChangeExtension(library, ".cks"), compiled.AssemblyBytes);
		File.Delete(library);
		Assert.That(RunScript(main, "runtime_import_sealed_ahk", true, false), Is.EqualTo("1|1|42|7"));
	}

	[TestCase(false), TestCase(true)]
	public void ExportedAhkAliasesKeepLibraryOwners(bool libraryHasCustomAhk)
	{
		var library = Write("Exported.ahk", Directives + "#Import Export AHK as Api\n"
			+ (libraryHasCustomAhk ? "#Module AHK\nOwnerValue() => 7\n" : ""));
		var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = library, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory,
		});
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		File.WriteAllBytes(Path.ChangeExtension(library, ".cks"), compiled.AssemblyBytes);
		File.Delete(library);
		var main = Write("main.ahk", Directives + "#Import \"Exported.cks\" { Api }\n#Import AHK as Host\n#Import Ks { A_Modules }\nSaved := Api\n"
			+ "if !A_Modules.Has(Host) || !A_Modules.Has(Api)\n    throw Error(\"A_Modules lost an AHK owner\")\n"
			+ (libraryHasCustomAhk
				? "FileAppend(Api.OwnerValue() \"|\" Saved.OwnerValue() \"|\" (Api != Host), \"*\")\n"
				: "FileAppend(HasProp(Api, \"OwnerValue\") \"|\" HasProp(Saved, \"OwnerValue\") \"|\" (Api != Host), \"*\")\n")
			+ "#Module AHK\nOwnerValue() => 42\n");
		Assert.That(RunScript(main, "compiled_import_exported_ahk", true, false),
			Is.EqualTo(libraryHasCustomAhk ? "7|7|1" : "0|0|1"));
	}

	[TestCase(false), TestCase(true)]
	public void CompiledImportInstancesStartOnce(bool sourceAvailable)
	{
		var dependency = Write("Dep.ahk", Directives + "#Startup FileAppend(\"startup-dep,\", \"*\")\n"
			+ "FileAppend(\"auto-dep,\", \"*\")\nCount := 0\nBump() {\nglobal Count\nreturn ++Count\n}\nclass Box {\n}\n");
		Write("Plugin.ahk", Directives + "#Import \"Dep.ahk\" as Dependency\nStaticDependency() => Dependency\nDynamicDependency() => Module.Import(\"Dep.ahk\")\nLoadNext() => Module.Import(\"NextPlugin.ahk\")\n");
		Write("NextPlugin.ahk", Directives + "#Import \"Dep.ahk\"\nStaticDependency() {\n#Import \"Dep.ahk\" as Dependency\nreturn Dependency\n}\nDynamicDependency() => Module.Import(\"Dep.ahk\")\n");
		var library = Write("A.ahk", Directives + "#Import \"Dep.ahk\" as Dependency\n"
			+ "#Startup FileAppend(\"startup-root,\", \"*\")\nFileAppend(\"auto-root,\", \"*\")\n"
			+ "StaticDependency() => Dependency\n"
			+ "DynamicDependency() => Module.Import(\"Dep.ahk\")\nLoadPlugin() => Module.Import(\"Plugin.ahk\")\n#Module Inner\nValue := 42\n");
		var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = library, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory,
		});
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		File.WriteAllBytes(Path.Combine(directory, "A.cks"), compiled.AssemblyBytes);
		File.WriteAllBytes(Path.Combine(directory, "B.cks"), compiled.AssemblyBytes);
		File.Delete(library);
		if (!sourceAvailable) File.Delete(dependency);
		var sourceImport = sourceAvailable ? """
			Source := Module.Import("Dep.ahk")
			if Source == L || Source == R || Source.Box == L.Box || Source.Box == R.Box || Source.Bump() != 1
			    throw Error("Importing source reused a closed artifact's dependency")
			if Left.DynamicDependency() != L || Right.DynamicDependency() != R || Plugin.DynamicDependency() != R || Next.DynamicDependency() != R
			    throw Error("A source import changed a closed artifact's dependency")
			""" : "";
		var main = Write("main.ahk", Directives + """
			Left := Module.Import("A.cks")
			Right := Module.Import("B.cks")
			L := Left.StaticDependency(), R := Right.StaticDependency()
			if Left != Module.Import("./A.cks") || Right != Module.Import("B.cks")
			    throw Error("One artifact path initialized more than once")
			if L != Left.DynamicDependency() || R != Right.DynamicDependency() || L == R
			    throw Error("A closed artifact lost its dependency identity")
			if L.Box == R.Box
			    throw Error("A dependency reference did not start its own instance")
			Plugin := Right.LoadPlugin()
			if Plugin.StaticDependency() != R || Plugin.DynamicDependency() != R || Left.LoadPlugin() != Plugin
			    throw Error("A new source import lost its caller's closed dependency")
			Next := Plugin.LoadNext()
			if Next.StaticDependency() != R || Next.DynamicDependency() != R
			    throw Error("A nested source import lost its caller's closed dependency")
			if L.Bump() != 1 || L.Bump() != 2 || R.Bump() != 1
			    throw Error("Independent artifact copies shared dependency state")
			if Module.Import("A.cks:Inner").Value != 42 || Module.Import("A.cks:Inner") != Module.Import("./A.cks:Inner")
			    throw Error("The artifact's nested module was imported again")
			""" + "\n" + sourceImport + "\nFileAppend(\"pass\", \"*\")\n");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("startup-dep,startup-root,auto-root,startup-dep,startup-root,auto-root,auto-dep,auto-dep,"
			+ (sourceAvailable ? "startup-dep,auto-dep," : "") + "pass"), result.Error);
	}

	[Test, Category("Internal")]
	public void HostImageCapture()
	{
		var previousAssembly = ScriptExecutionState.Assembly;
		var previousImage = ScriptExecutionState.AssemblyImage;
		try
		{
			ScriptExecutionState.Assembly = typeof(RuntimeImportLifecycleTests).Assembly;
			ScriptExecutionState.AssemblyImage = File.ReadAllBytes(typeof(Script).Assembly.Location);
			using var host = new Script(typeof(RuntimeImportLifecycleTests)) { ErrorStdOut = true };
			var library = Write("Library.ahk", Directives);
			Assert.That(() => host.Imports.Import(library), Throws.TypeOf<KeysharpException>()
				.With.Message.Contains("Module.Import: The compiled program image differs"));
		}
		finally
		{
			ScriptExecutionState.Assembly = previousAssembly;
			ScriptExecutionState.AssemblyImage = previousImage;
		}
	}

	[Test, Category("Internal")]
	public void NestedHostImportKeepsCallerRoot()
	{
		using var host = new Script(typeof(NestedHost)) { ErrorStdOut = true };
		Assert.That(host.Units.ModuleReference(typeof(NestedHost.Second)), Is.Not.Null);
		var imported = CallStack.RunModule(typeof(NestedHost.Second), () => host.Imports.Import("__Init"));
		Assert.That(((Keysharp.Runtime.Module)imported).ModuleType, Is.SameAs(typeof(NestedHost.Second)));
	}

	[TestCase("AHK"), TestCase("__Main")]
	public void ReopenedModulesUseTheirFileInstallFallback(string owner)
	{
		var payload = Write("payload.txt", "host");
		Write("New.ahk", Directives + "#Module " + owner + "\n"
			+ "ReadInstalled(Name, To) => (FileInstall(Name, To, 1), FileRead(To))\n");
		var main = Write("main.ahk", Directives + "#App { Files: [\"payload.txt\"] }\nModule.Import(\"New.ahk\")\n"
			+ "Api := Module.Import(\"" + owner + "\")\n"
			+ "FileAppend(Api.ReadInstalled(\"payload.txt\", A_ScriptDir \"/installed.txt\"), \"*\")\n#Module AHK\nExisting() => 1\n");
		var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = main, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory,
		});
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		var artifact = Path.ChangeExtension(main, ".cks");
		File.WriteAllBytes(artifact, compiled.AssemblyBytes);
		// A source import has no embedded files, so its FileInstall uses the live file, apart from the host's snapshot.
		File.WriteAllText(payload, "new");
		var result = Launch(artifact);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("new"), result.Error);
	}

	[Test]
	public void CompiledImportsKeepInitialAndRuntimeDefines()
	{
		Write("Library.ahk", Directives + "#if INITIAL\nInitial() => \"initial\"\n#else\nInitial() => \"missing\"\n#endif\n"
			+ "#if RUNTIME\nRuntime() => \"runtime\"\n#else\nRuntime() => \"missing\"\n#endif\n"
			+ "#if MODULE_LOCAL\nLocalFlag() => \"leaked\"\n#else\nLocalFlag() => \"isolated\"\n#endif\n");
		var main = Write("main.ahk", Directives + "#define MODULE_LOCAL\nm := Module.Import(\"Library.ahk\")\n"
			+ "FileAppend(m.Initial() \"|\" m.Runtime() \"|\" m.LocalFlag(), \"*\")\n");
		var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = main, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory, Defines = ["INITIAL"],
		});
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		var graph = compiled.CompiledGraph;
		Assert.That(graph.Application.Defines, Is.EqualTo(new[] { "INITIAL" }));
		graph.Application.Defines[0] = "CHANGED_BY_CALLER";
		Assert.That(compiled.RuntimeGraph.Application.Defines, Is.EqualTo(new[] { "INITIAL" }));
		var artifact = Path.ChangeExtension(main, ".cks");
		File.WriteAllBytes(artifact, compiled.AssemblyBytes);
		var result = Launch("--errorstdout", "--define:RUNTIME", artifact);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("initial|runtime|isolated"), result.Error);
	}

	[Test, Category("Internal")]
	public void ImportMetadataError()
	{
		var main = Write("main.ahk", Directives);
		var application = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main });
		Assert.That(application.Success, Is.True, application.ErrorText);
		var malformed = new CompilerHelper().CompileImport(new ScriptCompileRequest
		{
			Import = new ScriptImportRequest { Host = application.CompiledGraph with { Interfaces = [1] } },
		}, AppContext.BaseDirectory);
		Assert.That(malformed.Bytes, Is.Null);
		Assert.That(malformed.Text, Does.StartWith("Module.Import: ").And.Not.Contain("unusable"));
		var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
		var registry = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(assembly));
		using var host = new Script(registry.EntryProgram) { ErrorStdOut = true };
		var instance = registry.LoadedInstances[0];
		var source = instance.Source;
		try
		{
			instance.Source = source with { GroupFiles = [] };
			Assert.That(() => host.Imports.Import("__Main"), Throws.TypeOf<KeysharpException>()
				.With.Message.Contains("Module.Import: The loaded module's source groups"));
		}
		finally { instance.Source = source; }
	}

	[Test, Category("Internal")]
	public void ImportPackageFailure()
	{
		NuGetPackageLoader.ResetForTests();
		var previousError = Console.Error;
		using var error = new StringWriter();
		try
		{
			var manifest = new PackageManifest
			{
				Packages = [new PackageManifest.Entry { Id = "Owned.Empty", Requested = "1.0.0", Resolved = "1.0.0", Direct = true }],
			};
			using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(manifest.Write())))
				Assert.That(NuGetPackageLoader.TryLoad(stream, null, out var failure), Is.True, failure);
			var main = Write("main.ahk", Directives);
			Write("Library.ahk", Directives);
			var compiler = new CompilerComponent();
			var application = compiler.Compile(new ScriptCompileRequest { ScriptPath = main });
			Assert.That(application.Success, Is.True, application.ErrorText);
			var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
			var registry = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(assembly));
			using var host = new Script(registry.EntryProgram) { ErrorStdOut = true };
			var imported = compiler.Compile(new ScriptCompileRequest
			{
				IncludeDirectory = directory,
				Import = new ScriptImportRequest { ModuleName = "Library", ScriptPath = main, Importer = main, Host = application.CompiledGraph },
			});
			Assert.That(imported.Success, Is.True, imported.ErrorText);
			manifest.Packages[0].Resolved = "2.0.0";
			var graph = imported.CompiledGraph;
			graph = graph with { Application = graph.Application with { Resources = new Dictionary<string, byte[]>
			{
				[PackageManifest.ResourceName] = Encoding.UTF8.GetBytes(manifest.Write()),
			} } };
			var previous = registry.LoadedInstances;
			var previousAssemblies = registry.Context.Assemblies.ToArray();
			Console.SetError(error);
			for (var attempt = 0; attempt < 3; attempt++)
			{
				Assert.That(CompiledUnitLoader.LoadImport(registry, graph, out var reason, out var retry), Is.Null);
				Assert.That(retry, Is.False, "A package conflict does not change when recompiled.");
				Assert.That(reason, Does.StartWith("Module.Import: package ").And.Contain("uses as 1.0.0").And.Not.Contain("#Package:"));
				Assert.That(registry.LoadedInstances, Is.SameAs(previous));
				Assert.That(registry.Context.Assemblies, Is.EquivalentTo(previousAssemblies), "A rejected package loaded script assemblies.");
			}
			Assert.That(error.ToString(), Is.Empty, "Package failure must be reported after the caller releases its import lock.");
		}
		finally
		{
			Console.SetError(previousError);
			NuGetPackageLoader.ResetForTests();
		}
	}

	[TestCase(false), TestCase(true)]
	public void ImportedPackagesAreReadyBeforeStartup(bool compiled)
	{
		var feed = Path.Combine(directory, "feed");
		var cache = Path.Combine(directory, "cache");
		OwnedPackageFeed.WritePackage(feed, "runtime-import");
		OwnedPackageFeed.Configure(directory, feed, cache);
		var library = Write("lib/B.ahk", Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue
			+ "#Startup CheckPackage()\nCheckPackage() {\nif PackageValue() != \"runtime-import\"\nFileAppend(\"fail startup\", \"*\")\n}\nValue() => PackageValue()\n");
		if (compiled)
		{
			var built = Launch("--errorstdout", "--compile", library);
			Assert.That(built.ExitCode, Is.Zero, built.Error);
			File.Delete(library);
			Directory.Delete(feed, true);
			Directory.Delete(cache, true);
		}
		var main = Write("main.ahk", Directives
			+ $"lib := Module.Import(\"lib/B.{(compiled ? "cks" : "ahk")}\")\nFileAppend(lib.Value() == \"runtime-import\" ? \"pass\" : \"fail value\", \"*\")\n");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[Test, Category("Internal")]
	public void ImportRejectsAConflictingPinnedPackage()
	{
		NuGetPackageLoader.ResetForTests();
		var script = Script.TheScript;
		var previousMode = script.ErrorStdOut;
		var previousError = Console.Error;
		using var error = new StringWriter();
		try
		{
			script.ErrorStdOut = true;
			Console.SetError(error);
			Assert.That(Load("1.0.0"), Is.True);
			Assert.That(() => Load("2.0.0"), Throws.TypeOf<KeysharpException>().With.Message.Contains("uses as 1.0.0"));
			Assert.That(error.ToString(), Does.Contain("uses as 1.0.0"));
			Assert.That(Load("1.0.0"), Is.True);
		}
		finally
		{
			Console.SetError(previousError);
			script.ErrorStdOut = previousMode;
			NuGetPackageLoader.ResetForTests();
		}

		static bool Load(string version)
		{
			var manifest = new PackageManifest
			{
				Packages = [new PackageManifest.Entry { Id = "Owned.Empty", Requested = version, Resolved = version, Direct = true }],
			};
			using var stream = new MemoryStream(Encoding.UTF8.GetBytes(manifest.Write()));
			return NuGetPackageLoader.Load(stream, null, ErrorMode.Return);
		}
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
		var library = Write("build/Lib.ahk", Directives + "Value() => \"imported\"\n");
		var compiledLibrary = Launch("--errorstdout", "--compile", library);
		Assert.That(compiledLibrary.ExitCode, Is.Zero, compiledLibrary.Error);
		File.Delete(library);
		var main = Write("build/main.ahk", Directives + "#App { ConsoleApp: true, Files: [\"payload.txt\"] }\n"
			+ OwnedPackageFeed.Directive + "#Import \"Lib.cks\" { Value }\n#Import \"Ks\" { RunScript }\n" + OwnedPackageFeed.InlineValue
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

		var result = TestProcess.Run(executable, null, []);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("imported|packaged|installed|nested"), result.Error);
	}

	[TestCase(false), TestCase(true), Category("Internal")]
	public void DeferredInterfacesReleaseEarlierSourceMetadata(bool decode)
	{
		var main = Write("main.ahk", Directives);
		Write("New.ahk", Directives + "Value := 42\n");
		var compiler = new CompilerComponent();
		var application = compiler.Compile(new ScriptCompileRequest { ScriptPath = main });
		Assert.That(application.Success, Is.True, application.ErrorText);
		var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
		var registry = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(assembly));
		using var host = new Script(registry.EntryProgram);
		var imported = compiler.Compile(new ScriptCompileRequest
		{
			IncludeDirectory = directory,
			Import = new ScriptImportRequest { ModuleName = "New", Importer = main, ScriptPath = main, Host = application.CompiledGraph },
		});
		Assert.That(imported.Success, Is.True, imported.ErrorText);
		var source = AddWireGraph(registry, imported.CompiledGraph, decode);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.That(source.IsAlive, Is.False, "The deferred interfaces retained a copied source record of an already-loaded module.");

		[MethodImpl(MethodImplOptions.NoInlining)]
		static WeakReference AddWireGraph(ScriptUnits loadedUnits, CompiledUnitGraph canonical, bool decodeInterfaces)
		{
			using var stream = new MemoryStream(CompiledUnitFormat.Pack(canonical));
			var graph = CompiledUnitFormat.Read(stream, skipInterfaces: true);
			var copiedSource = new WeakReference(graph.Instances[0].Source);
			var added = CompiledUnitLoader.LoadImport(loadedUnits, graph, out var error, out _);
			Assert.That(added, Is.Not.Null, error);
			var interfaces = added.Instances[0].InterfaceUnits;
			Assert.That(interfaces.IsValueCreated, Is.False);
			if (decodeInterfaces) _ = loadedUnits.ImportsOf(added.Entry);
			Assert.That(interfaces.IsValueCreated, Is.EqualTo(decodeInterfaces));
			return copiedSource;
		}
	}

	[Test, Category("Internal")]
	public void ReopenedSectionsHaveTheirOwnerBeforeStartup()
	{
		var main = Write("main.ahk", Directives);
		Write("New.ahk", Directives + "#Module __Main\n#Import Ks { A_ProcessArch }\n#CSharp\n"
			+ "public static object Owner() => global::Keysharp.Runtime.Script.TheScript.CurrentModuleType;\n#EndCSharp\n");
		var compiler = new CompilerComponent();
		var application = compiler.Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory });
		Assert.That(application.Success, Is.True, application.ErrorText);
		var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
		var registry = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(assembly));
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
		var graph = imported.CompiledGraph;
		Assert.DoesNotThrow(() => CompiledUnitFormat.Validate(graph));
		var previousInstances = registry.LoadedInstances;
		var previousModules = registry.ModuleTypes;
		var previousVariables = host.Vars.GetModuleVars(registry.EntryModuleType);
		var invalid = graph.GetUnit(graph.Instances[^1].CodeId);
		Assert.That(invalid.Descriptor.Modules.SelectMany(module => module.Names).Any(name => name.Target.External != null), Is.True);
		var changedHost = graph with { Instances = [.. graph.Instances.Select((instance, index) => index == 0
			? instance with { CodeId = new string('f', 64) } : instance)] };
		Assert.That(CompiledUnitLoader.LoadImport(registry, changedHost, out var changedError, out var changedRetry), Is.Null);
		Assert.That(changedRetry, Is.False);
		Assert.That(changedError, Does.Contain("changed since the script started"));
		var damagedCode = graph with { Units = [.. graph.Units.Select(unit => unit == invalid ? unit with { CodeImage = [1, 2, 3] } : unit)] };
		Assert.That(CompiledUnitLoader.LoadImport(registry, damagedCode, out _, out var codeRetry), Is.Null);
		Assert.That(codeRetry, Is.True, "Only a failed code load calls for a fresh emission.");
		Assert.That(registry.LoadedInstances, Is.SameAs(previousInstances));
		var badHeap = invalid.CodeImage.ToArray();
		using (var pe = new PEReader(new MemoryStream(badHeap)))
		{
			var metadata = pe.GetMetadataReader();
			var table = TableIndex.Assembly;
			Assert.That(metadata.GetTableRowSize(table), Is.EqualTo(22), "the image has narrow string and blob indices");
			var nameAt = pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(table) + 18;
			System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(badHeap.AsSpan(nameAt), ushort.MaxValue);
		}
		Assert.That(() => UnitLinker.Link(badHeap, invalid.Descriptor.Vocabulary, new("fixture", "fixture"), []), Throws.InstanceOf<ArgumentException>());
		var badHeapGraph = graph with { Units = [.. graph.Units.Select(unit => unit == invalid ? unit with { CodeImage = badHeap } : unit)] };
		Assert.That(CompiledUnitLoader.LoadImport(registry, badHeapGraph, out var heapError, out var heapRetry), Is.Null);
		Assert.That(heapError, Does.StartWith("Module.Import: "));
		Assert.That(heapRetry, Is.True);
		Assert.That(registry.LoadedInstances, Is.SameAs(previousInstances));
		var missingType = invalid with { Descriptor = invalid.Descriptor with
		{
			Modules = [.. invalid.Descriptor.Modules.Select(module => module with
			{
				Address = module.Address with { TypeName = module.Address.TypeName + "Missing" },
			})],
		} };
		var missingGraph = graph with { Units = [.. graph.Units.Select(unit => unit == invalid ? missingType : unit)] };
		Assert.That(CompiledUnitLoader.LoadImport(registry, missingGraph, out var missingError, out var typeRetry), Is.Null);
		Assert.That(missingError, Does.Contain("Missing"));
		Assert.That(typeRetry, Is.True, "A type-resolution failure inside Add requests fresh code.");
		Assert.That(registry.LoadedInstances, Is.SameAs(previousInstances));
		Assert.That(registry.ModuleTypes, Is.SameAs(previousModules));
		foreach (var problem in new[] { "owner", "member", "storage", "assembly" })
		{
			var broken = invalid with { Descriptor = invalid.Descriptor with
			{
				Modules = [.. invalid.Descriptor.Modules.Select(module => module with
				{
					Names = [.. module.Names.Select(name => name.Target.External is { } external ? name with
					{
						Storage = problem == "storage" ? CompiledBindingStorage.Field : name.Storage,
						Target = name.Target with { External = external with
						{
							AssemblyName = problem == "assembly" ? "Missing.ImportAssembly" : external.AssemblyName,
							TypeName = problem == "owner" ? "Missing.ImportOwner" : external.TypeName,
							MemberName = problem == "member" ? "MissingMember" : external.MemberName,
						} },
					} : name)],
				})],
			} };
			var malformed = graph with { Units = [.. graph.Units.Select(unit => unit == invalid ? broken : unit)] };
			Assert.DoesNotThrow(() => CompiledUnitFormat.Validate(malformed));
			Assert.That(CompiledUnitLoader.LoadImport(registry, malformed, out var failure, out var retry), Is.Null, problem);
			Assert.That(retry, Is.False, "Changing code cannot repair an invalid import binding: " + problem);
			Assert.That(failure, Does.StartWith("Module.Import:").And.Contain(problem switch
			{
				"owner" => "Missing.ImportOwner", "member" => "MissingMember", "assembly" => "Missing.ImportAssembly", _ => "(Field)",
			}));
			Assert.That(registry.LoadedInstances, Is.SameAs(previousInstances), problem);
			Assert.That(registry.ModuleTypes, Is.SameAs(previousModules), problem);
			Assert.That(host.Vars.GetModuleVars(registry.EntryModuleType), Is.SameAs(previousVariables), problem);
		}
		var added = CompiledUnitLoader.LoadImport(registry, graph, out var error, out _);
		Assert.That(added, Is.Not.Null, error);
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

	[Test]
	public void ReopenedSectionsReleaseTheirVariablesAndClasses()
	{
		Write("New.ahk", Directives + "#Module __Main\nHeld := {}\nclass ExitClass {\n"
			+ " static __Delete() => FileAppend(IsSet(Held) ? \"fail retained global\" : \"pass\", \"*\")\n}\n");
		var main = Write("main.ahk", Directives + "Module.Import(\"New\")\nmain := Module.Import(\"__Main\")\ncls := main.ExitClass\n");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[TestCase(false), TestCase(true)]
	public void ReopenedConstructorCanReadPreparedAlias(bool fromOtherFile)
	{
		Write("Caller.ahk", Directives + """
			#Import __Main as Main
			Read() => Main.Held.Marker
			#Module Chosen
			Value := 2
			""");
		Write("Extension.ahk", Directives + """
			#Module __Main:Lazy
			#Startup Seed := true
			#CSharp
			public static object AliasSlot = InitializeAliasSlot();
			public static object InitializeAliasSlot() {
			    _ = Keysharp.Builtins.Accessors.A_ThisModule;
			    return 7L;
			}
			#EndCSharp
			""");
		var main = Write("main.ahk", Directives + $$"""
			#Import "Caller.ahk" as Caller
			#Import Lazy as Held
			#Import Chosen
			Module.Import("Extension")
			Marker := {{(fromOtherFile ? "Caller.Read()" : "Held.Marker")}}
			FileAppend(Marker == 7 && Held.Selected == Chosen ? "pass" : "fail", "*")
			#Module Lazy
			Value := 1
			#CSharp
			public static object Marker = ReadPreparedAlias();
			public static object Selected = Module.Import(null, "Chosen");
			private static object ReadPreparedAlias() {
			    var owner = (Keysharp.Runtime.Module)Keysharp.Builtins.Accessors.A_ThisModule;
			    var value = ((Keysharp.Builtins.VarRef)owner.__Ref("AliasSlot")).__Value;
			    if (((Keysharp.Builtins.VarRef)owner.__Ref("Value")).__Value != null)
			        throw new System.InvalidOperationException("The module body ran inside its CLR constructor.");
			    return value;
			}
			#EndCSharp
			#Module Chosen
			Value := 1
			""");
		Assert.That(RunScript(main, "runtime_import_reopened_constructor_alias", true, false), Is.EqualTo("pass"));
	}

	[Test]
	public void ModuleReferencesReleaseFieldsAtExit()
	{
		var main = Write("main.ahk", Directives + """
			#Import Holder
			#Startup HolderRuns := 0
			#Startup TargetRuns := 0
			if HolderRuns != 0 || TargetRuns != 0
			    throw Error("An unused module started its body")
			Identity := Holder.Held
			if HolderRuns != 1 || TargetRuns != 1
			    throw Error("A module reference did not start its body")
			class Resource {
			    __New() => FileAppend("created,", "*")
			    __Delete() => FileAppend("pass", "*")
			}
			#Module Holder
			#Import Target as Held
			#Import __Main as Host
			Host.HolderRuns += 1
			Ready := true
			#CSharp
			public static object Owned = Keysharp.Runtime.Script.Invoke(Keysharp.Runtime.Script.TheScript.Vars.Statics[typeof(Resource)], null);
			#EndCSharp
			#Module Target
			#Import __Main as Host
			Host.TargetRuns += 1
			Ready := true
			""");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("created,pass"), result.Error);
		Assert.That(result.Error, Is.Empty);
	}

	[Test]
	public void UnusedReopenedFieldsStayUnusedAtExit()
	{
		var marker = Path.Combine(directory, "constructor-started.txt");
		Write("New.ahk", Directives + $$"""
			#Startup FileAppend("pass", "*")
			#Startup ExitApp()
			#Module __Main
			#CSharp
			public static object Held = Touch();
			private static object Touch() {
			    System.IO.File.WriteAllText({{System.Text.Json.JsonSerializer.Serialize(marker)}}, "reached");
			    return null;
			}
			#EndCSharp
			""");
		var main = Write("main.ahk", Directives + "Module.Import(\"New\")\nFileAppend(\"fail import returned\", \"*\")\n");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
		Assert.That(File.Exists(marker), Is.False, "cleanup initialized an unused reopening");
	}

	[Test]
	public void FailedReopenedModuleConstructorDoesNotBreakExit()
	{
		var marker = Path.Combine(directory, "constructor-started.txt");
		Write("New.ahk", Directives + $$"""
			#Module AHK
			#CSharp
			public static object Held = Fail();
			private static object Fail() {
			    System.IO.File.WriteAllText({{System.Text.Json.JsonSerializer.Serialize(marker)}}, "reached");
			    throw new System.InvalidOperationException("reopen-ctor-failed");
			}
			#EndCSharp
			""");
		var main = Write("main.ahk", Directives + """
			Caught := false
			try ImportNew()
			catch as Failure {
			    Caught := true
			    if !FileExist(A_ScriptDir "/constructor-started.txt")
			        FileAppend("fail import before constructor: " Failure.Message, "*")
			}
			FileAppend(Caught ? "pass" : "fail import succeeded", "*")
			#CSharp
			public static object ImportNew() => Keysharp.Runtime.Module.Import(null, "New");
			#EndCSharp
			#Module AHK
			Existing := 1
			""");
		var result = Launch(main);
		Assert.That(File.Exists(marker), Is.True, result.Output + result.Error);
		Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
		Assert.That(result.Error, Is.Empty);
	}

	[TestCase(false), TestCase(true)]
	public void LaunchPendingModulesReleaseTheirVariables(bool assignedInStartup)
	{
		var main = Write("main.ahk", Directives + $$"""
			#Import Library
			#Startup Requested := Library
			{{(assignedInStartup ? "#Startup Held := {}" : "")}}
			FileAppend("fail main body ran", "*")
			Prepare() {
			    global Held := {}
			}
			HasHeld() => IsSet(Held)
			#Module Library
			#Import __Main as Main
			#Startup Ready := 0
			{{(assignedInStartup ? "" : "Main.Prepare()")}}
			Watcher := ExitClass
			ExitApp()
			class ExitClass {
			    static __Delete() => FileAppend(Main.HasHeld() ? "fail retained global" : "pass", "*")
			}
			""");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[Test]
	public void UnusedModuleNestedFieldsStayUnusedAtExit()
	{
		var main = Write("main.ahk", Directives + """
			#Import Unused
			FileAppend("pass", "*")
			#Module Unused
			FileAppend("fail: cleanup started an unused module", "*")
			#CSharp
			public class Storage { public static object Value = Touch(); }
			public static object Touch() => new object();
			#EndCSharp
			""");
		var result = Launch(main);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[Test, Category("Internal")]
	public void VisibleImportedModulesAreRegisteredWithTheRunningScript()
	{
		var main = Write("main.ahk", Directives);
		var compiler = new CompilerComponent();
		var application = compiler.Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory });
		Assert.That(application.Success, Is.True, application.ErrorText);
		var assembly = CompiledUnitLoader.Load(application.CompiledGraph, isCompiled: false);
		var registry = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(assembly));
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
			var added = CompiledUnitLoader.LoadImport(registry, imported.CompiledGraph, out var error, out _);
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

	private static class NestedHost
	{
		public class First : Keysharp.Runtime.Module
		{
			public static object AutoExecSection() => "";
		}
		public class Second : Keysharp.Runtime.Module
		{
			public static object AutoExecSection() => "";
		}
	}

	private string Write(string relative, string text)
	{
		var file = Path.Combine(directory, relative);
		Directory.CreateDirectory(Path.GetDirectoryName(file));
		File.WriteAllText(file, text);
		return file;
	}

	private (int ExitCode, string Output, string Error) Launch(params string[] arguments)
		=> compiler.Run(null, arguments);
}
