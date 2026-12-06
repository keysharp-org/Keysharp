namespace Keysharp.Tests;

[TestFixture, Category("Module")]
public class RuntimeImportHostTests
{
	private const string Directives = "#NoTrayIcon\n#SingleInstance Off\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n";
	private readonly TestCompileDaemon compiler = new();

	[OneTimeTearDown]
	public void StopCompiler() => compiler.Dispose();

	[TestCase("source"), TestCase("cks"), TestCase("exe"), TestCase("RunScript"), TestCase("own-package"), TestCase("exe-own-package")]
	public void SourceImportsUseLoadedHostAndPackages(string mode)
	{
		var directory = Path.Combine(Path.GetTempPath(), "Keysharp-Import-Host-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var ownPackage = mode is "own-package" or "exe-own-package";
		var executableHost = mode is "exe" or "exe-own-package";
		var feed = Path.Combine(directory, "feed");
		var cache = Path.Combine(directory, "cache");
		OwnedPackageFeed.WritePackage(feed, "host-package", referenceAssemblies: executableHost);
		OwnedPackageFeed.Configure(directory, feed, cache);
		File.WriteAllText(Path.Combine(directory, "Plugin.ahk"), Directives
			+ (ownPackage ? OwnedPackageFeed.Directive : "") + OwnedPackageFeed.InlineValue + """
			#Import __Main { HostBase }
			#Startup StartupValue := PackageValue()
			Make() => Derived()
			Value() => StartupValue
			class Derived extends HostBase {
			}
			""");
		var host = Path.Combine(directory, "Host.ahk");
		File.WriteAllText(host, Directives + "#App { ConsoleApp: true }\n"
			+ (ownPackage ? "" : OwnedPackageFeed.Directive) + """
			plugin := Module.Import("Plugin")
			if !(plugin.Make() is HostBase) || plugin.Value() != "host-package"
			    throw Error("Source import did not use the loaded host and its packages")
			FileAppend("pass", "*")
			class HostBase {
			}
			""");
		(int ExitCode, string Output, string Error) result;
		if (mode == "cks" || executableHost)
		{
			var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "host.exe" : "host");
			var built = mode == "cks" ? Launch(directory, "--errorstdout", "--compile", host)
				: Launch(directory, "--compile:exe", "--dest", executable, host);
			Assert.That(built.ExitCode, Is.Zero, built.Error);
			var artifact = mode == "cks" ? Path.ChangeExtension(host, ".cks") : executable;
			Assert.That(File.Exists(artifact), Is.True,
				$"Missing output {artifact}. Output: {built.Output} Error: {built.Error} Files: "
				+ (Directory.Exists(directory) ? string.Join(", ", Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName)) : "<directory missing>"));
			File.Delete(host);
			if (!ownPackage)
			{
				Directory.Delete(feed, true);
				Directory.Delete(cache, true);
			}
			result = mode == "cks" ? Launch(directory, Path.ChangeExtension(host, ".cks"))
				: TestProcess.Run(executable, directory, []);
		}
		else if (mode == "RunScript")
		{
			var parent = Path.Combine(directory, "Parent.ahk");
			File.WriteAllText(parent, Directives + """
				#Import Ks { RunScript }
				child := RunScript("Host.ahk")
				try {
				    if child.ExitCode != 0
				        throw Error(child.StdErr.Read())
				    FileAppend(child.StdOut.Read(), "*")
				} finally child.Close()
				""");
			result = Launch(directory, parent);
		}
		else result = Launch(directory, host);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	[Test]
	public void CompiledHostReusesDeletedSiblingFromIncludedCaller()
	{
		var directory = Path.Combine(Path.GetTempPath(), "Keysharp-Import-Paths-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var build = Directory.CreateDirectory(Path.Combine(directory, "build")).FullName;
		var app = Directory.CreateDirectory(Path.Combine(build, "app")).FullName;
		var library = Directory.CreateDirectory(Path.Combine(build, "lib")).FullName;
		var include = Directory.CreateDirectory(Path.Combine(app, "Lib")).FullName;
		File.WriteAllText(Path.Combine(library, "Shared.ahk"), Directives + "class SharedClass {\n}\n");
		File.WriteAllText(Path.Combine(include, "Caller.ahk"), Directives + """
			LoadSharedFromInclude() => Module.Import("../../lib/Shared.ahk")
			""");
		var host = Path.Combine(app, "Host.ahk");
		File.WriteAllText(host, Directives + """
			#Import "../lib/Shared.ahk" as Shared
			#Include Lib/Caller.ahk
			if LoadSharedFromInclude() != Shared || Module.Import("../lib/Shared.ahk") != Shared
			    throw Error("A compiled host lost its loaded sibling source module")
			FileAppend("pass", "*")
			""");
		var built = Launch(directory, "--compile", host);
		Assert.That(built.ExitCode, Is.Zero, built.Error);
		var moved = Directory.CreateDirectory(Path.Combine(directory, "moved", "app")).FullName;
		var program = Path.Combine(moved, "Host.cks");
		File.Copy(Path.ChangeExtension(host, ".cks"), program);
		Directory.Delete(build, true);
		var unrelated = Directory.CreateDirectory(Path.Combine(directory, "unrelated")).FullName;
		var result = Launch(unrelated, program);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("pass"), result.Error);
	}

	private (int ExitCode, string Output, string Error) Launch(string directory, params string[] arguments) =>
		compiler.Run(directory, arguments);
}
