namespace Keysharp.Main;

/// <summary>
/// Keeps one daemon per user through a mutex-guarded ownership file. The latest build started replaces
/// a different build; an identical build reuses its owner. PID and start time distinguish stale records.
/// </summary>
internal static class DaemonCoordinator
{
	private static readonly string LockFile = CompileDaemonProtocol.LockFile;
	private static readonly string MutexName = $@"Local\keysharp-compile-coord-{CompileDaemonProtocol.UserKey}";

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
		using var mutex = new Mutex(false, MutexName);

		if (!TryAcquire(mutex, timeout ?? TimeSpan.FromSeconds(5), out var acquired))
			return;

		try
		{
			var owner = CompileDaemonOwner.Read();

			if (owner != null && owner.Pid == Environment.ProcessId && File.Exists(LockFile))
				File.Delete(LockFile);
		}
		catch { }
		finally
		{
			Release(mutex, acquired);
		}
	}

	internal static void StopOwner()
	{
#if !WINDOWS
		// No record counts there, and a delete would follow whatever link another user puts in the path. So would the
		// mutex, which .NET keeps in the same folder.
		if (!CompileDaemonClient.IsPermitted)
		{
			CompileServer.Log($"stopped nothing, as another user could replace the daemon's files ('{CompileDaemonProtocol.RuntimeDirectory}').");
			return;
		}
#endif
		using var mutex = new Mutex(false, MutexName);

		if (!TryAcquire(mutex, TimeSpan.FromSeconds(5), out var acquired))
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
		finally
		{
			Release(mutex, acquired);
		}
	}

	internal static bool TryBecomeOwner(string pipeName)
	{
		using var mutex = new Mutex(false, MutexName);

		// Deliberately shorter than the client's SpawnWaitTimeout. The mutex is held across TryKill's
		// WaitForExit, so multi-second holds are normal rather than pathological; but if this wait were as
		// long as the client's whole budget, a contended startup could never finish in time to be used.
		if (!TryAcquire(mutex, TimeSpan.FromSeconds(4), out var acquired))
		{
			CompileServer.Log("could not acquire the coordination mutex; another daemon is starting, so exiting.");
			return false;
		}

		try
		{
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
		finally
		{
			Release(mutex, acquired);
		}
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

	private static void Release(Mutex mutex, bool acquired)
	{
		if (acquired)
			try
			{ mutex.ReleaseMutex(); }
			catch { }
	}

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
	/// Acquires the coordination mutex, or reports that it could not be had. The result of WaitOne must
	/// never be discarded: on timeout the caller would otherwise run the compare-and-kill critical section
	/// with no mutual exclusion at all, and then throw from ReleaseMutex on the way out.
	/// </summary>
	private static bool TryAcquire(Mutex mutex, TimeSpan timeout, out bool acquired)
	{
		acquired = false;

		try
		{
			acquired = mutex.WaitOne(timeout);
		}
		catch (AbandonedMutexException)
		{
			acquired = true; // A previous owner died holding it; ownership passes to us.
		}
		catch
		{
			return false;
		}

		return acquired;
	}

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
