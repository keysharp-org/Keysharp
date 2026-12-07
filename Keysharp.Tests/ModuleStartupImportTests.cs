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
			BodyReady := true
			FileAppend("inner-body,", "*")
			CheckPending() {
			    if IsSet(BodyReady)
			        throw Error("A nested import ran its body during startup")
			}
			""");
		File.WriteAllText(Path.Combine(directory, "Outer.ahk"), ImportHeader + $$"""
			{{(worker ? "#Import __Main as Main\n#Import Ks { A_RealThread, RealThread }" : "")}}
			#Startup Bootstrap()
			{{(worker ? "if A_RealThread == RealThread.Main\n    throw Error(\"A worker import ran on the main thread\")" : "")}}
			BodyReady := true
			FileAppend("outer-body,", "*")
			Bootstrap() {
			    FileAppend("outer-startup,", "*")
			    Inner := Module.Import("Inner")
			    Requested := Inner
			    Inner.CheckPending()
			    Requested := A_ThisModule
			    if IsSet(BodyReady)
			        throw Error("A module reference bypassed startup deferral")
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
			    {{(worker ? "global Worker := RealThread(LoadOuter)\n    if !WaitForWorker()\n        throw Error(\"The worker did not enter startup\")" : "Outer := Module.Import(\"Outer\")")}}
			}
			{{workerHelpers}}
			""" : """
			FileAppend("main-before,", "*")
			Outer := Module.Import("Outer")
			FileAppend("main-after,", "*")
			""") + "\nFileAppend(\"ordinary-use,\", \"*\")\nModule.Import(\"Outer\")\nModule.Import(\"Inner\")\n");
		Assert.That(RunScript(main, "module_startup_nested_import", true, false), Is.EqualTo(duringLaunch
			? "outer-startup,inner-startup,outer-end,last-startup,main-body,"
				+ (worker ? "outer-body,ordinary-use,inner-body," : "ordinary-use,outer-body,inner-body,extension,")
			: "main-before,outer-startup,inner-startup,outer-end,outer-body,main-after,ordinary-use,inner-body,"));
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
			    if !Main.BodyReady
			        throw Error("Startup reset a running module")
			    Main.CheckTimer()
			    Pending := Main.GetPending()
			    Pending.CheckPending()
			    Requested := Pending
			    Pending.CheckPending()
			    Cached := Module.Import("__Main:Pending")
			    Cached.CheckPending()
			    FileAppend("plugin-startup,", "*")
			}
			""");
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, ImportHeader + "#SingleInstance Off\n" + """
			#Import Pending
			#Import TimerLazy
			BodyReady := true
			PendingReady := false
			Module.Import("Plugin")
			if PendingReady || Observed != 42
			    throw Error("Startup selected a body or an independent timer did not run")
			FileAppend("ordinary-use,", "*")
			Requested := Pending
			if !PendingReady
			    throw Error("Ordinary use did not initialize the prepared module")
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
			#Import __Main as Main
			BodyReady := true
			Main.PendingReady := true
			FileAppend("pending-body,", "*")
			CheckPending() {
			    if IsSet(BodyReady)
			        throw Error("Cross-module startup access ran a body")
			}
			""");
		Assert.That(RunScript(main, "module_startup_loaded_import", true, false),
			Is.EqualTo("plugin-startup,plugin-body,ordinary-use,pending-body,pass"));
	}

	[TestCase(false), TestCase(true), Category("Module")]
	public void StartupImportFailureLeavesBodiesLazy(bool catchInStartup)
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
			    Main.GetOther()
			    throw Error("bootstrap failed")
			}
			""");
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, ImportHeader + "#SingleInstance Off\n" + $$"""
			#Import Other
			#Startup OtherReady := false
			{{(catchInStartup ? "#Startup TryBad()" : "TryBad()")}}
			if OtherReady
			    throw Error("A failed startup chain selected an ordinary body")
			Good := Module.Import("Good")
			Requested := Good
			Requested := Other
			if !OtherReady
			    throw Error("Ordinary use did not initialize the module after startup failed")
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
			#Import __Main { OtherReady }
			OtherReady := true
			FileAppend("other-body,", "*")
			""");
		Assert.That(RunScript(main, "module_startup_import_failure", true, false),
			Is.EqualTo("caught,good-body,other-body,pass"));
	}
}
