namespace Keysharp.Tests;

public class DaemonCompilationTests
{
	// An import carries the request its application was compiled from, which the daemon compiles again.
	[Test, Category("Misc"), Category("Internal")]
	public void ImportRequestRoundTrip()
	{
		var request = new ScriptCompileRequest
		{
			IncludeDirectory = "scripts",
			Defines = ["IMPORTING"],
			Import = new()
			{
				ModuleName = "Lib:Inner",
				Importer = "importer.ahk",
				ScriptPath = "app.ahk",
				Ahk = new(1, 2),
				Application = new() { ScriptPath = Path.GetFullPath("app.ahk"), Defines = ["APP"], CodePage = 65001, IncludeFile = "first.ahk" },
			},
		};
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			CompileDaemonProtocol.WriteRequest(writer, request);
		stream.Position = 0;
		using var reader = new BinaryReader(stream, Encoding.UTF8);
		var read = CompileDaemonProtocol.ReadRequest(reader, "runtime");
		Assert.That(stream.Position, Is.EqualTo(stream.Length));
		Assert.That((read.ScriptPath, read.SourceText, read.IncludeDirectory, read.RuntimeDirectory), Is.EqualTo(((string)null, (string)null, "scripts", "runtime")));
		Assert.That(read.Defines, Is.EqualTo(new[] { "IMPORTING" }));
		var import = read.Import;
		Assert.That((import.ModuleName, import.Importer, import.ScriptPath, import.Host), Is.EqualTo(("Lib:Inner", "importer.ahk", "app.ahk", (CompiledUnitGraph)null)));
		Assert.That((import.Application.ScriptPath, import.Application.CodePage, import.Application.IncludeFile, import.Application.Import),
			Is.EqualTo((Path.GetFullPath("app.ahk"), 65001, "first.ahk", (ScriptImportRequest)null)));
		Assert.That(import.Application.Defines, Is.EqualTo(new[] { "APP" }));
		Assert.That((import.Ahk.InstanceIndex, import.Ahk.ModuleSlot), Is.EqualTo((1, 2)));
	}

	[Test, Category("Misc"), Category("Curated")]
	public void ExistingDaemonAndLocalFallback()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		var launcherName = OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp";
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, launcherName)))
			Assert.Ignore("Keysharp launcher is not built.");
		var tempRoot = Path.GetFullPath(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp");
		var directory = Path.Combine(tempRoot, "keysharp-daemon-" + Guid.NewGuid().ToString("N"));
		CreatePrivateDirectory(directory);
		Process daemon = null;
		var completed = false;
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			var launcher = Path.Combine(installation, launcherName);
			var parent = Path.Combine(directory, "parent.ahk");
			File.WriteAllText(parent, ParentSource);
			File.WriteAllText(Path.Combine(directory, "injected.ahk"), "included := 'include-ok'\n");
			File.WriteAllText(Path.Combine(directory, "file-child.ahk"), Directives + "#Include %A_ScriptName%.inc\n"
				+ "if Module.Import(\"dynamic-lib\").Value() != 'dynamic-ok'\nthrow Error('file child import failed')\nFileAppend(fileValue, '*')\n");
			File.WriteAllText(Path.Combine(directory, "file-child.ahk.inc"), "fileValue := 'file-ok'\n");
			File.WriteAllText(Path.Combine(directory, "compile-file.ahk"), Directives + "#Include %A_ScriptName%.inc\nvalue := fileValue\n");
			File.WriteAllText(Path.Combine(directory, "compile-file.ahk.inc"), "fileValue := 'compile-file-ok'\n");
			File.WriteAllText(Path.Combine(directory, "dynamic-lib.ahk"), Directives + "Value() => 'dynamic-ok'\n");
			File.WriteAllText(Path.Combine(directory, "dynamic-user.ahk"), Directives + "#Import \"dynamic-lib\" as Lib\nValue() => Lib.Value() '-again'\n");
			var compile = Run(launcher, directory, "0", true, "--errorstdout", "--compile", "--without-compiler", parent);
			Assert.That(compile.ExitCode, Is.Zero, compile.Error);
			var assembly = Path.ChangeExtension(parent, ".cks");
			Assert.That(File.Exists(assembly), Is.True, compile.Output + compile.Error);
			var sealedLibrary = Path.Combine(directory, "sealed-lib.ahk");
			File.WriteAllText(sealedLibrary, Directives + "Value() => 'sealed-ok'\n");
			var sealedCompile = Run(launcher, directory, "0", true, "--errorstdout", "--compile", sealedLibrary);
			Assert.That(sealedCompile.ExitCode, Is.Zero, sealedCompile.Output + sealedCompile.Error);
			File.Delete(sealedLibrary);
			var sealedHost = Path.Combine(directory, "sealed-host.ahk");
			File.WriteAllText(sealedHost, Directives + "#Import \"sealed-lib\" { Value }\nFileAppend(Value(), '*')\n");

			// Hosting the daemon with dotnet exercises payload lookup independently of the host executable's directory.
			daemon = Process.Start(StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", directory, "1", false,
				Path.Combine(installation, "Keysharp.dll"), "--daemon"));
			_ = daemon.StandardOutput.ReadToEndAsync();
			var daemonError = daemon.StandardError.ReadToEndAsync();
			var watch = Stopwatch.StartNew();
			var ready = Run(launcher, directory, "1", false, "--daemon", "ping", Path.Combine(directory, "compile-file.ahk"));
			while (ready.ExitCode != 0 && !daemon.HasExited && watch.Elapsed < TimeSpan.FromSeconds(30))
			{
				Thread.Sleep(100);
				ready = Run(launcher, directory, "1", false, "--daemon", "ping", Path.Combine(directory, "compile-file.ahk"));
			}
			Assert.That(ready.ExitCode, Is.Zero, ready.Output + ready.Error + (daemonError.IsCompletedSuccessfully ? daemonError.Result : ""));
			Assert.That(daemon.HasExited, Is.False, "The isolated daemon exited during startup.");

			// Only the daemon compiles a ping, here from the compiled library alone.
			var sealedPing = Run(launcher, directory, "1", false, "--daemon", "ping", sealedHost);
			Assert.That(sealedPing.ExitCode, Is.Zero, sealedPing.Output + sealedPing.Error);
			var sealedRun = Run(launcher, directory, "1", false, "--errorstdout", sealedHost);
			Assert.That(sealedRun.Output.Trim(), Is.EqualTo("sealed-ok"), sealedRun.Error);

			// S0/selfbind compiled by the daemon: copies of one template, each file bound as its own unit.
			const string step = "#Import \"next\\Step.ahk\" {Get as GetNext}\nGet(n) {\n  return n > 4 ? \"...\" : \"LETTER>\" GetNext(n + 1)\n}\n";
			_ = Directory.CreateDirectory(Path.Combine(directory, "a", "next", "next"));
			File.WriteAllText(Path.Combine(directory, "a", "Step.ahk"), step.Replace("LETTER", "D"));
			File.WriteAllText(Path.Combine(directory, "a", "next", "Step.ahk"), step.Replace("LETTER", "E"));
			File.WriteAllText(Path.Combine(directory, "a", "next", "next", "Step.ahk"), "Get(n) {\n  return \"F\"\n}\n");
			File.WriteAllText(Path.Combine(directory, "chain.ahk"), Directives + "#Import \"a/Step.ahk\" {Get}\nFileAppend(\"chain=\" Get(0), '*')\n");
			File.WriteAllText(Path.Combine(directory, "chain-import.ahk"), Directives + "FileAppend(\"chain=\" Module.Import(\"a/Step.ahk\").Get(0), '*')\n");
			foreach (var chain in new[] { "chain.ahk", "chain-import.ahk" })
			{
				var chainRun = Run(launcher, directory, "1", false, "--errorstdout", Path.Combine(directory, chain));
				Assert.That(chainRun.Output.Trim(), Is.EqualTo("chain=D>E>F"), chain + ": " + chainRun.Error);
			}

			void CheckParent(string enabled, bool expectLocal)
			{
				var result = Run(launcher, directory, enabled, expectLocal, "--errorstdout", "--assembly", assembly);
				var daemonDiagnostics = "";
				if (result.ExitCode != 0)
				{
					try
					{
						Stop(daemon);
						daemonDiagnostics = daemonError.Wait(5000) ? "\n" + daemonError.GetAwaiter().GetResult()
							: "\nDaemon diagnostics did not close.";
					}
					catch (Exception ex)
					{
						daemonDiagnostics = "\nDaemon diagnostics unavailable: " + ex.GetBaseException().Message;
					}
				}
				Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error + daemonDiagnostics);
				Assert.That(result.Output.Trim(), Is.EqualTo("pass"), result.Error);
			}
			CheckParent("1", false);
			CheckParent("0", true);
#if WINDOWS
			// The same daemon, valid in all else, behind a pipe below its clients: every path compiles locally.
			var pipe = File.ReadAllText(Directory.GetFiles(Path.Combine(directory, "runtime"), "keysharp-compile-server-*.lock").Single()).Split('|')[3];
			using (var relabel = RunnerTests.ConnectForRelabelling(pipe))
				RunnerTests.SetPipeLabel(relabel, "LW");
			Assert.That(Run(launcher, directory, "1", false, "--daemon", "ping", sealedHost).ExitCode, Is.Not.Zero);
			CheckParent("1", true);
			foreach (var arguments in new string[][]
			{
				["--errorstdout", sealedHost],
				["--errorstdout", "--validate", sealedHost],
				["--errorstdout", "--compile", "--dest", Path.Combine(directory, "refused.cks"), sealedHost],
			})
			{
				var refused = Run(launcher, directory, "1", false, arguments);
				Assert.That(refused.ExitCode, Is.Zero, refused.Output + refused.Error);
			}
			Stop(daemon);
			Assert.That(daemonError.Wait(5000), Is.True, "Daemon diagnostics did not close.");
			Assert.That(daemonError.Result.Split($"compiled '{sealedHost}'").Length - 1, Is.EqualTo(2),
				"only the ping and the run from before the pipe was lowered reached the daemon");
#else
			Stop(daemon);
#endif
			CheckParent("1", true);
			completed = true;
		}
		finally
		{
			try
			{
				if (daemon != null)
				{
					Stop(daemon);
					daemon.Dispose();
				}
				Assert.That(Path.GetFullPath(directory).StartsWith(tempRoot, StringComparison.Ordinal), Is.True);
				Directory.Delete(directory, true);
			}
			catch (Exception ex) when (!completed)
			{
				TestContext.Out.WriteLine("Daemon fixture cleanup failed: " + ex);
			}
		}
	}

	[Test, Category("Misc"), Category("Curated")]
	public void ArtifactOutputUsesExistingDaemon()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		var launcherName = OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp";
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, launcherName)))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine(Path.GetFullPath(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp"),
			"keysharp-artifact-daemon-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		Process daemon = null;
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			var source = Path.Combine(directory, "source");
			var output = Path.Combine(directory, "output");
			Directory.CreateDirectory(source);
			Directory.CreateDirectory(output);
			var launcher = Path.Combine(installation, launcherName);
			var main = Path.Combine(source, "main.ahk");
			var second = Path.Combine(source, "second.ahk");
			var artifact = Path.Combine(output, "main.cks");
			File.WriteAllText(Path.Combine(source, "library.ahk"), Directives + "#Include library.inc\nValue() => Included()\n");
			File.WriteAllText(Path.Combine(source, "library.inc"), "Included() => 'library-ok'\n");
			File.WriteAllText(Path.Combine(source, "payload.txt"), "payload-one");
			// A console script, which is a bare executable on macOS too rather than an application bundle.
			File.WriteAllText(main, Directives + "#Warning artifact-warning\n#App { ConsoleApp: true, Files: [\"payload.txt\"] }\n"
				+ "#Import \"library\" { Value }\nExported() => Value()\n"
				+ "FileInstall('payload.txt', A_ScriptDir '/restored.txt', 1)\n"
				+ "FileAppend(Value() ':' FileRead(A_ScriptDir '/restored.txt'), '*')\n");
			File.WriteAllText(second, Directives + "FileAppend('second-ok', '*')\n");

			var daemonLines = new ConcurrentQueue<string>();
			daemon = Process.Start(StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", directory, "1", false,
				Path.Combine(installation, "Keysharp.dll"), "--daemon"));
			daemon.ErrorDataReceived += (_, message) => { if (message.Data != null) daemonLines.Enqueue(message.Data); };
			daemon.BeginErrorReadLine();
			_ = daemon.StandardOutput.ReadToEndAsync();
			var watch = Stopwatch.StartNew();
			var prime = Run(launcher, directory, "1", false, "--daemon", "ping", main);
			while (prime.ExitCode != 0 && !daemon.HasExited && watch.Elapsed < TimeSpan.FromSeconds(30))
			{
				Thread.Sleep(100);
				prime = Run(launcher, directory, "1", false, "--daemon", "ping", main);
			}
			Assert.That(prime.ExitCode, Is.Zero, prime.Error + "\n" + string.Join('\n', daemonLines));

			int Requests(string path) => daemonLines.Count(line => line.Contains($"'{path}'", StringComparison.Ordinal));
			void Handled(string path, int previous)
			{
				Assert.That(SpinWait.SpinUntil(() => Requests(path) > previous, 5000), Is.True,
					"The artifact request did not reach the owned daemon.\n" + string.Join('\n', daemonLines));
				Assert.That(Requests(path), Is.EqualTo(previous + 1), string.Join('\n', daemonLines));
			}
			(int ExitCode, byte[] Output, string Error) Compile(params string[] args)
			{
				var start = StartInfo(launcher, directory, "1", false, args);
				start.Environment[Runner.UnitReuseReportVariable] = "1";
				start.Environment["KEYSHARP_LAUNCH_PROFILE"] = "1";
				return RunBytes(start);
			}
			UnitReuseReport Reuse(string error) => UnitReuseReport.FromJson(error.Split('\n')
				.Single(line => line.StartsWith(Runner.UnitReuseReportPrefix, StringComparison.Ordinal))[Runner.UnitReuseReportPrefix.Length..].TrimEnd('\r'));

			// A .cks just compiled from an imported source, beside it, supplies that import no code.
			var library = Compile("--errorstdout", "--compile", Path.Combine(source, "library.ahk"));
			Assert.That(library.ExitCode, Is.Zero, library.Error);
			Assert.That(File.Exists(Path.Combine(source, "library.cks")), Is.True);
			void CompiledEverything(string error)
			{
				var report = Reuse(error);
				// A program's files without inline C# are its one unit (D18).
				Assert.That(report.Instances, Is.Not.Empty, error);
				Assert.That(report.Instances.All(instance => instance.Lowered), Is.True, error);
				Assert.That(report.Images.Select(image => (image.CodeId, image.Status, image.Origin)),
					Is.EqualTo(report.Instances.Select(instance => (instance.CodeId, "emit", "emitted"))), error);
			}

			// Repeated compiles share the same warm compiler, which compiles everything each time.
			var before = Requests(main);
			var first = Compile("--errorstdout", "--compile", "--dest", artifact, main);
			Assert.That(first.ExitCode, Is.Zero, first.Error);
			Assert.That(first.Output, Is.Empty, first.Error);
			Assert.That(first.Error, Does.Contain("artifact-warning"));
			Handled(main, before);
			CompiledEverything(first.Error);
			before = Requests(main);
			var next = Compile("--errorstdout", "--compile", "--dest", artifact, main);
			Assert.That(next.ExitCode, Is.Zero, next.Error);
			Handled(main, before);
			CompiledEverything(next.Error);

			var resourceName = AppManifest.FileResourceName("payload.txt");
			var payload = CompiledArtifactReader.Read(artifact, 64 << 20, 64 << 20, name => name == resourceName);
			Assert.That(payload, Is.Not.Null);
			using (var stream = new MemoryStream(payload.Payload))
			{
				var graph = CompiledUnitFormat.Read(stream);
				Assert.That(graph.Units.Any(unit => unit.Descriptor.Modules.Any(module => module.Names.Length > 0)), Is.True,
					"An importable artifact must retain its compiler interfaces.");
				Assert.That(graph.Instances.SelectMany(instance => instance.Source.Files).All(file => file.Text == null), Is.True);
				Assert.That(graph.Instances.SelectMany(instance => instance.Source.Files).All(file => !Path.IsPathRooted(file.LineFile ?? "")), Is.True,
					"Artifact filenames must be portable rather than source-run paths.");
			}
			Assert.That(Encoding.UTF8.GetString(payload.Resources[resourceName]), Is.EqualTo("payload-one"));

			before = Requests(main);
			var secondBefore = Requests(second);
			var batch = Compile("--errorstdout", "--compile", main, second);
			Assert.That(batch.ExitCode, Is.Zero, batch.Error);
			Handled(main, before);
			Handled(second, secondBefore);
			Assert.That(File.Exists(Path.ChangeExtension(second, ".cks")), Is.True);
			before = Requests(main);
			var stdout = Compile("--errorstdout", "--compile", "--dest", "*", main);
			Assert.That(stdout.ExitCode, Is.Zero, stdout.Error);
			Assert.That(stdout.Error, Does.Contain("Keysharp launch: "));
			Handled(main, before);
			using (var stream = new MemoryStream(stdout.Output))
				Assert.That(CompiledArtifactReader.Read(stream, "stdout", 64 << 20, 64 << 20), Is.Not.Null,
					"stdout must contain only the complete artifact, with diagnostics on stderr.");
			var rejected = Compile("--errorstdout", "--compile", "--with-compiler", "--dest", "*", main);
			Assert.That(rejected.ExitCode, Is.Not.Zero);
			Assert.That(rejected.Output, Is.Empty);
			Assert.That(rejected.Error, Does.Contain("requires sidecar scripting components"));

			var executableDirectory = Path.Combine(output, "exe");
			Directory.CreateDirectory(executableDirectory);
			var executable = Path.Combine(executableDirectory, OperatingSystem.IsWindows() ? "host.exe" : "host");
			before = Requests(main);
			var built = Compile("--errorstdout", "--compile:exe", "--dest", executable, main);
			Assert.That(built.ExitCode, Is.Zero, built.Error);
			Handled(main, before);
			Assert.That(Directory.GetFileSystemEntries(executableDirectory), Is.EqualTo(new[] { executable }), "the executable must be the only output");
			var executed = Run(executable, directory, "0", false);
			Assert.That(executed.ExitCode, Is.Zero, executed.Error);
			Assert.That(executed.Output.Trim(), Is.EqualTo("library-ok:payload-one"), executed.Error);

			var invalid = Path.Combine(source, "invalid.ahk");
			File.WriteAllText(invalid, Directives + "if (\n");
			before = Requests(second);
			var failedBatch = Compile("--errorstdout", "--compile", invalid, second);
			Assert.That(failedBatch.ExitCode, Is.Not.Zero);
			Assert.That(failedBatch.Error, Does.Contain("invalid.ahk"));
			Handled(second, before);
			Assert.That(File.Exists(Path.ChangeExtension(invalid, ".cks")), Is.False);

			Stop(daemon);
			Directory.Move(source, Path.Combine(directory, "source-unavailable"));
			var run = Run(launcher, directory, "0", false, "--errorstdout", artifact);
			Assert.That(run.ExitCode, Is.Zero, run.Error);
			Assert.That(run.Output.Trim(), Is.EqualTo("library-ok:payload-one"), run.Error);
			var consumer = Path.Combine(output, "consumer.ahk");
			var consumerArtifact = Path.ChangeExtension(consumer, ".cks");
			File.WriteAllText(consumer, Directives + "#Import \"main.cks\" { Exported }\nFileAppend('|' Exported(), '*')\n");
			var imported = Run(launcher, directory, "0", true, "--errorstdout", "--compile", consumer);
			Assert.That(imported.ExitCode, Is.Zero, imported.Error);
			File.Delete(consumer);
			File.Delete(artifact);
			Directory.Move(Path.Combine(installation, "components", "scripting"), Path.Combine(installation, "components", "scripting-unavailable"));
			var bundled = Run(launcher, directory, "0", false, "--errorstdout", consumerArtifact);
			Assert.That(bundled.ExitCode, Is.Zero, bundled.Error);
			Assert.That(bundled.Output.Trim(), Is.EqualTo("library-ok:payload-one|library-ok"), bundled.Error);
		}
		finally
		{
			if (daemon != null) { Stop(daemon); daemon.Dispose(); }
			Directory.Delete(directory, true);
		}
	}

#if WINDOWS
	// A low process can write the folder, so its record names a medium process in vain. A daemon's own record still counts.
	[Category("Misc"), Category("Curated")]
	[TestCase(false)]
	[TestCase(true)]
	public void LockFileDoesNotChooseWhatIsKilled(bool replace)
	{
		using var identity = WindowsIdentity.GetCurrent();
		if (CompileDaemonSecurity.GetIntegrityLevel(identity.AccessToken) != CompileDaemonSecurity.MediumIntegrity)
			Assert.Ignore("The expectations are those of a medium process.");
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp.exe")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("keysharp-daemon-record-").FullName;
		var owned = new List<Process>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			var low = Path.Combine(directory, "low");
			var plain = Path.Combine(directory, "plain");
			var lowRuntime = Directory.CreateDirectory(Path.Combine(low, "runtime")).FullName;
			Directory.CreateDirectory(Path.Combine(plain, "runtime"));
			// What is created in the folder inherits low.
			var label = RunBytes(StartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"), directory, "0", false,
				lowRuntime, "/setintegritylevel", "(OI)(CI)L"));
			Assert.That(label.ExitCode, Is.Zero, label.Error);

			string LockFile(string root) => Path.Combine(root, "runtime", $"keysharp-compile-server-{CompileDaemonProtocol.UserKey}.lock");
			void StopByRecord(string root)
			{
				var stop = Run(Path.Combine(installation, "Keysharp.exe"), root, "1", false, "--daemon", "stop");
				Assert.That(stop.ExitCode, Is.Zero, stop.Error);
				Assert.That(File.Exists(LockFile(root)), Is.False, "stop left the record");
			}
			Process StartDaemon()
			{
				var daemon = Process.Start(StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", low, "1", false,
					Path.Combine(installation, "Keysharp.dll"), "--daemon"));
				owned.Add(daemon);
				_ = daemon.StandardOutput.ReadToEndAsync();
				var error = daemon.StandardError.ReadToEndAsync();
				Assert.That(SpinWait.SpinUntil(() =>
				{
					try
					{
						using var file = new FileStream(LockFile(low), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
						using var reader = new StreamReader(file);
						return reader.ReadToEnd().StartsWith($"{daemon.Id}|", StringComparison.Ordinal);
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
				}, 30000), Is.True, () => "The daemon took no ownership. " + (error.IsCompletedSuccessfully ? error.Result : ""));
				return daemon;
			}

			var victim = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 300 127.0.0.1")
			{
				UseShellExecute = false,
				CreateNoWindow = true,
			});
			owned.Add(victim);
			var forged = $"{victim.Id}|{victim.ProcessName}|{victim.StartTime.ToUniversalTime().Ticks}|another-build";
			File.WriteAllText(LockFile(low), forged);

			Process daemon = null;
			if (replace)
				daemon = StartDaemon();
			else
				StopByRecord(low);
			Assert.That(victim.WaitForExit(500), Is.False, "a low-labelled lock file had a medium process killed");

			daemon ??= StartDaemon();
			if (replace)
			{
				// Writing over the file keeps its label, so this is a daemon's own record from another build.
				var record = File.ReadAllText(LockFile(low)).Split('|');
				record[3] = "another-build";
				File.WriteAllText(LockFile(low), string.Join('|', record));
				var replacement = StartDaemon();
				Assert.That(daemon.WaitForExit(5000), Is.True, "a daemon of another build was not replaced");
				daemon = replacement;
			}
			StopByRecord(low);
			Assert.That(daemon.WaitForExit(5000), Is.True, "the daemon was not stopped");

			// Without a label the file is medium, as an earlier build writes it.
			File.WriteAllText(LockFile(plain), forged);
			StopByRecord(plain);
			Assert.That(victim.WaitForExit(5000), Is.True, "an unlabelled record no longer stops a medium process");
		}
		finally
		{
			foreach (var process in owned)
			{
				Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	// A run's merged image is kept for unchanged runs, with a daemon, after its restart and without one, and the same input
	// merges to the same bytes in separate processes (D18, stage E2). A damaged entry is a miss, which a run replaces. The
	// entries are in the user's store, so the script is content no run has had, and the test removes what was kept.
	[Test, Category("Misc")]
	public void MergedImageIsKeptForUnchangedRuns()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp.exe")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("keysharp-merged-kept-").FullName;
		var store = Path.Combine(Keysharp.Internals.Os.CacheFolder.Root, "compiled");
		var kept = new HashSet<string>();
		Process daemon = null;
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			Directory.CreateDirectory(Path.Combine(directory, "runtime"));
			var launcher = Path.Combine(installation, "Keysharp.exe");
			var nonce = Guid.NewGuid().ToString("N");
			File.WriteAllText(Path.Combine(directory, "a.ahk"), $"A() => \"{nonce}\"\n");
			File.WriteAllText(Path.Combine(directory, "b.ahk"), "B() => 2\n");
			var main = Path.Combine(directory, "main.ahk");
			File.WriteAllText(main, Directives + "#Import \"a.ahk\" {A}\n#Import \"b.ahk\" {B}\nFileAppend(A() B(), '*')\n");
			var expected = nonce + "2";
			// An unchanged launch without a daemon takes its launch record (stage K), which a step that tests the daemon removes.
			var record = LaunchRecord.KeyOf(main, "main", [], 0, null);
			_ = kept.Add(record);
			string launchedFrom = null;

			// The status of the run's one merged image, and its key. The files whose units this run lowered are in lowered.
			var lowered = new List<string>();
			(string Status, string Key) Launch(string enabled)
			{
				var start = StartInfo(launcher, directory, enabled, enabled == "0", "--errorstdout", main);
				start.Environment[Runner.UnitReuseReportVariable] = "1";
				var (exitCode, output, error) = RunBytes(start);
				Assert.That((exitCode, Encoding.UTF8.GetString(output).Trim()), Is.EqualTo((0, expected)), error);
				var line = error.Split('\n').Single(text => text.StartsWith(Runner.UnitReuseReportPrefix, StringComparison.Ordinal));
				var report = UnitReuseReport.FromJson(line[Runner.UnitReuseReportPrefix.Length..]);
				var merged = report.Merged.Single();
				Assert.That(merged.Instances, Has.Length.EqualTo(3));
				_ = kept.Add(merged.CodeId);
				foreach (var image in report.Images) _ = kept.Add(image.Key);
				Assert.That(report.Instances.All(instance => instance.Lowered == instance.Emitted && instance.Lowered != instance.Reused), Is.True);
				lowered.Clear();
				lowered.AddRange(report.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())).Order());
				launchedFrom = report.LaunchRecord;
				return (merged.Status, merged.CodeId);
			}
			Process StartDaemon()
			{
				var started = Process.Start(StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", directory, "1", false,
					Path.Combine(installation, "Keysharp.dll"), "--daemon"));
				_ = started.StandardOutput.ReadToEndAsync();
				_ = started.StandardError.ReadToEndAsync();
				var watch = Stopwatch.StartNew();
				while (Run(launcher, directory, "1", false, "--daemon", "ping", main).ExitCode != 0 && !started.HasExited && watch.Elapsed < TimeSpan.FromSeconds(30))
					Thread.Sleep(100);
				Assert.That(started.HasExited, Is.False, "the daemon started");
				return started;
			}

			var (status, key) = Launch("0");
			Assert.That(status, Is.EqualTo("merge"));
			Assert.That(lowered, Is.EqualTo(new[] { "a.ahk", "b.ahk", "main.ahk" }), "a first run compiles every unit");
			var entry = Path.Combine(store, key);
			var first = File.ReadAllBytes(entry);
			File.Delete(entry);
			Assert.That(Launch("0").Status, Is.EqualTo("merge"));
			Assert.That(lowered, Is.Empty, "a second process takes every unit from the disk store");
			Assert.That(File.ReadAllBytes(entry), Is.EqualTo(first), "separate processes merge the same input to the same bytes");
			Assert.That(Launch("0").Status, Is.EqualTo("kept"), "an unchanged run without a daemon");
			Assert.That(launchedFrom, Is.EqualTo(record), "from its launch record");

			var damaged = (byte[])first.Clone();
			damaged[damaged.Length / 2] ^= 0xFF;
			File.WriteAllBytes(entry, damaged);
			Assert.That(Launch("0").Status, Is.EqualTo("merge"), "a damaged entry is a miss");
			Assert.That(File.ReadAllBytes(entry), Is.EqualTo(first), "and is replaced");

			daemon = StartDaemon();
			File.Delete(Path.Combine(store, record));
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "a daemon finds the entry");
			Assert.That(lowered, Is.Empty, "a new daemon takes every unit from the disk store");
			File.WriteAllText(Path.Combine(directory, "b.ahk"), "B() => 3\n");
			expected = nonce + "3";
			Assert.That(Launch("1").Status, Is.EqualTo("merge"), "an edit merges again");
			Assert.That(lowered, Is.EqualTo(new[] { "b.ahk" }), "an edit compiles its own file");
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "an unchanged run with a daemon");
			Assert.That(lowered, Is.Empty);
			Stop(daemon);
			daemon = StartDaemon();
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "after the daemon's restart");
			Assert.That(lowered, Is.Empty, "after the daemon's restart");
			Stop(daemon);
			daemon = null;
			Assert.That(Launch("0").Status, Is.EqualTo("kept"), "without the daemon");
			Assert.That(lowered, Is.Empty, "without the daemon");
			// Back at the content before the edit: unchanged means still kept, whatever came in between (D16).
			File.WriteAllText(Path.Combine(directory, "b.ahk"), "B() => 2\n");
			expected = nonce + "2";
			_ = Launch("0");
			Assert.That(lowered, Is.Empty, "older content");
		}
		finally
		{
			if (daemon != null)
			{
				Stop(daemon);
				daemon.Dispose();
			}
			foreach (var key in kept.Where(key => key?.Length == 64))
				File.Delete(Path.Combine(store, key));
			Directory.Delete(directory, true);
		}
	}
#endif

	// An unchanged launch takes its program from its launch record with nothing compiled (stage K), also for --validate,
	// and repeats the compile's warnings; Module.Import in it compiles as in a run the daemon compiled. --compile neither
	// uses nor replaces the record (D18), and an edit compiles again. The entries are in the user's store, so the test
	// removes what it kept.
	[Test, Category("Misc")]
	public void UnchangedLaunchesTakeTheirLaunchRecord()
	{
		var launcherName = OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp";
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, launcherName)))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("keysharp-launch-record-").FullName;
		var store = Path.Combine(Keysharp.Internals.Os.CacheFolder.Root, "compiled");
		var kept = new HashSet<string>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			var launcher = Path.Combine(installation, launcherName);
			var nonce = Guid.NewGuid().ToString("N");
			File.WriteAllText(Path.Combine(directory, "lib.ahk"), $"Value() => \"{nonce}\"\n");
			File.WriteAllText(Path.Combine(directory, "dynamic.ahk"), "Twice(x) => x * 2\n");
			var main = Path.Combine(directory, "main.ahk");
			File.WriteAllText(main, Directives + "#Warning launch-warning\n#Import \"lib\" { Value }\nFileAppend(Value() Module.Import(\"dynamic\").Twice(21), '*')\n");
			var record = LaunchRecord.KeyOf(main, "main", [], 0, null);
			_ = kept.Add(record);
			string processors = null;
			(string Output, string Error, UnitReuseReport Report) Launch(params string[] arguments)
			{
				var start = StartInfo(launcher, directory, "0", true, ["--errorstdout", .. arguments, main]);
				if (processors != null) start.Environment["DOTNET_PROCESSOR_COUNT"] = processors;
				start.Environment[Runner.UnitReuseReportVariable] = "1";
				var (exitCode, output, error) = RunBytes(start);
				Assert.That(exitCode, Is.Zero, error);
				var line = error.Split('\n').First(text => text.StartsWith(Runner.UnitReuseReportPrefix, StringComparison.Ordinal));
				var report = UnitReuseReport.FromJson(line[Runner.UnitReuseReportPrefix.Length..].Trim());
				foreach (var image in report.Images) _ = kept.Add(image.Key);
				foreach (var merged in report.Merged) _ = kept.Add(merged.CodeId);
				return (Encoding.UTF8.GetString(output).Trim(), error, report);
			}

			var expected = nonce + "42";
			var first = Launch();
			Assert.That((first.Output, first.Report.LaunchRecord), Is.EqualTo((expected, (string)null)), "a first launch compiles");
			Assert.That(first.Error, Does.Contain("launch-warning"));
			var second = Launch();
			Assert.That((second.Output, second.Report.LaunchRecord), Is.EqualTo((expected, record)), "an unchanged launch, with Module.Import");
			Assert.That(second.Error, Does.Contain("launch-warning"), "the compile's warnings");
			Assert.That(second.Report.Instances.Any(instance => instance.Lowered || !instance.Reused), Is.False, "nothing compiled");
			processors = "1";
			var single = Launch();
			processors = null;
			Assert.That((single.Output, single.Report.LaunchRecord), Is.EqualTo((expected, record)), "with one processor");
			var validated = Launch("--validate");
			Assert.That(validated.Output, Does.StartWith("Compilation succeeded"));
			Assert.That(validated.Report.LaunchRecord, Is.EqualTo(record), "--validate");

			var compiled = Launch("--compile");
			Assert.That(compiled.Report.LaunchRecord, Is.Null, "--compile");
			Assert.That(compiled.Report.Instances.All(instance => instance.Lowered), Is.True, "--compile compiles everything");
			File.Delete(Path.ChangeExtension(main, ".cks"));
			Assert.That(Launch().Report.LaunchRecord, Is.EqualTo(record), "--compile left the record");

			File.WriteAllText(Path.Combine(directory, "lib.ahk"), $"Value() => \"{nonce}-edited\"\n");
			var edited = Launch();
			Assert.That((edited.Output, edited.Report.LaunchRecord), Is.EqualTo((nonce + "-edited42", (string)null)), "an edit compiles");
			Assert.That(edited.Report.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())),
				Is.EqualTo(new[] { "lib.ahk" }), "an edit compiles its own file");
			Assert.That(Launch().Report.LaunchRecord, Is.EqualTo(record), "and records it again");
		}
		finally
		{
			foreach (var key in kept.Where(key => key?.Length == 64))
				File.Delete(Path.Combine(store, key));
			Directory.Delete(directory, true);
		}
	}

#if !WINDOWS
	// What can be at the lock file's path, and a daemon folder that is not this user's own directory.
	[Category("Misc"), Category("Curated")]
	[TestCase("link", false), TestCase("link", true)]
	[TestCase("dangling link", true)]
	[TestCase("fifo", false), TestCase("fifo", true)]
	[TestCase("linked folder", false), TestCase("linked folder", true)]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void LockFileIsNotFollowedOrForged(string kind, bool start)
	{
		var launcherSource = Path.Combine(AppContext.BaseDirectory, "Keysharp");
		if (!File.Exists(launcherSource))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine("/tmp", "ks-lock-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		var owned = new List<Process>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			var daemonFolder = DaemonFolder(directory);
			var folder = kind == "linked folder" ? Path.Combine(directory, "elsewhere") : daemonFolder;
			CreatePrivateDirectory(folder);
			if (folder != daemonFolder)
				File.CreateSymbolicLink(daemonFolder, folder);

			var victim = Process.Start(new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false });
			owned.Add(victim);
			var forged = $"{victim.Id}|{victim.ProcessName}|{ScriptEndpoint.ProcessStartTicks(victim.Id)}|another-build";
			var lockFile = Path.Combine(folder, $"keysharp-compile-server-{CompileDaemonProtocol.UserKey}.lock");
			var target = Path.Combine(directory, "target");
			if (kind == "fifo")
				Assert.That(MakeFifo(lockFile, 0x180), Is.Zero, "mkfifo failed"); // 0600
			else if (kind is "link" or "dangling link")
			{
				if (kind == "link")
					File.WriteAllText(target, forged);
				File.CreateSymbolicLink(lockFile, target);
			}
			else
				File.WriteAllText(lockFile, forged);

			var refusedFolder = kind == "linked folder";
			var process = StartOwned(owned, installation, directory, start ? ["--daemon"] : ["--daemon", "stop"]);
			if (start && !refusedFolder)
				Assert.That(SpinWait.SpinUntil(() => process.HasExited || Directory.GetFiles(folder, "ksc-*").Length != 0, 20000)
					&& !process.HasExited, Is.True, "the daemon did not listen");
			else
				Assert.That(process.WaitForExit(20000), Is.True, "Keysharp did not exit");

			if (kind == "link")
				Assert.That(File.ReadAllText(target), Is.EqualTo(forged), "the link's target was written");
			else if (kind == "dangling link")
				Assert.That(File.Exists(target), Is.False, "a file was created through the link");
			Assert.That(victim.WaitForExit(500), Is.False, "the lock file chose what was killed");

			if (refusedFolder)
			{
				Assert.That(process.ExitCode, Is.EqualTo(start ? 1 : 0));
				Assert.That(Directory.GetFileSystemEntries(folder), Is.EqualTo(new[] { lockFile }), "the folder was changed");
				Assert.That(File.ReadAllText(lockFile), Is.EqualTo(forged));
			}
			else if (start)
			{
				Assert.That(new FileInfo(lockFile).LinkTarget, Is.Null, "the record is a link");
				Assert.That(File.GetUnixFileMode(lockFile), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
				Assert.That(File.ReadAllText(lockFile), Does.StartWith($"{process.Id}|"));
			}
			else
			{
				Assert.That(process.ExitCode, Is.Zero);
				Assert.That(File.Exists(lockFile) || new FileInfo(lockFile).LinkTarget != null, Is.False, "stop left what it refused");
			}
		}
		finally
		{
			foreach (var process in owned)
			{
				Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	// A sticky folder that everyone can write, through this user's link, as /tmp is on macOS.
	[Test, Category("Misc"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void OwnLockFileStopsAndReplacesDaemon()
	{
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine("/tmp", "ks-lock-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		var owned = new List<Process>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			var shared = Path.Combine(directory, "shared");
			CreatePrivateDirectory(shared);
			File.SetUnixFileMode(shared, PrivateFolder | UnixFileMode.StickyBit | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
				| UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
			File.CreateSymbolicLink(Path.Combine(directory, "runtime"), "./shared");
			var lockFile = Path.Combine(DaemonFolder(directory), $"keysharp-compile-server-{CompileDaemonProtocol.UserKey}.lock");

			Process StartOwner()
			{
				var daemon = StartOwned(owned, installation, directory, "--daemon");
				Assert.That(SpinWait.SpinUntil(() =>
				{
					try { return File.ReadAllText(lockFile).StartsWith($"{daemon.Id}|", StringComparison.Ordinal); }
					catch (IOException) { return false; }
				}, 20000), Is.True, "the daemon took no ownership");
				return daemon;
			}

			var first = StartOwner();
			// Writing over the file keeps its owner, so this is a daemon's own record from another build.
			var record = File.ReadAllText(lockFile).Split('|');
			record[3] = "another-build";
			File.WriteAllText(lockFile, string.Join('|', record));
			var second = StartOwner();
			Assert.That(first.WaitForExit(5000), Is.True, "a daemon of another build was not replaced");

			var script = Path.Combine(directory, "ping.ahk");
			File.WriteAllText(script, Directives + "#Warn StdOut\nx := 1\n");
			var launcher = Path.Combine(installation, "Keysharp");
			var watch = Stopwatch.StartNew();
			var ping = Run(launcher, directory, "1", false, "--daemon", "ping", script);
			while (ping.ExitCode != 0 && !second.HasExited && watch.Elapsed < TimeSpan.FromSeconds(30))
			{
				Thread.Sleep(100);
				ping = Run(launcher, directory, "1", false, "--daemon", "ping", script);
			}
			Assert.That(ping.ExitCode, Is.Zero, ping.Output + ping.Error);

			Assert.That(Run(launcher, directory, "1", false, "--daemon", "stop").ExitCode, Is.Zero);
			Assert.That(second.WaitForExit(5000), Is.True, "the daemon was not stopped");
			Assert.That(File.Exists(lockFile), Is.False, "stop left the record");

			// A record of the user's own with the default mode.
			var earlier = Process.Start(new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false });
			owned.Add(earlier);
			File.WriteAllText(lockFile, $"{earlier.Id}|{earlier.ProcessName}|{ScriptEndpoint.ProcessStartTicks(earlier.Id)}|another-build");
			Assert.That(Run(launcher, directory, "1", false, "--daemon", "stop").ExitCode, Is.Zero);
			Assert.That(earlier.WaitForExit(5000), Is.True, "an earlier build's record no longer stops its process");
		}
		finally
		{
			foreach (var process in owned)
			{
				Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	[Test, Category("Internal"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void DaemonSharesScriptsPrivateFolder()
	{
		var folder = Path.GetDirectoryName(ScriptEndpoint.PathFor(1));
		Assert.That(CompileDaemonProtocol.RuntimeDirectory, Is.EqualTo(folder));
		Assert.That(Path.GetDirectoryName(CompileDaemonProtocol.LockFile), Is.EqualTo(folder));
		Assert.That(Path.GetDirectoryName(CompileDaemonProtocol.CreatePipeName("0")), Is.EqualTo(folder));
	}

	// A folder that everyone can write, as /tmp, holds nothing of the daemon's: neither this user's own file moved to the lock
	// file's name nor a link at the socket's name counts there.
	[Test, Category("Misc"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void SharedFolderNamesNothing()
	{
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine("/tmp", "ks-lock-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		var owned = new List<Process>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			var runtime = Path.Combine(directory, "runtime");
			CreatePrivateDirectory(runtime);
			File.SetUnixFileMode(runtime, PrivateFolder | UnixFileMode.StickyBit | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
				| UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

			var victim = Process.Start(new ProcessStartInfo("/bin/sleep", "300") { UseShellExecute = false });
			owned.Add(victim);
			var forged = $"{victim.Id}|{victim.ProcessName}|{ScriptEndpoint.ProcessStartTicks(victim.Id)}|another-build";
			var sharedRecord = Path.Combine(runtime, $"keysharp-compile-server-{CompileDaemonProtocol.UserKey}.lock");
			File.WriteAllText(sharedRecord, forged);

			var fingerprint = CompileDaemonFingerprint.Compute(CompileDaemonFingerprint.ReadMvid(Path.Combine(installation, "Keysharp.dll")), installation);
			var posing = Path.Combine(directory, "posing");
			using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
			listener.Bind(new UnixDomainSocketEndPoint(posing));
			listener.Listen();
			File.CreateSymbolicLink(Path.Combine(runtime, $"ksc-{fingerprint}-{CompileDaemonProtocol.UserKey}"), posing);
			var connections = 0;
			var accepting = Task.Run(() =>
			{
				try
				{
					while (true)
					{
						listener.Accept().Dispose();
						_ = Interlocked.Increment(ref connections);
					}
				}
				catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
			});

			var daemon = StartOwned(owned, installation, directory, "--daemon");
			Assert.That(SpinWait.SpinUntil(() => daemon.HasExited || victim.HasExited
				|| (Directory.Exists(DaemonFolder(directory)) && Directory.GetFiles(DaemonFolder(directory), "ksc-*").Length != 0), 20000),
				Is.True, "the daemon did not listen");
			Assert.That(victim.WaitForExit(500), Is.False, "a record in the shared folder chose what was killed");

			var script = Path.Combine(directory, "validate.ahk");
			File.WriteAllText(script, Directives + "#Warn StdOut\nx := 1\n");
			var launcher = Path.Combine(installation, "Keysharp");
			var validated = Run(launcher, directory, "1", false, "--validate", script);
			Assert.That(validated.ExitCode, Is.Zero, validated.Output + validated.Error);
			Assert.That(Run(launcher, directory, "1", false, "--daemon", "stop").ExitCode, Is.Zero);
			Assert.That(daemon.WaitForExit(5000), Is.True, "the daemon was not stopped");
			listener.Dispose();
			_ = accepting.Wait(5000);

			Assert.That(connections, Is.Zero, "a client connected through the shared folder");
			Assert.That(File.ReadAllText(sharedRecord), Is.EqualTo(forged));
			Assert.That(File.GetUnixFileMode(DaemonFolder(directory)), Is.EqualTo(PrivateFolder));
		}
		finally
		{
			foreach (var process in owned)
			{
				Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	// The lock is held by a process of another session, as every daemon that a launch starts leaves its launcher's.
	[Test, Category("Misc"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void CoordinationLockSpansSessions()
	{
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine("/tmp", "ks-lock-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		var owned = new List<Process>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			CreatePrivateDirectory(DaemonFolder(directory));
			var coordination = Path.Combine(DaemonFolder(directory), $"keysharp-compile-coord-{CompileDaemonProtocol.UserKey}.lock");
			bool Listens() => new[] { Path.Combine(directory, "runtime"), DaemonFolder(directory) }
				.Any(folder => Directory.GetFiles(folder, "ksc-*").Length != 0);

			using (var held = File.OpenHandle(coordination, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite))
			{
				Assert.That(LockFile(held, 2 | 4), Is.Zero, "flock failed"); // LOCK_EX | LOCK_NB
				var refused = StartOwned(owned, installation, directory, "--daemon");
				Assert.That(SpinWait.SpinUntil(() => refused.HasExited || Listens(), 20000), Is.True, "the daemon neither exited nor listened");
				Assert.That(refused.WaitForExit(500) && !Listens(), Is.True, "a daemon started while another held the lock");
				Assert.That(Directory.GetFiles(DaemonFolder(directory), "keysharp-compile-server-*"), Is.Empty);
			}

			var daemon = StartOwned(owned, installation, directory, "--daemon");
			Assert.That(SpinWait.SpinUntil(() => daemon.HasExited || Listens(), 20000) && !daemon.HasExited, Is.True, "the daemon did not listen");
			Assert.That(Run(Path.Combine(installation, "Keysharp"), directory, "1", false, "--daemon", "stop").ExitCode, Is.Zero);
			Assert.That(daemon.WaitForExit(5000), Is.True, "the daemon was not stopped");
		}
		finally
		{
			foreach (var process in owned)
			{
				Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	// .NET keeps a named mutex below the runtime folder's .dotnet, which another user can squat in a shared one.
	[Test, Category("Misc"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void DaemonIgnoresDotnetFolder()
	{
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine("/tmp", "ks-lock-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		var owned = new List<Process>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			File.WriteAllText(Path.Combine(directory, "runtime", ".dotnet"), "");

			var daemon = StartOwned(owned, installation, directory, "--daemon");
			Assert.That(SpinWait.SpinUntil(() => daemon.HasExited
				|| (Directory.Exists(DaemonFolder(directory)) && Directory.GetFiles(DaemonFolder(directory), "ksc-*").Length != 0), 20000)
				&& !daemon.HasExited, Is.True, "the daemon did not listen");
			var stop = Run(Path.Combine(installation, "Keysharp"), directory, "1", false, "--daemon", "stop");
			Assert.That(stop.ExitCode, Is.Zero, stop.Error);
			Assert.That(daemon.WaitForExit(5000), Is.True, "the daemon was not stopped");
		}
		finally
		{
			foreach (var process in owned)
			{
				Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	private static string DaemonFolder(string directory) => Path.Combine(directory, "runtime", "keysharp");

	[DllImport("libc", EntryPoint = "flock")]
	private static extern int LockFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, int operation);

	private static Process StartOwned(List<Process> owned, string installation, string directory, params string[] arguments)
	{
		var process = Process.Start(StartInfo(Path.Combine(installation, "Keysharp"), directory, "1", false, arguments));
		owned.Add(process);
		_ = process.StandardOutput.ReadToEndAsync();
		_ = process.StandardError.ReadToEndAsync();
		return process;
	}

	[DllImport("libc", EntryPoint = "mkfifo")]
	private static extern int MakeFifo(string path, uint mode);
#endif

#if LINUX
	[Test, Category("Misc"), Category("Curated")]
	public void AutoStartedDaemonSurvivesTerminalInterrupt()
	{
		var launcherSource = Path.Combine(AppContext.BaseDirectory, "Keysharp");
		if (!File.Exists(launcherSource) || !File.Exists("/usr/bin/setsid"))
			Assert.Ignore("The Keysharp launcher and setsid are required.");

		var directory = Path.Combine("/tmp", "keysharp-daemon-signal-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		Process client = null;
		Process daemon = null;
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			var launcher = Path.Combine(installation, "Keysharp");
			var script = Path.Combine(directory, "signal.ahk");
			var ready = Path.Combine(directory, "ready");
			File.WriteAllText(script, Directives + "Persistent()\nFileAppend('ready', A_ScriptDir '/ready')\n");
			client = Process.Start(StartInfo("/usr/bin/setsid", directory, "1", false, "--wait", launcher, script));
			var output = client.StandardOutput.ReadToEndAsync();
			var error = client.StandardError.ReadToEndAsync();
			Assert.That(SpinWait.SpinUntil(() => File.Exists(ready) || client.HasExited, 30000), Is.True,
				"The script did not start.");
			Assert.That(File.Exists(ready), Is.True, error.IsCompletedSuccessfully ? error.Result : "The script exited before startup.");
			var ownerFile = Directory.GetFiles(DaemonFolder(directory), "keysharp-compile-server-*.lock").Single();
			var owner = File.ReadAllText(ownerFile);
			daemon = Process.GetProcessById(int.Parse(owner.Split('|')[0]));

			// Signal only the isolated foreground job, never the test host's process group.
			Assert.That(GetProcessGroup(client.Id), Is.EqualTo(client.Id));
			Assert.That(GetProcessGroup(client.Id), Is.Not.EqualTo(GetProcessGroup(Environment.ProcessId)));
			Assert.That(SendSignal(-client.Id, 2), Is.Zero, "Could not send the terminal interrupt.");
			Assert.That(client.WaitForExit(20000), Is.True, "The script did not exit after the terminal interrupt.");
			Assert.That(Task.WaitAll([output, error], 5000), Is.True, "The script's output streams did not close.");

			var ping = Run(launcher, directory, "1", false, "--daemon", "ping", script);
			Assert.That(ping.ExitCode, Is.Zero, ping.Output + ping.Error);
			Assert.That(daemon.HasExited, Is.False, "The terminal interrupt stopped the compile daemon.");
			Assert.That(File.ReadAllText(ownerFile), Is.EqualTo(owner), "The compiler was restarted instead of reused.");
		}
		finally
		{
			if (client != null) { Stop(client); client.Dispose(); }
			if (daemon != null) { Stop(daemon); daemon.Dispose(); }
			Directory.Delete(directory, true);
		}
	}

	[DllImport("libc", EntryPoint = "getpgid")]
	private static extern int GetProcessGroup(int pid);

	[DllImport("libc", EntryPoint = "kill", SetLastError = true)]
	private static extern int SendSignal(int pid, int signal);
#endif

	private const UnixFileMode PrivateFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

	// A daemon is refused below a folder the group can write, which a plain create gives under umask 002.
	private static void CreatePrivateDirectory(string path)
	{
		if (OperatingSystem.IsWindows())
			Directory.CreateDirectory(path);
		else
			Directory.CreateDirectory(path, PrivateFolder);
	}

	private static void CopyInstallation(string destination)
	{
		Directory.CreateDirectory(destination);
		foreach (var source in Directory.EnumerateFiles(AppContext.BaseDirectory))
		{
			var name = Path.GetFileName(source);
			if ((name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
				|| name is "Keysharp.exe" or "Keysharp" or "Keysharp.deps.json" or "Keysharp.runtimeconfig.json")
				&& !name.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase)
				&& !name.StartsWith("Keysharp.Components.Scripting.Compiler", StringComparison.OrdinalIgnoreCase)
				&& !name.StartsWith("Keysharp.Components.Scripting.Parser", StringComparison.OrdinalIgnoreCase))
				File.Copy(source, Path.Combine(destination, name));
		}
		var scripting = Path.Combine(AppContext.BaseDirectory, "components", "scripting");
		foreach (var source in Directory.EnumerateFiles(scripting, "*", SearchOption.AllDirectories))
		{
			var target = Path.Combine(destination, "components", "scripting", Path.GetRelativePath(scripting, source));
			Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.Copy(source, target);
		}
		var native = CompilerHelper.ResolveAppNativeDependencyPath(AppContext.BaseDirectory, CompilerHelper.requiredNativeDependencies.Single());
		if (File.Exists(native))
			File.Copy(native, Path.Combine(destination, Path.GetFileName(native)), true);
		// Fingerprinting includes extra files, while the component registry loads only its descriptor's listed payload.
		File.WriteAllText(Path.Combine(destination, "components", "scripting", "compiler", Guid.NewGuid().ToString("N") + ".test"), "isolated");
	}

	private static ProcessStartInfo StartInfo(string launcher, string directory, string daemonEnabled, bool expectLocal, params string[] arguments)
	{
		var start = new ProcessStartInfo(launcher)
		{
			WorkingDirectory = directory,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		};
		start.Environment["KEYSHARP_DAEMON"] = daemonEnabled;
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		start.Environment["KEYSHARP_TEST_EXPECT_LOCAL"] = expectLocal ? "1" : "0";
		start.Environment["XDG_RUNTIME_DIR"] = Path.Combine(directory, "runtime");
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);
		return start;
	}

	private static (int ExitCode, string Output, string Error) Run(string launcher, string directory, string daemonEnabled,
		bool expectLocal, params string[] arguments)
	{
		var (exitCode, output, error) = RunBytes(StartInfo(launcher, directory, daemonEnabled, expectLocal, arguments));
		using var reader = new StreamReader(new MemoryStream(output));
		return (exitCode, reader.ReadToEnd(), error);
	}

	private static void Stop(Process process)
	{
		if (!process.HasExited)
		{
			process.Kill(entireProcessTree: true);
			Assert.That(process.WaitForExit(5000), Is.True, "Owned daemon or client did not stop.");
		}
	}

	private static (int ExitCode, byte[] Output, string Error) RunBytes(ProcessStartInfo start)
	{
		using var process = Process.Start(start);
		using var bytes = new MemoryStream();
		var output = process.StandardOutput.BaseStream.CopyToAsync(bytes);
		var error = process.StandardError.ReadToEndAsync();
		try
		{
			Assert.That(process.WaitForExit(60000), Is.True, "Keysharp process did not exit: " + string.Join(" ", start.ArgumentList));
			Assert.That(Task.WaitAll([output, error], 5000), Is.True, "Keysharp output streams did not close");
			return (process.ExitCode, bytes.ToArray(), error.GetAwaiter().GetResult());
		}
		finally { Stop(process); }
	}

	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";

	private const string ParentSource = """
		#NoTrayIcon
		#ErrorStdOut
		#Warn All, StdOut
		#Warn StdOut
		#Import Ks { RunScript, CompileScript }
		#CSharp
		public static string CompilationAssemblies() => string.Join(",", System.Linq.Enumerable.Select(
			System.Linq.Enumerable.Where(System.AppDomain.CurrentDomain.GetAssemblies(), a =>
				a.GetName().Name == "Keysharp.Components.Scripting.Parser" ||
				a.GetName().Name == "Keysharp.Components.Scripting.Compiler" ||
				a.GetName().Name.StartsWith("Microsoft.CodeAnalysis")), a => a.GetName().Name));
		#EndCSharp

		Check(condition, message) {
			if !condition
				throw Error(message)
		}
		HasMessage(messages, text) {
			for message in messages
				if InStr(message, text)
					return true
			return false
		}
		CheckComponents(expectLocal, request) {
			loaded := CompilationAssemblies()
			if expectLocal {
				Check(InStr(loaded, "Keysharp.Components.Scripting.Compiler") && InStr(loaded, "Keysharp.Components.Scripting.Parser") && InStr(loaded, "Microsoft.CodeAnalysis"), request " did not load local compilation components: " loaded)
			} else {
				Check(loaded == "", request " loaded local compilation components: " loaded)
			}
		}

		Check(CompilationAssemblies() == "", "caller loaded compilation components before the nested compile")
		parentSourceFile := A_LineFile
		parentSourceLine := A_LineNumber
		expectLocal := EnvGet("KEYSHARP_TEST_EXPECT_LOCAL") == "1"
		headless := "#NoTrayIcon`n#ErrorStdOut`n#Warn All, StdOut`n#Warn StdOut`n"
		child := headless '
		(
			#if DAEMON_TEST
				if Module.Import("dynamic-lib").Value() != "dynamic-ok"
					throw Error("source child import failed")
				stdin := FileOpen("*", "r")
				FileAppend(A_ScriptName "|" A_WorkingDir "|" included "|" stdin.ReadLine(), "*")
				FileAppend("stderr-ok", "**")
			#else
				#Error missing compile definition
			#endif
		)'
		info := RunScript(child, Async: true, Name: "ChosenChild", Options: ["--define:DAEMON_TEST", "--include", "injected.ahk"])
		try {
			info.StdIn.WriteLine("stdin-ok")
			info.StdIn.Close()
			deadline := A_TickCount + 20000
			while !info.IsExited && A_TickCount < deadline
				Sleep(10)
			if !info.IsExited {
				info.Kill()
				throw Error("RunScript child did not exit")
			}
			childError := info.StdErr.Read()
			Check(info.ExitCode == 0, "RunScript child failed: " childError)
			Check(info.StdOut.Read() == "ChosenChild|" A_WorkingDir "|include-ok|stdin-ok", "RunScript name, options, working directory or stdin differed")
			Check(childError == "stderr-ok", "RunScript stderr differed")
		} finally {
			if !info.IsExited
				info.Kill()
			info.Close()
		}
		CheckComponents(expectLocal, "RunScript source")

		fileChild := RunScript("file-child.ahk", Name: "IgnoredBuildName")
		Check(fileChild.ExitCode == 0, "file RunScript failed: " fileChild.StdErr.Read())
		Check(fileChild.StdOut.Read() == "file-ok", "file RunScript relative include differed")
		fileChild.Close()
		CheckComponents(expectLocal, "RunScript file")

		result := CompileScript(headless "#Warning compile-warning`nx := 1`n")
		Check(result.IsValid && result.Errors.Length == 0, "valid CompileScript failed")
		Check(HasMessage(result.Warnings, "compile-warning"), "successful compile lost its warning")
		CheckComponents(expectLocal, "CompileScript source")
		result := CompileScript("compile-file.ahk")
		Check(result.IsValid && result.Errors.Length == 0, "file CompileScript identity or relative include differed")
		CheckComponents(expectLocal, "CompileScript file")
		result := CompileScript(headless "x := (`n")
		Check(!result.IsValid && result.Errors.Length > 0, "CompileScript accepted invalid syntax")
		CheckComponents(expectLocal, "CompileScript syntax error")
		result := CompileScript(headless "#Warning failed-compile-warning`n#CSharp`npublic static object Bad() => new MissingDaemonType();`n#EndCSharp`nBad()`n")
		Check(!result.IsValid && HasMessage(result.Errors, "MissingDaemonType"), "CompileScript lost C# errors")
		Check(HasMessage(result.Warnings, "failed-compile-warning"), "failed compile lost its warning")

		CheckComponents(expectLocal, "CompileScript C# error")
		Check(A_LineFile == parentSourceFile && A_LineNumber > parentSourceLine, "nested compilation replaced the parent's source metadata")

		dynamic := Module.Import("dynamic-lib")
		Check(dynamic.Value() == "dynamic-ok", "Module.Import differed")
		Check(Module.Import("./dynamic-lib.ahk") == dynamic, "Module.Import loaded a module twice")
		Check(Module.Import("dynamic-user").Value() == "dynamic-ok-again", "a later import did not share an earlier one")
		CheckComponents(expectLocal, "Module.Import")
		FileAppend("pass", "*")
		""";
}
