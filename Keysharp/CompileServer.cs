using System.Globalization;
using static Keysharp.Internals.Scripting.CompileDaemonProtocol;

namespace Keysharp.Main;

/// <summary>
/// Compile daemon ("--daemon" mode). Holds one warm compiler component and one reused
/// parse-context <see cref="Script"/>, accepts compile requests over a per-build/per-user named pipe, and
/// returns compiled units so a thin launcher can run them in a lean process that never loads
/// the parser/Roslyn (see <see cref="CompileClient"/> and <see cref="CompileService"/>).
///
/// Compiles are serialized on the Script's original STA thread because its state is process-global.
/// Parsing only needs built-in reflection data and thread variables, so the parse context can be reused.
/// </summary>
internal static class CompileServer
{
	// Idle shutdown so an abandoned daemon does not linger forever. A day keeps the compiler warm from one
	// working session to the next; a daemon unused for longer is unlikely to be needed soon.
	private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromHours(24);

	// How long the daemon waits for another request before it hands back the memory the last compiles left
	// committed. Short enough not to hold it through a pause in work, long enough that an edit-and-rerun loop
	// never pays for committing it again.
	private static readonly TimeSpan DefaultReleaseMemoryDelay = TimeSpan.FromSeconds(60);

	/// <summary>
	/// Pipe name keyed on build fingerprint + user, so a client only connects to its own user's daemon of the
	/// same Keysharp and compiler component, which therefore speaks the same wire format. Null when the build
	/// has no fingerprint.
	/// </summary>
	internal static string PipeName { get; } = CreatePipeName(
		CompileDaemonFingerprint.Compute(typeof(CompileServer).Module.ModuleVersionId, AppContext.BaseDirectory));

	// All daemon-side diagnostics go to stderr with a common prefix, which reaches a console only when the
	// daemon was started by hand: a client-spawned one inherits none of its launcher's standard handles (see
	// TrySpawnServer). Logging must never be able to take the daemon down, whatever it is or is not attached to.
	internal static void Log(string message)
	{
		try
		{ Console.Error.WriteLine($"[keysharp --daemon] {message}"); }
		catch { }
	}

	internal static int Run()
	{
#if !WINDOWS
		// An auto-started daemon must survive the script's terminal interrupts and hangups.
		// A foreground daemon already leads its process group and stays under terminal control.
		if (GetProcessGroup() != Environment.ProcessId && StartSession() == -1)
		{
			Log($"could not detach from the terminal (errno {Marshal.GetLastPInvokeError()}); exiting.");
			return 1;
		}
#endif
		if (!CompileDaemonClient.IsPermitted)
		{
#if WINDOWS
			Log("a compile daemon does not run above medium integrity, where scripts compile in the requesting process; exiting.");
#else
			Log($"a compile daemon does not run where another user could replace its files ('{RuntimeDirectory}'), and scripts compile in the requesting process there; exiting.");
#endif
			return 1;
		}

		if (PipeName == null)
		{
			Log("the compiler component is missing or could not be read; exiting.");
			return 1;
		}

		// One daemon runs per user. A daemon of a different build already up is killed if its record allows
		// that, and we take over; if an identical-build daemon already owns the slot we defer and exit. This
		// keeps one daemon across builds, even though their fingerprint-keyed pipe names differ.
		if (!DaemonCoordinator.TryBecomeOwner(PipeName))
		{
			Log("an identical-build compile daemon already owns the slot; exiting.");
			return 0;
		}
		Keysharp.Internals.Scripting.CompiledStore.RemembersEntries = true;

		try
		{
			return Listen();
		}
		finally
		{
			DaemonCoordinator.ReleaseOwnership();
		}
	}

#if !WINDOWS
	[DllImport("libc", EntryPoint = "getpgrp")]
	private static extern int GetProcessGroup();

	[DllImport("libc", EntryPoint = "setsid", SetLastError = true)]
	private static extern int StartSession();
#endif

	// Wire format (length-prefixed, BinaryReader/Writer):
	//   request : the request as CompileDaemonProtocol.WriteRequest writes it, an import's application nested in it, then
	//             string workingDirectory, string processDirectory, string ahkPath, bool isCompiled and string[] the caller's value of each
	//             CompileEnvironment variable ("" when unset); a string[] is an int32 count, then the strings
	//   response: byte CompileDaemonStatus, then
	//             Compiled                  -> execution graph or an import's canonical graph, as an int32 length and its
	//                                          bytes, or packaged artifact and support-file plan,
	//                                          bool errorStdOut, string warnings ("" when none), string unit reuse
	//                                          report JSON ("" when not requested)
	//             CompileFailed/
	//             PackageRestoreNeeded      -> string errorMessage, bool errorStdOut, string warnings
	//             Unavailable               -> string reason: the daemon itself failed, so the client compiles
	// `warnings` carries the script's #Warning text to the client: the daemon compiles in a detached process
	// whose stderr goes nowhere, so a warning printed here would be lost on the path most runs take. A failure
	// carries what the client needs to report it as an in-process compile would, without compiling again.
	private static void HandleRequest(NamedPipeServerStream server, IScriptCompiler ch, string exeDir)
	{
		// Killed rather than exited: exit handlers could wait on whatever hangs, such as a key-mapper lock held by
		// a stalled layout query.
		using var watchdog = new System.Threading.Timer(_ =>
		{
			Log($"a request took longer than {RequestDeadline.TotalSeconds:0} s; exiting.");
			Process.GetCurrentProcess().Kill();
		}, null, RequestDeadline, Timeout.InfiniteTimeSpan);
		using var reader = new BinaryReader(server, Encoding.UTF8, leaveOpen: true);
		using var writer = new BinaryWriter(server, Encoding.UTF8, leaveOpen: true);
		var request = ReadRequest(reader, exeDir, leavesRestoreToCaller: true);
		var workingDirectory = reader.ReadString();
		var processDirectory = reader.ReadString();
		var ahkPath = reader.ReadString();
		var isCompiled = reader.ReadBoolean();
		var logName = request.Import != null ? "runtime import" : request.SourceText != null ? "<stdin>" : request.ScriptPath;
		var callerValues = ReadStrings(reader);
		var sw = Stopwatch.StartNew();
		IScriptCompilationResult compilation = null;
		CompileOutcome outcome;
		var previousPaths = CompileInputs.CallerPaths;

		try
		{
			CompileInputs.CallerPaths = (processDirectory.Length == 0 ? null : processDirectory, ahkPath.Length == 0 ? null : ahkPath, isCompiled);
			// The compile reads the caller's values. A request sets every one, "" removing a variable the caller has
			// unset, so none of an earlier caller's remain.
			for (var i = 0; i < CompileEnvironment.Length; i++)
				Environment.SetEnvironmentVariable(CompileEnvironment[i], callerValues[i]);

			// Compile where an in-process compile would: the working directory is a stdin script's #Include base,
			// A_ScriptDir and package-settings folder. Compiles are serialized, so each can borrow it.
			if (workingDirectory != null)
				Directory.SetCurrentDirectory(workingDirectory);

			compilation = ch.Compile(request);
			outcome = CompileOutcome.From(request, compilation);
		}
		catch (Exception ex)
		{
			outcome = new() { Status = CompileDaemonStatus.Unavailable, ErrorText = $"{ex.GetType().Name}: {ex.Message}" };
		}
		finally
		{
			CompileInputs.CallerPaths = previousPaths;
			if (workingDirectory != null)
				SetDaemonWorkingDirectory(exeDir);
		}

		sw.Stop();
		var status = outcome.Status;
		if (status == CompileDaemonStatus.Compiled && (compilation.RuntimeGraph == null
			|| request.Output != ScriptCompilationOutput.InMemory && outcome.Bytes == null))
			status = CompileDaemonStatus.CompileFailed;
		writer.Write((byte)status);

		if (status == CompileDaemonStatus.Compiled)
		{
			Log($"compiled '{logName}' ({compilation.RuntimeGraph.Units.Sum(unit => unit.CodeImage.Length)} code bytes) in {sw.ElapsedMilliseconds} ms.");
			if (request.Output == ScriptCompilationOutput.InMemory)
			{
				// The frame length must precede the graph; artifact and diagnostic replies stay streamed.
				using var graph = new MemoryStream();
				compilation.WriteRuntimeGraph(graph);
				if (graph.Length > CompiledUnitFormat.MaximumArtifactBytes)
					throw new InvalidDataException("The compiled graph exceeds the transport limit.");
				writer.Write((int)graph.Length);
				writer.Flush();
				graph.WriteTo(server);
			}
			else
				WriteArtifact(writer, outcome);
		}
		else
		{
			// A daemon fault leaves compilation to the caller; a compile or packaging error is returned as it is.
			Log(status == CompileDaemonStatus.Unavailable
				? $"compiling '{logName}' failed in the daemon after {sw.ElapsedMilliseconds} ms: {outcome.ErrorText}"
				: $"compile error for '{logName}' in {sw.ElapsedMilliseconds} ms.");
			writer.Write(outcome.ErrorText ?? "Unknown compile error.");
		}
		if (status != CompileDaemonStatus.Unavailable) writer.Write(outcome.ErrorStdOut);
		if (status != CompileDaemonStatus.Unavailable) writer.Write(outcome.WarningText ?? "");
		if (status == CompileDaemonStatus.Compiled) writer.Write(outcome.UnitReuseJson ?? "");

		writer.Flush();

#if WINDOWS
		server.WaitForPipeDrain();
#endif
	}

	private static int Listen()
	{
		var idleTimeout = ReadTimeout("KEYSHARP_DAEMON_IDLE_TIMEOUT", DefaultIdleTimeout);
		var releaseMemoryDelay = ReadTimeout("KEYSHARP_DAEMON_GC_DELAY", DefaultReleaseMemoryDelay);

		// Establish the single warm parse-context Script on this (STA) thread. The server never
		// registers hotkeys/hotstrings, so no input hooks or message pumps are ever activated.
		Script.IsUiInitializationBlocked = true;
		using var script = new Script();
		script.SuppressErrorOccurredDialog = true;

		if (!ScriptingComponentRegistry.TryGetCompiler(out var ch, out var componentError))
		{
			Log(componentError);
			return 1;
		}
		var exeDir = AppContext.BaseDirectory;
		SetDaemonWorkingDirectory(exeDir);
#if WINDOWS
		ShutdownWindow.StartShutdownListener();
#endif

		Log($"listening on pipe '{PipeName}' (idle timeout {idleTimeout.TotalSeconds:0} s, memory release delay {releaseMemoryDelay.TotalSeconds:0} s).");

		NamedPipeServerStream server;

		try
		{
			// Only this user's processes may connect, and a client checks the same of the pipe: a request carries
			// the caller's paths, and a reply is code the caller runs.
			server = new NamedPipeServerStream(
				PipeName,
				PipeDirection.InOut,
				maxNumberOfServerInstances: 1,
				PipeTransmissionMode.Byte,
				PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		}
		catch (IOException)
		{
			// The pipe name is already taken: another daemon with the same fingerprint owns it.
			// Two daemons would be redundant, so defer to the existing one and exit.
			Log("a compatible daemon is already running; exiting.");
			return 0;
		}

		// Retain the Unix listening socket so a queued next client survives the previous client's disconnect.
		using (server)
		{
			var releaseMemory = false;

			while (true)
			{
				try
				{
					if (!WaitForConnection(server, ch, idleTimeout, releaseMemoryDelay, ref releaseMemory))
					{
						Log("idle timeout reached, exiting.");
						return 0;
					}
				}
				// The pipe refuses another user's connection and keeps waiting for this user's clients.
				catch (AggregateException ex) when (ex.InnerException is UnauthorizedAccessException)
				{
					continue;
				}

				try
				{
					HandleRequest(server, ch, exeDir);
				}
				catch (Exception ex)
				{
					// A single bad request must not take down the daemon.
					Log($"request failed: {ex.Message}");
				}
				finally
				{
					server.Disconnect();
					releaseMemory = true;
				}
			}
		}
	}

	// A compile allocates hundreds of megabytes, and server GC keeps that committed while nothing allocates, so
	// an idle daemon would hold it until it exits.
	private static void ReleaseMemory(IScriptCompiler compiler)
	{
		compiler.ReleaseCaches();
		System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
		GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
		// An idle daemon also keeps the disk store within its bound.
		Keysharp.Internals.Scripting.CompiledStore.Trim();
	}

	private static void SetDaemonWorkingDirectory(string exeDir)
	{
		try
		{
			if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir))
				Directory.SetCurrentDirectory(exeDir);
		}
		catch (Exception ex)
		{
			Log($"could not set daemon working directory to '{exeDir}': {ex.Message}");
		}
	}

	private static TimeSpan ReadTimeout(string name, TimeSpan defaultValue)
	{
		var value = Environment.GetEnvironmentVariable(name);

		if (string.IsNullOrWhiteSpace(value))
			return defaultValue;

		// Task.Wait accepts at most Int32.MaxValue milliseconds.
		if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
			&& seconds > 0 && seconds <= int.MaxValue / 1000)
			return TimeSpan.FromSeconds(seconds);

		Log($"invalid {name} value '{value}'; expected whole seconds from 1 to {int.MaxValue / 1000}, using {defaultValue.TotalSeconds:0} s.");
		return defaultValue;
	}

	private static bool WaitForConnection(NamedPipeServerStream server, IScriptCompiler compiler, TimeSpan timeout, TimeSpan releaseMemoryDelay, ref bool releaseMemory)
	{
		var watch = Stopwatch.StartNew();
		var task = server.WaitForConnectionAsync();

		if (releaseMemory && releaseMemoryDelay < timeout)
		{
			if (task.Wait(releaseMemoryDelay))
				return true;

			releaseMemory = false;
			ReleaseMemory(compiler);
		}

		var remaining = timeout - watch.Elapsed;

		if (task.Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
			return true;

		// Unblock the pending async accept so the stream can be disposed cleanly.
		try
		{ server.Dispose(); }
		catch { }

		return false;
	}
}
