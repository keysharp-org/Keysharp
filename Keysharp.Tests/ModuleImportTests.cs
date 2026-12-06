namespace Keysharp.Tests;

public partial class ModuleTests
{
	private const string ImportHeader = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";

	[Test, Category("Module")]
	public void InitializationOrder() => Assert.IsTrue(TestScript("module-initialization-status", false));

	[Test, Category("Module")]
	public void ImportLoadedDirectoryAfterDeletion()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(root, "Library"));
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(Path.Combine(root, "Library", "__Init.ks"), ImportHeader + "Value := { Marker: 42 }\nclass Base {\n}\n");
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + "#Import \"Library\" { Base, Value }\nMake() => Base()\nCurrent() => Value\n");
		var host = Path.Combine(root, "Host.ahk");
		File.WriteAllText(host, ImportHeader + """
			#Import "Library" as Library
			DirDelete(A_ScriptDir "/Library", true)
			plugin := Module.Import("Plugin.ahk")
			if !(plugin.Make() is Library.Base) || plugin.Current() != Library.Value
			    throw Error("The deleted directory module lost its loaded class or variable identity")
			if Module.Import("Library") != Library
			    throw Error("The deleted directory module was imported again")
			FileAppend("pass", "*")
			""");
		Assert.That(RunScript(host, "import_deleted_directory", true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void ImportSourceLifecycle()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(Path.Combine(root, "Shared.ahk"), ImportHeader + "class Base {\n}\n");
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + """
			#Import __Main { Counter, StartupCount }
			#Import "Shared.ahk" { Base }
			#Startup StartupCount += 1
			#Hotstring EndChars qz
			Counter += 1
			Value := 41
			Make() => Base()
			#Module __Main
			Counter += 1
			Added() => 42
			#Module __Main:Extra
			Value := 43
			""");
		var host = Path.Combine(root, "Host.ahk");
		File.WriteAllText(host, ImportHeader + """
			#Import "Shared.ahk" as Shared
			#Import Ks { A_DefaultHotstringEndChars }
			Counter := 0
			StartupCount := 0
			FileDelete(A_ScriptFullPath)
			FileDelete(A_ScriptDir "/Shared.ahk")
			plugin := Module.Import("Plugin.ahk")
			if Counter != 2 || StartupCount != 1 || A_DefaultHotstringEndChars != "qz"
			    throw Error("Import did not complete its startup, declarations and requested bodies")
			if !(plugin.Make() is Shared.Base) || plugin.Value != 41
			    throw Error("Imported classes lost the loaded dependency's identity")
			main := Module.Import("__Main")
			if main.Counter != 2 || main.Added() != 42 || Module.Import("__Main:Extra").Value != 43
			    throw Error("Reopened module state was not shared")
			FileDelete(A_ScriptDir "/Plugin.ahk")
			Hotstring("EndChars", "xy")
			if Module.Import("./Plugin.ahk") != plugin || main.Counter != 2 || StartupCount != 1 || A_DefaultHotstringEndChars != "xy"
			    throw Error("A cached import repeated startup, declarations or its body")
			FileAppend("pass", "*")
			""");
		Assert.That(RunScript(host, "import_lifecycle", true, false), Is.EqualTo("pass"));
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void ImportReopenedInitializationStatus(bool started)
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + """
			#Import __Main as Host
			#Startup CheckPending()
			CheckPending() {
			    if Host.PluginRuns != 0 || Host.OriginalRuns != Host.StartBeforeImport
			        throw Error("An import started before its body or reopening reset a module")
			}
			Host.PluginRuns += 1
			#Module __Main:Target
			Value += 1
			Host.ReopenRuns += 1
			""");
		var host = Path.Combine(root, "Host.ahk");
		File.WriteAllText(host, ImportHeader + $$"""
			#Import Target
			StartBeforeImport := {{(started ? "true" : "false")}}
			OriginalRuns := 0
			ReopenRuns := 0
			PluginRuns := 0
			if StartBeforeImport {
			    if Target.Value != 1 || OriginalRuns != 1
			        throw Error("The original module did not finish")
			}
			plugin := Module.Import("Plugin.ahk")
			if PluginRuns != 1 || OriginalRuns != StartBeforeImport || ReopenRuns != (StartBeforeImport ? 1 : 0)
			    throw Error("Import changed the entry state or deferred an already-started reopening")
			if Target.Value != 2 || OriginalRuns != 1 || ReopenRuns != 1
			    throw Error("First use did not run the pending sections in owner order")
			Requested := Target
			if Target.Value != 2 || OriginalRuns != 1 || ReopenRuns != 1
			    throw Error("A reopened module body restarted")
			FileAppend("pass", "*")
			#Module Target
			#Import __Main as Host
			Host.OriginalRuns += 1
			Value := 1
			""");
		Assert.That(RunScript(host, "import_reopened_status", true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void LoadTimeDirectivesLeaveBodyPending()
	{
		Assert.That(RunScript(ImportHeader + """
			#Import Config
			#Startup ConfigRuns := 0
			#Import Ks { A_DefaultHotstringEndChars }
			if ConfigRuns != 0 || A_DefaultHotstringEndChars != "qz"
			    throw Error("Declaration setup did not leave the ordinary body pending")
			if Config.Read() != 5 || ConfigRuns != 1
			    throw Error("A module use did not retain its declaration defaults")
			FileAppend("pass", "*")
			#Module Config
			#Import __Main as Host
			#Import Ks { A_MaxThreadsPerHotkey }
			#ErrorStdOut
			#MaxThreadsPerHotkey 5
			#HotIf false
			#Hotstring EndChars qz
			Host.ConfigRuns += 1
			BodyRan := true
			Read() => BodyRan ? A_MaxThreadsPerHotkey : 0
			""", "module_lazy_directives", true, false), Is.EqualTo("pass"));
	}

	[TestCase(false, false), TestCase(false, true), TestCase(true, false), TestCase(true, true), Category("Module")]
	public void ImportBodyInitializationStatus(bool exit, bool preloaded)
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + """
			#Import __Main as Host
			Host.Count += 1
			""" + (exit ? "\nExit()\n" : "\nthrow Error(\"module body stopped\")\n"));
		var host = Path.Combine(root, "Host.ahk");
		var import = exit ? "plugin := Module.Import(\"Plugin.ahk\")\n" : """
			try {
			    Module.Import("Plugin.ahk")
			    throw Error("The module body error did not reach its caller")
			} catch Error as failure {
			    if failure.Message != "module body stopped"
			        throw failure
			}
			plugin := Module.Import("Plugin.ahk")
			""";
		File.WriteAllText(host, ImportHeader + (preloaded ? "#Import \"Plugin.ahk\" as Preloaded\n" : "")
			+ "#Startup Count := 0\nif Count != 0\n    throw Error(\"A static import started its ordinary body\")\n"
			+ import + "\n" + """
			if plugin != Module.Import("Plugin.ahk") || Count != 1
			    throw Error("An imported body restarted")
			FileAppend("pass", "*")
			""");
		Assert.That(RunScript(host, "import_body_status", true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void ImportThreadLimitInitializationStatus()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		var depth = (int)s.MaxThreadsTotal + Script.maxEmergencyThreads + 4;
		for (var index = 0; index < depth; index++)
			File.WriteAllText(Path.Combine(root, $"Plugin{index}.ahk"), ImportHeader + "#Import __Main as Host\nHost.Count += 1\n"
				+ "if A_TitleMatchMode != 1\n    throw Error(\"An import inherited its caller's thread settings\")\nSetTitleMatchMode(\"RegEx\")\n"
				+ (index < depth - 1 ? $"Next := Module.Import(\"Plugin{index + 1}.ahk\")\n"
					+ "if A_TitleMatchMode != \"RegEx\"\n    throw Error(\"An imported module did not start or leaked its thread settings\")\n"
					: "Exit()\nthrow Error(\"Exit returned to the imported module\")\n"));
		var host = Path.Combine(root, "Host.ahk");
		File.WriteAllText(host, ImportHeader + $$"""
			#MaxThreads 1
			#Import Ks { A_RealThread }
			Count := 0
			Before := A_RealThread.Threads.Length
			SetTitleMatchMode(1)
			first := Module.Import("Plugin0.ahk")
			if first != Module.Import("Plugin0.ahk") || Count != {{depth}}
			    throw Error("Module.Import hit a thread limit or reran")
			if A_TitleMatchMode != 1 || A_RealThread.Threads.Length != Before
			    throw Error("A module import leaked its thread state")
			FileAppend("pass", "*")
			""");
		Assert.That(RunScript(host, "import_thread_limit_status", true, false), Is.EqualTo("pass"));
		Assert.That(Script.TheScript.totalExistingThreads, Is.Zero);
	}

	[Test, Category("Module")]
	public void ImportLoadedAhkDefaults()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + """
			#Import AHK { SharedCounter }
			SharedCounter += 1
			#Module AHK
			SharedCounter += 1
			AddedValue() => SharedCounter
			""");
		var host = Path.Combine(root, "Host.ahk");
		File.WriteAllText(host, ImportHeader + """
			#Import AHK { SharedCounter }
			SharedCounter := 10
			Module.Import("Plugin.ahk")
			if SharedCounter != 12 || Module.Import("AHK").AddedValue() != 12
			    throw Error("The loaded AHK module was replaced")
			FileAppend("pass", "*")
			""");
		Assert.That(RunScript(host, "import_ahk", true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void ImportSourceErrors()
	{
		var source = ImportHeader + """
			try {
			    Module.Import("__Keysharp_missing_module_29f6155d.ahk")
			    throw Error("A missing source module was accepted")
			}
			catch TargetError as failure {
			    if !InStr(failure.Message, "Module.Import:")
			        throw Error("Import errors need their operation name")
			}
			try {
			    Module.Import("__Keysharp_missing_module_29f6155d.cks")
			    throw Error("A missing compiled module was accepted")
			}
			catch TargetError as failure {
			    if !InStr(failure.Message, "Module.Import:")
			        throw Error("Compiled import errors need their operation name")
			}
			FileAppend("pass", "*")
			""";
		Assert.That(RunScript(source, "import_errors", true, false), Is.EqualTo("pass"));
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void ImportPartialInitialization(bool continuedCapabilityError)
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		var requirement = continuedCapabilityError ? "#Requires capability KeysharpInvalidCapability_29f6155d\n" : "";
		var startup = continuedCapabilityError ? "#Startup Host.StartupCount += 1\n"
			: "#Startup FailStartup()\nFailStartup() {\nHost.StartupCount += 1\nthrow Error(\"plugin startup stopped\")\n}\n";
		File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + requirement + "#Import __Main as Host\n" + startup + """
			Host.BodyCount += 1
			MarkDeclaration() {
			    Host.DeclarationCount += 1
			    return 1
			}
			class NeverInitialized {
			    static Marker := MarkDeclaration()
			}
			""");
		var import = continuedCapabilityError ? "OnError(ContinueImportError)\nplugin := Module.Import(\"Plugin.ahk\")\n"
			: """
			try {
			    Module.Import("Plugin.ahk")
			    throw Error("The startup error did not reach the caller")
			} catch Error as failure {
			    if failure.Message != "plugin startup stopped"
			        throw failure
			}
			plugin := Module.Import("Plugin.ahk")
			""";
		var host = Path.Combine(root, "Host.ahk");
		File.WriteAllText(host, ImportHeader + "StartupCount := 0\nDeclarationCount := 0\nBodyCount := 0\nErrorCount := 0\n" + import + "\n" + """
			Module.Import("Plugin.ahk")
			if StartupCount != 1 || DeclarationCount != 0 || BodyCount != 0
			    throw Error("A partially initialized import reran or entered a stopped phase")
			try {
			    Requested := plugin
			    throw Error("A rejected module reference remained accessible")
			} catch Error as Failure {
			    if Failure.Message != "The module's setup did not complete."
			        throw Failure
			}
			""" + (continuedCapabilityError ? "\nif ErrorCount != 1\n    throw Error(\"The capability error was not continued exactly once\")\n" : "\n") + """
			FileAppend("pass", "*")
			ContinueImportError(Failure, Mode) {
			    global ErrorCount
			    ErrorCount += 1
			    return -1
			}
			""");
		Assert.That(RunScript(host, "import_partial", true, false), Is.EqualTo("pass"));
	}
}
