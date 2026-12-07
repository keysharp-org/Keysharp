using Keysharp.Components.Input;

namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void InitializationTimer()
	{
		Assert.That(RunScript("""
			#ErrorStdOut
			#Warn StdOut
			#Warn All, StdOut
			#NoTrayIcon
			#SingleInstance Off
			#Import Library
			Observed := ""
			Requested := Library
			FileAppend(Observed == "during" && Library.Phase == "done" ? "pass" : "fail", "*")
			ArmTimer() => SetTimer(Observe, -1)
			Observe() {
			    global Observed := Library.Phase
			}
			#Module Library
			#Import __Main as Main
			Phase := "during"
			Main.ArmTimer()
			Deadline := A_TickCount + 2000
			while Main.Observed == "" && A_TickCount < Deadline
			    Sleep(10)
			if Main.Observed != "during"
			    throw Error("A timer could not access the running module body")
			Phase := "done"
			""", "module_initialization_timer", true, false), Is.EqualTo("pass"));
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void LaunchSchedule(bool forceStart)
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-launch-schedule-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "Extension.ahk"), ImportHeader
			+ "#Module __Main\nFileAppend(\"extension,\", \"*\")\n" + (forceStart ? "" : "ExitApp()\n"));
		var source = $$"""
			#Import Library
			#Startup Seed := 7
			#Startup MainBodyRan := false
			MainBodyRan := true
			FileAppend("main:" Library.Ready ",", "*")
			Helper() => Seed
			class Box {
			    Read() => Seed
			}
			#Module Library
			#Import __Main as Main
			#Import __Main { Helper, Seed, Box, MainBodyRan }
			#Startup Ready := 0
			::ks_launch_schedule::z
			FileAppend("lib-start,", "*")
			Module.Import("Extension")
			if Helper() != 7 || Seed != 7 || Box().Read() != 7 || MainBodyRan
			    throw Error("A member use started the scheduled main body")
			{{(forceStart ? "Requested := Main" : "")}}
			Ready := 1
			FileAppend("lib-end,", "*")
			{{(forceStart ? "ExitApp()" : "")}}
			""";
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, source);
		Assert.That(RunWithDeclarationHook(main, "module_launch_schedule"),
			Is.EqualTo(forceStart ? "lib-start,main:0,extension,lib-end," : "lib-start,lib-end,main:1,extension,"));
	}

	[Test, Category("Module")]
	public void InitializationThreadLimit()
	{
		var depth = (int)s.MaxThreadsTotal + Script.maxEmergencyThreads + 4;
		var source = new StringBuilder($$"""
			#ErrorStdOut
			#Warn StdOut
			#Warn All, StdOut
			#NoTrayIcon
			#SingleInstance Off
			#MaxThreads 1
			#Import Ks { A_RealThread }
			#Import M0
			Count := 0
			Before := A_RealThread.Threads.Length
			SetTitleMatchMode(1)
			Requested := M0
			Requested := M0
			if Count != {{depth}} || A_TitleMatchMode != 1 || A_RealThread.Threads.Length != Before
			    throw Error("Module initialization hit a thread limit, reran, or leaked its thread state")
			FileAppend("pass", "*")

			""");
		for (var index = 0; index < depth; index++)
		{
			_ = source.AppendLine($"#Module M{index}\n#Import __Main as Main\nMain.Count += 1\n"
				+ "if A_TitleMatchMode != 1\n    throw Error(\"A module inherited its caller's thread settings\")\nSetTitleMatchMode(\"RegEx\")");
			if (index < depth - 1)
				_ = source.AppendLine($"#Import M{index + 1} as Next\nRequested := Next\n"
					+ "if A_TitleMatchMode != \"RegEx\"\n    throw Error(\"A child module did not start or leaked its thread settings\")");
			else
				_ = source.AppendLine("Exit()\nthrow Error(\"Exit returned to the module body\")");
		}
		Assert.That(RunScript(source.ToString(), "module_thread_limit", true, false), Is.EqualTo("pass"));
		Assert.That(Script.TheScript.totalExistingThreads, Is.Zero);
	}

	[Test, Category("Module")]
	public void InitializationConstructorFailure() => Assert.IsTrue(TestScript("module-initialization-constructor-failure", false));

	[TestCase("AHK"), TestCase("__Main"), Category("Module")]
	public void InitializationReopenedConstructor(string owner)
	{
		var directory = Directory.CreateTempSubdirectory("ks-reopen-constructor-").FullName;
		using var cleanup = new TestDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "New.ahk"), ImportHeader + "#Module " + owner + "\n" + $$"""
			Value := Marker
			#CSharp
			public static object Marker;
			static {{owner}}() { Marker = 7L; }
			#EndCSharp
			""");
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, ImportHeader + "Existing := 1\nModule.Import(\"New\")\nApi := Module.Import(\"" + owner + "\")\n"
			+ "FileAppend(Api.Value == 7 && Api.Marker == 7 && Api.Existing == 1 ? \"pass\" : \"fail\", \"*\")\n"
			+ (owner == "AHK" ? "#Module AHK\nExisting := 1\n" : ""));
		Assert.That(RunScript(main, "module_reopened_constructor", true, false), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void InitializationWorker() => Assert.IsTrue(TestScript("module-initialization-worker", false));

	[Test, Category("Module")]
	public void InitializationInlineAccess() => Assert.IsTrue(TestScript("module-initialization-inline-access", false));

	[TestCase("F13::return"), TestCase(":B0:activation::z"), TestCase("F13::F14"), TestCase("F13::AltTab"), Category("Module")]
	public void StaticDeclarationsStartBody(string declaration)
	{
		Assert.That(RunWithDeclarationHook($$"""
			#Startup AutomationRuns := 0
			#Startup SettingsRuns := 0
			#Import Automation
			#Import Settings
			FileAppend(AutomationRuns == 1 && SettingsRuns == 0 ? "pass" : "fail", "*")
			ExitApp()
			#Module Automation
			#Import __Main { AutomationRuns }
			AutomationRuns += 1
			{{declaration}}
			#Module Settings
			#InputLevel 3
			#Import __Main { SettingsRuns }
			SettingsRuns += 1
			""", "module_static_declarations"), Is.EqualTo("pass"));
	}

	[Test, Category("Module")]
	public void StartupImportedStaticDeclarationStartsBody()
	{
		var directory = Directory.CreateTempSubdirectory("ks-startup-static-").FullName;
		using var cleanup = new TestDirectory(directory);
		var child = Path.Combine(directory, "Child.ahk");
		File.WriteAllText(child, ImportHeader + """
			#Import __Main { MainEntered, ChildRuns }
			#Startup Ready := true
			::ks_startup_import_activation::z
			ChildRuns += 1
			FileAppend(Ready && MainEntered && ChildRuns == 1 ? "pass" : "fail body order", "*")
			ExitApp()
			""");
		var source = $$"""
			#Startup MainEntered := false
			#Startup ChildRuns := 0
			#Startup Module.Import({{System.Text.Json.JsonSerializer.Serialize(child.Replace('\\', '/'))}})
			MainEntered := true
			SetTimer(Watchdog, -3000)
			Watchdog() {
			    FileAppend("fail static body did not start", "*")
			    ExitApp()
			}
			""";
		Assert.That(RunWithDeclarationHook(source, "module_startup_imported_static"), Is.EqualTo("pass"));
	}

	private string RunWithDeclarationHook(string source, string name)
	{
		const string key = "Keysharp.Tests.DeclarationHook";
		var previous = AppContext.GetData(key);
		AppContext.SetData(key, new DeclarationHook());
		try
		{
			var prefix = """
				#ErrorStdOut
				#Warn StdOut
				#Warn All, StdOut
				#NoTrayIcon
				#SingleInstance Off
				#Startup InstallDeclarationHook()
				#CSharp
				public static object InstallDeclarationHook() {
				    Keysharp.Runtime.Script.TheScript.RegisterHookProvider((Keysharp.Components.Input.IHookProvider)
				        System.AppContext.GetData("Keysharp.Tests.DeclarationHook"));
				    return "";
				}
				#EndCSharp
				""" + "\n";
			if (File.Exists(source))
				File.WriteAllText(source, prefix + File.ReadAllText(source));
			else
				source = prefix + source;
			return RunScript(source, name, true, false);
		}
		finally { AppContext.SetData(key, previous); }
	}

	private sealed class DeclarationHook : IHookProvider
	{
		public bool SetHooks(bool Keyboard, bool Mouse, IHookHost Host, out string Message) { Message = ""; return true; }
		public void CallNextHook() { }
		public void Dispose() { }
	}
}
