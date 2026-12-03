using Keysharp.Builtins;
using Keysharp.Internals.Scripting;

namespace Keysharp.Runtime.Debugging
{
	/// <summary>
	/// Attaching an IDE to a script already running with <c>/Debug</c>, which <c>Keysharp.exe --attach</c> asks of the script
	/// through its endpoint. It serves the purpose of AutoHotkey's AHK_ATTACH_DEBUGGER message on every platform: the
	/// script connects out to the IDE and stops at its next statement, or at once when it is waiting for events.
	/// </summary>
	internal sealed partial class DebugSession
	{
		// Serializes the sessions a script opens, so it never has two at once.
		private static readonly Lock attachGate = new();
		private const int AttachTimeoutMs = 5000;

		/// <summary>
		/// The script's answer to an attach request: <paramref name="window"/>, when not empty, is a WinTitle which one of
		/// the script's own windows must match, hidden ones included. A script that is not a candidate, because it lacks
		/// debug instrumentation or a debugger or that window, answers Empty to a WinTitle, so a search moves on to the next.
		/// </summary>
		internal static Task<(byte Status, string Message)> AttachAsync(Script script, string address, string window)
		{
			var byWindow = !string.IsNullOrEmpty(window);

			if (!IsInstrumented(script))
				return Task.FromResult(byWindow ? (ScriptEndpoint.Empty, (string)null)
					: (ScriptEndpoint.Refused, "The script was not started with /Debug, so it has nothing to stop at."));

			if (IsAttached(script))
				return Task.FromResult(byWindow ? (ScriptEndpoint.Empty, (string)null)
					: (ScriptEndpoint.Refused, "The script already has a debugger attached."));

			if (!byWindow)
				return Task.FromResult(Attach(script, address));

			// A window search reads the script's settings, so it runs on the script's main thread.
			var answer = new TaskCompletionSource<(byte, string)>(TaskCreationOptions.RunContinuationsAsynchronously);

			try
			{
				_ = script.UIEventScheduler.EnqueueCallback(() =>
				{
					try
					{
						_ = answer.TrySetResult(OwnsWindow(window) ? Attach(script, address) : (ScriptEndpoint.Empty, null));
					}
					catch (Exception ex)
					{
						_ = answer.TrySetResult((ScriptEndpoint.Refused, ex.Message));
					}
				}, ScriptEventQueue.Interactive);
			}
			catch (InvalidOperationException)
			{
				return Task.FromResult((ScriptEndpoint.Refused, "The script is exiting."));
			}

			return answer.Task;
		}

		internal static bool IsInstrumented(Script script)
		{
			const BindingFlags any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
			return CheckpointOwners(script).Any(type => type.GetNestedType(Keywords.CheckpointsClassName, any) != null);
		}

		private static IEnumerable<Type> CheckpointOwners(Script script) => script.Units.LoadedInstances
			.SelectMany(instance => instance.ModuleTypes.Prepend(instance.Program)).Distinct();

		private static bool IsAttached(Script script) => script.debugger is { state: not State.Closed };

		private static (byte Status, string Message) Attach(Script script, string address)
		{
			DebugSession session;

			lock (attachGate)
			{
				if (script.hasExited || script.IsDisposed)
					return (ScriptEndpoint.Refused, "The script is exiting.");

				if (IsAttached(script))
					return (ScriptEndpoint.Refused, "The script already has a debugger attached.");

				if ((session = Open(script, address, attached: true, out var error)) == null)
					return (ScriptEndpoint.Refused, $"The script {error}");

				Volatile.Write(ref script.debugger, session);
			}

			session.Post(session.IdleBreak);
			return (ScriptEndpoint.Accepted, null);
		}

		private static bool OwnsWindow(string window)
		{
			var title = window.Contains("ahk_opt", StringComparison.OrdinalIgnoreCase) ? window : window + " ahk_opt Hidden";

			try
			{
				using (new Errors.SuppressErrors())
					return WindowX.WinExist($"{title} ahk_pid {Environment.ProcessId}") != 0;
			}
			catch (Exception)
			{
				return false;
			}
		}

		// ---- the requesting side ----

		/// <summary>
		/// <c>Keysharp.exe --attach</c>: asks the script <paramref name="target"/> names, by PID or by a WinTitle one of its
		/// windows matches, to connect to the IDE at <paramref name="address"/>. Writes the outcome and returns the exit code.
		/// </summary>
		internal static int RequestAttach(string target, string address)
		{
			_ = TryParseAddress(address, out var host, out var port);
			var where = $"{host}:{port}";
			target = target.Trim();

			if (int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
			{
				if (ScriptEndpoint.QueryAsync(pid).GetAwaiter().GetResult() is not { } script)
					return AttachFailed($"No Keysharp script is running with PID {pid}.");

				var (status, message) = RequestAttach(script, address, "");
				return status == ScriptEndpoint.Accepted ? Attached(script, where) : AttachFailed(message);
			}

			string refusal = null;

			foreach (var script in ScriptEndpoint.Running())
			{
				var (status, message) = RequestAttach(script, address, target);

				if (status == ScriptEndpoint.Accepted)
					return Attached(script, where);

				if (status == ScriptEndpoint.Refused)
					refusal ??= message;
			}

			return AttachFailed(refusal ?? $"No script started with /Debug and without a debugger attached has a window matching \"{target}\".");
		}

		private static (byte Status, string Message) RequestAttach(ScriptEndpoint.Peer script, string address, string window)
		{
			try
			{
				using var timeout = new CancellationTokenSource(AttachTimeoutMs);
				var reply = ScriptEndpoint.RequestAsync(script.Pid, script.ProcessStartTicks,
					ScriptEndpoint.AttachRequest(script.ProcessStartTicks, address, window), timeout.Token).GetAwaiter().GetResult();
				return ScriptEndpoint.DecodeAttachReply(reply);
			}
			catch (OperationCanceledException)
			{
				return (ScriptEndpoint.Refused, $"The script (PID {script.Pid}) did not answer in time.");
			}
			// A script of an older Keysharp closes the connection on a request it does not know.
			catch (Exception ex) when (ex is IOException or SocketException)
			{
				return (ScriptEndpoint.Empty, $"The script (PID {script.Pid}) did not take the request; it may run an older Keysharp.");
			}
		}

		private static int Attached(ScriptEndpoint.Peer script, string where)
		{
			Console.WriteLine($"Attached {script.FullPath} (PID {script.Pid}) to the debugger at {where}.");
			return 0;
		}

		private static int AttachFailed(string message)
		{
			Console.Error.WriteLine($"Keysharp: {message}");
			return 1;
		}
	}
}
