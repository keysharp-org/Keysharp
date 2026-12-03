namespace Keysharp.Tests;

public partial class FlowTests : TestRunner
{
	[Test, Category("Flow")]
	public void FlowEnum() => Assert.IsTrue(TestScript("flow-enum", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowExit()
	{
		Assert.IsTrue(HasPassed(RunScript(@"
			FileAppend('pass', '*')
			ExitApp(0)
			FileAppend('fail', '*')
		", "1", true, false, 0)));
		//Keysharp.Builtins.Flow.ResetState();
		Assert.IsTrue(HasPassed(RunScript(@"
			FileAppend('pass', '*')
			ExitApp(2)
			FileAppend('fail', '*')
		", "2", true, false, 2)));
		//Keysharp.Builtins.Flow.ResetState();
		Assert.IsTrue(HasPassed(RunScript(@"
			FileAppend('pass', '*')
			Exit(0)
			FileAppend('fail', '*')
		", "3", true, false, 0)));
		//Keysharp.Builtins.Flow.ResetState();
		Assert.IsTrue(HasPassed(RunScript(@"
			FileAppend('pass', '*')
			Exit(2)
			FileAppend('fail', '*')
		", "4", true, false, 2)));
		//As in AHK, the auto-execute section's Exit code stays pending while a timer keeps the script running, and the
		//timer's thread ending with nothing left running exits with it.
		Assert.IsTrue(HasPassed(RunScript(@"
			SetTimer((*) => FileAppend('pass', '*'), -1)
			Exit(1)
		", "5", true, false, 1)));
		//Keysharp.Builtins.Flow.ResetState();
		if (!Script.IsUiInitializationBlocked)
			Assert.IsTrue(HasPassed(RunScript(@"
				SetTimer((*) => (FileAppend('pass', '*'), Exit(3)), -1)
				Exit(2) ; Exits the auto-exec section, then the UI loop should process the timer
				FileAppend('fail', '*')
			", "6", true, false, 3)));
		//Keysharp.Builtins.Flow.ResetState();
		Assert.IsTrue(HasPassed(RunScript(@"
			SetTimer((*) => (FileAppend('pass', '*'), ExitApp(0)), -1)
			SomeLabel:
			Sleep(1)
			goto SomeLabel
		", "7", true, false, 0)));
		//Targeting an underlying pseudo-thread: the timer marks the auto-execute thread, the later request
		//replaces the pending exit code, and Exit returns the target's ID both times.
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_Thread }
			autoThread := A_Thread
			SetTimer((*) => (autoThread.Exit(6), FileAppend(autoThread.Exit(7) == autoThread.Id ? 'pass' : 'fail', '*')), -1)
			Loop
				Sleep(1)
		", "8", true, false, 7)));
		//The auto-execute thread is the oldest one on its real thread, so it is both Index 1 and Threads[1].
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_Thread, A_RealThread }
			if A_Thread.Index != 1
				ExitApp(1)
			autoId := A_Thread.Id
			SetTimer((*) => FileAppend(A_RealThread.Threads[1].Exit(7) == autoId ? 'pass' : 'fail', '*'), -1)
			Loop
				Sleep(1)
		", "9", true, false, 7)));
		//A pseudo-thread stays reachable through Underlying while it is the one being interrupted.
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_Thread }
			autoId := A_Thread.Id
			SetTimer((*) => FileAppend(A_Thread.Underlying.Id == autoId ? 'pass' : 'fail', '*'), -1)
			Sleep(200)
			ExitApp(0)
		", "10", true, false, 0)));
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_Thread }
			FileAppend('pass', '*')
			A_Thread.Exit(4)
			FileAppend('fail', '*')
		", "11", true, false, 4)));
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_RealThread }
			FileAppend('pass', '*')
			A_RealThread.Threads[1].Exit(5)
			FileAppend('fail', '*')
		", "12", true, false, 5)));
		//A Thread object held past its pseudo-thread's lifetime reports itself inactive and refuses to be
		//exited, rather than silently targeting whichever pseudo-thread reused the pooled slot.
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_Thread, A_RealThread }
			staleThread := 0
			SetTimer(CaptureThread, -1)
			while !staleThread
				Sleep(1)
			SetTimer(CheckStaleThread, -1)
			Loop
				Sleep(1)

			CaptureThread() {
				global staleThread := A_Thread
			}

			CheckStaleThread() {
				global staleThread
				if staleThread.IsActive
					FileAppend('fail', '*')
				try
					staleThread.Exit(9)
				catch TargetError
					FileAppend('pass', '*')
				A_RealThread.Threads[1].Exit(0)
			}
		", "13", true, false, 0)));
		//A Thread object first read while its thread unwinds by Exit reports the code, and keeps it once a later
		//thread reuses the pooled slot.
		Assert.IsTrue(HasPassed(RunScript(@"
			#import KS { A_Thread }
			exited := later := 0
			t0 := A_TickCount
			SetTimer(ExitInTry, -1)
			while !exited && A_TickCount - t0 < 4000
				Sleep(1)
			SetTimer(CaptureLater, -1)
			while !later && A_TickCount - t0 < 4000
				Sleep(1)
			reused := exited && later && later.Index == exited.Index && later.Id != exited.Id
			FileAppend(reused && exited.ExitCode == 5 && !exited.IsActive ? 'pass' : 'fail', '*')
			ExitApp(0)

			ExitInTry() {
				global exited
				try
					Exit(5)
				finally
					exited := A_Thread
			}

			CaptureLater() {
				global later := A_Thread
			}
		", "14", true, false, 0)));
	}

	// Regression for the double-teardown bug (ExitApp/Reload inside an OnExit handler). A nested ExitAppInternal
	// ran the ENTIRE termination sequence (including the __Delete loop over static/global objects) and set
	// hasExited, then the outer call resumed and ran it a SECOND time. A global object's __Delete fires exactly
	// once per teardown, so with the bug it printed twice; the hasExited guard added to ExitAppInternal restores
	// it to exactly once. Headless: no GUI or input required.
	[Test, Category("Flow"), NonParallelizable]
	public void FlowOnExitNestedExitApp()
	{
		var output = RunScript(@"
			class Cleaner {
				__Delete() {
					FileAppend('D', '*')
				}
			}
			g := Cleaner()
			OnExit((*) => ExitApp())
			ExitApp()
		", "flow-onexit-nested-exitapp", true, false, 0);
		var deletes = output.Count(c => c == 'D');
		Assert.That(deletes, Is.EqualTo(1), $"__Delete ran {deletes} time(s) during teardown; expected exactly 1. Raw output: [{output}]");
	}

	// A release made inside a thread takes effect when the last thread ends, as in AHK. Only a script whose
	// auto-execute section has run exits by itself; the C# fixture never runs one.
	[Test, Category("Flow"), NonParallelizable]
	public void FlowExitRequests()
	{
		// No check runs once an exit is committed: a __Delete in the exit sweep that releases and pumps must not
		// re-enter it, which would sweep again.
		Passes(RunScript(@"
			class Cleaner {
				__Delete() {
					SetTimer(Nothing, 0)
					Sleep(20)
					FileAppend(exits = 1 ? 'pass' : 'fail exits ' exits, '*')
				}
			}
			Nothing() {
			}
			Exiting(*) {
				global exits += 1
			}
			exits := 0
			swept := Cleaner()
			OnExit(Exiting)
		", "exit-request-delete", true, false, 0));

		// The rest end the script after auto-execute, which needs the message loop.
		if (Script.IsUiInitializationBlocked)
			return;

		// Persistent(false) inside a thread takes effect when that thread ends, not before.
		Passes(RunScript(@"
			Persistent()
			OnExit(Exiting)
			SetTimer(Release, -1)
			Release() {
				Persistent(false)
				Sleep(50)
				FileAppend('pass', '*')
			}
			Exiting(reason, *) {
				if reason != 'Exit'
					FileAppend(' fail reason ' reason, '*')
			}
		", "exit-request-persistent", true, false, 0));
		// An ExitApp which OnExit vetoes ends the thread which called it, at once, as AHK's EARLY_EXIT does.
		Passes(RunScript(@"
			after := '', start := A_TickCount
			OnExit(Veto)
			SetTimer(VetoedExit, -1)
			Sleep(100)
			OnExit(Veto, 0)
			FileAppend(after = '' && A_TickCount - start < 2000 ? 'pass' : 'fail: ' after, '*')
			Veto(*) => 1
			VetoedExit() {
				ExitApp()
				global after := 'continued'
			}
		", "exit-request-veto", true, false, 0));
		// SetTimer(f, 0): a timer that stops itself ends the script when its thread ends.
		Passes(RunScript(@"
			SetTimer(Tick, 10)
			Tick() {
				static n := 0
				if ++n < 3
					return
				SetTimer(Tick, 0)
				Sleep(50)
				FileAppend('pass', '*')
			}
		", "exit-request-settimer", true, false, 0));
		// A release made while another thread runs takes effect when the last thread ends.
		Passes(RunScript(@"
			Persistent()
			released := false
			SetTimer(Outer, -1)
			Outer() {
				SetTimer(Inner, -1)
				Sleep(100)
				FileAppend(released ? 'pass' : 'fail: Inner did not run', '*')
			}
			Inner() {
				global released := true
				Persistent(false)
			}
		", "exit-request-nested", true, false, 0));
		// The check at a thread end exits with the code that thread's Exit(n) set.
		Passes(RunScript(@"
			Persistent()
			SetTimer(Release, -1)
			Release() {
				Persistent(false)
				FileAppend('pass', '*')
				Exit(3)
			}
		", "exit-request-code", true, false, 3));
		// An Exit(n) in a thread that interrupted another is not left for the script's exit, as in AHK, where only
		// the only running thread's is: the auto-execute section ends later, and the script exits with 0.
		Passes(RunScript(@"
			SetTimer(() => Exit(5), -1)
			Sleep(100)
			FileAppend('pass', '*')
		", "exit-request-interrupted-code", true, false, 0));
		// SetTimer with no function refers to the timer that launched the current thread, even after another
		// timer's thread interrupted it and ended.
		Passes(RunScript(@"
			outerRuns := 0, innerRuns := 0
			SetTimer(Outer, -1)
			SetTimer(Finish, -300)
			Outer() {
				global outerRuns += 1
				if outerRuns = 1 {
					SetTimer(Inner, -1)
					Sleep(50)
					SetTimer(, -1)
				}
			}
			Inner() {
				global innerRuns += 1
			}
			Finish() {
				FileAppend(outerRuns = 2 && innerRuns = 1 ? 'pass' : 'fail ' outerRuns ' ' innerRuns, '*')
			}
		", "exit-request-own-timer", true, false, 0));
		// A failed auto-execute section ends a script nothing keeps running with the reason Error, as in AHK.
		var failed = RunScript(@"
			OnExit((reason, code) => FileAppend('reason ' reason ' ' code ';', '*'))
			throw Error('expected auto-execute failure')
		", "exit-request-autoexec-error", true, false, 1);
		Assert.That(failed, Does.Contain("reason Error 1;"));
		Assert.That(failed, Does.Not.Contain("fail exit"));
#if WINDOWS
		// That exit spends the check the section's end posted: a veto is not followed by a second, stale ask
		// (reason Exit, code 0) before the message the vetoing handler posted exits with 5.
		var vetoed = RunScript(@"
			calls := 0
			OnMessage(0x5555, (*) => ExitApp(5))
			OnExit(Exiting)
			Exiting(reason, code) {
				global calls += 1
				FileAppend('reason ' reason ' ' code ';', '*')
				if calls = 1 {
					DetectHiddenWindows(true)
					PostMessage(0x5555, 0, 0, , A_ScriptHwnd)
					return 1
				}
			}
			throw Error('expected auto-execute failure')
		", "exit-request-autoexec-veto", true, false, 5);
		Assert.That(vetoed, Does.Contain("reason Error 1;reason Exit 5;"));
		Assert.That(vetoed, Does.Not.Contain("fail exit"));
		// OnClipboardChange(f, 0) emptying the chain releases what kept the script running.
		Passes(RunScript(@"
			OnClipboardChange(Changed)
			SetTimer(Remove, -1)
			Changed(*) {
			}
			Remove() {
				OnClipboardChange(Changed, 0)
				Sleep(50)
				FileAppend('pass', '*')
			}
		", "exit-request-clipboard", true, false, 0));
		// A vetoing OnExit is asked once per last-thread end: checks made before the posted one runs join it, and the
		// next check waits for the message's thread to end.
		Passes(RunScript(@"
			calls := 0
			messaged := false
			OnMessage(0x5555, Received)
			OnExit(Exiting)
			SetTimer(Release, -1)
			Release() => Persistent(false)
			Received(*) {
				global messaged := true
			}
			Exiting(reason, *) {
				global calls += 1
				if calls = 1 {
					DetectHiddenWindows(true)
					PostMessage(0x5555, 0, 0, , A_ScriptHwnd)
					return 1
				}
				FileAppend(calls = 2 && messaged && reason = 'Exit' ? 'pass' : 'fail ' calls ' ' messaged ' ' reason, '*')
			}
		", "exit-request-veto", true, false, 0));
#endif

		static void Passes(string output) => Assert.IsTrue(HasPassed(output), $"[{output}]");
	}

	[Test, Category("Flow")]
	public void FlowForIn() => Assert.IsTrue(TestScript("flow-for-in", false));

	[Test, Category("Flow")]
	public void FlowIf() => Assert.IsTrue(TestScript("flow-if", true));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowLoop() => Assert.IsTrue(TestScript("flow-loop", true));

	[Test, Category("Flow")]
	public void FlowLoopParse() => Assert.IsTrue(TestScript("flow-loop-parse", true));

	[Test, Category("Flow")]
	public void FlowLoopFiles() => Assert.IsTrue(TestScript("flow-loop-files", true));

	[Test, Category("Flow")]
	public void FlowLoopRead() => Assert.IsTrue(TestScript("flow-loop-read", true));

	[Test, Category("Internal")]
	public void LoopCleanupAfterDisposeFailure()
	{
		var outer = Loops.Push();
		Loops.Push();
		var enumerator = FailOnDispose().GetEnumerator();
		Assert.IsTrue(enumerator.MoveNext());
		Assert.Throws<InvalidOperationException>(() => Loops.Pop(enumerator));
		Assert.AreSame(outer, Loops.Pop());

		static IEnumerable FailOnDispose()
		{
			try { yield return null; }
			finally { throw new InvalidOperationException(); }
		}
	}

#if WINDOWS

	[Test, Category("Flow")]
	public void FlowLoopReg() => Assert.IsTrue(TestScript("flow-loop-reg", true));

#endif

	[Test, Category("Flow")]
	public void FlowLoopReturn() => Assert.IsTrue(TestScript("flow-loop-return", false));

	[Test, Category("Flow")]
	public void FlowLoopSwitchBreakGoto() => Assert.IsTrue(TestScript("flow-loop-switch-break-goto", true));

	[Test, Category("Flow")]
	public void FlowLoopThrow() => Assert.IsTrue(TestScript("flow-loop-throw", false));

	[Test, Category("Flow"), Category("Curated"), NonParallelizable]
	public void FlowLoopInterrupt() => Assert.IsTrue(TestScript("flow-loop-interrupt", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowMultiStatement() => Assert.IsTrue(TestScript("flow-multi-statement", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowOnError()
	{
		SkipIfUiInitializationBlocked("Error dispatch path differs when UI initialization is blocked.");
		// The script's #ErrorStdOut makes the default error dialog its message on stderr, so the markers there
		// name exactly the errors which got the dialog.
		var previousError = Console.Error;
		using var stderr = new StringWriter();

		try
		{
			Console.SetError(stderr);
			Assert.IsTrue(TestScript("flow-onerror", false));
		}
		finally
		{
			Console.SetError(previousError);
		}

		var shown = stderr.ToString();
		int Count(string marker) => shown.Split("C3D38B48-" + marker).Length - 1;

		foreach (var marker in new[] { "exit-then-zero", "zero-dialog", "inner-throw", "inner-builtin", "rethrown", "dialog-at-throw" })
			Assert.That(Count(marker), Is.EqualTo(1), $"{marker} must get the dialog once. stderr:\n{shown}");

		foreach (var marker in new[] { "exit-then-continue", "one-silent", "thrown-negative", "outer-of-throw", "outer-of-builtin", "exitapp",
				"removed-callback", "located-builtin", "order-", "catch-rethrow", "bare-rethrow", "other-class", "caught", "late-builtin", "nested-other-class" })
			Assert.That(Count(marker), Is.Zero, $"{marker} must get no dialog. stderr:\n{shown}");

		var outputLines = shown.Replace("\r\n", "\n").Split('\n');
		var dialogIndex = System.Array.FindIndex(outputLines, line => line.Contains("C3D38B48-dialog-at-throw", StringComparison.Ordinal));
		Assert.GreaterOrEqual(dialogIndex, 0, shown);
		var expectedFile = System.Text.RegularExpressions.Regex.Escape(Path.Combine(path, "flow-onerror.ahk"));
		Assert.That(outputLines[dialogIndex], Does.Match($"^{expectedFile} \\(\\d+\\) : ==> C3D38B48-dialog-at-throw$"));
		Assert.That(outputLines[dialogIndex + 1], Is.EqualTo("     Specifically: C3D38B48-extra"));

		// A throw nothing catches gets its dialog before the stack unwinds, so ahead of the finally block's line.
		Assert.Less(shown.IndexOf("C3D38B48-dialog-at-throw"), shown.IndexOf("C3D38B48-finally-after-dialog"), $"The dialog must precede the finally block. stderr:\n{shown}");
	}

	// Without a desktop, an uncaught error is reported on stderr as #ErrorStdOut would, which the script does not use.
	[Test, Category("Flow")]
	public void HeadlessUncaughtError()
	{
		if (!File.Exists(TestProcess.Launcher)) Assert.Ignore($"launcher not built at {TestProcess.Launcher}");
		var directory = Directory.CreateTempSubdirectory("ks-headless-error-").FullName;
		using var cleanup = new TestDirectory(directory);
		var script = Path.Combine(directory, "uncaught.ahk");
		File.WriteAllText(script, "#NoTrayIcon\n#Warn StdOut\n#Warn All, StdOut\nthrow Error(\"5F0C-uncaught\")\n");
		var (exitCode, output, error) = TestProcess.Run(TestProcess.Launcher, directory, [script], 60_000);
		Assert.That(exitCode, Is.Not.Zero, error);
		Assert.That(output, Is.Empty);
		Assert.That(error, Does.Contain($"{script} (4) : ==> 5F0C-uncaught"));
	}

	[Test, Category("Flow"), NonParallelizable]
	public void FlowRealThreads() => Assert.IsTrue(TestScript("flow-realthreads", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowThreadPause() => Assert.IsTrue(TestScript("flow-thread-pause", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowWorkerBlockedQueue() => Assert.IsTrue(TestScript("flow-worker-blocked-queue", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowWorkerCriticalDispatch() => Assert.IsTrue(TestScript("flow-worker-critical-dispatch", false));

	// Clear NUnit's ambient context so the headless runtime installs the context a standalone script uses.
	[Test, Category("Flow"), NonParallelizable]
	public void FlowHeadlessAmbientContext()
		=> RunHeadless(() => Assert.IsTrue(TestScript("flow-headless-ambient-context", false)));

	[TestCase("Persistent"), TestCase("Timer"), TestCase("Hotkey"), TestCase("Hotstring")]
	[Category("Flow"), Category("Curated")]
	public void FlowHeadlessPersistence(string source) => RunHeadless(() =>
	{
		var script = $"Mode := \"{source}\"\n#Include \"{Path.Combine(path, "flow-headless-persistence.ahk")}\"\n";
		Assert.That(RunScript(script, "headless-persistence", true, false).Trim(), Is.EqualTo("pass"));
	});

	private static void RunHeadless(Action action)
	{
		var previous = Environment.GetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS");
		var previousContext = SynchronizationContext.Current;
		Environment.SetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS", "1");
		SynchronizationContext.SetSynchronizationContext(null);

		try
		{
			action();
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext(previousContext);
			Environment.SetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS", previous);
		}
	}

	// Forces the headless branch, where there is no UI framework to marshal through. Without it a display
	// is present and RunMainWindow takes the GUI path, so this scenario never reaches the code it covers.
	[Test, Category("Flow"), NonParallelizable]
	public void FlowRealThreadHeadlessMarshal()
	{
		var previous = Environment.GetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS");
		Environment.SetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS", "1");

		try
		{
			Assert.IsTrue(TestScript("flow-realthread-headless-marshal", false));
		}
		finally
		{
			Environment.SetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS", previous);
		}
	}

	[Test, Category("Flow")]
	public void FlowSwitch() => Assert.IsTrue(TestScript("flow-switch", false));

	[Test, Category("Flow")]
	public void FlowTryCatch() => Assert.IsTrue(TestScript("flow-trycatch", false));

	[TestCase(false), TestCase(true), Category("Flow"), Category("Curated"), Category("Internal")]
	public void FinalReleaseWaitsForDeferredExit(bool vetoFirst) => RunHeadless(() =>
	{
		var context = UseQueuedMainContext();
		var scheduler = s.MainEventScheduler;
		var mainThread = Thread.CurrentThread;
		var previousExitCode = Environment.ExitCode;
		using var released = new ManualResetEventSlim();
		using var firstExit = new ManualResetEventSlim();
		using var returned = new ManualResetEventSlim();
		var exitCodes = new List<long>();
		var stayedAlive = true;
		Exception producerFailure = null;
		var producer = new Thread(() =>
		{
			try
			{
				if (!released.Wait(2000))
					throw new TimeoutException("The main loop did not release its last pending work.");

				PostExit(41);

				if (vetoFirst)
				{
					if (!firstExit.Wait(2000))
						throw new TimeoutException("The deferred exit did not reach OnExit.");

					PostExit(42);
				}
			}
			catch (Exception ex)
			{
				producerFailure = ex;
				s.hasExited = true;
				scheduler.SignalPump();
			}

			void PostExit(int code)
			{
				// Wait until the main loop has chosen to block or return, without letting the exit post decide for it.
				var settled = SpinWait.SpinUntil(() => returned.IsSet
					|| (mainThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 2000);
				stayedAlive &= settled && !returned.IsSet;
				s.SetPendingExitCode(code);
				s.ExitIfNotPersistent();
				_ = scheduler.EnqueueCallback(context.DrainAll);
			}
		}) { IsBackground = true };

		Keysharp.Internals.Flow.noUiPumpScore++;
		try
		{
			producer.Start();
			try
			{
				s.RunMainWindow("headless-deferred-exit", () =>
				{
					_ = Builtins.Flow.OnExit(new KeysharpFunc((Func<object, object, object>)((reason, code) =>
					{
						exitCodes.Add(Convert.ToInt64(code));
						firstExit.Set();
						return vetoFirst && exitCodes.Count == 1 ? 1L : 0L;
					})));
					s.AdjustPendingSchedulerWork(1);
					_ = scheduler.EnqueueCallback(() =>
					{
						s.AdjustPendingSchedulerWork(-1);
						released.Set();
					});
					return 0L;
				}, false, true);
			}
			catch (Builtins.Flow.UserRequestedExitException) { }
		}
		finally
		{
			returned.Set();
			_ = producer.Join(5000);
			Keysharp.Internals.Flow.noUiPumpScore--;
			Environment.ExitCode = previousExitCode;
		}

		Assert.That(producerFailure, Is.Null);
		Assert.That(stayedAlive, Is.True, "Only the posted exit check may end the headless loop, including after an OnExit veto.");
		Assert.That(exitCodes, Is.EqualTo(vetoFirst ? new long[] { 41, 42 } : new long[] { 41 }));
	});

	[Test, Category("Flow"), Category("Internal")]
	public void WaitPredicateConsumesTimeout()
	{
		_ = UseQueuedMainContext();
		var dispatched = false;
		_ = s.EventScheduler.EnqueueCallback(() => dispatched = true);

		Assert.IsFalse(Keysharp.Internals.Flow.WaitUntil(() =>
		{
			Thread.Sleep(20);
			return false;
		}, 1, 100));
		Assert.IsFalse(dispatched, "An expired wait must return before dispatching more work.");
	}

	[TestCase(false), TestCase(true), Category("Flow"), Category("Internal")]
	public void CompletionWakesForeignUiContext(bool completeOnNativeLoop)
	{
		if (completeOnNativeLoop)
			SkipIfUiInitializationBlocked("The native UI loop is unavailable in this test host.");

		var previousContext = s.UIThreadContext;
		_ = UseQueuedMainContext();
		var completion = new TaskCompletionSource();
#if WINDOWS
		using var nativeContext = completeOnNativeLoop ? new WindowsFormsSynchronizationContext() : null;
#else
		var app = Application.Instance;
#endif
		long postedAt = 0;
		var completer = new Thread(() =>
		{
			Thread.Sleep(75);
			postedAt = Environment.TickCount64;

			if (completeOnNativeLoop)
#if WINDOWS
				nativeContext.Post(_ => completion.SetResult(), null);
#else
				app.AsyncInvoke(() => completion.SetResult());
#endif
			else
				completion.SetResult();
		}) { IsBackground = true };

		try
		{
			completer.Start();
			// The host context is never drained. Both a scheduler wake and native dispatch must still end
			// this wait without relying on the five-second deadline.
			Assert.IsTrue(Keysharp.Internals.Flow.WaitForCompletion(completion.Task, 5000));
			Assert.That(Environment.TickCount64 - postedAt, Is.LessThan(2000), "The completion did not wake its waiter.");
		}
		finally
		{
			_ = completer.Join(5000);
			s.UIThreadContext = previousContext;
		}
	}

	// An event's launch catch filter copies the frames before the finally blocks which pop them run.
	[Test, Category("Flow"), Category("Internal")]
	public void ForeignExceptionStack()
	{
		var context = UseQueuedMainContext();
		Error err = null;
		var onError = new KeysharpFunc((Func<object, object, object>)((error, _) =>
		{
			err = (Error)error;
			return 1L;
		}));
		_ = Errors.OnError(onError);
		var registry = new CallbackRegistry(threadName: "Event");
		_ = registry.ModifyEventHandlers(Functions.Func(ThrowForeign), 1);
		registry.InvokeEventHandlers(0L);
		context.DrainAll();

		Assert.That(err, Is.Not.Null);
		Assert.That(err.Message, Is.EqualTo("C3D38B48-foreign"));
		Assert.IsTrue(err.What.EndsWith(nameof(ThrowForeign), StringComparison.Ordinal), err.What);
		Assert.That(err.Extra, Is.EqualTo(typeof(InvalidOperationException).FullName));
		Assert.IsTrue(err.Stack.StartsWith($"[{err.What}]", StringComparison.Ordinal), err.Stack);
		Assert.That(err.Stack.Contains(typeof(InvalidOperationException).FullName, StringComparison.Ordinal), Is.False, err.Stack);
		Assert.That(err.Stack, Does.Contain("> Event"));

		var inner = new InvalidOperationException();
		var stack = CallStack.Current;
		var depth = stack.PushBoundary("Origin");
		CallStack.Remember(inner);
		stack.Pop(depth);
		CallStack.Remember(new ApplicationException("wrapper", inner));
		Assert.That(CallStack.Recall(inner).Stack, Does.Contain("> Origin"));
	}

	private static object ThrowForeign(object _) => throw new InvalidOperationException("C3D38B48-foreign");

	[Test, Category("Flow"), Category("Internal")]
	public void HotIfStackBoundary()
	{
		var stack = "";
		var criterion = new KeysharpFunc((Func<object, object>)(_ =>
		{
			stack = new Error("probe").Stack;
			return 1L;
		}));

		Assert.That(HotkeyDefinition.EvaluateCriterion(s, criterion, HotCriterionEnum.IfCallback, "F1", null), Is.EqualTo(1L));
		Assert.That(stack, Does.Contain("> #HotIf"));
	}

	// The error dialog quotes the two lines before the error and the two after, skipping blank and comment lines.
	[Test, Category("Flow"), Category("Internal")]
	public void ErrorDialogExcerpt()
	{
		var lines = "x := 1\n\n; a comment\n\ty := 2\nz := 3\nw := 4\n\nv := 5\nu := 6".Split('\n');
		var nl = Environment.NewLine;
		Assert.That(CallStack.Excerpt(lines, 5), Is.EqualTo($"\t001: x := 1{nl}\t004: y := 2{nl}▶\t005: z := 3{nl}\t006: w := 4{nl}\t008: v := 5{nl}"));
		Assert.That(CallStack.Excerpt(lines, 1), Is.EqualTo($"▶\t001: x := 1{nl}\t004: y := 2{nl}\t005: z := 3{nl}"));
		Assert.That(CallStack.Excerpt(lines, 9), Is.EqualTo($"\t006: w := 4{nl}\t008: v := 5{nl}▶\t009: u := 6{nl}"));
	}

	[Test, Category("Flow")]
	public void InvalidCatchClass()
	{
		foreach (var (source, name) in new[]
		{
			("try 0\ncatch MissingClass\n 0\n", "MissingClass"),
			("try 0\ncatch HashMap\n 0\n", "HashMap"),
			("F(Error) {\ntry 0\ncatch Error\n 0\n}\n", "Error"),
			("class C {\n}\nF(C) {\ntry 0\ncatch C\n 0\n}\n", "C"),
		})
		{
			var diagnostics = LoweringDiagnostics.Diagnostics(source);
			Assert.IsTrue(System.Array.Exists(diagnostics, d => d.EndsWith($"Invalid catch class: {name}")),
				$"Expected an invalid catch class diagnostic for {name}, got: " + string.Join("; ", diagnostics));
		}
	}

	[Test, Category("Flow"), NonParallelizable]
	public void FlowTryInterrupt() => Assert.IsTrue(TestScript("flow-try-interrupt", false));

	//Collections tests already test foreach in C#, so just test the script here.
	[Test, Category("Flow")]
	public void FlowUntil() => Assert.IsTrue(TestScript("flow-until", true));

	[Test, Category("Flow")]
	public void FlowUsing() => Assert.IsTrue(TestScript("flow-using", false));

	[Test, Category("Flow"), NonParallelizable]
	public void FlowWhile() => Assert.IsTrue(TestScript("flow-while", true));
}
