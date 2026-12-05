namespace Keysharp.Tests;

public partial class ModuleTests
{
	[TestCase(false, false), TestCase(true, false), TestCase(true, true), Category("Module")]
	public void StartupNestedImport(bool duringLaunch, bool worker)
	{
		var directory = Directory.CreateTempSubdirectory("ks-startup-import-").FullName;
		using var cleanup = new TestDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "Extension.ahk"), ImportHeader
			+ "#Module __Main\nFileAppend(\"extension,\", \"*\")\n");
		File.WriteAllText(Path.Combine(directory, "Inner.ahk"), ImportHeader + """
			#Startup FileAppend("inner-startup,", "*")
			FileAppend("inner-body,", "*")
			CheckPending() {
			    if Module.HasStarted(A_ThisModule)
			        throw Error("A nested import ran its body during startup")
			}
			""");
		File.WriteAllText(Path.Combine(directory, "Outer.ahk"), ImportHeader + $$"""
			{{(worker ? "#Import __Main as Main\n#Import Ks { A_RealThread, RealThread }" : "")}}
			#Startup Bootstrap()
			{{(worker ? "if A_RealThread == RealThread.Main\n    throw Error(\"A worker import ran on the main thread\")" : "")}}
			FileAppend("outer-body,", "*")
			Bootstrap() {
			    FileAppend("outer-startup,", "*")
			    Inner := Module.Import("Inner")
			    Module.Start(Inner)
			    Inner.CheckPending()
			    Module.Start(A_ThisModule)
			    if Module.HasStarted(Inner) || Module.HasStarted(A_ThisModule)
			        throw Error("Module.Start bypassed startup deferral")
			    FileAppend("outer-end,", "*")
			    {{(worker ? "if !Main.WaitForMain()\n        throw Error(\"The worker took over main's launch\")" : "")}}
			}
			{{(worker ? "#Module __Main\nWorkerExtension := true" : "")}}
			""");
		var main = Path.Combine(directory, "main.ahk");
		var workerHelpers = worker ? """
			#CSharp
			private static readonly System.Threading.ManualResetEventSlim workerReady = new();
			private static readonly System.Threading.ManualResetEventSlim mainReady = new();
			public static object WaitForWorker() => workerReady.Wait(5000);
			public static object WaitForMain() { workerReady.Set(); return mainReady.Wait(5000); }
			public static object ReleaseWorker() { mainReady.Set(); return ""; }
			#EndCSharp
			LoadOuter() => Module.Import("Outer")
			""" : "";
		File.WriteAllText(main, ImportHeader + "#SingleInstance Off\n" + (duringLaunch ? $$"""
			{{(worker ? "#Import Ks { RealThread, Await, A_RealThread }" : "")}}
			#Startup Bootstrap()
			{{(worker ? "" : "#Startup Module.Import(\"Extension\")")}}
			#Startup FileAppend("last-startup,", "*")
			FileAppend("main-body,", "*")
			{{(worker ? "if A_RealThread != RealThread.Main\n    throw Error(\"Main launched on a worker\")\nReleaseWorker()\nAwait(Worker.Task)" : "")}}
			Bootstrap() {
			    {{(worker ? "global Worker := RealThread(LoadOuter)\n    if !WaitForWorker()\n        throw Error(\"The worker did not enter startup\")" : "Outer := Module.Import(\"Outer\")\n    if Module.HasStarted(Outer)\n        throw Error(\"An import ran its body before the last startup expression\")")}}
			}
			{{workerHelpers}}
			""" : """
			FileAppend("main-before,", "*")
			Outer := Module.Import("Outer")
			if !Module.HasStarted(Outer)
			    throw Error("An ordinary import returned before its entry body")
			FileAppend("main-after,", "*")
			"""));
		Assert.That(RunScript(main, "module_startup_nested_import", true, false), Is.EqualTo(duringLaunch
			? "outer-startup,inner-startup,outer-end,last-startup,main-body," + (worker ? "" : "extension,") + "outer-body,inner-body,"
			: "main-before,outer-startup,inner-startup,outer-end,outer-body,inner-body,main-after,"));
	}

	[Test, Category("Module")]
	public void StartupImportUsesLoadedModule()
	{
		var directory = Directory.CreateTempSubdirectory("ks-startup-loaded-").FullName;
		using var cleanup = new TestDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "Plugin.ahk"), ImportHeader + """
			#Import __Main as Main
			#Startup Bootstrap()
			FileAppend("plugin-body,", "*")
			Bootstrap() {
			    if !Module.HasStarted(Main)
			        throw Error("Startup reset a running module")
			    Main.CheckTimer()
			    Pending := Main.GetPending()
			    Pending.CheckPending()
			    Module.Start(Pending)
			    if Module.HasStarted(Pending)
			        throw Error("Startup ran a previously loaded lazy body")
			    FileAppend("plugin-startup,", "*")
			}
			""");
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, ImportHeader + "#SingleInstance Off\n" + """
			#Import Pending
			#Import TimerLazy
			Module.Import("Plugin")
			if !Module.HasStarted(Pending) || Observed != 42
			    throw Error("A deferred body request was lost")
			FileAppend("pass", "*")
			GetPending() => Pending
			Observe() {
			    global Observed := TimerLazy.Value
			}
			CheckTimer() {
			    global Observed := 0
			    SetTimer(Observe, -1)
			    Deadline := A_TickCount + 2000
			    while !Observed && A_TickCount < Deadline
			        Sleep(10)
			    if Observed != 42
			        throw Error("A timer could not initialize an unrelated module")
			}
			#Module TimerLazy
			Value := 42
			#Module Pending
			FileAppend("pending-body,", "*")
			CheckPending() {
			    if Module.HasStarted(A_ThisModule)
			        throw Error("Cross-module startup access ran a body")
			}
			""");
		Assert.That(RunScript(main, "module_startup_loaded_import", true, false),
			Is.EqualTo("plugin-startup,plugin-body,pending-body,pass"));
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void StartupImportFailureReleasesPendingBodies(bool catchInStartup)
	{
		var directory = Directory.CreateTempSubdirectory("ks-startup-failure-").FullName;
		using var cleanup = new TestDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "Good.ahk"), ImportHeader + "FileAppend(\"good-body,\", \"*\")\n");
		File.WriteAllText(Path.Combine(directory, "Bad.ahk"), ImportHeader + """
			#Import __Main as Main
			#Startup Fail()
			FileAppend("fail bad body ran", "*")
			Fail() {
			    Module.Import("Good")
			    Module.Start(Main.GetOther())
			    throw Error("bootstrap failed")
			}
			""");
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, ImportHeader + "#SingleInstance Off\n" + $$"""
			#Import Other
			{{(catchInStartup ? "#Startup TryBad()" : "TryBad()")}}
			if Module.HasStarted(Other) != {{(catchInStartup ? "true" : "false")}}
			    throw Error("A caught failure did not preserve the enclosing chain's requests")
			Good := Module.Import("Good")
			if Module.HasStarted(Good)
			    throw Error("A failed bootstrap drained deferred bodies")
			Module.Start(Good)
			if !Module.HasStarted(Good)
			    throw Error("A failed bootstrap lost a completed nested import")
			FileAppend("pass", "*")
			GetOther() => Other
			TryBad() {
			    try Module.Import("Bad")
			    catch Error as Failure {
			        if Failure.Message != "bootstrap failed"
			            throw Failure
			        FileAppend("caught,", "*")
			    }
			}
			#Module Other
			FileAppend("other-body,", "*")
			""");
		Assert.That(RunScript(main, "module_startup_import_failure", true, false),
			Is.EqualTo("caught," + (catchInStartup ? "other-body," : "") + "good-body,pass"));
	}
}
