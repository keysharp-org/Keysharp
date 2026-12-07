namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void UnusedBodyWarning()
	{
		var source = """
			#ErrorStdOut
			#Warn StdOut
			#Warn All, StdOut
			#Import Dormant
			#Import Dormant as Again
			#Import Empty
			#Import Declarations
			#Import Ready
			#Import Registered
			#Import Activated
			#Import Started
			#Startup Dormant
			#Startup Dormant.Value
			#Module Dormant
			Value := 1
			SetTimer(Tick, -1)
			Tick() => 1
			#Module Empty
			#Module Declarations
			Read() => 1
			class Shape {
			}
			{
				Grouped() => 1
			}
			UnusedLabel:
			#Module Ready
			#Startup Seed := 7
			#Startup Prepared := Prepare(Seed)
			#Startup StrLen("literal")
			#Startup Base.Value := 5
			Value := 1
			SetTimer(Tick, -1)
			Tick() => 1
			Prepare(Value) => Value + Child().Read()
			class Base {
			    static Value := 5
			    Read() => Base.Value
			}
			class Child extends Base {
			}
			#Module Registered
			#MaxThreads 3
			Value := 1
			#Module Activated
			F24::return
			Value := 1
			#Module Started
			#Import AHK { Module as Lifecycle }
			#Startup A_ThisModule
			Value := 1
			#Module Unimported
			Value := 1
			""";
		var (bytes, errors, compilation) = new CompilerHelper().CompileCodeToByteArray(source, "unused-module-warning");
		Assert.That(bytes, Is.Not.Null, errors);
		var warnings = compilation.SourceMetadata.Warnings.Where(warning => warning.Message.Contains("its body will not run")).ToArray();
		Assert.That(warnings.Select(warning => warning.Message), Is.EqualTo(new[]
		{
			"Module 'Dormant' is imported but has no ordinary use; its body will not run.",
			"Module 'Ready' is imported but has no ordinary use; its body will not run.",
			"Module 'Registered' is imported but has no ordinary use; its body will not run.",
			"Module 'Started' is imported but has no ordinary use; its body will not run.",
		}));
		var warning = warnings[0];
		Assert.That(warning.Mode, Is.EqualTo("StdOut"));
		Assert.That(compilation.SourceMetadata.Sites[warning.Site].Line, Is.EqualTo(4));
	}

	[TestCase("Main.Publish(Callback)"), TestCase("Main.Published := [Callback]"), Category("Module")]
	public void PublishedStartupCallableDoesNotWarn(string publication)
	{
		var source = ImportHeader + $$"""
			#Import Dormant
			#Import Never
			Publish(Value) {
			    global Published := Value
			}
			#Module Dormant
			#Import __Main as Main
			#Startup {{publication}}
			Body := 1
			Callback() => 1
			#Module Never
			Body := 1
			""";
		var (bytes, errors, compilation) = new CompilerHelper().CompileCodeToByteArray(source, "published-startup-callable");
		Assert.That(bytes, Is.Not.Null, errors);
		Assert.That(compilation.SourceMetadata.Warnings.Where(warning => warning.Message.Contains("its body will not run")).Select(warning => warning.Message),
			Is.EqualTo(new[] { "Module 'Never' is imported but has no ordinary use; its body will not run." }));
	}

	[TestCase("#Startup Library.Install()"), TestCase("#Startup SetTimer(Library.Tick, -1)"),
	 TestCase("#Import Library { Install }\n#Startup Install()"),
	 TestCase("#Startup Saved := Library.Callback\nSaved()"), TestCase("#Startup SetTimer(Library.Callback, -1)"),
	 TestCase("#Import Library { Callback }\n#Startup Saved := Callback\nSaved()"), Category("Module")]
	public void StartupCanPublishImportedCallbacks(string startup)
	{
		AssertNoUnusedBodyWarning(ImportHeader + "#Import Library\n" + startup + "\n" + $$"""
			#Module Library
			{{(startup.Contains("Callback") ? "#Startup Callback := Tick" : "")}}
			Ready := true
			{{(startup.Contains("Install") ? "Install() => SetTimer(Tick, -1)" : "")}}
			Tick() => Ready
			""", "startup-published-import");
	}

	[Test, Category("Module")]
	public void UsedModuleBodiesDoNotWarn()
	{
		const string source = """
			#ErrorStdOut
			#Warn StdOut
			#Warn All, StdOut
			#Import Used as Alias
			#Import Named { Value as NamedValue }
			#Import Wild { * }
			#Import Inherited
			Result := Alias.Value + NamedValue + WildValue
			class Derived extends Inherited.Base {
			}
			Result += Derived().Read()
			ReadScoped() {
				#Import Scoped as LocalModule
				return LocalModule.Read()
			}
			#Module Used
			Value := 1
			#Module Named
			Value := 2
			#Module Wild
			WildValue := 3
			#Module Scoped
			Value := 4
			Read() => Value
			#Module Inherited
			Value := 5
			class Base {
				Read() => Value
			}
			""";
		AssertNoUnusedBodyWarning(source, "referenced-modules");
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void NestedUnusedBodyWarning(bool referenceChild)
	{
		var source = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import Parent\n#Import Parent:Child\n"
			+ (referenceChild ? "Result := Parent.Child.Value\n" : "Result := Parent.Read()\n")
			+ "#Module Parent\nRead() => 1\n#Module Parent:Child\nValue := 1\n";
		var (bytes, errors, compilation) = new CompilerHelper().CompileCodeToByteArray(source, "unused-nested-module");
		Assert.That(bytes, Is.Not.Null, errors);
		Assert.That(compilation.SourceMetadata.Warnings.Count(warning => warning.Message.Contains("its body will not run")),
			Is.EqualTo(referenceChild ? 0 : 1));
	}

	[TestCase("class Shape {\nstatic Value := 1\n}\n"),
	 TestCase("class Shape {\nstatic __New() {\nthis.Value := 1\n}\n}\n"),
	 TestCase("#Import Bases\nclass Shape extends Bases.Base {\n}\n#Module Bases\nclass Base {\nstatic Value := 1\n}\n"), Category("Module")]
	public void UnusedClassInitializationWarning(string declaration)
	{
		var source = ImportHeader + "#Import Dormant\n#Module Dormant\n" + declaration;
		var (bytes, errors, compilation) = new CompilerHelper().CompileCodeToByteArray(source, "unused-class-initialization");
		Assert.That(bytes, Is.Not.Null, errors);
		Assert.That(compilation.SourceMetadata.Warnings.Count(warning => warning.Message.Contains("its body will not run")), Is.EqualTo(1));
	}

	[TestCase("Result := A_ThisModule.Parent.Child.Value\n"),
	 TestCase("#Import AHK { A_ThisModule as Identity }\nResult := Identity.Parent.Child.Value\n"),
	 TestCase("#Import AHK as Builtins\nResult := Builtins.A_ThisModule.Parent.Child.Value\n"),
	 TestCase("Name := \"Child\"\nResult := Parent.%Name%.Value\n"),
	 TestCase("Held := Parent\nResult := Held.Child.Value\n"),
	 TestCase("Result := Parent.__Ref(\"Child\").__Value.Value\n", TestName = nameof(IndirectModuleReferencesDoNotWarn) + "(MemberReference)"), Category("Module")]
	public void IndirectModuleReferencesDoNotWarn(string body)
	{
		AssertNoUnusedBodyWarning(ImportHeader + "#Import Parent\n#Import Parent:Child as ImportedChild\n"
			+ body + "#Module Parent:Child\nValue := 1\n", "indirect-module-reference");
	}

	[TestCase("#Warn Unreachable, Off\n"),
	 TestCase("Held := %\"Dormant\"%\n"),
	 TestCase("#Import Ks { A_Modules }\nHeld := A_Modules[\"Dormant\"]\n"),
	 TestCase("#Import Ks { A_Modules as Modules }\nHeld := Modules\n"),
	 TestCase("#Import Ks { Clr as DotNet }\nHeld := DotNet\n"),
	 TestCase("Loader := Module.Import\nLoaded := Loader(Module, \"Dormant\")\nResult := Loaded.Value\n"),
	 TestCase("Loader := ObjBindMethod(Module, \"Import\")\nLoaded := Loader(\"Dormant\")\nResult := Loaded.Value\n"),
	 TestCase("Loader := GetMethod(Module, \"Import\")\nLoaded := Loader(Module, \"Dormant\")\nResult := Loaded.Value\n"),
	 TestCase("#CSharp\npublic static object Opaque() => null;\n#EndCSharp\n"), Category("Module")]
	public void UnusedBodyWarningSuppression(string suppression)
	{
		AssertNoUnusedBodyWarning("#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import Dormant\n"
			+ suppression + "#Module Dormant\nValue := 1\n", "unused-module-suppressed");
	}

	private static void AssertNoUnusedBodyWarning(string source, string name)
	{
		var (bytes, errors, compilation) = new CompilerHelper().CompileCodeToByteArray(source, name);
		Assert.That(bytes, Is.Not.Null, errors);
		Assert.That(compilation.SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("its body will not run"));
	}

	[Test, Category("Module"), Category("Internal")]
	public void UnusedBodyWarningCache()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unused-module-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = false;
			File.WriteAllText(Path.Combine(directory, "Lib.ahk"), "Value := 1\n");
			var cache = new ProjectCompilationCache();
			var main = Path.Combine(directory, "main.ahk");
			ScriptCompilationResult Compile(string body, bool moduleLookup = false, ProjectCompilationCache currentCache = null)
			{
				File.WriteAllText(main, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Lib\" as Lib\n"
					+ (moduleLookup ? "#Import Ks { A_Modules as Modules }\n" : "") + body);
				var (bytes, errors, result) = new CompilerHelper { ProjectCache = currentCache ?? cache }.CompileCodeToByteArray(
					main, "unused-module-cache", sourceIsFile: true, reportUnitReuse: true, includeDirOverride: directory);
				Assert.That(bytes, Is.Not.Null, errors);
				return result;
			}
			Assert.That(Compile("Result := Lib.Value\n").SourceMetadata.Warnings.Select(warning => warning.Message),
				Has.None.Contains("its body will not run"));
			Assert.That(Compile("Result := Lib.Value + 1\n").ProjectSnapshot, Is.Not.Null);
			foreach (var body in new[] { "", "Extra := 1\n" })
				Assert.That(Compile(body).SourceMetadata.Warnings.Count(warning => warning.Message.Contains("its body will not run")), Is.EqualTo(1));
			Assert.That(Compile("Result := Lib.Value\n").SourceMetadata.Warnings.Select(warning => warning.Message),
				Has.None.Contains("its body will not run"));
			Assert.That(Compile("Result := Lib.Value\nExtra := 2\n").ProjectSnapshot, Is.Not.Null);
			Assert.That(Compile("Held := Modules\n", true).SourceMetadata.Warnings.Select(warning => warning.Message),
				Has.None.Contains("its body will not run"));
			Assert.That(Compile("Held := Modules\nExtra := 3\n", true).ProjectSnapshot, Is.Not.Null);
			Assert.That(Compile("", true).SourceMetadata.Warnings.Count(warning => warning.Message.Contains("its body will not run")), Is.EqualTo(1));
			const string boundLookup = "Loader := ObjBindMethod(Module, \"Import\")\nLoaded := Loader(\"Lib\")\nResult := Loaded.Value\n";
			Assert.That(Compile(boundLookup).SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("its body will not run"));
			Assert.That(Compile(boundLookup + "Extra := 4\n").ProjectSnapshot, Is.Not.Null);
			var warm = Compile("").SourceMetadata.Warnings.Where(warning => warning.Message.Contains("its body will not run")).Select(warning => warning.Message).ToArray();
			var cold = Compile("", currentCache: new ProjectCompilationCache()).SourceMetadata.Warnings.Where(warning => warning.Message.Contains("its body will not run")).Select(warning => warning.Message).ToArray();
			Assert.That(warm, Has.Length.EqualTo(1));
			Assert.That(warm, Is.EqualTo(cold));
			ScriptCompilationResult CompileWildcard(bool ownValue, bool extraRead = false)
			{
				File.WriteAllText(main, ImportHeader + "#Import \"Lib\" { * }\n" + (ownValue ? "Value := 2\n" : "")
					+ "Result := Value\n" + (extraRead ? "Result += 1\n" : ""));
				var (bytes, errors, result) = new CompilerHelper { ProjectCache = cache }.CompileCodeToByteArray(
					main, "unused-module-wildcard-cache", sourceIsFile: true, includeDirOverride: directory);
				Assert.That(bytes, Is.Not.Null, errors);
				return result;
			}
			Assert.That(CompileWildcard(false).SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("its body will not run"));
			Assert.That(CompileWildcard(false, true).ProjectSnapshot, Is.Not.Null);
			Assert.That(CompileWildcard(true).SourceMetadata.Warnings.Count(warning => warning.Message.Contains("its body will not run")), Is.EqualTo(1));
		}
		finally
		{
			CompiledUnitLoader.MergingOverride = previousMerging;
			Directory.Delete(directory, true);
		}
	}

	[TestCase(false), TestCase(true), Category("Module"), Category("Internal")]
	public void UnusedBodyWarningOpaqueCache(bool compiledLibrary)
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-module-opaque-cache-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = false;
			var library = Path.Combine(directory, "Lookup.ahk");
			File.WriteAllText(library, "#Import Ks { A_Modules }\nFind(Name) {\nfor Mod, Label in A_Modules {\nif Label = Name\nreturn Mod\n}\n}\n");
			if (compiledLibrary)
			{
				var result = new CompilerComponent().Compile(new ScriptCompileRequest
				{
					ScriptPath = library, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory,
				});
				Assert.That(result.Success, Is.True, result.ErrorText);
				File.WriteAllBytes(Path.ChangeExtension(library, ".cks"), result.AssemblyBytes);
				File.Delete(library);
			}
			File.WriteAllText(Path.Combine(directory, "Child.ahk"), "Value := 42\n");
			var main = Path.Combine(directory, "main.ahk");
			ScriptCompilationResult Compile(ProjectCompilationCache cache, bool extra)
			{
				File.WriteAllText(main, ImportHeader + "#Import \"Child\"\n#Import \"Lookup" + (compiledLibrary ? ".cks" : "")
					+ "\" as API\nResult := API.Find(\"Child\").Value\nFileAppend(Result = 42 ? \"pass\" : \"fail\", \"*\")\n"
					+ (extra ? "Extra := 1\n" : ""));
				var (bytes, errors, result) = new CompilerHelper { ProjectCache = cache }.CompileCodeToByteArray(
					main, "unused-module-opaque-cache", sourceIsFile: true, includeDirOverride: directory);
				Assert.That(bytes, Is.Not.Null, errors);
				Assert.That(result.SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("its body will not run"));
				return result;
			}
			var cache = new ProjectCompilationCache();
			_ = Compile(cache, false);
			var warm = Compile(cache, true);
			if (!compiledLibrary) Assert.That(warm.ProjectSnapshot, Is.Not.Null);
			_ = Compile(new ProjectCompilationCache(), true);
			Assert.That(RunScript(main, "opaque-module-lookup", true, false), Is.EqualTo("pass"));
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	[Test, Category("Module")]
	public void UnusedBodyWarningCompiledImport()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-module-warning-artifact-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var library = Path.Combine(directory, "Library.ahk");
		File.WriteAllText(library, ImportHeader + "#Import Dormant\n#Module Dormant\nValue := 42\n");
		var compiler = new CompilerComponent();
		var compiled = compiler.Compile(new ScriptCompileRequest
		{
			ScriptPath = library, Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory,
		});
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		Assert.That(compiled.CompiledGraph.Instances.SelectMany(instance => instance.Source.Warnings).Count(warning => warning.GraphDependent), Is.EqualTo(1));
		File.WriteAllBytes(Path.ChangeExtension(library, ".cks"), compiled.AssemblyBytes);
		File.Delete(library);
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, ImportHeader + "#Import \"Library.cks:Dormant\" as Used\nFileAppend(Used.Value = 42 ? \"pass\" : \"fail\", \"*\")\n");
		var consumer = compiler.Compile(new ScriptCompileRequest { ScriptPath = main });
		Assert.That(consumer.Success, Is.True, consumer.ErrorText);
		Assert.That(consumer.CompiledGraph.Instances.SelectMany(instance => instance.Source.Warnings).Any(warning => warning.GraphDependent), Is.False);
		Assert.That(RunScript(main, "compiled-module-warning", true, false), Is.EqualTo("pass"));
	}

	[TestCase(""), TestCase("A_ThisModule."), Category("Module"), Category("Internal")]
	public void UnusedBodyWarningMemberPathCache(string prefix)
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-module-path-cache-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = false;
			foreach (var name in new[] { "Parent", "Other" })
				File.WriteAllText(Path.Combine(directory, name + ".ahk"), "#Module One\nValue := 1\n#Module Two\nValue := 2\n");
			var main = Path.Combine(directory, "main.ahk");
			ScriptCompilationResult Compile(string body, ProjectCompilationCache cache)
			{
				File.WriteAllText(main, ImportHeader + "#Import \"Parent\" as Parent\n#Import \"Other\" as Other\n"
					+ "#Import \"Parent:One\" as First\n#Import \"Other:Two\" as Second\n" + body);
				var (bytes, errors, result) = new CompilerHelper { ProjectCache = cache }.CompileCodeToByteArray(
					main, "unused-module-path-cache", sourceIsFile: true, includeDirOverride: directory);
				Assert.That(bytes, Is.Not.Null, errors);
				return result;
			}
			var cache = new ProjectCompilationCache();
			var used = $"Result := {prefix}Parent.One.Value + {prefix}Other.Two.Value\n";
			Assert.That(Compile(used, cache).SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("its body will not run"));
			Assert.That(Compile(used + "Extra := 1\n", cache).ProjectSnapshot, Is.Not.Null);
			cache = new ProjectCompilationCache();
			Assert.That(Compile(used + "Extra := 2\n", cache).ProjectSnapshot?.IsRecorded, Is.True);
			var swapped = $"Result := {prefix}Parent.Two.Value + {prefix}Other.One.Value\n";
			var warm = Compile(swapped, cache).SourceMetadata.Warnings.Where(warning => warning.Message.Contains("its body will not run"))
				.Select(warning => warning.Message).Order().ToArray();
			var cold = Compile(swapped, new ProjectCompilationCache()).SourceMetadata.Warnings.Where(warning => warning.Message.Contains("its body will not run"))
				.Select(warning => warning.Message).Order().ToArray();
			Assert.That(warm, Has.Length.EqualTo(2));
			Assert.That(warm, Is.EqualTo(cold));
			var indirect = $"Held := {prefix}Parent\nResult := {prefix}Parent.One.Value + {prefix}Other.One.Value\n";
			Assert.That(Compile(indirect, cache).SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("its body will not run"));
			Assert.That(Compile(indirect + "Extra := 2\n", cache).ProjectSnapshot, Is.Not.Null);
			var withoutEscape = $"Result := {prefix}Parent.One.Value + {prefix}Other.One.Value\n";
			Assert.That(Compile(withoutEscape, cache).SourceMetadata.Warnings.Count(warning => warning.Message.Contains("its body will not run")), Is.EqualTo(1));
		}
		finally { CompiledUnitLoader.MergingOverride = previousMerging; }
	}

	[Test, Category("Module")]
	public void LaunchDefinitionOrder()
	{
		Assert.That(RunWithDeclarationHook("""
			FileAppend("Main", "*")
			ExitApp()
			#Module First
			::ks_launch_first::z
			FileAppend("First,", "*")
			#Module Second
			::ks_launch_second::z
			FileAppend("Second,", "*")
			#Module Third
			::ks_launch_third::z
			FileAppend("Third,", "*")
			#Module AHK
			FileAppend("AHK,", "*")
			""", "launch-definition-order"), Is.EqualTo("AHK,First,Second,Third,Main"));
	}

	[Test, Category("Module")]
	public void LaunchFileDefinitionOrder()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-launch-file-order-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		foreach (var name in new[] { "First", "Second" })
			File.WriteAllText(Path.Combine(directory, name + ".ahk"), ImportHeader + "::ks_launch_" + name + "::z\nFileAppend(\"" + name + ",\", \"*\")\n");
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, "#Import \"First\"\nFileAppend(\"Main\", \"*\")\nExitApp()\n"
			+ "#Module Middle\n::ks_launch_middle::z\nFileAppend(\"Middle,\", \"*\")\n#Module Last\n#Import \"Second\"\n");
		Assert.That(RunWithDeclarationHook(main, "launch-file-definition-order"), Is.EqualTo("First,Middle,Second,Main"));
	}

	[Test, Category("Module")]
	public void LaunchDependencyOrder()
	{
		Assert.That(RunWithDeclarationHook("""
			FileAppend("Main", "*")
			ExitApp()
			#Module First
			#Import Third
			::ks_launch_first::z
			FileAppend("First,", "*")
			#Module Second
			::ks_launch_second::z
			FileAppend("Second,", "*")
			#Module Third
			::ks_launch_third::z
			FileAppend("Third,", "*")
			#Module AHK
			FileAppend("AHK,", "*")
			""", "launch-dependency-order"), Is.EqualTo("AHK,Second,Third,First,Main"));
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void LaunchAhkDependencyOrder(bool cycle)
	{
		var source = """
			FileAppend("Main", "*")
			ExitApp()
			#Module Keys
			::ks_launch_keys::z
			if A_TitleMatchMode != 3
			    throw Error("A launch module did not receive AHK's defaults")
			FileAppend("Keys,", "*")
			#Module Config
			#Import BaseConfig
			::ks_launch_config::z
			FileAppend("Config,", "*")
			#Module BaseConfig
			::ks_launch_base::z
			FileAppend("Base,", "*")
			#Module AHK
			#Import Config
			SetTitleMatchMode(3)
			FileAppend("AHK,", "*")
			""";
		if (cycle) source = source.Replace("#Import BaseConfig", "#Import BaseConfig\n#Import AHK");
		Assert.That(RunWithDeclarationHook(source, "launch-ahk-dependency-order"),
			Is.EqualTo(cycle ? "Base,AHK,Config,Keys,Main" : "Base,Config,AHK,Keys,Main"));
	}

	[Test, Category("Module")]
	public void LaunchCycleOrder()
	{
		Assert.That(RunWithDeclarationHook("""
			FileAppend("Main", "*")
			ExitApp()
			#Module First
			#Import Second
			#Import Third
			::ks_launch_first::z
			FileAppend("First,", "*")
			#Module Second
			#Import First
			::ks_launch_second::z
			FileAppend("Second,", "*")
			#Module Other
			::ks_launch_other::z
			FileAppend("Other,", "*")
			#Module Third
			::ks_launch_third::z
			FileAppend("Third,", "*")
			#Module AHK
			FileAppend("AHK,", "*")
			""", "launch-cycle-order"), Is.EqualTo("AHK,Other,Third,First,Second,Main"));
	}
}
