using System.IO.Pipes;

namespace Keysharp.Tests;

public class DaemonCompilationTests
{
	[TestCase(false), TestCase(true), Category("Misc"), Category("Internal")]
	public async Task NonresponsiveReplyHasADeadline(bool partialPayload)
	{
		var name = "ks-deadline-" + Guid.NewGuid().ToString("N");
		// An absolute socket path avoids the long macOS temporary directory used for relative pipe names.
		if (!OperatingSystem.IsWindows()) name = Path.Combine("/tmp", name);
		using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
		using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
		var accepting = server.WaitForConnectionAsync();
		await client.ConnectAsync(5000);
		await accepting;
		var sending = partialPayload ? server.WriteAsync(new byte[] { 16, 0, 0, 0, 1 }, 0, 5) : Task.CompletedTask;
		using var deadline = new CancellationTokenSource(100);
		using var stream = new CompileDaemonClient.RequestStream(client, deadline.Token);
		using var reader = new BinaryReader(stream);
		if (partialPayload) Assert.Catch<OperationCanceledException>(() => CompiledUnitFormat.ReadBytes(reader, 16));
		else Assert.Catch<OperationCanceledException>(() => reader.ReadByte());
		await sending.WaitAsync(TimeSpan.FromSeconds(5));
	}

	[Test, Category("Misc"), Category("Internal")]
	public void DaemonIdentityIncludesItsCacheFolder()
	{
		var first = Path.Combine(Path.GetTempPath(), "keysharp-daemon-cache", "first");
		var second = Path.Combine(Path.GetTempPath(), "keysharp-daemon-cache", "second");
		Assert.That(CompileDaemonProtocol.UserKeyFor(first), Is.Not.EqualTo(CompileDaemonProtocol.UserKeyFor(second)));
		Assert.That(CompileDaemonProtocol.UserKey, Is.EqualTo(CompileDaemonProtocol.UserKeyFor(CacheFolder.Root)));
#if WINDOWS
		Assert.That(CompileDaemonProtocol.UserKeyFor(first.ToLowerInvariant() + Path.DirectorySeparatorChar),
			Is.EqualTo(CompileDaemonProtocol.UserKeyFor(Path.Combine(first, "..", "first"))), "equivalent Windows cache paths name the same daemon");
#endif
	}

	[TestCase(-1), TestCase(65537), TestCase(int.MaxValue), Category("Misc"), Category("Internal")]
	public void StringArraysRejectInvalidCounts(int count)
	{
		using var stream = new MemoryStream(BitConverter.GetBytes(count));
		using var reader = new BinaryReader(stream);
		Assert.Throws<InvalidDataException>(() => CompileDaemonProtocol.ReadStrings(reader));
	}

	[TestCase(-1), TestCase(int.MaxValue), Category("Misc"), Category("Internal")]
	public void ArtifactRepliesRejectInvalidComponentCounts(int count)
	{
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(1);
			writer.Write((byte)0);
			writer.Write(false);
			writer.Write(count);
		}
		stream.Position = 0;
		using var reader = new BinaryReader(stream);
		Assert.Throws<InvalidDataException>(() => CompileDaemonProtocol.ReadArtifact(reader));
	}

	// Imports carry the original program graph, including the interfaces needed to bind without its source.
	[Test, Category("Misc"), Category("Internal")]
	public void ImportRequestRoundTrip()
	{
		var compiled = new Keysharp.Components.Scripting.Compiler.CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = Directives + "Value() => 1\n#Module AHK\nProtocolValue() => 2\n",
			CompilationName = "import_protocol_host",
			Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(compiled.Success, Is.True, compiled.ErrorText);
		var host = compiled.CompiledGraph;
		var ahk = host.Instances.SelectMany((instance, index) => host.GetUnit(instance.CodeId).Descriptor.Modules
			.Where(module => module.Name == "AHK")
			.Select(module => new GraphModuleReference(index, module.Address.ModuleSlot))).Single();
		var request = new ScriptCompileRequest
		{
			IncludeDirectory = "scripts",
			Defines = ["IMPORTING"],
			DebugInstrumentation = true,
			RefreshStore = true,
			Import = new()
			{
				ModuleName = "Lib:Inner",
				Importer = "importer.ahk",
				ScriptPath = "app.ahk",
				Ahk = ahk,
				Caller = host.Schedule.Entry,
				Host = host,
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
		Assert.That((read.DebugInstrumentation, read.RefreshStore, read.AllowPackageRestore), Is.EqualTo((true, true, true)));
		// A daemon leaves package restoration to its caller.
		stream.Position = 0;
		Assert.That(CompileDaemonProtocol.ReadRequest(reader, "runtime", leavesRestoreToCaller: true).AllowPackageRestore, Is.False);
		var import = read.Import;
		Assert.That((import.ModuleName, import.Importer, import.ScriptPath), Is.EqualTo(("Lib:Inner", "importer.ahk", "app.ahk")));
		Assert.That(import.Host.Units.Select(unit => unit.Descriptor.CodeId), Is.EqualTo(host.Units.Select(unit => unit.Descriptor.CodeId)));
		Assert.That(import.Host.Schedule.Entry, Is.EqualTo(host.Schedule.Entry));
		Assert.That(import.Caller, Is.EqualTo(host.Schedule.Entry));
		Assert.That(import.Host.Units.All(unit => unit.Descriptor.Modules.All(module => !module.Names.IsDefault)), Is.True);
		Assert.That((import.Ahk.InstanceIndex, import.Ahk.ModuleSlot), Is.EqualTo((ahk.InstanceIndex, ahk.ModuleSlot)));
	}

	[Test, Category("Misc"), Category("Internal")]
	public void ConcurrentColdLaunches()
	{
		if (!CompileDaemonClient.IsPermitted) Assert.Ignore("A process above medium integrity has no compile daemon.");
		var launcherName = OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp";
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, launcherName))) Assert.Ignore("Keysharp launcher is not built.");
		var directory = OperatingSystem.IsWindows() ? Directory.CreateTempSubdirectory("ks-daemon-race-").FullName
			: Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp", "ks-daemon-race-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var installation = Path.Combine(directory, "host");
		var runtime = Path.Combine(directory, "runtime");
		var launcher = Path.Combine(installation, launcherName);
		var clients = new List<Process>();
		var kept = new HashSet<string>();
		Process daemon = null;
		try
		{
			CopyInstallation(installation);
			CreatePrivateDirectory(runtime);
			var nonce = Guid.NewGuid().ToString("N");
			string owner = null, lockFile = null;
			for (var pass = 0; pass < 2; pass++)
			{
				var batch = new List<(Process Process, Task<string> Output, Task<string> Error, string Expected)>();
				for (var index = 0; index < 4; index++)
				{
					var script = Path.Combine(directory, $"client{index}.ahk");
					var expected = $"{nonce}-{pass}-{index}";
					File.WriteAllText(script, Directives + "#SingleInstance Off\n" + """
						#CSharp
						public static object DaemonOnly() => System.Linq.Enumerable.Any(System.AppDomain.CurrentDomain.GetAssemblies(),
						    assembly => assembly.GetName().Name is "Keysharp.Components.Scripting.Parser" or "Keysharp.Components.Scripting.Compiler"
						        || assembly.GetName().Name.StartsWith("Microsoft.CodeAnalysis"))
						    ? throw new System.InvalidOperationException("local compiler fallback") : 1L;
						#EndCSharp
						""" + (pass == 1 ? "\nDaemonOnly()\n" : "\n") + $"FileAppend(\"{expected}\", \"*\")\n");
					var start = StartInfo(launcher, directory, "1", false, "--errorstdout", script);
					start.Environment[Runner.UnitReuseReportVariable] = "1";
					start.Environment["KEYSHARP_DAEMON_IDLE_TIMEOUT"] = "120";
					var client = Process.Start(start);
					clients.Add(client);
					batch.Add((client, client.StandardOutput.ReadToEndAsync(), client.StandardError.ReadToEndAsync(), expected));
					kept.Add(LaunchRecord.KeyOf(script, $"client{index}", [], 0, null));
				}
				foreach (var (process, output, error, expected) in batch)
				{
					TestProcess.WaitForExit(process, (int)CompileDaemonProtocol.RequestDeadline.TotalMilliseconds + 30000, output, error);
					Assert.That((process.ExitCode, output.Result), Is.EqualTo((0, expected)), error.Result);
					var report = UnitReuseReport.FromJson(error.Result.Split('\n')
						.Single(line => line.StartsWith(Runner.UnitReuseReportPrefix, StringComparison.Ordinal))[Runner.UnitReuseReportPrefix.Length..]);
					foreach (var image in report.Images) kept.Add(image.Key);
				}
				if (pass == 0)
				{
					lockFile = Directory.GetFiles(runtime, "keysharp-compile-server-*.lock", SearchOption.AllDirectories).Single();
					owner = File.ReadAllText(lockFile);
					daemon = VerifiedDaemon(owner, launcher);
					var ping = Run(launcher, directory, "1", false, "--daemon", "ping", Path.Combine(directory, "client0.ahk"));
					Assert.That(ping.ExitCode, Is.Zero, ping.Output + ping.Error);
				}
				Assert.That(daemon.HasExited, Is.False);
				Assert.That(File.ReadAllText(lockFile), Is.EqualTo(owner), "concurrent clients keep the same verified owner");
			}
			var stop = Run(launcher, directory, "1", false, "--daemon", "stop");
			Assert.That(stop.ExitCode, Is.Zero, stop.Output + stop.Error);
			Assert.That(daemon.WaitForExit(10000), Is.True, "the daemon was not stopped");
			// A daemon that lost the race exits by itself.
			bool IsOwned(Process process)
			{
				using (process)
					try { return string.Equals(process.MainModule?.FileName, launcher, StringComparison.OrdinalIgnoreCase); }
					catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
			}
			Assert.That(SpinWait.SpinUntil(() => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(launcherName)).Count(IsOwned) == 0, 10000), Is.True,
				"a launcher or daemon of the fixture remains");
		}
		finally
		{
			foreach (var client in clients) { TestProcess.Stop(client); client.Dispose(); }
			StopRecordedDaemon(launcher, directory);
			if (daemon != null) { TestProcess.Stop(daemon); daemon.Dispose(); }
			foreach (var key in kept.Where(CompiledUnitFormat.IsCodeId)) File.Delete(Path.Combine(ChildProcessEnvironment.CacheRoot, "compiled", key));
		}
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
			var standardLibrary = Path.Combine(installation, "Lib");
			Directory.CreateDirectory(Path.Combine(standardLibrary, "Nested"));
			File.WriteAllText(Path.Combine(standardLibrary, "DaemonStdRoot.ahk"), Directives + "#Import \"Nested/DaemonStdNested.ahk\" as Nested\nValue() => Nested.Value()\n");
			File.WriteAllText(Path.Combine(standardLibrary, "Nested", "DaemonStdNested.ahk"), Directives
				+ "#Import \"DaemonStdLeaf\" as Leaf\n#Include <DaemonStdInclude>\n#Include %a_ahkpath%.inc\nValue() => Leaf.Value() '-' IncludedValue() '-' CallerPathValue()\n");
			File.WriteAllText(launcher + ".inc", "CallerPathValue() => 'caller-path'\n");
			File.WriteAllText(Path.Combine(standardLibrary, "DaemonStdLeaf.ahk"), Directives + "Value() => 'standard'\n");
			var standardInclude = Path.Combine(standardLibrary, "DaemonStdInclude.ahk");
			File.WriteAllText(standardInclude, "IncludedValue() => 'include'\n");
			var standardHost = Path.Combine(directory, "standard-host.ahk");
			File.WriteAllText(standardHost, Directives + "#Import \"DaemonStdRoot\" as Std\nFileAppend(Std.Value(), '*')\n");
			var compile = Run(launcher, directory, "0", true, "--errorstdout", "--compile", "--without-compiler", parent);
			Assert.That(compile.ExitCode, Is.Zero, compile.Error);
			var assembly = Path.ChangeExtension(parent, ".cks");
			Assert.That(File.Exists(assembly), Is.True, compile.Output + compile.Error);
			var sealedLibrary = Path.Combine(directory, "sealed-lib.ahk");
			File.WriteAllText(Path.Combine(directory, "scope-dependency.ahk"), Directives
				+ "#Startup FileAppend('D', A_ScriptDir '/scope-startup.txt')\nFileAppend('d', A_ScriptDir '/scope-startup.txt')\n"
				+ "Count := 0\nBump() {\nglobal Count\nreturn ++Count\n}\nclass Box {\n}\n");
			File.WriteAllText(sealedLibrary, Directives + "#Import \"scope-dependency.ahk\" as Dependency\n"
				+ "#Startup FileAppend('L', A_ScriptDir '/scope-startup.txt')\nFileAppend('l', A_ScriptDir '/scope-startup.txt')\n"
				+ "Value() => 'sealed-ok'\nStaticDependency() => Dependency\nDynamicDependency() => Module.Import(\"scope-dependency.ahk\")\n"
				+ "LoadPlugin() => Module.Import(\"scope-plugin.ahk\")\n");
			var sealedCompile = Run(launcher, directory, "0", true, "--errorstdout", "--compile", sealedLibrary);
			Assert.That(sealedCompile.ExitCode, Is.Zero, sealedCompile.Output + sealedCompile.Error);
			File.Copy(Path.ChangeExtension(sealedLibrary, ".cks"), Path.Combine(directory, "sealed-copy.cks"));
			File.WriteAllText(Path.Combine(directory, "scope-plugin.ahk"), Directives + "#Import \"scope-dependency.ahk\" as Dependency\n"
				+ "#Startup FileAppend('P', A_ScriptDir '/scope-startup.txt')\nFileAppend('p', A_ScriptDir '/scope-startup.txt')\n"
				+ "StaticDependency() => Dependency\nDynamicDependency() => Module.Import(\"scope-dependency.ahk\")\nLoadNext() => Module.Import(\"scope-next.ahk\")\n");
			File.WriteAllText(Path.Combine(directory, "scope-next.ahk"), Directives + "#Import \"scope-dependency.ahk\"\n"
				+ "#Startup FileAppend('N', A_ScriptDir '/scope-startup.txt')\nFileAppend('n', A_ScriptDir '/scope-startup.txt')\n"
				+ "StaticDependency() {\n#Import \"scope-dependency.ahk\" as Dependency\nreturn Dependency\n}\nDynamicDependency() => Module.Import(\"scope-dependency.ahk\")\n");
			var sealedHost = Path.Combine(directory, "sealed-host.ahk");
			File.WriteAllText(sealedHost, Directives + "#Import \"sealed-lib\" { Value }\nFileAppend(Value(), '*')\n");

			// Hosting the daemon with dotnet exercises payload lookup independently of the host executable's directory.
			daemon = Process.Start(StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", directory, "1", false,
				Path.Combine(installation, "Keysharp.dll"), "--daemon"));
			_ = daemon.StandardOutput.ReadToEndAsync();
			var daemonError = daemon.StandardError.ReadToEndAsync();
			var ready = WaitForDaemon(daemon, launcher, directory, Path.Combine(directory, "compile-file.ahk"));
			Assert.That(ready.ExitCode, Is.Zero, ready.Output + ready.Error + (daemonError.IsCompletedSuccessfully ? daemonError.Result : ""));
			Assert.That(daemon.HasExited, Is.False, "The isolated daemon exited during startup.");
			var ownerFile = Path.Combine(OperatingSystem.IsWindows() ? Path.Combine(directory, "runtime") : Path.Combine(directory, "runtime", "keysharp"),
				$"keysharp-compile-server-{ChildUserKey}.lock");
			var owner = File.ReadAllText(ownerFile);
			var otherHome = Path.Combine(directory, "other-cache");
			CreatePrivateDirectory(otherHome);
			if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Path.Combine(otherHome, "AppData", "Local"));
			var otherCache = StartInfo(launcher, directory, "1", false, "--daemon", "ping", Path.Combine(directory, "compile-file.ahk"));
			otherCache.Environment[OperatingSystem.IsWindows() ? "USERPROFILE" : OperatingSystem.IsMacOS() ? "HOME" : "XDG_CACHE_HOME"] = otherHome;
			var isolated = RunBytes(otherCache);
			Assert.That(isolated.ExitCode, Is.Not.Zero, "a client with another cache must not use this daemon");
			var sameCache = Run(launcher, directory, "1", false, "--daemon", "ping", Path.Combine(directory, "compile-file.ahk"));
			Assert.That(sameCache.ExitCode, Is.Zero, sameCache.Error);
			Assert.That(File.ReadAllText(ownerFile), Is.EqualTo(owner), "the original cache keeps its daemon");
			var probe = Path.Combine(directory, "debug-probe.ahk");
			File.WriteAllText(probe, Directives + """
				#CSharp
				public static object DebugShape() => System.Reflection.MethodBase.GetCurrentMethod().DeclaringType
					.GetNestedType("KS_Checkpoints", System.Reflection.BindingFlags.NonPublic) != null
					&& !System.Linq.Enumerable.Any(System.AppDomain.CurrentDomain.GetAssemblies(),
						assembly => assembly.GetName().Name == "Keysharp.Components.Scripting.Compiler") ? "debug-pass" : "debug-fail";
				public static object ReplyRouting()
				{
				    var client = typeof(Keysharp.Runtime.Script).Assembly.GetType("Keysharp.Internals.Scripting.CompileDaemonClient");
				    var flags = System.Reflection.BindingFlags.NonPublic;
				    var compile = client.GetMethod("TryCompile", flags | System.Reflection.BindingFlags.Static, null,
				        new[] { typeof(Keysharp.Components.Scripting.ScriptCompileRequest), typeof(int) }, null);
				    foreach (var expected in new[] { false, true })
				    {
				        var request = new Keysharp.Components.Scripting.ScriptCompileRequest
				        {
				            SourceText = (expected ? "#ErrorStdOut\n" : "") + "#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\nx := 1\n",
				            CompilationName = "reply-routing",
				        };
				        var reply = compile.Invoke(null, new object[] { request, 1000 });
				        if (reply == null) return "reply-fail";
				        var type = reply.GetType();
				        if (type.GetProperty("Status", flags | System.Reflection.BindingFlags.Instance).GetValue(reply).ToString() != "Compiled"
				            || (bool)type.GetProperty("ErrorStdOut", flags | System.Reflection.BindingFlags.Instance).GetValue(reply) != expected)
				            return "reply-fail";
				    }
				    return "reply-pass";
				}
				#EndCSharp
				FileAppend(DebugShape() "|" ReplyRouting(), "*")
				""");
			var closed = new TcpListener(IPAddress.Loopback, 0);
			closed.Start();
			var port = ((IPEndPoint)closed.LocalEndpoint).Port;
			closed.Stop();
			var debug = Run(launcher, directory, "1", false, "--errorstdout", "--debug=127.0.0.1:" + port, probe);
			Assert.That(debug.ExitCode, Is.Zero, debug.Error);
			Assert.That(debug.Output, Is.EqualTo("debug-pass|reply-pass"),
				"the daemon must add checkpoints and return the source's error routing while the launcher remains lean: " + debug.Error);

			// A ping compiles the source import through the daemon.
			var sealedPing = Run(launcher, directory, "1", false, "--daemon", "ping", sealedHost);
			Assert.That(sealedPing.ExitCode, Is.Zero, sealedPing.Output + sealedPing.Error);
			var sealedRun = Run(launcher, directory, "1", false, "--errorstdout", sealedHost);
			Assert.That(sealedRun.Output.Trim(), Is.EqualTo("sealed-ok"), sealedRun.Error);
			for (var run = 0; run < 4; run++)
			{
				if (run == 2) File.AppendAllText(standardInclude, "; changed compile input\n");
				var standard = Run(launcher, directory, "1", false, "--errorstdout", standardHost);
				Assert.That(standard.ExitCode, Is.Zero, standard.Output + standard.Error);
				Assert.That(standard.Output.Trim(), Is.EqualTo("standard-include-caller-path"), standard.Error);
			}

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
						TestProcess.Stop(daemon);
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
			// A lower-integrity pipe refuses requests; source launches may still use the daemon's earlier launch record.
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
#endif
			TestProcess.Stop(daemon);
			Assert.That(daemonError.Wait(5000), Is.True, "Daemon diagnostics did not close.");
			int Served(string script) => daemonError.Result.Split($"compiled '{script}'").Length - 1;
			Assert.That(Served(standardHost), Is.EqualTo(2), "each unchanged apphost launch must reuse the daemon's record; an edited nested include invalidates it");
			foreach (var chain in new[] { "chain.ahk", "chain-import.ahk" })
				Assert.That(Served(Path.Combine(directory, chain)), Is.EqualTo(1), chain + " was not compiled by the daemon");
#if WINDOWS
			Assert.That(Served(sealedHost), Is.EqualTo(1), "the ping records a launch the apphost reuses, and the lowered pipe accepts no requests");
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
					TestProcess.Stop(daemon);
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
	public void CompiledHostDirectivePathsMatchDaemon()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		if (!File.Exists(TestProcess.Launcher)) Assert.Ignore("Keysharp launcher is not built.");
		var directory = Path.Combine(Path.GetFullPath(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp"),
			"ks-daemon-mode-" + Guid.NewGuid().ToString("N")[..8]);
		CreatePrivateDirectory(directory);
		using var cleanup = new TestDirectory(directory);
		var installation = Path.Combine(directory, "host");
		CopyInstallation(installation);
		CreatePrivateDirectory(Path.Combine(directory, "runtime"));
		var launcher = Path.Combine(installation, Path.GetFileName(TestProcess.Launcher));
		var plugin = Path.Combine(directory, "plugin.ahk");
		File.WriteAllText(plugin, Directives + "#Include %A_IsCompiled%/helper.ahk\n");
		foreach (var mode in new[] { bool.TrueString, bool.FalseString })
		{
			Directory.CreateDirectory(Path.Combine(directory, mode));
			File.WriteAllText(Path.Combine(directory, mode, "helper.ahk"), $"Value() => '{mode}'\n");
		}
		var main = Path.Combine(directory, "main.ahk");
		File.WriteAllText(main, Directives + "#SingleInstance Off\n#App { ConsoleApp: true }\n" + $$"""
			#CSharp
			public static object CompilerLocation() => System.Linq.Enumerable.Any(System.AppDomain.CurrentDomain.GetAssemblies(),
			    assembly => assembly.GetName().Name == "Keysharp.Components.Scripting.Compiler") ? "local" : "remote";
			#EndCSharp
			value := Module.Import("{{plugin.Replace('\\', '/')}}").Value()
			FileAppend((A_IsCompiled ? "compiled|" : "source|") value "|" CompilerLocation(), "*")
			""");
		var artifact = Path.Combine(installation, "compiled-host.dll");
		var built = Run(launcher, directory, "0", true, "--errorstdout", "--compile", "--dest", artifact, main);
		Assert.That(built.ExitCode, Is.Zero, built.Output + built.Error);
		var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
		string[] hostArguments = ["exec", "--runtimeconfig", Path.Combine(installation, "Keysharp.runtimeconfig.json"),
			"--depsfile", Path.Combine(installation, "Keysharp.deps.json"), artifact];
		var local = Run(dotnet, directory, "0", true, hostArguments);
		Assert.That(local.ExitCode, Is.Zero, local.Output + local.Error);
		Assert.That(local.Output, Is.EqualTo("compiled|True|local"), local.Error);
		using var daemon = Process.Start(StartInfo(dotnet, directory, "1", false, Path.Combine(installation, "Keysharp.dll"), "--daemon"));
		_ = daemon.StandardOutput.ReadToEndAsync();
		var daemonError = daemon.StandardError.ReadToEndAsync();
		try
		{
			var ready = WaitForDaemon(daemon, launcher, directory, main);
			Assert.That(ready.ExitCode, Is.Zero, ready.Output + ready.Error);
			var remote = Run(dotnet, directory, "1", false, hostArguments);
			Assert.That(remote.ExitCode, Is.Zero, remote.Output + remote.Error);
			Assert.That(remote.Output, Is.EqualTo("compiled|True|remote"), remote.Error);
			var source = Run(launcher, directory, "1", false, "--errorstdout", main);
			Assert.That(source.ExitCode, Is.Zero, source.Output + source.Error);
			Assert.That(source.Output, Is.EqualTo("source|False|remote"), source.Error);
		}
		finally { TestProcess.Stop(daemon); }
		Assert.That(daemonError.Wait(5000), Is.True, "Daemon diagnostics did not close.");
		Assert.That(daemonError.Result, Does.Contain("compiled 'runtime import'"));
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
			var prime = WaitForDaemon(daemon, launcher, directory, main);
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
				// A program's files are its one unit.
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
			var payload = CompiledArtifactReader.Read(File.ReadAllBytes(artifact), artifact, name => name == resourceName);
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
			Assert.That(CompiledArtifactReader.Read(stdout.Output, "stdout"), Is.Not.Null,
				"stdout must contain only the complete artifact, with diagnostics on stderr.");
			var rejected = Compile("--compile", "--with-compiler", "--dest", "*", main);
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

			TestProcess.Stop(daemon);
			Directory.Move(source, Path.Combine(directory, "source-unavailable"));
			var run = Run(launcher, directory, "0", false, "--errorstdout", artifact);
			Assert.That(run.ExitCode, Is.Zero, run.Error);
			Assert.That(run.Output.Trim(), Is.EqualTo("library-ok:payload-one"), run.Error);

		}
		finally
		{
			if (daemon != null) { TestProcess.Stop(daemon); daemon.Dispose(); }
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

			string LockFile(string root) => Path.Combine(root, "runtime", $"keysharp-compile-server-{ChildUserKey}.lock");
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
				TestProcess.Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	// A run's merged image is kept for unchanged runs, with a daemon, after its restart and without one, and the same input
	// merges to the same bytes in separate processes. A damaged entry is a miss, which a run replaces. The
	// entries are in the store every process of the test run shares, which is the user's on macOS or above medium integrity,
	// so the script is content no run has had, and the test removes what was kept.
	[Test, Category("Misc")]
	public void MergedImageIsKeptForUnchangedRuns()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp.exe")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("keysharp-merged-kept-").FullName;
		var store = Path.Combine(ChildProcessEnvironment.CacheRoot, "compiled");
		var kept = new HashSet<string>();
		Process daemon = null;
		Task<string> daemonError = null;
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			Directory.CreateDirectory(Path.Combine(directory, "runtime"));
			var launcher = Path.Combine(installation, "Keysharp.exe");
			var nonce = Guid.NewGuid().ToString("N");
			// The content of every unit cleanup deletes is unique to this fixture.
			File.WriteAllText(Path.Combine(directory, "a.ahk"), $"A() => \"{nonce}\"\n");
			File.WriteAllText(Path.Combine(directory, "b.ahk"), $"B() => 2\n__FixtureNonce := \"{nonce}\"\n");
			File.WriteAllText(Path.Combine(directory, "c.ahk"), $"C() => 4\n__FixtureNonce := \"{nonce}\"\n");
			var main = Path.Combine(directory, "main.ahk");
			File.WriteAllText(main, Directives + "#Import \"a.ahk\" {A}\n#Import \"b.ahk\" {B}\n#Import \"c.ahk\" {C}\nFileAppend(A() B() C(), '*')\n" + $"__FixtureNonce := \"{nonce}\"\n");
			var expected = nonce + "24";
			string[] mergedFiles = ["a.ahk", "b.ahk", "c.ahk"];
			// An unchanged launch without a daemon takes its launch record, which a step that tests the daemon removes.
			var record = LaunchRecord.KeyOf(main, "main", [], 0, null);
			_ = kept.Add(record);
			string launchedFrom = null;
			var frontendFilesReused = 0;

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
				Assert.That(report.Instances.Where(instance => merged.Instances.Contains(instance.InstanceIndex))
					.SelectMany(instance => instance.Files).Select(Path.GetFileName), Is.EquivalentTo(mergedFiles));
				Assert.That(merged.Instances, Does.Not.Contain(report.Instances.Single(instance => instance.IsEntryInstance).InstanceIndex));
				_ = kept.Add(merged.CodeId);
				foreach (var image in report.Images) _ = kept.Add(image.Key);
				Assert.That(report.Instances.All(instance => instance.Lowered == instance.Emitted && instance.Lowered != instance.Reused), Is.True, line);
				lowered.Clear();
				lowered.AddRange(report.Instances.Where(instance => instance.Lowered).Select(instance => Path.GetFileName(instance.Files.Single())).Order());
				launchedFrom = report.LaunchRecord;
				frontendFilesReused = report.FrontendFilesReused;
				return (merged.Status, merged.CodeId);
			}
			void StartDaemon()
			{
				daemon = Process.Start(StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", directory, "1", false,
					Path.Combine(installation, "Keysharp.dll"), "--daemon"));
				_ = daemon.StandardOutput.ReadToEndAsync();
				daemonError = daemon.StandardError.ReadToEndAsync();
				var ready = WaitForDaemon(daemon, launcher, directory, main);
				Assert.That(ready.ExitCode, Is.Zero, ready.Output + ready.Error + (daemonError.IsCompletedSuccessfully ? daemonError.Result : ""));
				Assert.That(daemon.HasExited, Is.False, "the daemon started");
			}

			var (status, key) = Launch("0");
			Assert.That(status, Is.EqualTo("merge"));
			Assert.That(lowered, Is.EqualTo(new[] { "a.ahk", "b.ahk", "c.ahk", "main.ahk" }), "a first run compiles every unit");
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

			StartDaemon();
			File.Delete(Path.Combine(store, record));
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "a daemon finds the entry");
			Assert.That(lowered, Is.Empty, "a new daemon takes every unit from the disk store");
			File.AppendAllText(main, "\nExtra := 1\n");
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "a main-script edit keeps the library merge");
			Assert.That(lowered, Is.EqualTo(new[] { "main.ahk" }), "a main-script edit compiles only that script");
			Assert.That(frontendFilesReused, Is.EqualTo(3), "a main-script edit reuses every library frontend");
			// Content no run has had, as the store would otherwise hold its unit, which a compile does not keep apart.
			File.WriteAllText(Path.Combine(directory, "b.ahk"), $"B() => 3\n__FixtureNonce := \"{nonce}\"\n");
			expected = nonce + "34";
			// The edited file stays out of the merged image, whose next edit then keeps the merged image of the rest.
			mergedFiles = ["a.ahk", "c.ahk"];
			Assert.That(Launch("1").Status, Is.EqualTo("merge"), "an edit merges the rest again");
			Assert.That(lowered, Is.EqualTo(new[] { "b.ahk" }), "an edit compiles its own file");
			// Without its record an unchanged run is the daemon's to serve.
			File.Delete(Path.Combine(store, record));
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "an unchanged run with a daemon");
			Assert.That(lowered, Is.Empty);
			TestProcess.Stop(daemon);
			Assert.That(daemonError.Wait(5000), Is.True, "daemon diagnostics did not close");
			Assert.That(daemonError.Result.Split($"compiled '{main}'").Length - 1, Is.EqualTo(5),
				"the daemon served the ping, record miss, main edit, library edit and unchanged run");
			daemon.Dispose();
			daemon = null;
			StartDaemon();
			File.Delete(Path.Combine(store, record));
			Assert.That(Launch("1").Status, Is.EqualTo("kept"), "after the daemon's restart");
			Assert.That(lowered, Is.Empty, "after the daemon's restart");
			TestProcess.Stop(daemon);
			Assert.That(daemonError.Wait(5000), Is.True, "daemon diagnostics did not close");
			Assert.That(daemonError.Result.Split($"compiled '{main}'").Length - 1, Is.EqualTo(2), "the restarted daemon served its ping and the run");
			daemon.Dispose();
			daemon = null;
			Assert.That(Launch("0").Status, Is.EqualTo("kept"), "without the daemon");
			Assert.That(lowered, Is.Empty, "without the daemon");
			// Back at the content before the edit: unchanged means still kept, whatever came in between.
			File.WriteAllText(Path.Combine(directory, "b.ahk"), $"B() => 2\n__FixtureNonce := \"{nonce}\"\n");
			expected = nonce + "24";
			_ = Launch("0");
			Assert.That(lowered, Is.Empty, "older content");
		}
		finally
		{
			if (daemon != null)
			{
				TestProcess.Stop(daemon);
				daemon.Dispose();
			}
			foreach (var key in kept.Where(key => key?.Length == 64))
				File.Delete(Path.Combine(store, key));
			Directory.Delete(directory, true);
		}
	}

	// A daemon the launcher starts holds no handle the launcher was given: whoever reads a pipe whose write end the launcher
	// inherited sees its end when the launcher exits, while the daemon runs on.
	[Test, Category("Misc"), Category("Internal")]
	public void SpawnedDaemonInheritsNoHandles()
	{
		if (!CompileDaemonClient.IsPermitted)
			Assert.Ignore("A process above medium integrity has no compile daemon.");
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Keysharp.exe")))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("keysharp-spawn-handles-").FullName;
		using var cleanup = new TestDirectory(directory);
		var main = Path.Combine(directory, "main.ahk");
		var installation = Path.Combine(directory, "host");
		var launcher = Path.Combine(installation, "Keysharp.exe");
		Process daemon = null;
		try
		{
			CopyInstallation(installation);
			var runtime = Path.Combine(directory, "runtime");
			Directory.CreateDirectory(runtime);
			File.WriteAllText(main, Directives + "FileAppend('spawned', '*')\n");
			using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
			var start = StartInfo(launcher, directory, "1", false, "--errorstdout", main);
			start.Environment["KEYSHARP_DAEMON_IDLE_TIMEOUT"] = "120";
			var (exitCode, output, error) = RunBytes(start);
			pipe.DisposeLocalCopyOfClientHandle();
			Assert.That((exitCode, Encoding.UTF8.GetString(output)), Is.EqualTo((0, "spawned")), error);
			var owner = File.ReadAllText(Path.Combine(runtime, $"keysharp-compile-server-{ChildUserKey}.lock"));
			daemon = VerifiedDaemon(owner, launcher);
			var read = Task.Run(() => pipe.Read(new byte[1], 0, 1));
			Assert.That(read.Wait(10000), Is.True, "the daemon holds the launcher's pipe");
			Assert.That((read.Result, daemon.HasExited), Is.EqualTo((0, false)));
		}
		finally
		{
			StopRecordedDaemon(launcher, directory);
			if (daemon != null)
			{
				TestProcess.Stop(daemon);
				daemon.Dispose();
			}
			File.Delete(Path.Combine(ChildProcessEnvironment.CacheRoot, "compiled", LaunchRecord.KeyOf(main, "main", [], 0, null)));
		}
	}
#endif

	[TestCase("png"), TestCase("ico"), Category("Misc")]
	public void TrayIconLaunch(string extension)
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");
		if (!File.Exists(launcher)) Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("ks-tray-launch-").FullName;
		using var cleanup = new TestDirectory(directory);
		CreatePrivateDirectory(Path.Combine(directory, "runtime"));
		var kept = new HashSet<string>();
		var store = Path.Combine(ChildProcessEnvironment.CacheRoot, "compiled");
		try
		{
			File.Copy(Path.Combine(TestRunner.FindRepositoryRoot(AppContext.BaseDirectory), "assets", "Keysharp." + extension), Path.Combine(directory, "tray." + extension));
			var main = Path.Combine(directory, "main.ahk");
			File.WriteAllText(main, Directives + $"#TrayIcon \"tray.{extension}\"\nx := \"{Guid.NewGuid():N}\"\n");
			var key = LaunchRecord.KeyOf(main, "main", [], 0, null);
			kept.Add(key);
			for (var launch = 0; launch < 2; launch++)
			{
				var start = StartInfo(launcher, directory, "0", true, "--errorstdout", "--validate", main);
				start.Environment[Runner.UnitReuseReportVariable] = "1";
				var (exit, _, error) = RunBytes(start);
				Assert.That(exit, Is.Zero, error);
				var line = error.Split('\n').Single(text => text.StartsWith(Runner.UnitReuseReportPrefix, StringComparison.Ordinal));
				var report = UnitReuseReport.FromJson(line[Runner.UnitReuseReportPrefix.Length..].Trim());
				foreach (var image in report.Images) kept.Add(image.Key);
				foreach (var merged in report.Merged) kept.Add(merged.CodeId);
				Assert.That(report.LaunchRecord, Is.EqualTo(launch == 0 ? null : key));
			}
		}
		finally
		{
			foreach (var key in kept) File.Delete(Path.Combine(store, key));
		}
	}

	// An unchanged launch takes its program from its launch record with nothing compiled, also for --validate,
	// and repeats the compile's warnings; Module.Import in it compiles as in a run the daemon compiled. --compile neither
	// uses nor replaces the record, and an edit compiles again. The entries are in the store the run's processes share,
	// so the test removes what it kept.
	[Test, Category("Misc")]
	public void UnchangedLaunchesTakeTheirLaunchRecord()
	{
		var launcherName = OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp";
		if (!File.Exists(Path.Combine(AppContext.BaseDirectory, launcherName)))
			Assert.Ignore("Keysharp launcher is not built.");
		var directory = Directory.CreateTempSubdirectory("keysharp-launch-record-").FullName;
		var store = Path.Combine(ChildProcessEnvironment.CacheRoot, "compiled");
		var kept = new HashSet<string>();
		try
		{
			var installation = Path.Combine(directory, "host");
			CopyInstallation(installation);
			CreatePrivateDirectory(Path.Combine(directory, "runtime"));
			var launcher = Path.Combine(installation, launcherName);
			var nonce = Guid.NewGuid().ToString("N");
			static string Library(string value) => $"Value() => \"{value}\"\nclass Base {{\nDouble(x) => x * 2\n}}\n";
			File.WriteAllText(Path.Combine(directory, "lib.ahk"), Library(nonce));
			File.WriteAllText(Path.Combine(directory, "dynamic.ahk"), "#Import \"lib\" { Base }\nclass Derived extends Base {\n}\nTwice(x) => Derived().Double(x)\n");
			var main = Path.Combine(directory, "main.ahk");
			File.WriteAllText(main, Directives + "#Warning launch-warning\n#Import \"lib\" { Value }\nloader := Module\nFileAppend(Value() loader.Import(\"dynamic\").Twice(21), '*')\n" + $"__FixtureNonce := \"{nonce}\"\n");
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

			File.WriteAllText(Path.Combine(directory, "lib.ahk"), Library(nonce + "-edited"));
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
			var lockFile = Path.Combine(folder, $"keysharp-compile-server-{ChildUserKey}.lock");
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
				TestProcess.Stop(process);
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
			var lockFile = Path.Combine(DaemonFolder(directory), $"keysharp-compile-server-{ChildUserKey}.lock");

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
			File.WriteAllText(script, Directives + "x := 1\n");
			var launcher = Path.Combine(installation, "Keysharp");
			var ping = WaitForDaemon(second, launcher, directory, script);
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
				TestProcess.Stop(process);
				process.Dispose();
			}
			Directory.Delete(directory, true);
		}
	}

	// A folder that everyone can write, as /tmp, holds nothing of the daemon's: neither this user's own file moved to the lock
	// file's name nor a link at the socket's name counts there.
	[Test, Category("Misc"), Category("Curated")]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public async Task SharedFolderNamesNothing()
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
			var sharedRecord = Path.Combine(runtime, $"keysharp-compile-server-{ChildUserKey}.lock");
			File.WriteAllText(sharedRecord, forged);

			var fingerprint = CompileDaemonFingerprint.Compute(CompileDaemonFingerprint.ReadMvid(Path.Combine(installation, "Keysharp.dll")), installation);
			var posing = Path.Combine(directory, "posing");
			using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
			listener.Bind(new UnixDomainSocketEndPoint(posing));
			listener.Listen();
			File.CreateSymbolicLink(Path.Combine(runtime, $"ksc-{fingerprint}-{ChildUserKey}"), posing);
			using var stopping = new CancellationTokenSource();
			var connections = 0;
			var accepting = Task.Run(async () =>
			{
				try
				{
					while (true)
					{
						using var client = await listener.AcceptAsync(stopping.Token);
						_ = Interlocked.Increment(ref connections);
					}
				}
				catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
			});

			try
			{
				var daemon = StartOwned(owned, installation, directory, "--daemon");
				Assert.That(SpinWait.SpinUntil(() => daemon.HasExited || victim.HasExited
					|| (Directory.Exists(DaemonFolder(directory)) && Directory.GetFiles(DaemonFolder(directory), "ksc-*").Length != 0), 20000),
					Is.True, "the daemon did not listen");
				Assert.That(victim.WaitForExit(500), Is.False, "a record in the shared folder chose what was killed");

				var script = Path.Combine(directory, "validate.ahk");
				File.WriteAllText(script, Directives + "x := 1\n");
				var launcher = Path.Combine(installation, "Keysharp");
				var validated = Run(launcher, directory, "1", false, "--validate", script);
				Assert.That(validated.ExitCode, Is.Zero, validated.Output + validated.Error);
				Assert.That(Run(launcher, directory, "1", false, "--daemon", "stop").ExitCode, Is.Zero);
				Assert.That(daemon.WaitForExit(5000), Is.True, "the daemon was not stopped");
			}
			finally
			{
				stopping.Cancel();
				await accepting.WaitAsync(TimeSpan.FromSeconds(5));
			}

			Assert.That(connections, Is.Zero, "a client connected through the shared folder");
			Assert.That(File.ReadAllText(sharedRecord), Is.EqualTo(forged));
			Assert.That(File.GetUnixFileMode(DaemonFolder(directory)), Is.EqualTo(PrivateFolder));
		}
		finally
		{
			foreach (var process in owned)
			{
				TestProcess.Stop(process);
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
			var coordination = Path.Combine(DaemonFolder(directory), $"keysharp-compile-coord-{ChildUserKey}.lock");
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
				TestProcess.Stop(process);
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
				TestProcess.Stop(process);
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
	// The processes the tests start have a cache folder of their own, which names their daemon.
	private static string ChildUserKey => CompileDaemonProtocol.UserKeyFor(ChildProcessEnvironment.CacheRoot);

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
			var start = StartInfo("/usr/bin/setsid", directory, "1", false, "--wait", launcher, script);
			start.Environment["KEYSHARP_DAEMON_IDLE_TIMEOUT"] = "120";
			client = Process.Start(start);
			var output = client.StandardOutput.ReadToEndAsync();
			var error = client.StandardError.ReadToEndAsync();
			Assert.That(SpinWait.SpinUntil(() => File.Exists(ready) || client.HasExited, 30000), Is.True,
				"The script did not start.");
			Assert.That(File.Exists(ready), Is.True, error.IsCompletedSuccessfully ? error.Result : "The script exited before startup.");
			var ownerFile = Directory.GetFiles(DaemonFolder(directory), "keysharp-compile-server-*.lock").Single();
			var owner = File.ReadAllText(ownerFile);
			daemon = VerifiedDaemon(owner, launcher);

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
			if (client != null) { TestProcess.Stop(client); client.Dispose(); }
			if (daemon != null) { TestProcess.Stop(daemon); daemon.Dispose(); }
			Directory.Delete(directory, true);
		}
	}

	[DllImport("libc", EntryPoint = "getpgid")]
	private static extern int GetProcessGroup(int pid);

	[DllImport("libc", EntryPoint = "kill", SetLastError = true)]
	private static extern int SendSignal(int pid, int signal);
#endif

	private static Process VerifiedDaemon(string owner, string launcher)
	{
		var parts = owner.Split('|');
		Assert.That(parts, Has.Length.EqualTo(4));
		var daemon = Process.GetProcessById(int.Parse(parts[0]));
		try
		{
			Assert.That(ScriptEndpoint.ProcessStartTicks(daemon.Id), Is.EqualTo(long.Parse(parts[2])));
			Assert.That(daemon.ProcessName, Is.EqualTo(parts[1]));
			Assert.That(string.Equals(daemon.MainModule.FileName, launcher,
				OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), Is.True, "owned daemon image");
			return daemon;
		}
		catch { daemon.Dispose(); throw; }
	}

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
		TestProcess.CopyLeanHost(destination);
		foreach (var name in new[] { "Keysharp.exe", "Keysharp" })
		{
			var source = Path.Combine(AppContext.BaseDirectory, name);
			if (File.Exists(source))
				File.Copy(source, Path.Combine(destination, name));
		}
		var scripting = Path.Combine(AppContext.BaseDirectory, "components", "scripting");
		foreach (var source in Directory.EnumerateFiles(scripting, "*", SearchOption.AllDirectories))
		{
			var target = Path.Combine(destination, "components", "scripting", Path.GetRelativePath(scripting, source));
			Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.Copy(source, target);
		}
		// Fingerprinting includes extra files, while the component registry loads only its descriptor's listed payload.
		File.WriteAllText(Path.Combine(destination, "components", "scripting", "compiler", Guid.NewGuid().ToString("N") + ".test"), "isolated");
	}

	private static ProcessStartInfo StartInfo(string launcher, string directory, string daemonEnabled, bool expectLocal, params string[] arguments)
	{
		var start = TestProcess.StartInfo(launcher, directory, arguments);
		start.Environment["KEYSHARP_DAEMON"] = daemonEnabled;
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		start.Environment["KEYSHARP_TEST_EXPECT_LOCAL"] = expectLocal ? "1" : "0";
		start.Environment["XDG_RUNTIME_DIR"] = Path.Combine(directory, "runtime");
		if (OperatingSystem.IsMacOS()) start.Environment["TMPDIR"] = Path.Combine(directory, "runtime");
		return start;
	}

	private static (int ExitCode, string Output, string Error) WaitForDaemon(Process daemon, string launcher, string directory, string script)
	{
		var watch = Stopwatch.StartNew();
		var reply = Run(launcher, directory, "1", false, "--daemon", "ping", script);
		while (reply.ExitCode != 0 && !daemon.HasExited && watch.Elapsed < TimeSpan.FromSeconds(30))
		{
			Thread.Sleep(100);
			reply = Run(launcher, directory, "1", false, "--daemon", "ping", script);
		}
		return reply;
	}

	private static void StopRecordedDaemon(string launcher, string directory)
	{
		try
		{
			var result = Run(launcher, directory, "0", false, "--errorstdout", "--daemon", "stop");
			if (result.ExitCode != 0) TestContext.Error.WriteLine("Daemon cleanup failed: " + result.Output + result.Error);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or AssertionException)
		{
			TestContext.Error.WriteLine("Daemon cleanup failed: " + error);
		}
	}

	private static (int ExitCode, string Output, string Error) Run(string launcher, string directory, string daemonEnabled,
		bool expectLocal, params string[] arguments)
	{
		var (exitCode, output, error) = RunBytes(StartInfo(launcher, directory, daemonEnabled, expectLocal, arguments));
		using var reader = new StreamReader(new MemoryStream(output));
		return (exitCode, reader.ReadToEnd(), error);
	}

	private static (int ExitCode, byte[] Output, string Error) RunBytes(ProcessStartInfo start)
	{
		using var process = Process.Start(start);
		using var bytes = new MemoryStream();
		var output = process.StandardOutput.BaseStream.CopyToAsync(bytes);
		var error = process.StandardError.ReadToEndAsync();
		TestProcess.WaitForExit(process, 60000, output, error);
		return (process.ExitCode, bytes.ToArray(), error.GetAwaiter().GetResult());
	}

	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";

	private const string ParentSource = """
		#NoTrayIcon
		#ErrorStdOut
		#Warn StdOut
		#Warn All, StdOut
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
		Check(Module.Import("DaemonStdRoot").Value() == "standard-include-caller-path", "standard-library runtime import or its nested import/include differed")
		CheckComponents(expectLocal, "Module.Import")
		ScopeLog := A_ScriptDir "/scope-startup.txt"
		if FileExist(ScopeLog)
			FileDelete(ScopeLog)
		Left := Module.Import("sealed-lib.cks"), Right := Module.Import("sealed-copy.cks")
		LeftDependency := Left.StaticDependency(), RightDependency := Right.StaticDependency()
		Check(Left != Right && LeftDependency != RightDependency && LeftDependency.Box != RightDependency.Box, "compiled copies shared module or class identity")
		Check(Module.Import("./sealed-lib.cks") == Left && Module.Import("./sealed-copy.cks") == Right, "a compiled copy loaded twice")
		Check(Left.DynamicDependency() == LeftDependency && Right.DynamicDependency() == RightDependency, "a compiled copy lost its private dependency")
		Plugin := Right.LoadPlugin(), Next := Plugin.LoadNext()
		Check(Plugin.StaticDependency() == RightDependency && Plugin.DynamicDependency() == RightDependency, "source plugin lost the right copy's dependency")
		Check(Next.StaticDependency() == RightDependency && Next.DynamicDependency() == RightDependency, "nested source import lost the right copy's dependency")
		Check(Left.LoadPlugin() == Plugin && Plugin.LoadNext() == Next, "source imports lost their first-loaded identity")
		Check(LeftDependency.Bump() == 1 && LeftDependency.Bump() == 2 && RightDependency.Bump() == 1, "compiled copies shared dependency state")
		Check(FileRead(ScopeLog) == "DLdlDLdlPpNn", "compiled or source module startup ran more than once or out of order")
		CheckComponents(expectLocal, "closed Module.Import")
		FileAppend("pass", "*")
		""";
}
