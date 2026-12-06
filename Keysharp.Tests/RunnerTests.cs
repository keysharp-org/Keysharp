using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
#if WINDOWS
using Keysharp.Internals.Os.Windows;
#endif

namespace Keysharp.Tests;

public class RunnerTests : TestRunner
{
	[TestCase("--errorstdout", true), TestCase("/ErrorStdOut=UTF-8", true), TestCase("--ERRORSTDOUT=UTF-16", true)]
	[TestCase("--errorstdoutOther", false), TestCase("--define:ErrorStdOut", false), Category("Internal"), Category("Curated")]
	public void EarlyErrorStdOutSwitch(string argument, bool expected) =>
		Assert.That(Runner.HasErrorStdOutSwitch(["launcher", argument]), Is.EqualTo(expected));

	[Test, Category("Internal"), Category("Curated")]
	public void LocalCompilationReleasesProjectState()
	{
		var directory = Directory.CreateTempSubdirectory("ks-local-cache-").FullName;
		using var cleanup = new TestDirectory(directory);
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Library\" { Value }\nx := Value()\n");
		File.WriteAllText(Path.Combine(directory, "Library.ahk"), "Value() => 42\n");
		var daemon = Environment.GetEnvironmentVariable("KEYSHARP_DAEMON");
		try
		{
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", "0");
			var request = new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", ReportUnitReuse = true };
			var outcome = CompileService.Compile(request, mayStartDaemon: false);
			Assert.That(outcome.HasProgram, Is.True, outcome.ErrorText);
			Assert.That(ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var error), Is.True, error);
			var next = compiler.Compile(request);
			Assert.That(next.Success, Is.True, next.ErrorText);
			Assert.That(next.UnitReuseReport.FrontendCache, Is.EqualTo("record"), "the next compile recovers libraries from disk rather than retained project state");
			compiler.ReleaseCaches();
		}
		finally { Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", daemon); }
	}

	[Test, Category("Internal"), Category("Curated")]
	public void RestartUsesEffectiveArguments()
	{
		var previousArgs = s.LaunchArgs;
		var previousLaunchArgs = ScriptExecutionState.LaunchArgs;
		var args = new[] { "--define:RESTART_TEST", Path.Combine(Path.GetTempPath(), "Finder script.ks"), "argument with spaces", "é" };

		try
		{
			s.LaunchArgs = args;
			var start = Runner.CreateRestartStartInfo();
			Assert.That(start.ArgumentList.TakeLast(args.Length), Is.EqualTo(args));
			var explicitStart = Runner.CreateRestartStartInfo(["--version"]);
			Assert.That(explicitStart.ArgumentList.Last(), Is.EqualTo("--version"));
			Assert.That(explicitStart.ArgumentList.Count, Is.EqualTo(start.ArgumentList.Count - args.Length + 1));
			Script.TheScript = null;
			ScriptExecutionState.LaunchArgs = args;
			Assert.That(Runner.CreateRestartStartInfo().ArgumentList.TakeLast(args.Length), Is.EqualTo(args));
		}
		finally
		{
			Script.TheScript = s;
			s.LaunchArgs = previousArgs;
			ScriptExecutionState.LaunchArgs = previousLaunchArgs;
		}
	}

	[TestCase("net10.0"), TestCase("net10.0/osx-arm64"), TestCase("net10.0-windows/win-arm64")]
	[Category("Internal"), Category("Curated")]
	public void FixtureRoot(string outputDirectory)
	{
		var output = Path.Combine(RepositoryRoot, "bin", "Debug", outputDirectory);
		Assert.That(FindRepositoryRoot(output), Is.EqualTo(RepositoryRoot));
	}

	[Test, Category("Internal"), Category("Curated")]
	public void FixturePathsOutsideWorkingDirectory()
	{
		var workingDirectory = Directory.GetCurrentDirectory();

		try
		{
			Directory.SetCurrentDirectory(Path.GetTempPath());
			Assert.IsTrue(TestScript("file-filegetsize", true));
		}
		finally
		{
			Directory.SetCurrentDirectory(workingDirectory);
		}
	}

	[TestCase(true), TestCase(false), Category("Internal"), Category("Curated")]
	public void CompilationContextLifetime(bool execute)
	{
		Script compilationContext = null;

		void CaptureContext(object sender, AssemblyLoadEventArgs args)
		{
			if (args.LoadedAssembly.GetTypes().Any(type => type.Name == Keywords.MainClassName && Keywords.IsProgramNamespace(type.Namespace)))
				compilationContext = Script.TheScript;
		}

		AppDomain.CurrentDomain.AssemblyLoad += CaptureContext;

		try
		{
			var previousOutput = Console.Out;
			var output = RunScript("#ErrorStdOut\n#Warn All, StdOut\nFileAppend 'pass', '*'\n",
				"compilation-context-lifetime", execute, false);
			Assert.That(Console.Out, Is.SameAs(previousOutput), "A script run must restore the test host's output writer.");
			Assert.That(compilationContext, Is.Not.Null);
			Assert.That(compilationContext.IsDisposed, Is.EqualTo(execute),
				"An executing program must release its compilation context; a compile-only run still owns it.");
			Assert.That(ReferenceEquals(compilationContext, s), Is.EqualTo(!execute));

			if (execute)
				Assert.IsTrue(HasPassed(output));
		}
		finally
		{
			AppDomain.CurrentDomain.AssemblyLoad -= CaptureContext;
			compilationContext?.Dispose();
		}
	}

	[Test, Category("Misc")]
	public void CommandLineSwitches()
	{
		var scriptPath = Path.GetTempFileName();
		var includePath = Path.GetTempFileName();

		try
		{
			var args = new[]
			{
				"/force",
				"/f",
				"/restart",
				"/r",
				"/ErrorStdOut=UTF-8",
				"/Debug",
				"/CP65001",
				"/Validate",
				"/iLib",
				"ignored.txt",
				"/include",
				includePath,
				scriptPath,
				"script-arg"
			};
			var command = Runner.Parse(args);

			Assert.That(command.Kind, Is.EqualTo(CliCommandKind.RunSource));
			Assert.That(command.ScriptName, Is.EqualTo(Path.GetFullPath(scriptPath)));
			Assert.IsTrue(command.Validate);
			Assert.That(command.CodePage, Is.EqualTo(65001));
			Assert.That(command.IncludeFile, Is.EqualTo(Path.GetFullPath(includePath)));
			Assert.That(command.KeysharpArgs, Is.EqualTo(args.Take(args.Length - 2).ToArray()));
			Assert.That(command.ScriptArgs, Is.EqualTo(["script-arg"]));

			s.KeysharpArgs = command.KeysharpArgs;
			Assert.That(Env.FindCommandLineArg("errorstdout"), Is.EqualTo("/ErrorStdOut=UTF-8"));
			Assert.That(Env.FindCommandLineArgVal("include"), Is.EqualTo(includePath));
			foreach (var startsWith in new[] { true, false })
			{
				Assert.That(Assert.Throws<ArgumentNullException>(() => Env.FindCommandLineArg(null, startsWith)).ParamName,
					Is.EqualTo("value"));
				Assert.That(Assert.Throws<ArgumentNullException>(() => Env.FindCommandLineArgVal(null, startsWith)).ParamName,
					Is.EqualTo("value"));
			}
		}
		finally
		{
			File.Delete(scriptPath);
			File.Delete(includePath);
		}
	}

	[TestCase("compiled.cks"), TestCase("compiled.DLL"), Category("Internal"), Category("Curated")]
	public void CompiledScriptInput(string name)
	{
		var input = Path.Combine(Path.GetTempPath(), name);
		foreach (var args in new[]
		{
			new[] { input, "argument" }, ["--asm", input, "argument"], ["--assembly", input, "argument"],
			["--cp65001", "--define:COMPILED_INPUT", "--with-parser", input, "argument"],
		})
		{
			var command = Runner.Parse(args);
			Assert.That(command.Kind, Is.EqualTo(CliCommandKind.RunAssembly));
			Assert.That(command.ScriptName, Is.EqualTo(input));
			Assert.That(command.ScriptArgs, Is.EqualTo(["argument"]));
			Assert.That(command.CodePage, Is.Zero);
			Assert.That(command.Defines, Is.EqualTo(args.Contains("--define:COMPILED_INPUT") ? new[] { "COMPILED_INPUT" } : System.Array.Empty<string>()));
			Assert.That(command.IncludeComponents, Is.Empty);
		}

		// What only checks or compiles source would run a compiled script instead.
		foreach (var args in new[]
		{
			new[] { "--validate", input }, ["--parse-only", input], ["--compile", input], ["--compile:exe", input], ["--dest", "out", input],
		})
			Assert.That(Runner.Parse(args).ErrorText, Does.Contain("cannot be given a compiled script"), args[0]);

		// An entry point cannot be named: compiled code starts from its graph.
		foreach (var option in new[] { "--asm:My.Program.Main", "--assembly:My.Program.Main" })
		{
			var command = Runner.Parse([option, input]);
			Assert.That(command.Kind, Is.EqualTo(CliCommandKind.Error));
			Assert.That(command.ErrorText, Does.Contain("recorded entry point"));
		}
	}

	// As Keysharp.OutputTest starts: generated code in an assembly that carries no metadata.
	[Test, Category("Internal"), Category("Curated")]
	public void ProgramWithoutMetadata()
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Startup FileAppend('startup,', '*')\n"
				+ "class C {\n\tstatic Value() => 'pass'\n}\nFileAppend(C.Value(), '*')\n",
			CompilationName = "program_without_metadata",
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var unit = compilation.CompiledGraph.EntryUnit;
		var program = Assembly.Load(unit.CodeImage).GetType(UnitNames.NamespacePlaceholder(unit.Descriptor.Vocabulary, 0) + "." + Keywords.MainClassName, throwOnError: true);
		var previousOutput = Console.Out;
		using var output = new StringWriter();

		try
		{
			Console.SetOut(output);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				var exitCode = StaTask.RunSync(() => CompiledUnitLoader.RunProgram(program, []));
#else
				var exitCode = CompiledUnitLoader.RunProgram(program, []);
#endif
				Assert.That(exitCode, Is.Zero, output.ToString());
			});
		}
		finally
		{
			Console.SetOut(previousOutput);
		}

		Assert.That(output.ToString(), Is.EqualTo("startup,pass"));
	}

#if !WINDOWS
	// Node-based editors use a Windows pipe name for a Unix socket and separate source and reply connections.
	[Test, Category("Internal"), Category("Curated")]
	public void ScriptRunsFromSocketNamedAsPipe()
	{
		const string name = @"\\.\pipe\keysharp-test";
		var directory = Directory.CreateTempSubdirectory("keysharp-pipe-").FullName;

		using var cleanup = new TestDirectory(directory);
		using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
		listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(directory, name)));
		listener.Listen(1);
		// C# reads directive lines inside raw strings when this platform block is disabled.
		const string source = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n" + """
			try {
				FileOpen(A_ScriptFullPath "-missing", "w")
				ExitApp(1)
			} catch OSError {
			}
			read := FileRead(A_ScriptFullPath, "UTF-8")
			FileOpen(A_ScriptFullPath, "w", "UTF-8-RAW").Write(read "|" A_ScriptFullPath "|" A_Args[1])
			""";
		var served = Task.Run(() =>
		{
			foreach (var text in new[] { source, "read" })
				using (var connection = new NetworkStream(listener.Accept(), ownsSocket: true))
					connection.Write(Encoding.UTF8.GetBytes(text));

			using var answer = new StreamReader(new NetworkStream(listener.Accept(), ownsSocket: true));
			return answer.ReadToEnd();
		});
		var result = TestProcess.Run(TestProcess.Launcher, directory, ["/ErrorStdOut", name, "argument"]);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(served.Wait(10000), Is.True, "the script did not connect three times");
		Assert.That(served.Result, Is.EqualTo($"read|{FilePaths.CanonicalPath(Path.Combine(directory, name))}|argument"));
		Assert.That(File.Exists(Path.Combine(directory, name + "-missing")), Is.False);
	}

	[Test, Category("Internal"), Category("Curated")]
	public void DialogsRaiseAnErrorWithoutADisplay()
	{
		var directory = Directory.CreateTempSubdirectory("keysharp-headless-").FullName;

		using var cleanup = new TestDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "dialogs.ahk"), "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Requires AutoHotkey v2.0\n" + """
			for show in [() => MsgBox("text"), () => InputBox("prompt"), () => FileSelect(), () => DirSelect()]
				try show()
				catch Error as e
					FileAppend(Type(e) ": " e.Message "`n", "*")
			ContinueDialogError(e, mode) {
				FileAppend(Type(e) ":" mode "`n", "*")
				return -1
			}
			OnError(ContinueDialogError)
			for show in [() => MsgBox("text"), () => FileSelect(), () => DirSelect()]
				FileAppend(show() == "" ? "empty`n" : "nonempty`n", "*")
			""");
		var result = TestProcess.Run(TestProcess.Launcher, directory, ["dialogs.ahk"]);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		Assert.That(lines, Has.Length.EqualTo(10), result.Output);
		Assert.That(lines.Take(4), Has.All.StartsWith("Error: The dialog could not be displayed, as the script is running without a display."));
		Assert.That(lines.Skip(4), Is.EqualTo(new[] { "Error:Return", "empty", "Error:Return", "empty", "Error:Return", "empty" }));
	}
#endif

	[Test, Category("Misc")]
	public void ErrorStdOutRouting()
	{
		var previousError = Console.Error;
		var previousArgs = s.KeysharpArgs;
		using var output = new StringWriter();

		try
		{
			Console.SetError(output);
			s.KeysharpArgs = [];
			Assert.That(Runner.Message("source routing", true, errorStdOut: true), Is.EqualTo(1));
			Assert.IsTrue(output.ToString().Contains("source routing", StringComparison.Ordinal));

			_ = output.GetStringBuilder().Clear();
			s.KeysharpArgs = ["--errorstdout"];
			Assert.That(Runner.Message("command-line routing", true, errorStdOut: false), Is.EqualTo(1));
			Assert.IsTrue(output.ToString().Contains("command-line routing", StringComparison.Ordinal));
		}
		finally
		{
			s.KeysharpArgs = previousArgs;
			Console.SetError(previousError);
		}
	}

	[TestCase(-1), TestCase(65537), Category("Internal"), Category("Curated")]
	public void ArtifactReplyRejectsInvalidSupportFileCount(int count)
	{
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(1);
			writer.Write((byte)0);
			writer.Write(false);
			writer.Write(0);
			writer.Write(count);
		}
		stream.Position = 0;
		using var reader = new BinaryReader(stream);
		Assert.Throws<InvalidDataException>(() => CompileDaemonProtocol.ReadArtifact(reader));
	}

	[TestCase(false), TestCase(true), Category("Internal"), Category("Curated")]
	public void OptionalDiagnosticsWithUnavailableStderr(bool disposed)
	{
		var previousError = Console.Error;
		using var error = disposed ? new StringWriter() : new BrokenErrorWriter();
		if (disposed) error.Dispose();

		try
		{
			Console.SetError(error);
			Assert.DoesNotThrow(() => LaunchDiagnostics.End("test", Stopwatch.GetTimestamp()));
			Assert.DoesNotThrow(() => Runner.WriteUnitReuse("{}"));
		}
		finally { Console.SetError(previousError); }
	}

	private sealed class BrokenErrorWriter : StringWriter
	{
		public override void WriteLine(string value) => throw new IOException("stderr is closed");
	}

	[Test, Category("Misc")]
	public void AbsoluteScriptPath()
	{
		var scriptPath = Path.GetTempFileName();

		try
		{
			var command = Runner.Parse([scriptPath]);

			Assert.That(command.ScriptName, Is.EqualTo(Path.GetFullPath(scriptPath)));
			Assert.IsEmpty(command.KeysharpArgs);
		}
		finally
		{
			File.Delete(scriptPath);
		}
	}

	[Test, Category("Internal"), Category("Misc")]
	public void CompileSwitches()
	{
		var scriptPath = Path.GetTempFileName();

		try
		{
			Assert.That(Runner.Parse(["--compile", scriptPath]).Kind, Is.EqualTo(CliCommandKind.CompileAsm));
			Assert.That(Runner.Parse(["--compile:exe", scriptPath]).Kind, Is.EqualTo(CliCommandKind.CompileExe));
			Assert.That(Runner.Parse([OperatingSystem.IsWindows() ? "/Compile:EXE" : "--Compile:EXE", scriptPath]).Kind, Is.EqualTo(CliCommandKind.CompileExe));
			Assert.That(Runner.Parse(["--compile", "--compile:exe", scriptPath]).ErrorText, Does.Contain("cannot be combined"));
			Assert.That(Runner.Parse(["--compile:exe", "--dest", "*", scriptPath]).ErrorText, Does.Contain("only valid with --compile."));
			Assert.That(Runner.Parse(["--compile:exe", scriptPath, scriptPath]).ErrorText, Does.Contain("takes a single script"));
			Assert.That(Runner.Parse(["--compile:exe", scriptPath, "--dest", "out"]).ErrorText, Does.Contain("before the script"));
			Assert.That(Runner.Parse(["--compile", scriptPath, "--define:X", scriptPath]).ErrorText, Does.Contain("before the script"));
			Assert.That(Runner.Parse(["--transpile", scriptPath, "--dest", "out"]).ErrorText, Does.Contain("before the script"));
			Assert.That(Runner.Parse(["--transpile", scriptPath, scriptPath]).ErrorText, Does.Contain("takes a single script"));
			Assert.That(Runner.Parse(["--dest", "out", scriptPath]).ErrorText, Does.Contain("--compile:exe"));
			Assert.That(Runner.Parse(["--compile:exe", "--dest", "bad\0path", scriptPath]).ErrorText, Does.Contain("not a valid path"));
			Assert.That(Runner.Parse(["--compile", "--dest", "bad\0path", scriptPath]).ErrorText, Does.Contain("not a valid path"));
			Assert.That(Runner.Parse(["--compile", scriptPath, "compiled.cks"]).ErrorText, Does.Contain("cannot be given a compiled script"));
			Assert.That(Runner.Parse(["--compile", scriptPath, "compiled.dll"]).ErrorText, Does.Contain("cannot be given a compiled script"));

			foreach (var word in new[] { "exe", "EXE", "exe-min" })
			{
				var command = Runner.Parse(["--compile", word, scriptPath]);
				Assert.That(command.Kind, Is.EqualTo(CliCommandKind.Error), word);
				Assert.That(command.ErrorText, Does.Contain("--compile:exe"), word);
			}
			foreach (var word in new[] { "asm", "dll" })
				Assert.That(Runner.Parse(["--compile", word, scriptPath]).Kind, Is.EqualTo(CliCommandKind.CompileAsm));

			Assert.That(Runner.Parse(["--compile", "missing", scriptPath]).ErrorText, Does.Not.Contain("is now"));
		}
		finally
		{
			File.Delete(scriptPath);
		}
	}

	[Test, Category("Internal"), Category("Curated")]
	public void LauncherOnlyOptions()
	{
		string[] options = ["--compile:exe", "--daemon", "--kpm", "--attach"
#if WINDOWS
			, "--install", "--uninstall", "--close-instances"
#endif
		];
		var scriptPath = Path.GetTempFileName();

		try
		{
#if WINDOWS
			Assert.That(options.Select(option => Runner.Parse([option, scriptPath]).Kind),
				Is.EquivalentTo(Enum.GetValues<CliCommandKind>().Where(kind => new CliCommand { Kind = kind }.RequiresLauncher)));
#endif

			foreach (var option in options)
			{
				// Checked first, as any other command would run instead of raising the error.
				Assert.That(Runner.Parse([option, scriptPath]).RequiresLauncher, Is.True, option);
				var error = Assert.Throws<Exception>(() => Keysharp.Builtins.Env.HandleCommandLineParams(["--script", option, scriptPath]));
				Assert.That(error.Message, Does.EndWith(": --compile:exe, --daemon, --kpm, --attach, --install, --uninstall, --close-instances."), option);
			}
		}
		finally
		{
			File.Delete(scriptPath);
		}
	}

	[Test, Category("Internal"), Category("Curated")]
	public void SupportFilesDeployOncePerPath()
	{
		var root = Directory.CreateTempSubdirectory("keysharp-support-").FullName;

		try
		{
			var first = Path.Combine(root, "first.txt");
			var second = Path.Combine(root, "second.txt");
			File.WriteAllText(first, "first");
			File.WriteAllText(second, "second");

			Assert.That(CompiledScriptDeployment.Verify(() => [new(first, "lib/a.txt"), new(first, "lib\\a.txt")], out var verified), Is.Null);
			Assert.That(verified.Select(file => file.Source), Is.EqualTo(new[] { first }));
			Assert.That(CompiledScriptDeployment.Verify(() => [new(first, "lib/a.txt"), new(second, "lib/a.txt")], out _),
				Does.Contain("are both deployed to lib/a.txt"));
			// A case-insensitive file system, or the runtime's assembly names, would merge these.
			Assert.That(CompiledScriptDeployment.Verify(() => [new(first, "lib/A.txt"), new(second, "lib/a.txt")], out _),
				Does.Contain("are both deployed to"));
			Assert.That(CompiledScriptDeployment.Verify(() => [new(first, "../a.txt")], out _), Does.Contain("outside the compiled script's folder"));
			Assert.That(CompiledScriptDeployment.Verify(() => [new(Path.Combine(root, "missing.txt"), "a.txt")], out _), Does.Contain("was not found"));
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}

	/// <summary>A .cks whose support files fail their check is not written, and neither is the --dest folder for it.</summary>
	[Test, Category("Internal"), Category("Curated")]
	public void UnverifiedSupportFilesWriteNoAssembly() => FailedSupportDeployment(copyFailure: false, existingAssembly: false);

	[TestCase(false), TestCase(true), Category("Internal"), Category("Curated")]
	public void FailedSupportCopyPreservesAssembly(bool existingAssembly) => FailedSupportDeployment(copyFailure: true, existingAssembly);

	private static void FailedSupportDeployment(bool copyFailure, bool existingAssembly)
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity cannot use the test's compile daemon.");
		var root = Directory.CreateTempSubdirectory("keysharp-cks-deployment-").FullName;
		var daemon = Environment.GetEnvironmentVariable("KEYSHARP_DAEMON");
		var startingDaemon = CompileService.StartingDaemon;
		var previousError = Console.Error;
		using var error = new StringWriter();
		try
		{
			var script = Path.Combine(root, "script.ks");
			File.WriteAllText(script, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\nx := 1\n");
			var support = Path.Combine(root, "support.txt");
			var output = Path.Combine(root, "out");
			if (copyFailure)
			{
				File.WriteAllText(support, "support");
				_ = Directory.CreateDirectory(Path.Combine(output, "blocked.txt"));
			}
			var destination = Path.Combine(output, "script.cks");
			byte[] previous = [1, 2, 3];
			if (existingAssembly) File.WriteAllBytes(destination, previous);
			CompileService.StartingDaemon = _ => new()
			{
				Status = CompileDaemonStatus.Compiled,
				Bytes = [4, 5, 6],
				ErrorStdOut = true,
				SupportFiles = [new(support, "blocked.txt")],
			};
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", "1");
			Console.SetError(error);
			Assert.That(Runner.Execute(Runner.Parse(["--compile", "--dest", destination, script])), Is.Not.Zero);
			Assert.That(error.ToString(), Is.Not.Empty);
			Assert.That(File.Exists(destination), Is.EqualTo(existingAssembly));
			if (existingAssembly) Assert.That(File.ReadAllBytes(destination), Is.EqualTo(previous));
			if (copyFailure) Assert.That(Directory.GetFiles(output, "*.tmp"), Is.Empty);
			else Assert.That(Directory.Exists(output), Is.False);
		}
		finally
		{
			Console.SetError(previousError);
			CompileService.StartingDaemon = startingDaemon;
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", daemon);
			Directory.Delete(root, true);
		}
	}

	/// <summary>--compile writes over neither its own source nor another output of the same batch.</summary>
	[Test, Category("Internal"), Category("Curated")]
	public void CompileKeepsItsSources()
	{
		var root = Directory.CreateTempSubdirectory("keysharp-cks-sources-").FullName;
		var previousError = Console.Error;
		using var error = new StringWriter();
		try
		{
			const string text = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\nx := 1\n";
			var script = Path.Combine(root, "script.ahk");
			var twin = Path.Combine(root, "script.ks");
			File.WriteAllText(script, text);
			File.WriteAllText(twin, text);
			Console.SetError(error);
			Assert.That(Runner.Execute(Runner.Parse(["--compile", "--dest", script, script])), Is.Not.Zero);
			Assert.That(File.ReadAllText(script), Is.EqualTo(text));
			Assert.That(Runner.Execute(Runner.Parse(["--compile", script, twin])), Is.Not.Zero);
			Assert.That(File.Exists(Path.Combine(root, "script.cks")), Is.False);
			Assert.That(error.ToString(), Does.Contain("replace its source").And.Contain("More than one script"));
			Assert.That(Runner.Execute(Runner.Parse(["--compile", script, ""])), Is.Not.Zero);
			Assert.That(File.Exists(Path.Combine(root, "script.cks")), Is.True, "a missing later input does not prevent the valid script from compiling");
		}
		finally
		{
			Console.SetError(previousError);
			Directory.Delete(root, true);
		}
	}

	[Test, Category("Internal")]
	public void FingerprintMvid()
	{
		Assert.That(CompileDaemonFingerprint.Hash("hello"u8), Is.EqualTo(0xA430D84680AABD0BUL));
		foreach (var assembly in new[] { typeof(Script).Assembly, typeof(Keysharp.Main.Program).Assembly, typeof(RunnerTests).Assembly,
			typeof(object).Assembly, typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly })
			Assert.That(CompileDaemonFingerprint.ReadMvid(assembly.Location), Is.EqualTo(assembly.ManifestModule.ModuleVersionId), assembly.GetName().Name);
	}

	[Test, Category("Internal"), Category("Curated")]
	public void FingerprintSeparatesInstalls()
	{
		var root = Directory.CreateTempSubdirectory("keysharp-fingerprint-").FullName;
		using var cleanup = new TestDirectory(root);
		var first = Path.Combine(root, "first");
		var second = Path.Combine(root, "second");
		foreach (var install in new[] { first, second })
		{
			var payload = Directory.CreateDirectory(Path.Combine(install,
				ScriptingComponentRegistry.RelativeDirectory(ScriptingComponentIds.Compiler))).FullName;
			File.WriteAllText(Path.Combine(payload, "same.dat"), "same");
		}
		var launcher = typeof(Runner).Module.ModuleVersionId;
		var fingerprint = CompileDaemonFingerprint.Compute(launcher, first);
		Assert.That(fingerprint, Is.Not.Null);
		Assert.That(CompileDaemonFingerprint.Compute(launcher, second), Is.Not.EqualTo(fingerprint),
			"separate installs can have different standard libraries even when their compiler payloads match");
		Assert.That(CompileDaemonFingerprint.Compute(launcher, first + Path.DirectorySeparatorChar), Is.EqualTo(fingerprint));
	}

	[Test, Category("Internal")]
	public void FingerprintUncompressedMetadata()
	{
		var image = File.ReadAllBytes(typeof(Keysharp.Main.Program).Assembly.Location);
		using var pe = new PEReader(new MemoryStream(image));
		var root = pe.PEHeaders.MetadataStartOffset;
		var name = image.AsSpan(root, pe.PEHeaders.MetadataSize).IndexOf("#~\0"u8);
		Assert.That(name, Is.GreaterThanOrEqualTo(0));
		image[root + name + 1] = (byte)'-';
		using var uncompressed = new PEReader(new MemoryStream(image));
		var metadata = uncompressed.GetMetadataReader();
		var expected = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
		var path = Path.GetTempFileName();

		try
		{
			File.WriteAllBytes(path, image);
			Assert.That(CompileDaemonFingerprint.ReadMvid(path), Is.EqualTo(expected));
		}
		finally { File.Delete(path); }
	}

	[Test, Category("Internal")]
	public void FingerprintInvalidImage()
	{
		var original = File.ReadAllBytes(typeof(Keysharp.Main.Program).Assembly.Location);
		using var pe = new PEReader(new MemoryStream(original));
		var path = Path.GetTempFileName();

		try
		{
			foreach (var offset in new[] { 0, BitConverter.ToInt32(original, 0x3C), pe.PEHeaders.MetadataStartOffset })
			{
				var image = (byte[])original.Clone();
				image[offset] = 0;
				File.WriteAllBytes(path, image);
				Assert.Throws<BadImageFormatException>(() => CompileDaemonFingerprint.ReadMvid(path), $"Signature at {offset}");
			}
		}
		finally { File.Delete(path); }
	}

	[Test, Category("Internal")]
	public void DaemonFallback()
	{
		Assert.That(CompileService.ShouldRetryLocally(null, false), Is.True);
		Assert.That(CompileService.ShouldRetryLocally(CompileOutcome.Unavailable, false), Is.True);
		Assert.That(CompileService.ShouldRetryLocally(new() { Status = CompileDaemonStatus.Compiled }, true), Is.False);
		Assert.That(CompileService.ShouldRetryLocally(new() { Status = CompileDaemonStatus.PackageRestoreNeeded }, true), Is.True);
		Assert.That(CompileService.ShouldRetryLocally(new() { Status = CompileDaemonStatus.PackageRestoreNeeded }, false), Is.False);
		Assert.That(CompileService.ShouldRetryLocally(new() { Status = CompileDaemonStatus.CompileFailed }, true), Is.False);
	}

	/// <summary>Only a compile that may start a daemon asks the launcher's, whose answer stands unless it leaves the compile
	/// to this process; generated code is never asked of a daemon.</summary>
	[Test, Category("Internal")]
	public void CompileServiceStartsDaemonOnlyWhenAllowed()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		var daemon = Environment.GetEnvironmentVariable("KEYSHARP_DAEMON");
		var startingDaemon = CompileService.StartingDaemon;
		var asked = 0;
		var reply = new CompileOutcome { Status = CompileDaemonStatus.CompileFailed, ErrorText = "from the daemon", ErrorStdOut = true };
		ScriptCompileRequest Request(bool generatedCode = false) => new()
		{
			SourceText = "x := 1\n",
			CompilationName = "compile_service",
			RuntimeDirectory = AppContext.BaseDirectory,
			EmitGeneratedCode = generatedCode,
		};

		try
		{
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", "1");
			CompileService.StartingDaemon = _ => { asked++; return reply; };
			var answered = CompileService.Compile(Request(), mayStartDaemon: true);
			Assert.That((asked, answered.HasProgram, answered.ErrorText, answered.ErrorStdOut), Is.EqualTo((1, false, "from the daemon", true)));
			Assert.That(CompileService.Compile(Request(), mayStartDaemon: false).HasProgram, Is.True);
			Assert.That(CompileService.Compile(Request(generatedCode: true), mayStartDaemon: true).HasProgram, Is.True);
			Assert.That(asked, Is.EqualTo(1));
			reply = CompileOutcome.Unavailable;
			var local = CompileService.Compile(Request(), mayStartDaemon: true);
			Assert.That((asked, local.HasProgram, local.Graph != null), Is.EqualTo((2, true, true)), "an unavailable daemon leaves the compile to this process");
		}
		finally
		{
			CompileService.StartingDaemon = startingDaemon;
			Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", daemon);
		}
	}

#if WINDOWS
	[Test, Category("Internal"), Category("Curated")]
	public void FailedCompilationHasNoProgram()
	{
		var directory = Directory.CreateTempSubdirectory("keysharp-failed-compile-").FullName;
		using var cleanup = new TestDirectory(directory);
		var source = Path.Combine(directory, "main.ahk");
		File.WriteAllText(source, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Library\" { Value }\nValue()\n");
		File.WriteAllText(Path.Combine(directory, "Library.ahk"), "#Import \"Dependency\" { DependencyValue }\nValue() => DependencyValue()\n");
		File.WriteAllText(Path.Combine(directory, "Dependency.ahk"), "DependencyValue() => 42\n");
		var previousMerging = CompiledUnitLoader.MergingOverride;
		var beforeCreate = CompiledStore.BeforeCreate;
		const string failure = "injected post-emission store failure";

		try
		{
			CompiledUnitLoader.MergingOverride = true;
			CompiledStore.BeforeCreate = () => throw new InvalidOperationException(failure);
			var request = new ScriptCompileRequest { ScriptPath = source };
			var result = new CompilerComponent().Compile(request);
			Assert.That(result.Success, Is.False);
			Assert.That(result.ErrorText, Does.Contain(failure));
			Assert.That(result.CompiledGraph, Is.Null);
			Assert.That(result.RuntimeGraph, Is.Null);
			var outcome = CompileOutcome.From(request, result);
			Assert.That(outcome.Status, Is.EqualTo(CompileDaemonStatus.CompileFailed));
			Assert.That(outcome.Graph, Is.Null);
			Assert.That(outcome.HasProgram, Is.False);
			Assert.That(outcome.Program, Is.Null);
			var partial = outcome with { Graph = new CompiledUnitGraph() };
			Assert.That(partial.HasProgram, Is.False);
			Assert.That(partial.Program, Is.Null);
		}
		finally
		{
			CompiledStore.BeforeCreate = beforeCreate;
			CompiledUnitLoader.MergingOverride = previousMerging;
		}
	}

	[Test, Category("Internal")]
	public void DaemonIntegrityLevel()
	{
		using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
		var current = CompileDaemonSecurity.GetIntegrityLevel(identity.AccessToken);
		Assert.That(current, Is.Not.Null);
		Assert.That(CompileDaemonClient.IsPermitted, Is.EqualTo(current <= CompileDaemonSecurity.MediumIntegrity));
		using (var self = System.Diagnostics.Process.GetCurrentProcess())
		{
			Assert.That(CompileDaemonSecurity.IsOwnUserAtOrBelow(self.Handle, current), Is.True);
			Assert.That(CompileDaemonSecurity.IsOwnUserAtOrBelow(self.Handle, current - 1), Is.False);
			Assert.That(CompileDaemonSecurity.IsOwnUserAtOrBelow(self.Handle, null), Is.False, "a level that cannot be read is a refusal");
			Assert.That(CompileDaemonSecurity.IsOwnUserAtOrBelow(0, current), Is.False, "a user that cannot be read is a refusal");
		}

		// A copy of this process's token can be lowered without elevation, which gives a second, known level.
		const uint low = 0x1000;
		if (current < low)
			Assert.Ignore("The test process runs below low integrity.");
		const int tokenAllAccess = 0xF01FF, impersonation = 2, primary = 1;
		Assert.That(OpenProcessToken(GetCurrentProcess(), tokenAllAccess, out var own), Is.True);
		using (own)
		{
			Assert.That(DuplicateTokenEx(own, 0, 0, impersonation, primary, out var copy), Is.True);
			using (copy)
			{
				var sid = new System.Security.Principal.SecurityIdentifier("S-1-16-" + low);
				var bytes = new byte[sid.BinaryLength];
				sid.GetBinaryForm(bytes, 0);
				var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
				try
				{
					var label = new TokenLabel { Sid = pinned.AddrOfPinnedObject(), Attributes = 0x20 };
					Assert.That(SetTokenInformation(copy, 25, ref label, Marshal.SizeOf<TokenLabel>() + bytes.Length), Is.True);
				}
				finally { pinned.Free(); }

				Assert.That(CompileDaemonSecurity.GetIntegrityLevel(copy), Is.EqualTo(low));
			}
		}
	}

	// Any process of the session, another user's too, can take the coordination mutex's name for another kind of object,
	// or deny this user the mutex. Then there is no daemon, and stop stops nothing.
	[Test, Category("Internal"), Category("Curated")]
	public void DaemonCoordinationNameTaken()
	{
		var directory = Directory.CreateTempSubdirectory("ks-daemon-coordination-").FullName;
		using var cleanup = new TestDirectory(directory);
		var profile = Path.Combine(directory, "profile");
		Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local"));
		var script = Path.Combine(directory, "coordination.ahk");
		File.WriteAllText(script, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n#CSharp\n" + """
			public static object CheckCoordination()
			{
			    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
			    var protocol = typeof(Keysharp.Runtime.Script).Assembly.GetType("Keysharp.Internals.Scripting.CompileDaemonProtocol");
			    var key = (string)protocol.GetField("UserKey", flags).GetValue(null);
			    using var taken = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset,
			        @"Local\keysharp-compile-coord-" + key);
			    var coordinator = System.Reflection.Assembly.GetEntryAssembly().GetType("Keysharp.Main.DaemonCoordinator");
			    var owned = (bool)coordinator.GetMethod("TryBecomeOwner", flags).Invoke(null, new object[] { "unused" });
			    coordinator.GetMethod("StopOwner", flags).Invoke(null, null);
			    coordinator.GetMethod("ReleaseOwnership", flags).Invoke(null, new object[] { null });
			    return owned ? "fail" : "pass";
			}
			""" + "\n#EndCSharp\nFileAppend(CheckCoordination(), \"*\")\n");
		var start = TestProcess.StartInfo(TestProcess.Launcher, directory, [script]);
		start.Environment["USERPROFILE"] = profile;
		start.Environment["KEYSHARP_DAEMON"] = "0";
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		var result = TestProcess.Run(start, 120_000);
		Assert.That((result.ExitCode, result.Output), Is.EqualTo((0, "pass")), result.Error);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct TokenLabel
	{
		internal nint Sid;
		internal int Attributes;
	}

	[DllImport("kernel32.dll")]
	private static extern nint GetCurrentProcess();

	[DllImport("advapi32.dll")]
	private static extern bool OpenProcessToken(nint process, int access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

	[DllImport("advapi32.dll")]
	private static extern bool DuplicateTokenEx(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int access, nint attributes,
		int impersonationLevel, int type, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle copy);

	[DllImport("advapi32.dll")]
	private static extern bool SetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int informationClass,
		ref TokenLabel information, int length);

	// A volume without persistent ACLs cannot be had in a test. On NTFS the owner decides.
	[Test, Category("Internal"), Category("Curated")]
	public void DaemonRecordOwner()
	{
		var path = Path.Combine(Path.GetTempPath(), "keysharp-owner-" + Guid.NewGuid().ToString("N"));
		try
		{
			CompileDaemonSecurity.ReplaceAtOwnLevel(path, "record");
			using (var own = File.OpenHandle(path))
				Assert.That(CompileDaemonSecurity.IsOwnFile(own), Is.True);
			using (var identity = WindowsIdentity.GetCurrent())
				Assert.That(new FileInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier)), Is.EqualTo(identity.User));
			// A file of the system's stands in for another user's.
			using (var other = File.OpenHandle(Path.Combine(Environment.SystemDirectory, "kernel32.dll")))
				Assert.That(CompileDaemonSecurity.IsOwnFile(other), Is.False);
			using (var unreadable = new Microsoft.Win32.SafeHandles.SafeFileHandle(0, false))
				Assert.That(CompileDaemonSecurity.IsOwnFile(unreadable), Is.False, "an owner and volume that cannot be read are a refusal");
		}
		finally { File.Delete(path); }
	}
#else
	[Test, Category("Internal"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void DaemonRecordOwner()
	{
		const UnixFileMode privateFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
		var directory = Path.Combine("/tmp", "ks-owner-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(directory, privateFolder);
		try
		{
			bool Opens(string path)
			{
				using var file = CompileDaemonSecurity.OpenRecord(path);
				return file != null;
			}

			var own = Path.Combine(directory, "own");
			CompileDaemonSecurity.ReplaceRecord(own, "record");
			Assert.That(Opens(own), Is.True);
			Assert.That(File.GetUnixFileMode(own), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
			Assert.That(Opens(directory), Is.False, "a directory is no record");
			Assert.That(Opens(Path.Combine(directory, "none")), Is.False);
			var link = Path.Combine(directory, "link");
			File.CreateSymbolicLink(link, own);
			Assert.That(Opens(link), Is.False, "a link is no record, whatever it names");

			using var self = System.Diagnostics.Process.GetCurrentProcess();
			Assert.That(CompileDaemonSecurity.IsOwnProcess(self.Id), Is.True);
			Assert.That(CompileDaemonSecurity.IsOwnProcess(int.MaxValue), Is.False, "a user that cannot be read is a refusal");
			if (Platform.Process.EffectiveUserId() != 0)
			{
				// Root's stand in for another user's. In a container the first process can be this user's.
				Assert.That(Opens("/etc/passwd"), Is.False, "another user's file is no record");
				if (Platform.Process.GetEffectiveUserId(1) == 0)
					Assert.That(CompileDaemonSecurity.IsOwnProcess(1), Is.False, "another user's process is not this user's");
			}

			Assert.That(CompileDaemonSecurity.IsSafeFolder("/tmp"), Is.True, "a sticky folder of root's");
			var folder = Path.Combine(directory, "folder");
			Directory.CreateDirectory(folder, privateFolder);
			var folderLink = Path.Combine(directory, "folder-link");
			File.CreateSymbolicLink(folderLink, "./link-name/../folder");
			Assert.That(CompileDaemonSecurity.IsSafeFolder(folderLink), Is.False, "'..' does not skip a component that is missing");
			File.Delete(folderLink);
			File.CreateSymbolicLink(folderLink, "./folder");
			Assert.That(CompileDaemonSecurity.IsSafeFolder(folderLink), Is.True, "this user's link to a safe folder");
			File.SetUnixFileMode(folder, privateFolder | UnixFileMode.GroupWrite);
			Assert.That(CompileDaemonSecurity.IsSafeFolder(folderLink), Is.False, "the folder a link names counts");
			var loop = Path.Combine(directory, "loop");
			File.CreateSymbolicLink(loop, loop);
			Assert.That(CompileDaemonSecurity.IsSafeFolder(loop), Is.False);
		}
		finally { Directory.Delete(directory, true); }
	}
#endif

	[Test, Category("Internal"), Category("Curated")]
	public async Task ScriptEndpointStartup()
	{
		var pid = Environment.ProcessId;
		var path = ScriptEndpoint.PathFor(pid);
		var processStartTicks = ScriptEndpoint.CurrentProcessStartTicks;
		var folder = Directory.CreateDirectory(Path.GetDirectoryName(path));

		// Scripts use only a folder that is closed to other users.
		if (!OperatingSystem.IsWindows())
			File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

		File.Delete(path);

		try
		{
			Assert.That(processStartTicks, Is.GreaterThan(0));
			Assert.That(ScriptEndpoint.ProcessStartTicks(pid), Is.EqualTo(processStartTicks));
			using var timeout = new CancellationTokenSource(5000);

			using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
			{
				socket.Bind(new UnixDomainSocketEndPoint(path));
				Assert.That(await ScriptEndpoint.QueryAsync(pid), Is.Null);
				Assert.That(File.Exists(path), Is.True, "Discovery must preserve a live process's socket before Listen.");
				var request = ScriptEndpoint.RequestAsync(pid, processStartTicks, [ScriptEndpoint.Version, ScriptEndpoint.Info], timeout.Token);
				Assert.That(request.IsCompleted, Is.False, "A refused startup connection must wait for the listener.");
				socket.Listen();
				using var client = await socket.AcceptAsync(timeout.Token);
				using var stream = new NetworkStream(client, ownsSocket: false);
				await stream.WriteAsync(new byte[] { 3, 0, 0, 0, 7, 8, 9 }, timeout.Token);
				Assert.That(await request, Is.EqualTo(new byte[] { 7, 8, 9 }));
			}

			File.Delete(path);
			var foreignPath = ScriptEndpoint.PathFor(int.MaxValue);

			try
			{
				using var foreign = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
				foreign.Bind(new UnixDomainSocketEndPoint(foreignPath));
				Assert.That(await ScriptEndpoint.QueryAsync(int.MaxValue), Is.Null);
				Assert.That(File.Exists(foreignPath), Is.True, "Discovery does not own another process's endpoint path.");
			}
			finally { File.Delete(foreignPath); }

			using var endpoint = ScriptEndpoint.Start(s);
			Assert.That(endpoint, Is.Not.Null);
			Assert.That(await ScriptEndpoint.QueryAsync(0), Is.Null);
			var info = await ScriptEndpoint.RequestAsync(pid, processStartTicks, [ScriptEndpoint.Version, ScriptEndpoint.Info], timeout.Token);
			var peer = ScriptEndpoint.DecodeInfo(pid, info);
			Assert.That(peer.ScriptPath, Is.EqualTo(s.scriptPath ?? ""));
			var retired = new KeysharpScript(pid, "*", processStartTicks + 1);
			Assert.That(retired.IsExited, Is.True, "A different process lifetime must not become the old script.");
			var rejected = (KeysharpTask)retired.Post("wrong lifetime");
			Assert.That(rejected.Wait(2000), Is.EqualTo(true));
			Assert.That(rejected.Error, Is.TypeOf<TargetError>());
			_ = await Assert.CatchAsync<IOException>(async () =>
				await ScriptEndpoint.RequestAsync(pid, processStartTicks,
					ScriptEndpoint.ExitRequest(Keysharp.Builtins.Flow.ExitReasons.Close, processStartTicks + 1), timeout.Token));
			Assert.That(s.hasExited, Is.False, "A stale script's exit request must leave the current process alone.");

			using var olderReload = new ReloadHandshake(s);
			using var currentReload = new ReloadHandshake(s);
			s.FlowData.pendingReload = currentReload;

			try
			{
				foreach (var token in new[] { 0, olderReload.RequestToken })
				{
					var oldRequest = ScriptEndpoint.ExitRequest(Keysharp.Builtins.Flow.ExitReasons.Reload, processStartTicks, token);
					var declined = await ScriptEndpoint.RequestAsync(pid, processStartTicks, oldRequest, timeout.Token);
					Assert.That(declined, Is.EqualTo(new byte[] { ScriptEndpoint.Empty }), "A reload request belongs to one attempt.");
				}

				var valid = ScriptEndpoint.ExitRequest(Keysharp.Builtins.Flow.ExitReasons.Reload, processStartTicks, currentReload.RequestToken);
				var accepted = await ScriptEndpoint.RequestAsync(pid, processStartTicks, valid, timeout.Token);
				Assert.That(accepted, Is.EqualTo(new byte[] { ScriptEndpoint.Accepted }));
			}
			finally { s.FlowData.pendingReload = null; }

			endpoint.Dispose();
			Assert.That(File.Exists(path), Is.False, "A script which ends removes its socket.");
		}
		finally { File.Delete(path); }
	}

#if !WINDOWS
	private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
	private const UnixFileMode SharedMode = PrivateMode | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
		| UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

#if LINUX
	// A system socket, reached through a link, stands in for one that another user put in the folder.
	[Test, Category("Internal"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public async Task ScriptEndpointRefusesAnotherUsersSocket()
	{
		const string systemSocket = "/run/dbus/system_bus_socket";

		if (Platform.Process.EffectiveUserId() == 0 || !File.Exists(systemSocket))
			Assert.Ignore("No socket of another user's to connect to.");

		var path = ScriptEndpoint.PathFor(int.MaxValue);
		_ = Directory.CreateDirectory(Path.GetDirectoryName(path), PrivateMode);
		File.SetUnixFileMode(Path.GetDirectoryName(path), PrivateMode);
		File.Delete(path);
		File.CreateSymbolicLink(path, systemSocket);

		try
		{
			using var timeout = new CancellationTokenSource(5000);
			var refused = await Assert.CatchAsync<IOException>(async () =>
				await ScriptEndpoint.RequestAsync(int.MaxValue, 1, [ScriptEndpoint.Version, ScriptEndpoint.Info], timeout.Token));
			Assert.That(refused.Message, Does.Contain("another user's"));
		}
		finally { File.Delete(path); }
	}
#endif

	// This user's own socket, where any user could have put one, poses as a running script.
	[TestCase("open runtime", "Ignore"), TestCase("open runtime", "Off"), TestCase("linked folder", "Ignore"), TestCase("open folder", "Ignore")]
	[Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public async Task ScriptEndpointIgnoresPlantedSockets(string kind, string mode)
	{
		var directory = CreateEndpointDirectory();

		try
		{
			var runtime = Directory.CreateDirectory(Path.Combine(directory, "runtime"), PrivateMode).FullName;
			var folder = Path.Combine(runtime, "keysharp");
			var planted = kind == "linked folder" ? Path.Combine(directory, "theirs") : folder;
			_ = Directory.CreateDirectory(planted);
			var plantedMode = kind == "open runtime" ? PrivateMode | UnixFileMode.OtherExecute : SharedMode;
			File.SetUnixFileMode(planted, plantedMode);

			if (kind == "open runtime")
				File.SetUnixFileMode(runtime, SharedMode);
			else if (kind == "linked folder")
				File.CreateSymbolicLink(folder, planted);

			var script = Path.Combine(directory, "script.ks");
			var pid = Environment.ProcessId;
			File.WriteAllText(script, EndpointScriptHeader(mode) + $$"""
				found := ""
				if ("{{mode}}" = "Off")
					for running in Script.Running
						if running.PID = {{pid}}
							found := " found the planted socket"
				FileAppend "new" found, "*"
				""");

			using var info = new MemoryStream();

			using (var writer = new BinaryWriter(info, Encoding.UTF8, true))
			{
				writer.Write(0); // The frame's length, once it is known.
				writer.Write(script);
				writer.Write(ScriptEndpoint.CurrentProcessStartTicks);
				writer.Write(script);
				writer.Seek(0, SeekOrigin.Begin);
				writer.Write((int)info.Length - sizeof(int));
			}

			using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
			listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(planted, pid.ToString(CultureInfo.InvariantCulture))));
			listener.Listen();
			using var stopping = new CancellationTokenSource();
			var connections = 0;
			var posing = Task.Run(async () =>
			{
				try
				{
					while (true)
					{
						using var client = await listener.AcceptAsync(stopping.Token);
						_ = Interlocked.Increment(ref connections);
						_ = await client.ReceiveAsync(new byte[64], SocketFlags.None, stopping.Token);
						_ = await client.SendAsync(info.ToArray(), SocketFlags.None, stopping.Token);
					}
				}
				catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
			});

			string output;
			try { output = RunEndpointScript(runtime, script); }
			finally
			{
				stopping.Cancel();
				// The headless test host cannot pump Eto's synchronization context.
				await posing.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
			}
			Assert.That(output, Is.EqualTo("new"));
			Assert.That(connections, Is.Zero, "nothing connects through a folder that others control");

			if (kind != "open folder")
				Assert.That(File.GetUnixFileMode(planted), Is.EqualTo(plantedMode), "nothing is changed through such a folder");
		}
		finally { Directory.Delete(directory, true); }
	}

	[Test, Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void ScriptEndpointLeavesSwappedFolderAlone()
	{
		var directory = CreateEndpointDirectory();

		try
		{
			var runtime = Directory.CreateDirectory(Path.Combine(directory, "runtime"), PrivateMode).FullName;
			var other = Directory.CreateDirectory(Path.Combine(directory, "other"), PrivateMode).FullName;
			var script = Path.Combine(directory, "script.ks");
			var exit = Path.Combine(directory, "exit");
			File.WriteAllText(script, EndpointScriptHeader() + $$"""
				FileAppend "ready`n", "*"
				Loop 400 {
					if FileExist("{{exit}}")
						break
					Sleep 50
				}
				""");
			using var process = Process.Start(EndpointScript(runtime, script));

			try
			{
				var ready = process.StandardOutput.ReadLineAsync();
				Assert.That(ready.Wait(30000) && ready.Result == "ready", Is.True);
				var folder = Path.Combine(runtime, "keysharp");
				Directory.Move(folder, Path.Combine(directory, "moved"));
				File.CreateSymbolicLink(folder, other);
				var victim = Path.Combine(other, process.Id.ToString(CultureInfo.InvariantCulture));
				File.WriteAllText(victim, "keep");
				File.WriteAllText(exit, "");
				Assert.That(process.WaitForExit(30000), Is.True);
				Assert.That(File.Exists(victim), Is.True, "exiting deletes nothing through a folder put in the socket's place");
			}
			finally
			{
				if (!process.HasExited)
					process.Kill(entireProcessTree: true);
			}
		}
		finally { Directory.Delete(directory, true); }
	}

	[TestCase("private"), TestCase("open"), TestCase("none"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void ScriptMessageAndReload(string runtimeFolder)
	{
		var directory = CreateEndpointDirectory();

		try
		{
			string runtime = null;

			if (runtimeFolder != "none")
			{
				runtime = Directory.CreateDirectory(Path.Combine(directory, "runtime"), PrivateMode).FullName;

				if (runtimeFolder == "open")
					File.SetUnixFileMode(runtime, SharedMode);
			}

			var script = Path.Combine(directory, "script.ks");
			var started = Path.Combine(directory, "started");
			File.WriteAllText(script, EndpointScriptHeader() + $$"""
				if FileExist("{{started}}") {
					FileAppend " reloaded", "*"
					ExitApp
				}
				FileAppend "", "{{started}}"
				Persistent
				SetTimer(() => ExitApp(88), -20000)
				Script.OnMessage((Data, Sender) => "reply")
				for running in Script.Running
					if running.PID = ProcessExist()
						FileAppend running.Send("message"), "*"
				OnExit((Reason, Code) => FileAppend(" " Reason, "*"))
				Reload
				""");
			Assert.That(RunEndpointScript(runtime, script), Is.EqualTo("reply Reload reloaded"));
		}
		finally { Directory.Delete(directory, true); }
	}

	// Not in a raw string, where a line starting with # is a C# directive to the compilers that skip this block.
	private static string EndpointScriptHeader(string mode = "Off") =>
		$"#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n#SingleInstance {mode}\n#Import Ks {{ Script }}\n";

	// A short path, as a socket's is limited.
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	private static string CreateEndpointDirectory()
	{
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp")))
			Assert.Ignore("Keysharp launcher is not built.");

		return Directory.CreateDirectory(Path.Combine("/tmp", "ks-ep-" + Guid.NewGuid().ToString("N")[..8]), PrivateMode).FullName;
	}

	private static ProcessStartInfo EndpointScript(string runtime, string script)
	{
		var start = TestProcess.StartInfo(Path.Combine(AppContext.BaseDirectory, "Keysharp"), arguments: [script]);
		start.Environment["KEYSHARP_DAEMON"] = "0";
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";

		if (runtime == null)
		{
			_ = start.Environment.Remove("XDG_RUNTIME_DIR");
			_ = start.Environment.Remove("TMPDIR");
		}
		else
			start.Environment[OperatingSystem.IsMacOS() ? "TMPDIR" : "XDG_RUNTIME_DIR"] = runtime;

		return start;
	}

	private static string RunEndpointScript(string runtime, string script)
	{
		var result = TestProcess.Run(EndpointScript(runtime, script), 30000, pipeTimeout: 30000);
		Assert.That(result.Error, Is.Empty);
		return result.Output;
	}
#endif

	/// <summary>
	/// The information switches print to standard output, without a message box, when it is redirected and headless mode is
	/// forced. Only run in that case: elsewhere they would show a box. --errorstdout keeps a failure off a dialog too.
	/// </summary>
	[TestCase("--version"), TestCase("--help"), TestCase("--about"), Category("Curated")]
	public void InformationSwitchesPrintWhenRedirected(string option)
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var start = TestProcess.StartInfo(launcher, arguments: ["--errorstdout", option]);
		start.RedirectStandardInput = true;
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		using var process = Process.Start(start);
		process.StandardInput.Close();
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();

		TestProcess.WaitForExit(process, 30000, 30000, output, error);

		Assert.That(process.ExitCode, Is.Zero, error.Result);
		Assert.That(error.Result, Is.Empty);
		var expected = option switch
		{
			"--version" => (NUnit.Framework.Constraints.IResolveConstraint)Does.Match(@"^\d+\.\d+\.\d+\.\d+\s*$"),
			"--help" => Does.Contain("--version"),
			_ => Does.Contain("Copyright"),
		};
		Assert.That(output.Result, expected);
	}

	[TestCase("Ignore"), TestCase("Force"), TestCase("Off"), TestCase("Prompt"), TestCase("Default"), Category("Curated")]
	public void HeadlessSingleInstance(string mode) => CheckSingleInstance(mode, true);

#if WINDOWS
	[Test, Category("Curated")]
	public void WindowSingleInstance() => CheckSingleInstance("Force", false);

	[Test, Category("Curated")]
	public void WindowSingleInstanceWithHeadlessPredecessor() => CheckSingleInstance("Ignore", true, nextHeadless: false, expectedOutput: "new");
#endif

	private static void CheckSingleInstance(string mode, bool headless, bool? nextHeadless = null, string expectedOutput = null)
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var script = Path.Combine(Path.GetTempPath(), "keysharp-instance-" + Guid.NewGuid().ToString("N") + ".ahk");
		var artifact = Path.ChangeExtension(script, ".cks");
		var closeMonitor = headless ? "" : "OnMessage(0x10, (WParam, LParam, Msg, Hwnd) => (FileAppend(\"WM_CLOSE:\", \"*\"), \"\"))";
#if WINDOWS
		var endpointRoot = CreateEndpointRoot();
#endif
		Process previous = null, next = null;

		try
		{
			File.WriteAllText(script, $$"""
				#ErrorStdOut
				#Warn StdOut
				#Warn All, StdOut
				#NoTrayIcon
				{{(mode == "Default" ? "" : "#SingleInstance " + mode)}}
				if (A_Args[1] = "old") {
					Persistent
					OnExit((Reason, Code) => FileAppend(Reason, "*"))
					SetTimer(() => ExitApp(88), -45000)
					{{closeMonitor}}
					FileAppend "ready`n", "*"
				} else {
					if (A_Args[3] = "Force" && ProcessExist(A_Args[2]))
						throw Error("The previous instance is still running.")
					FileAppend "new", "*"
				}
				""");
			// These cases test instance retirement, so cold compiler startup is outside the readiness deadline.
			var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = script, Output = ScriptCompilationOutput.Assembly, OutputDirectory = Path.GetDirectoryName(script),
			});
			Assert.That(compiled.Success, Is.True, compiled.ErrorText);
			File.WriteAllBytes(artifact, compiled.AssemblyBytes);
			previous = Process.Start(Start("old"));
			var ready = previous.StandardOutput.ReadLineAsync();
			var oldError = previous.StandardError.ReadToEndAsync();
			if (!ready.Wait(30000) || ready.Result != "ready")
			{
				TestProcess.Stop(previous);
				TestProcess.WaitForExit(previous, 5000, ready, oldError);
				Assert.Fail($"The previous instance must be ready to receive the retirement request. Exit code: {previous.ExitCode}; stdout: {ready.Result}; stderr: {oldError.Result}");
			}
			var oldOutput = previous.StandardOutput.ReadToEndAsync();
			next = Process.Start(Start("new"));
			var newOutput = next.StandardOutput.ReadToEndAsync();
			var newError = next.StandardError.ReadToEndAsync();
			Assert.That(next.WaitForExit(30000), Is.True, "Forced replacement and headless launch policies must not open a dialog.");
			Assert.That(next.ExitCode, Is.Zero, newError.GetAwaiter().GetResult());
			Assert.That(newError.GetAwaiter().GetResult(), Is.Empty);
			Assert.That(newOutput.GetAwaiter().GetResult(), Is.EqualTo(expectedOutput ?? (mode == "Ignore" ? "" : "new")));

			if (mode == "Force")
			{
				Assert.That(previous.HasExited, Is.True, "The replacement must wait for the previous process to end.");
				Assert.That(oldOutput.GetAwaiter().GetResult(), Is.EqualTo(headless ? "Single" : "WM_CLOSE:Single"));
				Assert.That(oldError.GetAwaiter().GetResult(), Is.Empty);
			}
			else
				Assert.That(previous.HasExited, Is.False, "Ignore and Off must leave the previous instance running.");
		}
		finally
		{
			foreach (var child in new[] { next, previous })
				if (child != null)
				{
					TestProcess.Stop(child);
					child.Dispose();
				}

			File.Delete(script);
			File.Delete(artifact);
#if WINDOWS
			endpointRoot.Delete(recursive: true);
#endif
		}

		ProcessStartInfo Start(string role)
		{
			var start = TestProcess.StartInfo(launcher, arguments: ["--errorstdout", artifact, role, (previous?.Id ?? 0).ToString(CultureInfo.InvariantCulture), mode]);
			start.Environment["KEYSHARP_DAEMON"] = "0";
			start.Environment["KEYSHARP_FORCE_HEADLESS"] = (role == "new" ? nextHeadless ?? headless : headless) ? "1" : "0";
#if WINDOWS
			start.Environment["LOCALAPPDATA"] = endpointRoot.FullName;
#endif
			return start;
		}
	}

#if WINDOWS

	// The children's LOCALAPPDATA, which keeps their sockets apart from the user's scripts. A socket path is limited to
	// about 108 characters, so the root is in the user's own LocalAppData, as a script's is, rather than in TEMP, which
	// can be much longer.
	private static DirectoryInfo CreateEndpointRoot()
	{
		var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ks-" + Guid.NewGuid().ToString("N")[..8]);
		using var self = Process.GetCurrentProcess();
		var socket = Path.Combine(root, "Keysharp", "Scripts", self.SessionId.ToString(CultureInfo.InvariantCulture), uint.MaxValue.ToString(CultureInfo.InvariantCulture));

		try
		{
			_ = new UnixDomainSocketEndPoint(socket);
		}
		catch (ArgumentOutOfRangeException)
		{
			Assert.Ignore($"A script's socket would be {socket} ({socket.Length} characters), longer than a socket path may be.");
		}

		return Directory.CreateDirectory(root);
	}

	// The host accepts the replacement's request without exiting, as a busy or vetoing predecessor would.
	[Test, Category("Internal")]
	public void InstanceReplacementWaitTimeout()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, "Keysharp.exe");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var script = Path.Combine(Path.GetTempPath(), "keysharp-reload-" + Guid.NewGuid().ToString("N") + ".ahk");

		using var requested = new CountdownEvent(2);
		var ready = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
		var children = new List<(Process Process, Task<string> Output, Task<string> Error)>();
		var thread = new Thread(() =>
		{
			try
			{
				using var window = new InstanceReplacementWaitWindow(requested, script);
				ready.SetResult(window.Handle);
				Application.Run();
			}
			catch (Exception ex) { ready.TrySetException(ex); }
		}) { IsBackground = true };
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		nint hwnd = 0;

		try
		{
			File.WriteAllText(script, "#ErrorStdOut\n#Warn All, StdOut\n#NoTrayIcon\n#SingleInstance Force\nFileAppend 'replacement-started', '*'\n");
			Assert.That(ready.Task.Wait(10000), Is.True);
			hwnd = ready.Task.Result;
			var elapsed = Stopwatch.StartNew();

			// Both waits run together so SingleInstance and Reload exercise the same refusal without doubling the delay.
			foreach (var reload in new[] { true, false })
			{
				var start = TestProcess.StartInfo(launcher, arguments: [script]);
				start.Environment["KEYSHARP_DAEMON"] = "0";
				start.Environment["KEYSHARP_FORCE_HEADLESS"] = "0";
				if (reload)
					start.Environment[ReloadHandshake.HandshakeVar] = FormattableString.Invariant($"{Environment.ProcessId},{hwnd},{ScriptEndpoint.CurrentProcessStartTicks},1");

				var process = Process.Start(start);
				children.Add((process, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync()));
			}

			Assert.That(requested.Wait(30000), Is.True, "Both replacements ask once they are compiled and about to run.");

			foreach (var child in children)
			{
				Assert.That(child.Process.WaitForExit(35000), Is.True, "#ErrorStdOut must prevent a retry dialog, even with a desktop.");
				Assert.That(child.Process.ExitCode, Is.EqualTo(2), "A replacement which did not run exits as a critical error, as in AutoHotkey.");
				Assert.That(child.Output.GetAwaiter().GetResult(), Is.Empty, "The replacement must not execute while the predecessor is alive.");
				Assert.That(child.Error.GetAwaiter().GetResult(), Does.Contain("did not exit within 15000 ms."));
			}

			Assert.That(elapsed.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(14)));
		}
		finally
		{
			foreach (var child in children)
			{
				TestProcess.Stop(child.Process);
				child.Process.Dispose();
			}

			if (hwnd != 0)
				_ = WindowsAPI.PostMessage(hwnd, InstanceReplacementWaitWindow.StopMessage, (nint)0, (nint)0);

			_ = thread.Join(5000);
			File.Delete(script);
		}
	}

	private sealed class InstanceReplacementWaitWindow : NativeWindow, IDisposable
	{
		internal const int StopMessage = 0x8000;
		private readonly CountdownEvent requested;

		internal InstanceReplacementWaitWindow(CountdownEvent requested, string script)
		{
			this.requested = requested;
			CreateHandle(new CreateParams { Caption = script + " - Keysharp v" + typeof(Script).Assembly.GetName().Version });
			_ = WindowsAPI.SetProp(Handle, ScriptEndpoint.MainWindowProperty, 1);
		}

		protected override void WndProc(ref Message message)
		{
			if (message.Msg == WindowsAPI.WM_CLOSE)
			{
				if (!requested.IsSet)
					requested.Signal();
			}
			else if (message.Msg == StopMessage)
				Application.ExitThread();
			else
				base.WndProc(ref message);
		}

		public void Dispose() => DestroyHandle();
	}

	[Test, Category("Internal")]
	public void CompileDaemonRejectsUnregisteredServer()
	{
		var name = "keysharp-daemon-test-" + Guid.NewGuid().ToString("N");
		using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
			PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
			TokenImpersonationLevel.Identification);
		var waiting = server.WaitForConnectionAsync();
		client.Connect(2000);
		Assert.IsTrue(waiting.Wait(2000));
		Assert.That(CompileDaemonSecurity.IsExpectedServer(client, name, Environment.ProcessPath,
			typeof(Keysharp.Main.Program).Assembly.Location), Is.False);
	}

	[Test, Category("Internal")]
	public void CompileDaemonPipeLabel()
	{
		using var identity = WindowsIdentity.GetCurrent();
		if (CompileDaemonSecurity.GetIntegrityLevel(identity.AccessToken) != CompileDaemonSecurity.MediumIntegrity)
			Assert.Ignore("The expectations are those of a medium client.");
		var name = "keysharp-daemon-test-" + Guid.NewGuid().ToString("N");
		// As the daemon makes it, so without a label.
		using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
			PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		var waiting = server.WaitForConnectionAsync();
		using var client = ConnectForRelabelling(name);
		Assert.IsTrue(waiting.Wait(2000));
		Assert.That(CompileDaemonSecurity.GetLabelLevel(client.SafePipeHandle), Is.EqualTo(CompileDaemonSecurity.MediumIntegrity));
		Assert.That(CompileDaemonSecurity.IsAtClientLevelOrAbove(client.SafePipeHandle), Is.True);

		foreach (var (label, level) in new[] { ("S-1-16-8191", 0x1FFFu), ("LW", 0x1000u) })
		{
			SetPipeLabel(client, label);
			Assert.That(CompileDaemonSecurity.GetLabelLevel(client.SafePipeHandle), Is.EqualTo(level));
			Assert.That(CompileDaemonSecurity.IsAtClientLevelOrAbove(client.SafePipeHandle), Is.False, label);
		}

		SetPipeLabel(client, "ME");
		Assert.That(CompileDaemonSecurity.IsAtClientLevelOrAbove(client.SafePipeHandle), Is.True);

		using var unreadable = new Microsoft.Win32.SafeHandles.SafePipeHandle(0, false);
		Assert.That(CompileDaemonSecurity.GetLabelLevel(unreadable), Is.Null);
		Assert.That(CompileDaemonSecurity.IsAtClientLevelOrAbove(unreadable), Is.False, "a label that cannot be read is a refusal");
	}

	/// <summary>Connects with the right to change the pipe's label.</summary>
	internal static NamedPipeClientStream ConnectForRelabelling(string name)
	{
		var client = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite | PipeAccessRights.TakeOwnership,
			PipeOptions.None, TokenImpersonationLevel.Identification, HandleInheritability.None);
		client.Connect(5000);
		return client;
	}

	/// <summary>Labels the pipe, which every client's handle of it then shows.</summary>
	internal static void SetPipeLabel(NamedPipeClientStream client, string level)
	{
		var descriptor = new System.Security.AccessControl.RawSecurityDescriptor($"S:(ML;;NW;;;{level})");
		var bytes = new byte[descriptor.BinaryLength];
		descriptor.GetBinaryForm(bytes, 0);
		Assert.That(SetKernelObjectSecurity(client.SafePipeHandle, 0x10, bytes), Is.True,
			() => "SetKernelObjectSecurity failed: " + Marshal.GetLastWin32Error());
	}

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool SetKernelObjectSecurity(Microsoft.Win32.SafeHandles.SafePipeHandle handle, int information, byte[] descriptor);

	[Category("Internal")]
	[TestCase("host --daemon", true)]
	[TestCase("host --Daemon", true)]
	[TestCase("\"C:\\Program Files\\Keysharp.exe\" --daemon", true)]
	[TestCase("host script.ahk", false)]
	[TestCase("host script.ahk --daemon", false)]
	[TestCase("host --daemon stop", false)]
	[TestCase("host --daemonx", false)]
	public void CompileDaemonArguments(string commandLine, bool expected) =>
		Assert.That(CompileDaemonSecurity.HasDaemonArguments(commandLine, "Keysharp.exe", null), Is.EqualTo(expected));

	[Test, Category("Internal")]
	public void CompileDaemonCommandLine()
	{
		using var process = System.Diagnostics.Process.GetCurrentProcess();
		Assert.That(CompileDaemonSecurity.ReadCommandLine(process.Handle), Is.EqualTo(Marshal.PtrToStringUni(GetCommandLineW())));
		Assert.IsTrue(CompileDaemonSecurity.HasDaemonArguments("dotnet \"C:\\Keysharp.dll\" --daemon", "dotnet.exe", "C:\\Keysharp.dll"));
		Assert.That(CompileDaemonSecurity.HasDaemonArguments("dotnet \"C:\\Other.dll\" --daemon", "dotnet.exe", "C:\\Keysharp.dll"), Is.False);
		var image = Keysharp.Internals.Platform.Process.GetProcessImage((uint)process.Id, false);
		Assert.That(image, Is.Not.Empty);
		Assert.That(CompileDaemonSecurity.HasImage(process.Handle, image), Is.True);
		Assert.That(CompileDaemonSecurity.HasImage(process.Handle, image.ToUpperInvariant()), Is.True);
		Assert.That(CompileDaemonSecurity.HasImage(process.Handle, image + ".other"), Is.False);
		Assert.That(CompileDaemonSecurity.HasImage(process.Handle, "x"), Is.False);
		Assert.That(CompileDaemonSecurity.HasImage(0, Environment.ProcessPath), Is.False);
		Assert.That(CompileDaemonSecurity.ReadCommandLine(0), Is.Null);
	}

	[DllImport("kernel32.dll")]
	private static extern nint GetCommandLineW();

	[Test, Category("Internal")]
	public void CompileDaemonRejectsPayloadAliases()
	{
		var directory = Directory.CreateTempSubdirectory("keysharp-daemon-paths-").FullName;
		try
		{
			var original = Path.Combine(directory, "Keysharp.dll");
			var alias = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "Other")).FullName, "Keysharp.dll");
			File.WriteAllText(original, "payload");
			Assert.That(CreateHardLinkW(alias, original, 0), Is.True);
			Assert.That(CompileDaemonSecurity.HasDaemonArguments($"dotnet \"{alias}\" --daemon", "dotnet.exe", original), Is.False);
		}
		finally { Directory.Delete(directory, true); }
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool CreateHardLinkW(string link, string existing, nint securityAttributes);

#endif
}
