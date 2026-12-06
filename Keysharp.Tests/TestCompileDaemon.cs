namespace Keysharp.Tests;

/// <summary>A private warm compiler for tests which need separate script processes.</summary>
internal sealed class TestCompileDaemon : IDisposable
{
	private string runtime;
	private Process daemon;
	private Task<string> output;
	private Task<string> error;

	internal (int ExitCode, string Output, string Error) Run(string directory, params string[] arguments)
	{
		if (ChildProcessEnvironment.CacheRoot == null
#if WINDOWS
			|| CompileDaemonSecurity.IsAboveMedium
#endif
		)
			return TestProcess.Run(TestProcess.Launcher, directory, arguments);

		Start();
		return TestProcess.Run(StartInfo(directory, arguments), 120_000);
	}

	private ProcessStartInfo StartInfo(string directory, params string[] arguments)
	{
		var start = TestProcess.StartInfo(TestProcess.Launcher, directory, arguments);
		start.Environment["KEYSHARP_DAEMON"] = "1";
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		start.Environment["XDG_RUNTIME_DIR"] = runtime;
		if (OperatingSystem.IsMacOS()) start.Environment["TMPDIR"] = runtime;
		return start;
	}

	private void Start()
	{
		if (daemon != null) return;
		var name = "ks-test-compiler-" + Guid.NewGuid().ToString("N")[..12];
		runtime = Path.Combine(OperatingSystem.IsWindows() ? ChildProcessEnvironment.TemporaryRoot : "/tmp", name);
		if (OperatingSystem.IsWindows()) Directory.CreateDirectory(runtime);
		else Directory.CreateDirectory(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		var start = StartInfo(null, "--daemon");
		start.Environment["KEYSHARP_DAEMON_IDLE_TIMEOUT"] = "3600";
		start.Environment.TryAdd("DOTNET_TieredPGO", "0");
		start.Environment.TryAdd("DOTNET_gcServer", "1");
		start.Environment.TryAdd("DOTNET_gcConcurrent", "0");
		if (Environment.ProcessorCount > 1) start.Environment.TryAdd("DOTNET_TC_CallCountingDelayMs", "0");
		daemon = Process.Start(start);
		output = daemon.StandardOutput.ReadToEndAsync();
		error = daemon.StandardError.ReadToEndAsync();
		var folder = OperatingSystem.IsWindows() ? runtime : Path.Combine(runtime, "keysharp");
		var owner = Path.Combine(folder, $"keysharp-compile-server-{CompileDaemonProtocol.UserKeyFor(ChildProcessEnvironment.CacheRoot)}.lock");
		Assert.That(SpinWait.SpinUntil(() => File.Exists(owner) || daemon.HasExited, 30_000), Is.True,
			"The private test compiler did not record its ownership.");
		Assert.That(daemon.HasExited, Is.False, error.IsCompletedSuccessfully ? error.Result : "The private test compiler stopped.");
	}

	public void Dispose()
	{
		try
		{
			if (daemon == null) return;
			try
			{
				// A failed request can make a launcher replace the daemon within this private endpoint.
				var stopped = TestProcess.Run(StartInfo(null, "--daemon", "stop"), 30_000);
				Assert.That(stopped.ExitCode, Is.Zero, stopped.Error);
			}
			finally
			{
				try
				{
					TestProcess.Stop(daemon);
					Assert.That(Task.WaitAll([output, error], 5000), Is.True, "The private test compiler's streams stayed open.");
				}
				finally { daemon.Dispose(); }
			}
		}
		finally
		{
			if (runtime != null) new TestDirectory(runtime).Dispose();
		}
	}
}
