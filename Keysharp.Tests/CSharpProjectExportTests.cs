using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

public class CSharpProjectExportTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";

	// Lines matter: the expected output names the line of Fail's throw.
	private const string Library = Directives
		+ "#Startup FileAppend(\"startup-lib,\", \"*\")\n"
		+ "FileAppend(\"auto-lib,\", \"*\")\n"
		+ "Count := 0\n"
		+ "Next() {\n\tglobal Count\n\treturn ++Count\n}\n"
		+ "Greeting() => \"from-lib\"\n"
		+ "class Shape {\n\tKind() => \"shape\"\n}\n"
		+ "class Money {\n\t__New(Value) => this.Value := Value\n\t+(Right) => Money(this.Value + Right)\n}\n"
		+ "Fail() {\n\tthrow Error(\"lib failure\")\n}\n"
		+ "#DllLoad \"*i %A_ScriptDir%\\ks-missing-library.dll\"\n";

	private const string Main = Directives
		+ "#App { Files: [\"data.txt\", \"data.cs\", \"data.resx\", \"data.licx\", \"data.fr.txt\"] }\n"
		+ "#Import \"lib\" as Lib\n"
		+ "#Import \"lib\" { Shape, Money }\n"
		+ "#Import Extra { ExtraValue }\n"
		+ "#Import Extra:Inner { InnerValue }\n"
		+ "#Startup FileAppend(\"startup-main,\", \"*\")\n"
		+ "FileAppend(\"auto-main,\", \"*\")\n"
		+ "#CSharp\npublic static object Inline() => \"inline-cs\";\n#EndCSharp\n"
		+ "class Square extends Shape {\n\tKind() => \"square:\" super.Kind()\n}\n"
		+ "Out := Lib.Greeting() \",\" Lib.Next() \",\" Lib.Next() \",\" Lib.Count \",\" Square().Kind() \",\" Inline()"
		+ " \",\" (Money(1) + 2).Value \",\" RegExReplace(\"abc\", \"b\", \"B\") \",\" ExtraValue() \",\" InnerValue() \",\" AhkValue()\n"
		+ "Dest := A_ScriptDir \"/installed.txt\"\n"
		+ "for Name in [\"data.txt\", \"data.cs\", \"data.resx\", \"data.licx\", \"data.fr.txt\"] {\n"
		+ "\tFileInstall(Name, Dest, 1)\n\tOut .= \",\" FileRead(Dest)\n\tFileDelete(Dest)\n}\n"
		+ "Out .= \",\" (A_IsCompiled ? \"compiled\" : \"source\")\n"
		+ "try\n\tLib.Fail()\ncatch as Problem\n\tOut .= \",\" Problem.Line\n"
		+ "FileAppend(Out, \"*\")\n"
		+ "#Module Extra\nExtraValue() => \"extra\"\n"
		+ "#Module Extra:Inner\nInnerValue() => \"inner\"\n"
		+ "#Module AHK\nAhkValue() => \"ahk\"\n";

	private const string Expected = "startup-lib,startup-main,auto-main,auto-lib,from-lib,1,2,2,square:shape,inline-cs,3,aBc,extra,inner,ahk,"
		+ "resource-data,resource-code-data,resource-resx-data,resource-license-data,resource-culture-data,compiled,20";

	private const string Package = OwnedPackageFeed.Directive
		+ OwnedPackageFeed.InlineValue
		+ "FileAppend(PackageValue() \",\", \"*\")\n";

	private static string Launcher => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

	[TestCase("€ := 11\nFileAppend(€, \"*\")\n", "€", TestName = nameof(RejectsUnsupportedIdentifiers) + "(CurrencyVariable)")]
	[TestCase("😀() => 17\nFileAppend(😀(), \"*\")\n", "😀", TestName = nameof(RejectsUnsupportedIdentifiers) + "(EmojiFunction)")]
	[TestCase("Take(😀) => 😀\nFileAppend(Take(17), \"*\")\n", "😀", TestName = nameof(RejectsUnsupportedIdentifiers) + "(EmojiParameter)")]
	[TestCase("a\u200cb := 11\nFileAppend(a\u200cb, \"*\")\n", "a\u200cb", TestName = nameof(RejectsUnsupportedIdentifiers) + "(FormatCharacter)")]
	[TestCase("class Value {\n\t€ => 11\n}\nFileAppend(Value().€, \"*\")\n", "€", TestName = nameof(RejectsUnsupportedIdentifiers) + "(CurrencyProperty)")]
	[TestCase("Take() {\n\tstatic € := 11\n\treturn €\n}\nFileAppend(Take(), \"*\")\n", "€", TestName = nameof(RejectsUnsupportedIdentifiers) + "(CurrencyStaticLocal)")]
	[Category("Curated")]
	public void RejectsUnsupportedIdentifiers(string source, string name)
	{
		var result = Compile(source);
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain($"script identifier '{name}'").And.Contain("cannot be represented in exported C#"));
		Assert.That(result.ProjectFiles, Is.Empty);
	}

	[TestCase("bad/name", "cannot name a compiled program")]
	[TestCase("Keysharp.Core", "is the name of an assembly the program references")]
	[Category("Curated")]
	public void RejectsInvalidProgramNames(string name, string diagnostic)
	{
		var result = Compile($"#App {{ Name: \"{name}\" }}\nx := 1\n");
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain($"#App Name '{name}'").And.Contain(diagnostic));
		Assert.That(result.ProjectFiles, Is.Empty);
	}

	[Test, Category("Curated")]
	public void KeepsUnicodeLettersAndEscapedKeywords()
	{
		var result = Compile("õ := 11\nfrom := õ\n数据 := from\nFileAppend(数据, \"*\")\n");
		Assert.That(result.Success, Is.True, result.ErrorText);
		Assert.That(result.ProjectFiles.Select(file => file.RelativePath), Does.Contain("Script.csproj"));
		var sources = result.ProjectFiles.Where(file => file.RelativePath.EndsWith(".cs", StringComparison.Ordinal));
		Assert.That(sources, Is.Not.Empty);
		foreach (var file in sources)
			Assert.That(CSharpSyntaxTree.ParseText(Encoding.UTF8.GetString(file.Content)).GetDiagnostics()
				.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty, file.RelativePath);
	}

	private static IScriptCompilationResult Compile(string source) => new CompilerComponent().Compile(new ScriptCompileRequest
	{
		SourceText = "#NoTrayIcon\n" + Directives + source,
		Output = ScriptCompilationOutput.CSharpProject,
	});

	[TestCase(false), TestCase(true), Category("Export")]
	public void RuntimeDirectoryOverride(bool trailingSeparator)
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(root);
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(main, "#NoTrayIcon\n" + Directives + "FileAppend(\"pass\", \"*\")\n");
			var project = Path.Combine(root, "project");
			Assert.That(Export(main, project), Is.Null);
			var runtime = RuntimeOnly(project, Path.Combine(root, "runtime"));
			Assert.That(BuildAndRun(project, runtime, trailingSeparator: trailingSeparator), Is.EqualTo("pass"));
		}
		finally { DeleteRoot(root); }
	}

	[Test, Category("Export"), Category("Curated")]
	public void ProjectBuildAndEdit()
	{
		var root = NewRoot();
		try
		{
			var source = WriteScript(Path.Combine(root, "source"), Package);
			OwnedPackageFeed.WritePackage(Path.Combine(root, "feed"), "packaged", referenceAssemblies: true);
			OwnedPackageFeed.Configure(source, Path.Combine(root, "feed"), Path.Combine(root, "cache"));
			var project = Path.Combine(root, "project");
			Assert.That(Export(Path.Combine(source, "main.ahk"), project), Is.Null);
			foreach (var folder in new[] { "source", "feed", "cache" })
				Directory.Delete(Path.Combine(root, folder), true);

			var runtime = RuntimeOnly(project, Path.Combine(root, "runtime"));
			Assert.That(Directory.GetFiles(runtime, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Intersect(
				["Keysharp.exe", "Keysharp.dll", "Keysharp.Components.Scripting.Parser.dll", "Keysharp.Components.Scripting.Compiler.dll"],
				StringComparer.OrdinalIgnoreCase), Is.Empty);
			var expected = Expected.Replace("auto-main,", "packaged,auto-main,");
			Assert.That(BuildAndRun(project, runtime), Is.EqualTo(expected));
			// The launcher runs the built assembly as it runs a .cks.
			var built = Directory.GetFiles(Path.Combine(project, "bin"), "main.dll", SearchOption.AllDirectories).Single();
			var (launched, launchOutput) = Launch(root, Launcher, null, "--errorstdout", built);
			Assert.That(launched, Is.Zero, launchOutput);
			Assert.That(launchOutput, Is.EqualTo(expected.Replace(",compiled,", ",source,")));
			Assert.That(Directory.GetFiles(Path.Combine(project, "bin"), "owned-native.dat", SearchOption.AllDirectories), Is.Not.Empty,
				"the package's native asset is deployed");
			Assert.That(Directory.GetFiles(Path.Combine(project, "bin"), "main.pdb", SearchOption.AllDirectories), Is.Not.Empty, "a build is debuggable");

			var library = Path.Combine(project, "Modules", "lib.cs");
			var code = File.ReadAllText(library);
			File.WriteAllText(library, code.Replace("return \"from-lib\";", "return \"edited-lib\" + Helpers.Suffix();"));
			File.WriteAllText(Path.Combine(project, "Helpers.cs"),
				"namespace Keysharp.CompiledMain;\n\npublic static class Helpers\n{\n\tpublic static string Suffix() => \"+helper\";\n}\n");
			Assert.That(BuildAndRun(project, runtime), Is.EqualTo(expected.Replace("from-lib", "edited-lib+helper")));

			var other = WriteScript(Path.Combine(root, "other"));
			var (exit, errors) = Launch(root, Launcher, null, "--errorstdout", "--transpile", "--dest", project, Path.Combine(other, "main.ahk"));
			Assert.That(exit, Is.Not.Zero);
			Assert.That(errors, Does.Contain("has changed since it was transpiled").And.Contain("Helpers.cs").And.Contain("lib.cs"));
			Assert.That(File.ReadAllText(library), Does.Contain("edited-lib"));
		}
		finally { DeleteRoot(root); }
	}

	// A project an earlier build transpiled still builds against this runtime and runs: its checked-in C# calls the runtime
	// as generated code did then, and CreatorProblem must accept its metadata. docs/building.md has each release refresh the
	// fixture, and before 0.1.0 every change to generated code or the compiled-program format too.
	[Test, Category("Export"), Category("Curated")]
	public void EarlierExportBuildsAndRuns()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("The checked-in project was transpiled on Windows, which it targets.");
		var root = NewRoot();
		try
		{
			var fixture = Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code", "export-guard", "project");
			var project = Path.Combine(root, "project");
			foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories)
				.Where(file => Path.GetRelativePath(fixture, file).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj")))
			{
				var copy = Path.Combine(project, Path.GetRelativePath(fixture, file));
				_ = Directory.CreateDirectory(Path.GetDirectoryName(copy));
				File.Copy(file, copy);
			}
			var runtime = RuntimeOnly(project, Path.Combine(root, "runtime"));
			const string refresh = "Refresh this fixture with scripts/refresh-export-guard.ps1.\n";
			Assert.That(BuildAndRun(project, runtime, failureHint: refresh), Is.EqualTo("startup-lib,startup-main,auto-main,auto-lib,3,6,ba,rect:6,shape:0,2,2,2,x1y2,a+b+c,key42,ABC,"
				+ "lib failure@35+finally,12,get:Anything,call:Do2,42,3.14,Float,compiled"), refresh);
		}
		finally { DeleteRoot(root); }
	}

	[Test, Category("Curated")]
	public void Reexport()
	{
		var root = NewRoot();
		try
		{
			var source = WriteScript(Path.Combine(root, "source"));
			var main = Path.Combine(source, "main.ahk");
			var project = Path.Combine(root, "project");
			Assert.That(Export(main, project), Is.Null);
			// Windows rejects replacing a file held open without sharing writes.
			if (OperatingSystem.IsWindows())
				using (new FileStream(Path.Combine(project, "Program.cs"), FileMode.Open, FileAccess.Read, FileShare.Read))
					Assert.That(Export(main, project), Does.Contain("Writing the C# project"));

			_ = Directory.CreateDirectory(Path.Combine(project, "obj"));
			File.WriteAllText(Path.Combine(project, "obj", "state"), "");
			File.WriteAllText(main, Directives + "FileAppend(\"alone\", \"*\")\n");
			Assert.That(Export(main, project), Is.Null);
			Assert.That(File.Exists(Path.Combine(project, "Modules", "lib.cs")), Is.False);

			var module = Path.Combine(project, "Modules", "main.cs");
			Assert.That(Export(main, project, () => File.AppendAllText(module, "// mine\n")), Does.Contain("has changed since it was transpiled").And.Contain("Modules/main.cs"));
			Assert.That(File.ReadAllText(module), Does.EndWith("// mine\n"));

			var occupied = Path.Combine(root, "occupied");
			_ = Directory.CreateDirectory(occupied);
			File.WriteAllText(Path.Combine(occupied, "notes.txt"), "");
			Assert.That(Export(main, occupied), Does.Contain("holds no project that Keysharp transpiled"));
		}
		finally { DeleteRoot(root); }
	}

	[TestCase("Debug"), TestCase("Release"), Category("Export")]
	public void ConditionalSymbols(string configuration)
	{
		var root = NewRoot();
		try
		{
			Directory.CreateDirectory(root);
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(Path.Combine(root, "library.ahk"), Directives + """
				#CSharp
				private static long conditionalMarks;
				[System.Diagnostics.Conditional("CAPTURED_MARK")]
				private static void CapturedMark() => conditionalMarks++;
				public static object Marks() {
				    CapturedMark();
				    return conditionalMarks;
				}
				#EndCSharp
				""");
			File.WriteAllText(main, Directives + "#Import \"library.ahk\" as Library\n" + """
				#NoTrayIcon
				#undef DEBUG
				#undef RELEASE
				#undef TRACE
				#undef NET
				#undef WINDOWS
				#define CAPTURED_MARK
				#CSharp
				private static long conditionalMarks;
				[System.Diagnostics.Conditional("DEBUG")]
				private static void DebugMark() => conditionalMarks++;
				[System.Diagnostics.Conditional("RELEASE")]
				private static void ReleaseMark() => conditionalMarks++;
				[System.Diagnostics.Conditional("TRACE")]
				private static void TraceMark() => conditionalMarks++;
				[System.Diagnostics.Conditional("NET")]
				private static void FrameworkMark() => conditionalMarks++;
				[System.Diagnostics.Conditional("WINDOWS")]
				private static void PlatformMark() => conditionalMarks++;
				[System.Diagnostics.Conditional("CAPTURED_MARK")]
				private static void CapturedMark() => conditionalMarks++;
				public static object Marks() {
				    DebugMark(); ReleaseMark(); TraceMark(); FrameworkMark(); PlatformMark(); CapturedMark();
				    return conditionalMarks;
				}
				#EndCSharp
				FileAppend(Marks() "|" Library.Marks(), "*")
				""");
			Assert.That(RunScript(main, "conditional-symbols", true, false), Is.EqualTo("1|1"),
				"Conditional methods use the program's final symbols in imported C# too");
			var project = Path.Combine(root, "project");
			Assert.That(Export(main, project), Is.Null);
			var runtime = RuntimeOnly(project, Path.Combine(root, "runtime"));
			Assert.That(BuildAndRun(project, runtime, configuration), Is.EqualTo("1|1"), "the exported project preserves the symbol scope");
		}
		finally { DeleteRoot(root); }
	}

	// The portable System.Management asset is a stub that only throws.
	[Test, Category("Curated"), Category("Internal")]
	public void RuntimeClosure()
	{
		var files = CompilerHelper.RuntimeFiles(CompilerHelper.RuntimeRoot(AppContext.BaseDirectory))
			.Select(file => file.RelativePath.Replace('\\', '/')).ToArray();
		Assert.That(files, Does.Contain("Keysharp.Core.dll"));
		if (OperatingSystem.IsWindows())
			Assert.That(files.Single(file => Path.GetFileName(file) == "System.Management.dll"), Does.StartWith("runtimes/win/"));
	}

	[TestCase(false), TestCase(true), Category("Export")]
	public void TranspiledHostImportsDerivedClasses(bool ownPackage)
	{
		var root = NewRoot();
		try
		{
			var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
			if (ownPackage)
			{
				var feed = Path.Combine(root, "feed");
				OwnedPackageFeed.WritePackage(feed, "owned-import-package");
				OwnedPackageFeed.Configure(root, feed, Path.Combine(root, "cache"));
			}
			var plugin = Path.Combine(source, "Plugin.ahk");
			File.WriteAllText(plugin, Directives + (ownPackage ? OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue : "")
				+ "#Import __Main { Parent }\nclass Child extends Parent {\n Value() => super.Value() + 1\n}\nValue() => Child().Value()"
				+ (ownPackage ? " \"|\" PackageValue()" : "") + "\n#CSharp\n"
				+ "public static object Identity() => global::Keysharp.CompiledMain.Program.Module_Holder.held;\n#EndCSharp\n");
			File.WriteAllText(Path.Combine(source, "Holder.ahk"), "#Warn StdOut\n#Warn All, StdOut\n#Import HeldTarget as Held\n"
				+ "#Import __Main as Host\nHost.HolderRuns += 1\nReady := true\n#Module HeldTarget\n"
				+ "#Import __Main as Host\nHost.TargetRuns += 1\nReady := true\n");
			var main = Path.Combine(source, "main.ahk");
			File.WriteAllText(main, Directives + "#NoTrayIcon\n#SingleInstance Off\n#App { ConsoleApp: true }\nclass Parent {\n Value() => 41\n}\n"
				+ "#Startup HolderRuns := 0\n#Startup TargetRuns := 0\n#Import \"Holder.ahk\" as Holder\nplugin := Module.Import(\"" + plugin.Replace('\\', '/') + "\")\n"
				+ "Identity := plugin.Identity()\nif HolderRuns != 1 || TargetRuns != 1 || Identity != Holder.Held\n"
				+ "    throw Error(\"Reading an imported module identity did not start its modules\")\nFileAppend(plugin.Value(), \"*\")\n");
			var project = Path.Combine(root, "project");
			Assert.That(Export(main, project), Is.Null);
			Assert.That(BuildAndRun(project, RuntimeOnly(project, Path.Combine(root, "runtime"))),
				Is.EqualTo(ownPackage ? "42|owned-import-package" : "42"));
			Assert.That(Directory.GetFiles(Path.Combine(project, "bin"), "provider.json", SearchOption.AllDirectories)
				.Any(file => Path.GetRelativePath(project, file).Replace('\\', '/').EndsWith("components/packages/nuget/provider.json", StringComparison.Ordinal)), Is.True);
		}
		finally { DeleteRoot(root); }
	}

	[Test, Category("Curated")]
	public void RejectsCompiledImport()
	{
		var root = NewRoot();
		try
		{
			var source = WriteScript(Path.Combine(root, "source"));
			var library = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = Path.Combine(source, "lib.ahk"),
				CompilationName = "lib",
				Output = ScriptCompilationOutput.Assembly,
				OutputDirectory = source,
			});
			Assert.That(library.Success, Is.True, library.ErrorText);
			File.WriteAllBytes(Path.Combine(source, "lib.cks"), library.AssemblyBytes);
			var main = Path.Combine(source, "host.ahk");
			File.WriteAllText(main, Directives + "#Import \"lib.cks\" as Lib\nFileAppend(Lib.Greeting(), \"*\")\n");
			var project = Path.Combine(root, "project");
			Assert.That(Export(main, project), Does.Contain("cannot be transpiled to a C# project").And.Contain("Import the module's source instead").And.Contain("host.ahk"));
			Assert.That(Directory.Exists(project), Is.False, "nothing is written");
		}
		finally { DeleteRoot(root); }
	}

	[Test, Category("Curated")]
	public void CommandLineExport()
	{
		var root = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(root);
			var (exit, output) = Launch(root, Launcher, Directives + "x := 1\n", "--errorstdout", "--transpile", "*");
			Assert.That(exit, Is.Zero, output);
			Assert.That(File.Exists(Path.Combine(root, "Script-csharp", "Script.csproj")), Is.True, output);
			Assert.That(output, Does.Contain("Transpiled to a C# project in"));

			var tampered = Path.Combine(root, "tampered");
			_ = Directory.CreateDirectory(tampered);
			var main = Path.Combine(WriteScript(Path.Combine(root, "source")), "main.ahk");
			foreach (var record in new[] { "{\"../outside.cs\": \"00\"}", OperatingSystem.IsWindows() ? "{\"same.cs\": \"00\", \"SAME.cs\": \"00\"}" : "[]" })
			{
				File.WriteAllText(Path.Combine(tampered, CSharpProjectExport.RecordFileName), record);
				(exit, output) = Launch(root, Launcher, null, "--errorstdout", "--transpile", "--dest", tampered, main);
				Assert.That(exit, Is.Not.Zero);
				Assert.That(output, Does.Contain("Cannot transpile to a C# project in").And.Contain("is invalid"));
			}

			File.WriteAllBytes(Path.Combine(root, "compiled.cks"), []);
			(exit, output) = Launch(root, Launcher, null, "--errorstdout", "--transpile", Path.Combine(root, "compiled.cks"));
			Assert.That(exit, Is.Not.Zero);
			Assert.That(output, Does.Contain("transpiles source to a C# project, so it cannot be given a compiled script"));
		}
		finally { DeleteRoot(root); }
	}

	private static string WriteScript(string directory, string prefix = "")
	{
		_ = Directory.CreateDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "lib.ahk"), Library);
		File.WriteAllText(Path.Combine(directory, "main.ahk"), Main.Insert(Directives.Length, prefix));
		File.WriteAllText(Path.Combine(directory, "data.txt"), "resource-data");
		File.WriteAllText(Path.Combine(directory, "data.cs"), "resource-code-data");
		File.WriteAllText(Path.Combine(directory, "data.resx"), "resource-resx-data");
		File.WriteAllText(Path.Combine(directory, "data.licx"), "resource-license-data");
		File.WriteAllText(Path.Combine(directory, "data.fr.txt"), "resource-culture-data");
		return directory;
	}

	private static string Export(string script, string project, Action duringCompile = null) => CSharpProjectExport.Export(
		duringCompile == null ? new CompilerComponent() : new EditingCompiler(duringCompile), new ScriptCompileRequest
		{
			ScriptPath = script,
			CompilationName = Path.GetFileNameWithoutExtension(script),
			RuntimeDirectory = AppContext.BaseDirectory,
			Output = ScriptCompilationOutput.CSharpProject,
		}, project, out _);

	private sealed class EditingCompiler(Action edit) : IScriptCompiler
	{
		private readonly CompilerComponent compiler = new();
		public string Id => compiler.Id;
		public ScriptingCapability Capabilities => compiler.Capabilities;

		public IScriptCompilationResult Compile(ScriptCompileRequest request)
		{
			edit();
			return compiler.Compile(request);
		}
	}

	private static string RuntimeOnly(string project, string runtime)
	{
		const string prefix = "$(KeysharpDir)";
		var named = XDocument.Load(Directory.GetFiles(project, "*.csproj").Single()).Descendants()
			.SelectMany(element => element.Attributes("Include").Select(attribute => attribute.Value).Append(element.Name.LocalName == "HintPath" ? element.Value : null))
			.Where(path => path?.StartsWith(prefix, StringComparison.Ordinal) == true).Select(path => path[prefix.Length..]).Distinct();
		foreach (var file in named)
		{
			var target = Path.Combine(runtime, file);
			_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.Copy(Path.Combine(AppContext.BaseDirectory, file), target);
		}
		return runtime;
	}

	private static string BuildAndRun(string project, string runtime, string configuration = "Debug", bool trailingSeparator = true, string failureHint = null)
	{
		var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
		var (built, log) = Launch(project, dotnet, null, "build", "--nologo", "-v:q", "-nodeReuse:false", "-p:UseSharedCompilation=false",
			"--configuration", configuration,
			"-p:KeysharpDir=" + runtime + (trailingSeparator ? Path.DirectorySeparatorChar.ToString() : ""));
		Assert.That(built, Is.Zero, failureHint + log);
		var program = Directory.GetFiles(Path.Combine(project, "bin"), OperatingSystem.IsWindows() ? "main.exe" : "main", SearchOption.AllDirectories).Single();
		var (exit, output) = Launch(project, program, null);
		Assert.That(exit, Is.Zero, failureHint + output);
		return output;
	}

	private static (int ExitCode, string Output) Launch(string directory, string file, string input, params string[] arguments)
	{
		var start = TestProcess.StartInfo(file, directory, arguments);
		start.RedirectStandardInput = true;
		start.Environment["KEYSHARP_DAEMON"] = "0";
		// A program that fails to load reports on stderr instead of opening a window.
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		// The test host's MSBuild settings would point a nested build at the wrong SDK resolver.
		foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToArray())
			_ = start.Environment.Remove(name);
		using var process = System.Diagnostics.Process.Start(start);
		process.StandardInput.Write(input ?? "");
		process.StandardInput.Close();
		var errors = process.StandardError.ReadToEndAsync();
		var output = process.StandardOutput.ReadToEndAsync();
		TestProcess.WaitForExit(process, 300_000, output, errors);
		return (process.ExitCode, output.Result + errors.Result);
	}

	private static string NewRoot() => Path.Combine(Path.GetTempPath(), "ks-csharp-export-" + Guid.NewGuid().ToString("N"));

	private static void DeleteRoot(string root)
	{
		try { Directory.Delete(root, true); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
	}
}
