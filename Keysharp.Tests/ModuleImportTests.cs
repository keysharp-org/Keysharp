namespace Keysharp.Tests;

public partial class ModuleTests
{
	private const string ImportHeader = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";

	[Test, Category("Module")]
	public void ImportLoadedDirectoryAfterDeletion()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(root, "Library"));
		try
		{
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
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module")]
	public void ImportSourceLifecycle()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			File.WriteAllText(Path.Combine(root, "Shared.ahk"), ImportHeader + "class Base {\n}\n");
			File.WriteAllText(Path.Combine(root, "Plugin.ahk"), ImportHeader + """
				#Import __Main { Counter }
				#Import "Shared.ahk" { Base }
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
				Counter := 0
				FileDelete(A_ScriptFullPath)
				FileDelete(A_ScriptDir "/Shared.ahk")
				plugin := Module.Import("Plugin.ahk")
				if !(plugin.Make() is Shared.Base) || plugin.Value != 41
				    throw Error("Imported classes lost the loaded dependency's identity")
				main := Module.Import("__Main")
				if main.Counter != 2 || main.Added() != 42 || Module.Import("__Main:Extra").Value != 43
				    throw Error("Reopened module state was not shared")
				FileDelete(A_ScriptDir "/Plugin.ahk")
				if Module.Import("./Plugin.ahk") != plugin || main.Counter != 2
				    throw Error("The same source module initialized twice")
				FileAppend("pass", "*")
				""");
			Assert.That(RunScript(host, "import_lifecycle", true, false), Is.EqualTo("pass"));
		}
		finally { Directory.Delete(root, true); }
	}

	[Test, Category("Module")]
	public void ImportLoadedAhkDefaults()
	{
		var root = Path.Combine(Path.GetTempPath(), "Keysharp-Import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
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
		finally { Directory.Delete(root, true); }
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
			    throw TargetError("A compiled module was accepted")
			}
			catch Error as failure {
			    if failure is TargetError || !InStr(failure.Message, "Module.Import:")
			        throw Error("Compiled imports need a clear unsupported error")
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
		try
		{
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
				if plugin != Module.Import("Plugin.ahk") || StartupCount != 1 || DeclarationCount != 0 || BodyCount != 0
				    throw Error("A partially initialized import reran or entered a stopped phase")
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
		finally { Directory.Delete(root, true); }
	}
}
