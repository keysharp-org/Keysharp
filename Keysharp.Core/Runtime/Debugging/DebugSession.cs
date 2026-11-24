using Keysharp.Builtins;
using Keysharp.Internals.Threading;

namespace Keysharp.Runtime.Debugging
{
	/// <summary>
	/// A DBGp session with an IDE, which Keysharp opens as AutoHotkey does for <c>/Debug</c>: it connects out to the IDE,
	/// sends the init packet, and waits for a continuation command before the auto-execute section runs. A worker thread
	/// owns the socket and answers what is safe off the script thread; a command that reads frames or variables is queued
	/// to the script thread, which serves it while stopped at a checkpoint and does nothing else, so new script callbacks
	/// wait until it continues.
	/// </summary>
	internal sealed partial class DebugSession
	{
		internal const string DefaultHost = "localhost";
		internal const int DefaultPort = 9000;

		private enum State { Starting, Running, Break, Stopping, Closed }
		private enum Step { None, Into, Over, Out }
		private enum Outcome { Stay, Resume, Stop }

		private readonly Script script;
		private readonly int scriptThreadId;
		private readonly TcpClient client;
		private readonly NetworkStream stream;
		private readonly Lock writeGate = new();
		private readonly Lock gate = new();
		private readonly Queue<DbgpCommand> queue = new();
		// Set when a command is queued or the session ends, which wakes a stopped script thread.
		private readonly AutoResetEvent commandReady = new(false);
		private volatile State state = State.Starting;
		// Whether the script thread serves the commands, which it does from the init packet until the IDE first continues.
		private bool inCommandLoop = true;
		// A break or stop the IDE asked for while the script ran, with the transaction its response answers.
		private volatile bool breakRequested, stopRequested;
		private string breakId, stopId;
		// The continuation command the script is running under, which the next stop or the end of the session answers.
		private string continuationName, continuationId;

		private Step step;
		private int stepDepth;
		private long stepThread;
		private ThreadVariables stepTv;

		// Where the script last stopped. Further checkpoints of that statement's line in the same frame, moving forward along
		// it, belong to the line already shown, so neither a breakpoint nor a step stops there again.
		private int guardDepth = -1, guardFile, guardLine, guardColumn;
		// While stopped at a function's return, the frames above its caller, which the IDE does not see.
		private int hiddenFrames;

		private int maxData = 1024, maxChildren = 1000, maxDepth = 1;
		private int stderrMode;
		private string ideName = "";

		// An attached session starts out running with a break requested, so the script stops at its next statement.
		private DebugSession(Script script, TcpClient client, bool attached)
		{
			this.script = script;
			this.client = client;
			stream = client.GetStream();
			scriptThreadId = script.ManagedMainThreadID;

			if (attached)
			{
				state = State.Running;
				breakRequested = true;
			}
		}

		/// <summary>The name the IDE gave itself through A_DebuggerName, or empty while no IDE is attached.</summary>
		internal string DebuggerName => state is State.Closed ? "" : ideName;

		/// <summary>
		/// Parses the value of <c>/Debug=host:port</c>, either part of which may be left out. An IPv6 host is written in
		/// brackets.
		/// </summary>
		internal static bool TryParseAddress(string value, out string host, out int port)
		{
			host = DefaultHost;
			port = DefaultPort;

			if (string.IsNullOrEmpty(value))
				return true;

			var text = value.Trim();
			string portText = null;

			if (text.StartsWith('['))
			{
				var close = text.IndexOf(']');

				if (close < 0)
					return false;

				host = text[1..close];
				var rest = text[(close + 1)..];

				if (rest.Length != 0)
				{
					if (rest[0] != ':')
						return false;

					portText = rest[1..];
				}
			}
			else if (text.LastIndexOf(':') is var colon and >= 0)
			{
				host = colon == 0 ? DefaultHost : text[..colon];
				portText = text[(colon + 1)..];
			}
			else
				host = text;

			if (host.Length == 0)
				host = DefaultHost;

			return portText is null or "" || int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and < 65536;
		}

		/// <summary>
		/// Connects the script to the IDE listening at <paramref name="address"/> as it starts, or returns null, having
		/// written why to the standard error stream, when there is none. The script then runs without a debugger.
		/// </summary>
		internal static DebugSession Launch(Script script, string address)
		{
			DebugSession session;
			string error;

			lock (attachGate)
			{
				if (script.debugger != null)
					return null;

				Volatile.Write(ref script.debugger, session = Open(script, address, attached: false, out error));
			}

			if (session == null)
				Console.Error.WriteLine($"Keysharp: {error}");

			return session;
		}

		// Connects to the IDE and sends the init packet, or returns null with the reason.
		private static DebugSession Open(Script script, string address, bool attached, out string error)
		{
			error = null;

			if (!TryParseAddress(address, out var host, out var port))
			{
				error = $"{address} is not a valid host:port.";
				return null;
			}

			TcpClient client = null;

			try
			{
				client = new TcpClient { NoDelay = true };
				client.Connect(host, port);
				var session = new DebugSession(script, client, attached);
				session.SendInit();
				var reader = new Thread(session.ReadLoop) { IsBackground = true, Name = "Keysharp DBGp" };
				reader.Start();
				return session;
			}
			catch (Exception ex) when (ex is SocketException or IOException)
			{
				client?.Dispose();
				error = $"could not connect to a debugger at {host}:{port}: {ex.Message}";
				return null;
			}
		}

		private void SendInit()
		{
			var path = script.scriptPath;
			var version = typeof(Script).Assembly.GetName().Version?.ToString() ?? "";
			Send($"<init appid=\"Keysharp\" ide_key=\"{Dbgp.Escape(Environment.GetEnvironmentVariable("DBGP_IDEKEY"))}\" "
				+ $"session=\"{Dbgp.Escape(Environment.GetEnvironmentVariable("DBGP_COOKIE"))}\" thread=\"{Environment.ProcessId}\" parent=\"\" "
				+ $"language=\"AutoHotkey\" protocol_version=\"1.0\" fileuri=\"{Dbgp.Escape(Dbgp.FileUri(path))}\">"
				+ $"<engine version=\"{Dbgp.Escape(version)}\">Keysharp</engine></init>");
		}

		/// <summary>
		/// Serves the IDE before the auto-execute section runs, until it sends a continuation command. False when the IDE
		/// asked to stop instead, in which case the script is already exiting.
		/// </summary>
		internal bool Start()
		{
			var outcome = CommandLoop();

			if (outcome == Outcome.Stop)
			{
				PerformStop(useThrow: false);
				return false;
			}

			lock (gate)
				if (state == State.Starting)
					state = State.Running;

			return true;
		}

		// ---- transport ----

		private void ReadLoop()
		{
			var buffer = new MemoryStream();
			var chunk = new byte[4096];

			try
			{
				while (true)
				{
					var read = stream.Read(chunk, 0, chunk.Length);

					if (read <= 0)
						break;

					for (var i = 0; i < read; i++)
					{
						if (chunk[i] != 0)
						{
							buffer.WriteByte(chunk[i]);
							continue;
						}

						var line = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
						buffer.SetLength(0);

						if (line.Length != 0)
							Dispatch(DbgpCommand.Parse(line));
					}
				}
			}
			catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
			{
			}

			OnDisconnected();
		}

		private void Send(string xml)
		{
			var packet = Dbgp.Frame(xml);

			lock (writeGate)
			{
				try
				{
					stream.Write(packet, 0, packet.Length);
				}
				catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
				{
				}
			}
		}

		private void SendError(DbgpCommand command, int code, string message = null) =>
			Send($"<response command=\"{Dbgp.Escape(command.Name)}\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\">"
				+ $"<error code=\"{code}\">{(message == null ? "" : "<message>" + Dbgp.Escape(message) + "</message>")}</error></response>");

		private void SendContinuation(string name, string id, string status, string reason = "ok") =>
			Send($"<response command=\"{Dbgp.Escape(name)}\" status=\"{status}\" reason=\"{reason}\" transaction_id=\"{Dbgp.Escape(id)}\"/>");

		// The continuation command still waiting for its response, which the caller now answers.
		private (string Name, string Id) TakeContinuation()
		{
			lock (gate)
			{
				var taken = (continuationName, continuationId);
				(continuationName, continuationId) = (null, null);
				return taken;
			}
		}

		private void CloseTransport()
		{
			try
			{
				client.Client.Shutdown(SocketShutdown.Both);
			}
			catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
			{
			}

			client.Dispose();
		}

		// ---- dispatch ----

		private void Dispatch(DbgpCommand command)
		{
			lock (gate)
			{
				if (state == State.Closed)
					return;

				if (inCommandLoop)
				{
					queue.Enqueue(command);
					_ = commandReady.Set();
					return;
				}
			}

			Serve(command, HandleWhileRunning);
		}

		// A failure in serving one command is the IDE's error to read, never the script's or the reader's.
		private void Serve(DbgpCommand command, Action<DbgpCommand> handle)
		{
			try
			{
				handle(command);
			}
			catch (Exception ex) when (!Keysharp.Internals.Flow.TryGetException<Keysharp.Builtins.Flow.UserRequestedExitException>(ex, out _))
			{
				SendError(command, DbgpError.Internal, ex.Message);
			}
		}

		private void SendStatus(DbgpCommand command) =>
			Send($"<response command=\"status\" status=\"{StatusName()}\" reason=\"ok\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\"/>");

		private void SendBreak(string transactionId) =>
			Send($"<response command=\"break\" status=\"break\" reason=\"ok\" success=\"1\" transaction_id=\"{Dbgp.Escape(transactionId)}\"/>");

		// A command that arrives while the script runs. Nothing here reads the script thread's frames.
		private void HandleWhileRunning(DbgpCommand command)
		{
			if (command.Malformed)
			{
				SendError(command, DbgpError.Parse);
				return;
			}

			switch (command.Name)
			{
				case "status":
					SendStatus(command);
					return;

				case "break":
					lock (gate)
						breakId = command.TransactionId;

					breakRequested = true;
					Post(IdleBreak);
					return;

				case "stop":
					lock (gate)
						stopId = command.TransactionId;

					stopRequested = true;
					Post(() => PerformStop(useThrow: false));
					return;

				case "detach":
					Detach(command.TransactionId);
					return;

				case "run" or "step_into" or "step_over" or "step_out"
					or "stack_get" or "stack_depth" or "context_get" or "property_get" or "property_value":
					SendError(command, DbgpError.Unavailable);
					return;
			}

			if (!HandleCommon(command))
				SendError(command, DbgpError.Unimplemented);
		}

		private string StatusName() => state switch
		{
			State.Starting => "starting",
			State.Break => "break",
			State.Stopping => "stopping",
			State.Closed => "stopped",
			_ => "running",
		};

		// Runs an action on the script's main thread from its event queue, which is how a break reaches a script that is
		// waiting for events rather than running statements.
		private void Post(Action action)
		{
			try
			{
				_ = script.UIEventScheduler.EnqueueCallback(action, ScriptEventQueue.Interactive);
			}
			catch (InvalidOperationException)
			{
			}
		}

		// ---- the script thread ----

		/// <summary>Serves queued commands on the script thread until one continues or ends the session.</summary>
		private Outcome CommandLoop()
		{
			lock (gate)
				inCommandLoop = true;

			var outcome = Outcome.Resume;

			try
			{
				while (true)
				{
					DbgpCommand command = null;

					lock (gate)
					{
						if (queue.Count != 0)
							command = queue.Dequeue();
						else if (state == State.Closed)
							break;
					}

					if (command == null)
					{
						if (script.hasExited || script.IsDisposed)
							break;

						WaitForCommand();
						continue;
					}

					outcome = Outcome.Stay;
					Serve(command, queued => outcome = HandleInLoop(queued));

					if (outcome != Outcome.Stay)
						break;
				}
			}
			finally
			{
				DbgpCommand[] leftover;

				lock (gate)
				{
					inCommandLoop = false;
					leftover = [.. queue];
					queue.Clear();
				}

				foreach (var command in leftover)
					Serve(command, HandleWhileRunning);
			}

			return outcome;
		}

		// A managed wait on an STA thread pumps window messages, which could run script callbacks while the script is meant
		// to be stopped, so Windows waits on the native handle. The timeout lets the caller see that the script exited.
		private void WaitForCommand()
		{
#if WINDOWS
			var handle = commandReady.SafeWaitHandle;
			var added = false;

			try
			{
				handle.DangerousAddRef(ref added);
				_ = Keysharp.Internals.Os.Windows.WindowsAPI.WaitForSingleObject(handle.DangerousGetHandle(), 100);
			}
			finally
			{
				if (added)
					handle.DangerousRelease();
			}
#else
			_ = commandReady.WaitOne(100);
#endif
		}

		private Outcome HandleInLoop(DbgpCommand command)
		{
			if (command.Malformed)
			{
				SendError(command, DbgpError.Parse);
				return Outcome.Stay;
			}

			switch (command.Name)
			{
				case "run":
				case "step_into":
				case "step_over":
				case "step_out":
					if (command.Args.Count != 0)
					{
						SendError(command, DbgpError.InvalidOptions);
						return Outcome.Stay;
					}

					BeginContinuation(command);
					return Outcome.Resume;

				case "status":
					SendStatus(command);
					return Outcome.Stay;

				case "break":
					SendBreak(command.TransactionId);
					return Outcome.Stay;

				case "stop":
					lock (gate)
						stopId = command.TransactionId;

					stopRequested = true;
					return Outcome.Stop;

				case "detach":
					Detach(command.TransactionId);
					return Outcome.Resume;

				case "stack_depth":
					Send($"<response command=\"stack_depth\" depth=\"{ScriptFrames().Count}\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\"/>");
					return Outcome.Stay;

				case "stack_get":
					StackGet(command);
					return Outcome.Stay;

				case "context_get":
					ContextGet(command);
					return Outcome.Stay;

				case "property_get":
					PropertyGet(command, valueOnly: false);
					return Outcome.Stay;

				case "property_value":
					PropertyGet(command, valueOnly: true);
					return Outcome.Stay;

				case "property_set":
					PropertySet(command);
					return Outcome.Stay;
			}

			if (!HandleCommon(command))
				SendError(command, DbgpError.Unimplemented);

			return Outcome.Stay;
		}

		private void BeginContinuation(DbgpCommand command)
		{
			var stack = CallStack.Current;
			var tv = stack.Depth > 0 ? script.Threads.CurrentThread : null;

			step = command.Name switch
			{
				"step_into" => Step.Into,
				"step_over" => Step.Over,
				"step_out" => Step.Out,
				_ => Step.None,
			};
			stepDepth = stack.Depth - hiddenFrames;
			stepTv = tv;
			stepThread = tv?.pseudoThreadId ?? 0;

			lock (gate)
			{
				(continuationName, continuationId) = (command.Name, command.TransactionId);

				if (state == State.Break)
					state = State.Running;
			}
		}

		/// <summary>The checkpoint before a statement, on whichever thread runs it. Only the script's main thread stops.</summary>
		internal void OnCheckpoint(CallStack.Frame frame)
		{
			if (state != State.Running || Environment.CurrentManagedThreadId != scriptThreadId)
				return;

			if (stopRequested)
			{
				PerformStop(useThrow: true);
				return;
			}

			var stack = CallStack.Current;
			var depth = stack.Depth;
			var location = frame.Location;
			var forward = false;

			if (guardDepth >= 0)
			{
				if (depth == guardDepth && Site(location, frame.DebugColumn) is var site
					&& site.File == guardFile && site.Line == guardLine && site.Column > guardColumn)
				{
					forward = true;
					guardColumn = site.Column;
				}
				else if (depth <= guardDepth)
					guardDepth = -1;
			}

			var stop = breakRequested;

			if (!stop && !forward)
			{
				stop = step switch
				{
					Step.Into => true,
					Step.Over => !StepThreadRunning() || depth <= stepDepth && IsStepThread(),
					Step.Out => !StepThreadRunning() || depth < stepDepth && IsStepThread(),
					_ => false,
				};

				if (!stop && HasBreakpoints && Site(location) is var at && TakeBreakpoint(at.File, at.Line))
					stop = true;
			}

			if (stop)
				Break(depth, location, column: frame.DebugColumn);
		}

		// Whether the thread a step began in is still running, interrupted or not. A step that outlives its thread stops at
		// the next statement any thread runs, as AutoHotkey's does.
		private bool StepThreadRunning() => stepTv != null && stepTv.pseudoThreadId == stepThread;

		private bool IsStepThread() => script.Threads.CurrentThread.pseudoThreadId == stepThread;

		private void Break(int depth, int location, string reason = "ok", int column = 0)
		{
			var site = location == 0 ? (File: -1, Line: 0, Column: 0) : Site(location, column);
			(guardDepth, guardFile, guardLine, guardColumn) = location == 0 ? (-1, 0, 0, 0) : (depth, site.File, site.Line, site.Column);
			EnterBreak(reason);
		}

		/// <summary>
		/// A function returning, before its frame is popped. A step into, or a step over or out that began in it or deeper,
		/// stops at the line which called it, so a step does not appear to jump from the function to whatever runs next.
		/// The frames above the caller are hidden while it is stopped there.
		/// </summary>
		internal void OnLeave(CallStack.Frame frame)
		{
			if (state != State.Running || step == Step.None || Environment.CurrentManagedThreadId != scriptThreadId)
				return;

			var stack = CallStack.Current;
			var depth = stack.Depth;

			if (depth < 2 || !ReferenceEquals(stack.FrameAt(depth - 1), frame))
				return;

			// The script frame which made the call, past any builtin which passed it on; none when a new thread started it.
			var caller = depth - 2;

			while (caller >= 0 && stack.FrameAt(caller).Function is { IsScript: false })
				caller--;

			if (caller < 0 || stack.FrameAt(caller) is not { Function: not null, Location: not 0 } callerFrame)
				return;

			var callerDepth = caller + 1;

			if (step != Step.Into && (!IsStepThread() || callerDepth >= stepDepth))
				return;

			hiddenFrames = depth - callerDepth;

			try
			{
				Break(callerDepth, callerFrame.Location, column: callerFrame.DebugColumn);
			}
			finally
			{
				hiddenFrames = 0;
			}
		}

		/// <summary>
		/// An error about to be reported, before the stack unwinds. With an exception breakpoint set, as AutoHotkey's, the
		/// script stops there: for "exception" when a try handles it, else for "error".
		/// </summary>
		internal void OnError(bool caught)
		{
			if (state != State.Running || Environment.CurrentManagedThreadId != scriptThreadId
				|| exceptionBreakpoint is not { } breakpoint)
				return;

			// As AutoHotkey, a temporary exception breakpoint is disabled once it fires, where a line breakpoint is removed.
			if (breakpoint.Temporary)
				lock (gate)
				{
					breakpoint.Enabled = false;
					Rearm();
				}

			var stack = CallStack.Current;
			var top = stack.ScriptFrame(stack.Depth - 1);
			Break(stack.Depth, top?.Location ?? 0, caught ? "exception" : "error", top?.DebugColumn ?? 0);
		}

		private void EnterBreak(string reason = "ok")
		{
			string pendingBreak;

			lock (gate)
			{
				if (state != State.Running)
					return;

				state = State.Break;
				// Before the responses below go out, so a command the IDE sends on reading them is queued for this thread.
				inCommandLoop = true;
				pendingBreak = breakId;
				breakId = null;
				breakRequested = false;
			}

			step = Step.None;
			stepTv = null;

			// A break is answered before the continuation it interrupts, where AutoHotkey answers the continuation first. An
			// IDE handling both inspects the script on each, and in the reverse order vscode-autohotkey-debug can resume the
			// script from the continuation's handler before the break's marks it paused. AutoHotkey hides that by reading
			// frames and variables while running; here they are read only while stopped, on the script thread.
			if (pendingBreak != null)
				SendBreak(pendingBreak);

			var (name, id) = TakeContinuation();

			if (id != null)
				SendContinuation(name, id, "break", reason);

			var outcome = CommandLoop();

			lock (gate)
				if (state == State.Break)
					state = State.Running;

			if (outcome == Outcome.Stop)
				PerformStop(useThrow: true);
		}

		// A break the IDE asked for while the script waits for events: it stops there, with whatever script frames the wait
		// interrupted, or none when the script is idle.
		private void IdleBreak()
		{
			if (state != State.Running || !breakRequested || Environment.CurrentManagedThreadId != scriptThreadId)
				return;

			guardDepth = -1;
			EnterBreak();
		}

		/// <summary>
		/// Ends the script through the normal exit path without its OnExit callbacks, as AutoHotkey's stop does, so none can
		/// refuse it or run script code the IDE has asked to end. Checkpoints are ignored from here on.
		/// </summary>
		private void PerformStop(bool useThrow)
		{
			lock (gate)
			{
				if (state is State.Stopping or State.Closed && !stopRequested)
					return;

				if (state != State.Closed)
					state = State.Stopping;
			}

			if (script.hasExited || script.IsDisposed)
				return;

			_ = Keysharp.Internals.Flow.ExitAppInternal(script, Keysharp.Builtins.Flow.ExitReasons.Exit, 0L, useThrow, runExitHandlers: false);
		}

		private void Detach(string transactionId)
		{
			lock (gate)
			{
				if (state == State.Closed)
					return;

				state = State.Closed;
			}

			_ = commandReady.Set();
			var (name, id) = TakeContinuation();

			if (id != null)
				SendContinuation(name, id, "stopped");

			SendContinuation("detach", transactionId, "stopped");
			CloseTransport();
		}

		private void OnDisconnected()
		{
			lock (gate)
			{
				if (state == State.Closed)
					return;

				state = State.Closed;
			}

			_ = commandReady.Set();
			client.Dispose();
		}

		/// <summary>
		/// Ends the session as the script exits: the continuation command in progress and a stop the IDE asked for are
		/// answered as stopped, and the connection is closed.
		/// </summary>
		internal void Close()
		{
			string pendingStop, pendingBreak;

			lock (gate)
			{
				if (state == State.Closed)
					return;

				state = State.Closed;
				pendingStop = stopId;
				pendingBreak = breakId;
				(stopId, breakId) = (null, null);
			}

			_ = commandReady.Set();

			var reason = script.FlowData?.exitReason == Keysharp.Builtins.Flow.ExitReasons.Error ? "error" : "ok";
			var (name, id) = TakeContinuation();

			if (id != null)
				SendContinuation(name, id, "stopped", reason);

			if (pendingBreak != null)
				SendBreak(pendingBreak);

			if (pendingStop != null)
				SendContinuation("stop", pendingStop, "stopped", reason);

			CloseTransport();
		}

		/// <summary>
		/// Sends OutputDebug text to the IDE when it asked for it with the stderr command. True when the IDE asked for it
		/// alone, so it goes nowhere else.
		/// </summary>
		internal bool OutputDebug(string text)
		{
			var mode = stderrMode;

			if (mode == 0 || state == State.Closed)
				return false;

			Send($"<stream type=\"stderr\" encoding=\"base64\">{Dbgp.Base64(text)}</stream>");
			return mode == 2;
		}
	}
}
