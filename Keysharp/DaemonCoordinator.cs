namespace Keysharp.Main;

/// <summary>
/// Keeps one daemon per user through a lock-guarded ownership file. The latest build started replaces
/// a different build; an identical build reuses its owner. PID and start time distinguish stale records.
/// </summary>
internal static class DaemonCoordinator
{
	private static readonly string LockFile = CompileDaemonProtocol.LockFile;
#if WINDOWS
	private static readonly string MutexName = $@"Local\keysharp-compile-coord-{CompileDaemonProtocol.UserKey}";
#else
	// Not a named mutex: .NET keeps those per terminal session, which every auto-started daemon leaves, and in a folder
	// of its own choosing.
	private static readonly string CoordinationFile = Path.Combine(CompileDaemonProtocol.RuntimeDirectory,
		$"keysharp-compile-coord-{CompileDaemonProtocol.UserKey}.lock");
#endif

	/// <summary>
	/// Whether the lock file names a live daemon serving <paramref name="pipeName"/>. Read without the coordination
	/// mutex, since it only decides whether a client waits for that daemon's pipe or first spawns a daemon.
	/// </summary>
	internal static bool HasLiveOwner(string pipeName) =>
		CompileDaemonOwner.Read() is { } owner && string.Equals(owner.Pipe, pipeName, StringComparison.Ordinal) && IsLiveDaemon(owner);

	/// <param name="timeout">
	/// Kept short on the shutdown path. This runs inside the WM_ENDSESSION handler, and Windows' default
	/// HungAppTimeout is five seconds - spending that long waiting on a mutex gets the daemon classed as
	/// not responding and listed, captionless, on the "these apps are preventing shutdown" screen.
	/// Releasing ownership is only tidiness: a lock file left behind is recognised as stale by IsLiveDaemon.
	/// </param>
	internal static void ReleaseOwnership(TimeSpan? timeout = null)
	{
		using var coordination = TryAcquire(timeout ?? TimeSpan.FromSeconds(5));

		if (coordination == null)
			return;

		try
		{
			var owner = CompileDaemonOwner.Read();

			if (owner != null && owner.Pid == Environment.ProcessId && File.Exists(LockFile))
				File.Delete(LockFile);
		}
		catch { }
	}

	internal static void StopOwner()
	{
#if !WINDOWS
		// No record counts outside this user's private folder, and a delete would follow whatever link another user put there.
		if (!CompileDaemonClient.IsPermitted)
		{
			CompileServer.Log($"stopped nothing, as another user could replace the daemon's files ('{CompileDaemonProtocol.RuntimeDirectory}').");
			return;
		}
#endif
		using var coordination = TryAcquire(TimeSpan.FromSeconds(5));

		if (coordination == null)
			return;

		try
		{
			var owner = CompileDaemonOwner.Read();
			var spent = true;

			if (owner != null && owner.Pid != Environment.ProcessId && IsLiveDaemon(owner))
			{
				// Deleting the record after a failed kill would hide a live daemon from the next one, which would then
				// start alongside it instead of replacing it. A refused record is deleted, as a forged one would
				// otherwise hold the slot.
				spent = TryKill(owner);
			}

			if (spent && File.Exists(LockFile))
				File.Delete(LockFile);
		}
		catch { }
	}

	internal static bool TryBecomeOwner(string pipeName)
	{
		// Deliberately shorter than the client's SpawnWaitTimeout. The lock is held across TryKill's
		// WaitForExit, so multi-second holds are normal rather than pathological; but if this wait were as
		// long as the client's whole budget, a contended startup could never finish in time to be used.
		using var coordination = TryAcquire(TimeSpan.FromSeconds(4));

		if (coordination == null)
		{
			CompileServer.Log("could not take the coordination lock, which another daemon holds or this process may not open; exiting.");
			return false;
		}

		var owner = CompileDaemonOwner.Read();

		if (owner != null && owner.Pid != Environment.ProcessId && IsLiveDaemon(owner))
		{
			if (string.Equals(owner.Pipe, pipeName, StringComparison.Ordinal))
				return false; // An identical-build daemon already owns the slot.

			_ = TryKill(owner); // Any different build: replace it so only one runs, or take over a record it refuses.
		}

		// Clients authenticate the pipe server against this ownership record.
		if (!Write(pipeName))
		{
			CompileServer.Log("could not record daemon ownership; exiting.");
			return false;
		}

		return true;
	}

	// A recorded PID counts as a live daemon only if it is running AND is the same process instance that
	// wrote the record.
	//
	// The process NAME is nowhere near enough on its own: every script the user launches is also a process
	// called "Keysharp", so a lock file left behind by a hard kill - the MSI closing the daemon, Task
	// Manager, a crash - whose PID Windows later hands to one of those scripts would satisfy a name check
	// and get the user's own running script killed as an "older daemon". Start time is what actually
	// identifies the instance; a recycled PID cannot match it.
	private static bool IsLiveDaemon(CompileDaemonOwner owner)
	{
		try
		{
			using var p = Process.GetProcessById(owner.Pid);

			return IsRecordedProcess(p, owner);
		}
		catch
		{
			return false;
		}
	}

	private static bool IsRecordedProcess(Process p, CompileDaemonOwner owner) =>
		!p.HasExited && string.Equals(p.ProcessName, owner.ProcName, StringComparison.OrdinalIgnoreCase) && StartStamp(p) == owner.StartStamp;

	// Compared across processes, so it has to be exact. Linux derives Process.StartTime from a boot time which
	// each process computes from the wall clock, so two processes disagree on it by up to a clock tick; the
	// kernel's own stamp, in clock ticks since boot, is field 22 of the process's stat line.
	private static long StartStamp(Process p)
	{
#if LINUX
		var stat = File.ReadAllText($"/proc/{p.Id}/stat");
		// Field 2, the command name, is parenthesised and may itself contain spaces and parentheses.
		return long.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19]);
#else
		return p.StartTime.ToUniversalTime().Ticks;
#endif
	}

	/// <summary>
	/// Takes the coordination lock, released by disposing what this returns, or returns null when it could not be had
	/// within the timeout or not opened at all, as where any process of the session, another user's too, gave the mutex's
	/// name to another kind of object or denied this user the mutex. The record is then left alone: no daemon starts, and
	/// stop stops nothing.
	/// </summary>
	private static IDisposable TryAcquire(TimeSpan timeout)
	{
#if WINDOWS
		Mutex mutex = null;

		try
		{
			mutex = new Mutex(false, MutexName);

			try
			{
				if (mutex.WaitOne(timeout))
					return new HeldMutex(mutex);
			}
			catch (AbandonedMutexException)
			{
				return new HeldMutex(mutex); // A previous owner died holding it; ownership passes to us.
			}
		}
		catch { }

		mutex?.Dispose();
		return null;
#else
		return CompileDaemonSecurity.TryLock(CoordinationFile, timeout);
#endif
	}

#if WINDOWS
	private sealed class HeldMutex(Mutex mutex) : IDisposable
	{
		public void Dispose()
		{
			try
			{ mutex.ReleaseMutex(); }
			catch { }

			mutex.Dispose();
		}
	}
#endif

	/// <summary>
	/// Kills the process the record names. Whoever can write the lock file chooses that process, so it must be this user's
	/// and, on Windows, at or below the file's label. Returns whether the record is spent: its process is gone or refused.
	/// </summary>
	private static bool TryKill(CompileDaemonOwner owner)
	{
		try
		{
			using var p = Process.GetProcessById(owner.Pid);
#if WINDOWS
			// Opened before the checks, the handle keeps the pid from being reused, and p does the rest through it.
			var process = p.Handle;
#elif LINUX
			// Opened before the checks, so that the signal cannot reach a process which reused the pid.
			using var process = CompileDaemonSecurity.PinProcess(owner.Pid);
#endif
#if !WINDOWS
			// Read before the identity check, which is then the last one: macOS can only kill by pid.
			var isOwnUsers = CompileDaemonSecurity.IsOwnProcess(owner.Pid);
#endif
			if (!IsRecordedProcess(p, owner))
				return true;
#if WINDOWS
			if (!CompileDaemonSecurity.IsOwnUserAtOrBelow(process, owner.LabelLevel))
			{
				CompileServer.Log($"left pid {owner.Pid} running: the lock file may only stop this user's processes at or below its integrity level.");
				return true;
			}
#else
			if (!isOwnUsers)
			{
				CompileServer.Log($"left pid {owner.Pid} running: the lock file may only stop this user's processes.");
				return true;
			}
#endif
#if LINUX
			CompileDaemonSecurity.Kill(p, process);
#else
			p.Kill();
#endif
			var exited = p.WaitForExit(5000);
			CompileServer.Log($"killed older compile daemon (pid {owner.Pid}).");
			return exited;
		}
		catch (Exception ex)
		{
			CompileServer.Log($"could not kill older daemon (pid {owner.Pid}): {ex.Message}");
			return !IsLiveDaemon(owner);
		}
	}

	private static bool Write(string pipeName)
	{
		try
		{
			using var self = Process.GetCurrentProcess();
			var record = $"{Environment.ProcessId}|{self.ProcessName}|{StartStamp(self)}|{pipeName}";
#if WINDOWS
			CompileDaemonSecurity.ReplaceAtOwnLevel(LockFile, record);
#else
			CompileDaemonSecurity.ReplaceRecord(LockFile, record);
#endif
			return true;
		}
		catch
		{
			return false;
		}
	}

}
