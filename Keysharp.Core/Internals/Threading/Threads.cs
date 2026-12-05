using Keysharp.Builtins;
namespace Keysharp.Internals.Threading
{
	public class Threads
	{
		private readonly Script script;

		/// <summary>
		/// Each thread has its own TVM. This means the main UI thread gets one, and worker threads get their own.
		/// This allows the hook thread to run #HotIf evaluations separately without interfering with the main thread.
		/// It could conceivably lead to more threads being in existence than the user allowed, for a very brief moment.
		/// This shouldn't be a problem though.
		/// Note that we use ThreadLocal<T> here because it allows initialization for each thread, whereas
		/// [ThreadStatic] doesn't.
		/// Always add 1 because a dummy entry is always added in the constructor.
		/// Add the emergency reserve so synchronous unbufferable emergencies can exceed the normal limit safely.
		/// </summary>
		private readonly ThreadLocal<ThreadVariableManager> tvm;

		// The pseudo-thread running on this real thread.
		[ThreadStatic]
		private static ThreadVariables current;

		/// <summary>The current pseudo-thread of <see cref="Script.TheScript"/>; never null while a script exists.</summary>
		internal static ThreadVariables Current
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => current is { } tv && ReferenceEquals(tv.owner, Script.TheScript) ? tv : RefreshCurrent();
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static ThreadVariables RefreshCurrent() => Script.TheScript?.Threads.EnsureCurrentThreadVariables();

		// This script's current pseudo-thread, which differs from Current only for a script other than TheScript, such as the
		// owner of a pump posted before another script replaced it.
		internal ThreadVariables CurrentThread => current is { } tv && ReferenceEquals(tv.owner, script) ? tv : EnsureCurrentThreadVariables();

		private ThreadVariableManager ThreadVariableManagerForCurrentThread => tvm.Value;

		// The thread beneath the current one, which is the idle thread for one launched while the script was idle. The
		// auto-execute thread is AHK's thread #0, which has nothing beneath it.
		internal ThreadVariables UnderlyingThread
			=> CurrentThread.kind == ThreadKind.Auto ? null : ThreadVariableManagerForCurrentThread.threadVars.TryPeekSecond();

		internal int ActivePseudoThreadCount => ThreadVariableManagerForCurrentThread.PseudoThreadCount;

		/// <summary>
		/// Whether a new pseudo-thread may interrupt the ones on this real thread, AHK's g_AllowInterruption. It is per real
		/// thread, as AHK's is per its one thread, so a Send sleeping on a RealThread does not hold off the main thread's
		/// hotkeys.
		/// </summary>
		internal bool allowInterruption = true;

		/// <summary>
		/// How many of this real thread's pseudo-threads are paused, the idle one included: AHK's g_nPausedThreads, which
		/// holds off every timer while it is above zero. Per real thread for the same reason as <see cref="allowInterruption"/>.
		/// </summary>
		internal int pausedThreadCount;

		/// <summary>
		/// Whether timers may run in the current pseudo-thread. This is the runtime's own state, so the
		/// scheduler and Flow read it here; the script-facing <c>A_Thread.AllowTimers</c> wraps this property.
		/// </summary>
		internal bool AllowTimers
		{
			get => CurrentThread?.configData.allowTimers ?? true;
			set => SetAllowTimers(CurrentThread, value);
		}

		/// <summary>
		/// Sets whether timers may run in one pseudo-thread, waking the scheduler when they again may — an
		/// overdue timer is otherwise waited out rather than run at the moment it becomes allowed.
		/// </summary>
		internal void SetAllowTimers(ThreadVariables tv, bool value)
		{
			if (tv != null)
				tv.configData.allowTimers = value;

			if (value)
				script.CurrentSchedulerIfCreated?.WakeForTimerCheck();
		}

		internal void SetPriority(ThreadVariables target, long value)
		{
			var previous = target.priority;
			target.priority = value;

			if (value < previous)
				script.CurrentSchedulerIfCreated?.WakeForTimerCheck();
		}

		internal Threads(Script script)
		{
			this.script = script ?? throw new ArgumentNullException(nameof(script));
			var tvmSize = (int)script.MaxThreadsTotal + Script.maxEmergencyThreads + 1;
			//No trackAllValues: nothing enumerates them, and tracking would pin every thread's manager for as long
			//as this Script lives -- one per thread per create-dispose cycle in a host that makes many.
			tvm = new ThreadLocal<ThreadVariableManager>(() => new ThreadVariableManager(script, tvmSize));
			_ = EnsureCurrentThreadVariables();
		}

		internal ThreadVariables EnsureCurrentThreadVariables()
		{
			var tvmLocal = ThreadVariableManagerForCurrentThread;

			//Ensure there is always one thread in existence for reference purposes, but do not increment the actual thread counter.
			return current = tvmLocal.threadVars.Index != 0
				   ? tvmLocal.threadVars.TryPeek()
				   : tvmLocal.PushThreadVariables(0, true, false);
		}

		public bool TryBeginThread(out ThreadVariables tv)
		{
			var skip = !allowInterruption;
			return TryPushThreadVariables(0, skip, false, true, false, out tv);
		}

		public bool TryBeginEmergencyThread(out ThreadVariables tv)
		{
			var skip = !allowInterruption;
			return TryPushThreadVariables(0, skip, false, true, true, out tv);
		}

		internal bool TryReserveThreadCount(bool allowEmergencyOverflow = false)
		{
			while (true)
			{
				var existingCount = Volatile.Read(ref script.totalExistingThreads);

				if (existingCount >= script.MaxThreadsTotal)
				{
					if (!allowEmergencyOverflow)
						return false;

					if (existingCount >= script.MaxThreadsTotal + Script.maxEmergencyThreads)
						return false;
				}

				if (Interlocked.CompareExchange(ref script.totalExistingThreads, existingCount + 1, existingCount) == existingCount)
					return true;
			}
		}

		public void EndThread(ThreadVariables tv, bool checkThread = false)
		{
			if (tv == null)
				return;

			tv.task = false;
			tv.IsPaused = false;   // A thread exited while paused no longer holds off timers.

			var autoExecute = tv.kind == ThreadKind.Auto;         // read before the pop recycles the slot
			var stack = CallStack.Current;
			var invocationModule = tv.callStackInvocationModule;
			tv.callStackInvocationModule = null;
			stack.Pop(Math.Min(stack.Depth, tv.callStackDepth));
			PopThreadVariables(tv, checkThread);
			stack.InvocationModule = invocationModule;
			var remaining = Interlocked.Decrement(ref script.totalExistingThreads);

			// An ExitApp inside the pseudo-thread disposes the script before this unwind runs; resolving a
			// scheduler then would throw and replace the in-flight UserRequestedExitException.
			if (script.IsDisposed)
				return;

			script.EventScheduler.SchedulePump();
			script.ScheduleBlockedEventSchedulers();

			// AHK checks at every last-thread end (ResumeUnderlyingThread), which is where a release made inside a
			// thread takes effect: Persistent(false), a deleted timer, a stopped hook. One that does not exit forgets
			// an Exit's pending code, as AHK's does, except at the auto-execute section's end, which keeps it as AHK's does.
			if (remaining == 0 && !script.ExitIfNotPersistent() && !autoExecute)
				script.ForgetPendingExitCode();

			// With nothing paused here and no pause shown, the resumed thread cannot be paused, so the common case
			// costs these two reads.
			if (pausedThreadCount != 0 || script.showsPaused)
			{
				var resumed = CurrentThread;

				if (resumed.IsPaused != script.showsPaused)
					script.UpdatePauseIndicators();

				// The thread beneath this one may have been paused while it was interrupted, by Pause(1), A_IsPaused
				// or thr.Paused. Those only set a flag; this is the point AHK observes it, when the underlying thread
				// resumes. The idle thread has nothing to resume, so pausing it only holds off timers, as in AHK.
				if (resumed.IsPaused && ActivePseudoThreadCount != 0)
					Keysharp.Internals.Flow.WaitWhilePaused(resumed);
			}
		}

		internal bool TryPushThreadVariables(long priority, bool skipUninterruptible,
				bool isCritical, bool inc, bool allowEmergencyOverflow, out ThreadVariables tv, ThreadKind kind = ThreadKind.None)
		{
			tv = null;

			if (inc)
			{
				// Module auto-execute is synchronous work and keeps its isolated context beyond the event-thread limit.
				if (kind == ThreadKind.Auto)
					Interlocked.Increment(ref script.totalExistingThreads);
				else if (!TryReserveThreadCount(allowEmergencyOverflow))
					return false;
			}

			var manager = ThreadVariableManagerForCurrentThread;
			tv = manager.PushThreadVariables(priority, skipUninterruptible, isCritical, kind);

			if (tv == null)
			{
				// Roll back counter (if we incremented it) and undo pause. The reservation may have hidden a release
				// from a check made meanwhile, so the last one to go checks, as a thread end would.
				if (inc && Interlocked.Decrement(ref script.totalExistingThreads) == 0)
					script.ExitIfNotPersistent();

				return false;
			}

			current = tv;
			var stack = CallStack.Current;
			tv.callStackInvocationModule = stack.InvocationModule;
			tv.callStackDepth = stack.PushThread(kind);
			stack.InvocationModule = null;

			//We successfully pushed—and if inc == true, we’ve already counted it
			tv.task = true;

			// A new thread is never paused, so only a paused one it interrupts shows otherwise.
			if (script.showsPaused)
				script.UpdatePauseIndicators();

			return true;
		}

		internal bool AnyThreadsAvailable()
		{
			return Volatile.Read(ref script.totalExistingThreads) < script.MaxThreadsTotal;
		}

		/// <summary>
		/// Requests that <paramref name="targetThread"/> exit with <paramref name="exitCode"/>. The current
		/// pseudo-thread exits immediately (by throw); any other one is marked and unwinds when it next reaches an
		/// exit-enabled TryDoEvents safe point. A later request wins until the target actually exits.
		/// </summary>
		/// <returns>The targeted pseudo-thread's ID.</returns>
		internal long RequestExit(ThreadVariables targetThread, int exitCode)
		{
			if (targetThread == null)
				return 0L;

			targetThread.requestedExitCode = exitCode;

			if (ReferenceEquals(targetThread, ThreadVariableManagerForCurrentThread.threadVars.TryPeek()))
				ThrowIfExitRequested(targetThread);

			return targetThread.pseudoThreadId;
		}

		/// <summary>Requests that the current pseudo-thread exit. Does not return.</summary>
		internal long RequestExit(int exitCode)
			=> RequestExit(ThreadVariableManagerForCurrentThread.threadVars.TryPeek(), exitCode);

		/// <summary>The pseudo-thread stack manager of the calling real thread.</summary>
		internal ThreadVariableManager CurrentManager => ThreadVariableManagerForCurrentThread;

		/// <summary>
		/// The script-visible <c>KeysharpThread</c> for the current pseudo-thread (<c>A_Thread</c>), created on first
		/// read or when Exit unwinds the thread, and cached on the pooled <see cref="ThreadVariables"/> so repeated reads
		/// do not allocate.
		/// </summary>
		internal Keysharp.Builtins.KeysharpThread CurrentThreadObject
			=> Keysharp.Builtins.KeysharpThread.Wrap(ThreadVariableManagerForCurrentThread, CurrentThread);

		/// <summary>
		/// An Exit inside a callback run within another thread's call, such as an OnError callback or an inline COM event,
		/// ends only the callback (AHK EARLY_EXIT), so the thread takes back its exit state.
		/// </summary>
		internal readonly struct ExitState
		{
			private readonly ThreadVariables tv;
			private readonly int? requested;
			private readonly object recorded;

			internal ExitState(ThreadVariables tv)
			{
				this.tv = tv;
				requested = tv.requestedExitCode;
				recorded = tv.threadObject?.RecordedExitCode;
			}

			internal void Restore()
			{
				tv.requestedExitCode = requested;

				if (tv.threadObject is { } thread)
					thread.RecordedExitCode = recorded;
			}
		}

		internal void ThrowIfExitRequested(ThreadVariables tv)
		{
			if (tv.requestedExitCode is not int exitCode)
				return;

			// The code lives on the wrapper, which outlives the pooled slot, so it is made here when nothing has read it yet
			// and a first read during the unwind still finds the code. Only an exiting thread pays for it.
			Keysharp.Builtins.KeysharpThread.Wrap(ThreadVariableManagerForCurrentThread, tv).RecordedExitCode = (long)exitCode;

			// As in AHK, the code is left for the exit that may follow only when this is the only running thread.
			if (Volatile.Read(ref script.totalExistingThreads) <= 1)
				script.SetPendingExitCode(exitCode);

			throw new Keysharp.Builtins.Flow.UserRequestedExitException();
		}

		internal bool IsInterruptible()
		{
			if (!allowInterruption)
				return false;

			if (Volatile.Read(ref script.totalExistingThreads) == 0)//Before _ks_UserMainCode() starts to run.1
				return true;

			var tv = CurrentThread;

			if (!tv.isCritical//Added this whereas AHK doesn't check it. We should never make a critical thread interruptible.
					&& !tv.allowThreadToBeInterrupted // Those who check whether g->AllowThreadToBeInterrupted==false should then check whether it should be made true.
					&& tv.UninterruptibleDuration > -1 // Must take precedence over the below.  g_script.mUninterruptibleTime is not checked because it's supposed to go into effect during thread creation, not after the thread is running and has possibly changed the timeout via 'Thread "Interrupt"'.
					&& Environment.TickCount64 - tv.threadStartTick >= tv.UninterruptibleDuration// See big comment section above.
					&& !script.FlowData.callingCritical // In case of "Critical" on the first line.  See v2.0 comment above.
			   )
			{
				// Once the thread becomes interruptible by any means, g->ThreadStartTime/UninterruptibleDuration
				// can never matter anymore because only Critical (never "Thread Interrupt") can turn off the
				// interruptibility again, and it resets g->UninterruptibleDuration.
					tv.allowThreadToBeInterrupted = true; // Avoids issues with 49.7 day limit of 32-bit TickCount, and also helps performance future callers of this function (they can skip most of the checking above).

					if (!tv.isCritical)
						tv.configData.peekFrequency = ThreadVariables.DefaultPeekFrequency;
				}

			return tv.allowThreadToBeInterrupted;
		}

		internal void LaunchThreadInMain(Action act, long priority = 0, bool skipUninterruptible = false,
							 bool isCritical = false, ThreadKind kind = ThreadKind.None)
		{
			try
			{
				script.UIEventScheduler.EnqueueThreadLaunch(priority, skipUninterruptible, isCritical, act, kind);
			}
			catch (Exception ex) when (ex.InnerException is not null)
			{
				ExceptionDispatchInfo.Throw(ex.InnerException);
			}
		}

		internal void PopThreadVariables(ThreadVariables tv, bool checkThread = false)
		{
			var manager = ThreadVariableManagerForCurrentThread;
			manager.PopThreadVariables(tv, checkThread);
			current = manager.threadVars.TryPeek();
		}
	}
}
