namespace Keysharp.Main;

/// <summary>
/// Thin client for the compile server. Connects to (and, on request, spawns) a daemon with a matching
/// build fingerprint, and returns a compiled graph so the caller can run it via the lean path.
/// </summary>
internal static class CompileClient
{
	// A daemon that cannot start promptly leaves compilation to the caller.
	private static readonly TimeSpan SpawnWaitTimeout = TimeSpan.FromSeconds(10);

	/// <summary>
	/// Compiles through the shared daemon, starting one if needed. Waiting lets concurrent launches share one
	/// compiler; DaemonCoordinator resolves racing spawns. Unavailable leaves compilation to the caller.
	/// <see cref="CompileService"/> calls it when a compile may start a daemon.
	/// </summary>
	internal static CompileOutcome CompileViaServer(ScriptCompileRequest request)
	{
		// Wait for an existing owner before spawning; do not retry a request that exhausted its deadline.
		var sw = Stopwatch.StartNew();

		if (TryCompile(request, 0) is { } reply)
			return reply;

		if (sw.Elapsed >= CompileDaemonProtocol.RequestDeadline || (!DaemonCoordinator.HasLiveOwner(CompileServer.PipeName) && !TrySpawnServer()))
			return CompileOutcome.Unavailable;

		// Another attempt follows only when a daemon went away mid-request, such as one replaced by a different build.
		sw.Restart();

		do
			if (TryCompile(request, (int)Math.Max(1, (SpawnWaitTimeout - sw.Elapsed).TotalMilliseconds)) is { } answer)
				return answer;
		while (sw.Elapsed < SpawnWaitTimeout);

		return CompileOutcome.Unavailable;
	}

	/// <summary>
	/// Attempts a single compile against an already-running daemon. Returns null (no exception) when no daemon
	/// answered: none is listening, or it went away mid-request. A build without a pipe, and a daemon which
	/// itself failed, answer <see cref="CompileDaemonStatus.Unavailable"/>.
	/// </summary>
	internal static CompileOutcome TryCompile(ScriptCompileRequest request, int connectTimeoutMs) =>
		CompileDaemonClient.TryCompile(request,
			new CompileDaemonEndpoint(CompileServer.PipeName, Assembly.GetEntryAssembly()?.Location, Environment.ProcessPath, CompileDaemonClient.FindDotnetHost()),
			connectTimeoutMs);

	/// <summary>
	/// Launches "<this host> --daemon" detached so it outlives the current process. The spawned daemon runs
	/// DaemonCoordinator.TryBecomeOwner at startup, which replaces a different-build daemon and defers to an
	/// identical one, so racing spawns converge on a single owner.
	/// A daemon which cannot be spawned only means compiling in-process, so the reason is not reported.
	/// </summary>
	internal static bool TrySpawnServer()
	{
		if (!CompileDaemonClient.IsPermitted) return false;

		try
		{
			var processPath = Environment.ProcessPath;

			if (string.IsNullOrEmpty(processPath))
				return false;

			var psi = new ProcessStartInfo
			{
				FileName = processPath,
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = Path.GetDirectoryName(processPath),
			};

			// When launched as "dotnet Keysharp.dll", re-pass the managed dll so the child runs Keysharp.
			var entryDll = Assembly.GetEntryAssembly()?.Location;

			if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
					&& !string.IsNullOrEmpty(entryDll)
					&& entryDll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
				psi.ArgumentList.Add(entryDll);

			psi.ArgumentList.Add("--daemon");

			// A compile is short and allocation-heavy: Dynamic PGO's instrumented tier never pays for itself in the
			// daemon, and workstation GC leaves Roslyn's parallel binding waiting on collections (3.5 s → 1.7 s per
			// warm compile of a 24k-line script). Scripts run in the launching process, which keeps the defaults.
			psi.Environment.TryAdd("DOTNET_TieredPGO", "0");
			psi.Environment.TryAdd("DOTNET_gcServer", "1");
			psi.Environment.TryAdd("DOTNET_gcConcurrent", "0");

			// Call counting waits while methods are still being called for the first time, as they are throughout a large
			// compile, so Roslyn's optimized code would take some ten compiles to arrive. Counting at once brings it within
			// two or three, but on one CPU the tier-1 compiles slow the first compile instead.
			if (Environment.ProcessorCount > 1)
				psi.Environment.TryAdd("DOTNET_TC_CallCountingDelayMs", "0");

#if WINDOWS
			return StartWithoutHandles(psi);
#else
			psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
			using var daemon = Process.Start(psi);

			if (daemon == null)
				return false;

			daemon.StandardInput.Close();
			daemon.StandardOutput.Close();
			daemon.StandardError.Close();
			return true;
#endif
		}
		catch (Exception)
		{
			return false;
		}
	}

#if WINDOWS
	private const int CREATE_NO_WINDOW = 0x08000000;

	private const int CREATE_UNICODE_ENVIRONMENT = 0x00000400;

	[StructLayout(LayoutKind.Sequential)]
	private struct StartupInfo
	{
		public int Size;
		public nint Reserved, Desktop, Title;
		public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
		public short ShowWindow, Reserved2Size;
		public nint Reserved2, StdInput, StdOutput, StdError;
	}

	private struct ProcessInformation
	{
		public nint Process, Thread;
		public int ProcessId, ThreadId;
	}

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CreateProcessW(string applicationName, char[] commandLine, nint processAttributes, nint threadAttributes,
		bool inheritHandles, int creationFlags, string environment, string currentDirectory, ref StartupInfo startupInfo,
		out ProcessInformation processInformation);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(nint handle);

	/// <summary>
	/// Starts the daemon without inheriting any handle: Process.Start always passes this process's inheritable handles on,
	/// and a launcher can hold one its caller waits on, such as the write end of a pipe, which a daemon would keep open for
	/// as long as it runs.
	/// </summary>
	private static bool StartWithoutHandles(ProcessStartInfo psi)
	{
		var commandLine = string.Join(' ', psi.ArgumentList.Prepend(psi.FileName).Select(argument => $"\"{argument}\"")) + '\0';
		var environment = string.Concat(psi.Environment.Where(variable => variable.Value != null)
			.OrderBy(variable => variable.Key, StringComparer.OrdinalIgnoreCase)
			.Select(variable => $"{variable.Key}={variable.Value}\0")) + '\0';
		var startupInfo = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };

		if (!CreateProcessW(psi.FileName, commandLine.ToCharArray(), 0, 0, false, CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
				environment, psi.WorkingDirectory, ref startupInfo, out var process))
			return false;

		_ = CloseHandle(process.Thread);
		_ = CloseHandle(process.Process);
		return true;
	}
#endif
}
