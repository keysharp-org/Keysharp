using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

#if LINUX
using Keysharp.Internals.Linux;

namespace Keysharp.Internals.Window.Linux.Wayland
{
	/// <summary>
	/// Positions Keysharp's own top-level windows on Wayland. A GTK/Eto client cannot set its own
	/// xdg-toplevel position (Eto's <c>window.Location</c> is a silent no-op on Wayland), so, as
	/// <c>WinMove</c> does for foreign windows, the active compositor backend moves the window once it has
	/// been mapped. This is the one place that tells the compositor about our windows, so what it holds is
	/// never contradicted by another path.
	///
	/// <para>The form's GTK window says when there is a compositor window to talk to: mapping creates one and
	/// unmapping destroys it, whichever path hid the form. A mapped form is correlated with its compositor window
	/// once, through a reservation made before Show or a unique temporary app_id; a metadata match is allowed
	/// only when the compositor also reports this process as the owner, and an unproven match is never mutated.
	/// Resolved compositor ids are claimed so two Keysharp windows cannot resolve to the same one. The binding
	/// lasts until the form is unmapped, so later requests cost no lookup.</para>
	///
	/// <para>Each move is a compositor round-trip, so moves requested through <see cref="Position"/> run on a
	/// background thread and are coalesced per form (latest position wins). A rapid stream of Moves, such as a
	/// Highlight tracking a moving target, collapses to the most recent position instead of queuing.
	/// <c>Gui.Move</c> and <c>WinMove</c> go through <see cref="MoveResize"/> instead, which applies on the
	/// caller's thread as AutoHotkey's do, serialized with that background pass.</para>
	///
	/// <para>This is best-effort: a brief map-then-move is unavoidable (Wayland maps the window where the
	/// compositor chooses, then it is moved), and on compositors that cannot move windows (foreign-toplevel-only:
	/// sway/COSMIC) it degrades to a no-op.</para>
	/// </summary>
	internal static class WaylandOwnToplevels
	{
		private const string NormalAppId = "keysharp";
		private const string CorrelationAppIdPrefix = "keysharp.self.";

		private sealed class FormState
		{
			internal TaskCompletionSource<WaylandWindowInfo> CorrelationCompletion;
			internal int CorrelationGeneration;       // the map CorrelationCompletion is searching for
			internal nint FormHandle;
			internal Eto.Forms.Window Form;
			internal nint CompositorHandle;          // resolved compositor window handle; 0 until correlated
			internal string CompositorId = "";       // its id, kept for claim bookkeeping
			internal string Title = "";
			internal int TargetX = WindowInfoBase.Unchanged;
			internal int TargetY = WindowInfoBase.Unchanged;
			internal int MatchW;
			internal int MatchH;
			internal bool Busy;                       // a reconcile pass is running for this form
			internal bool Dirty;                      // ...and a request arrived after it read the desired state
			internal bool RemoveBorder;               // strip the server-side titlebar
			internal bool KeepAbove;                  // assert keep-above (Eto +AlwaysOnTop is a no-op on Wayland)
			internal bool SkipTaskbar;                // hide from taskbar/pager/switcher (GTK's hint is X11-only)
			internal object Opacity;                  // whole-window alpha (null = never asked for)
			internal nint AppliedTo;                  // the compositor window Applied was pushed to
			internal Traits Applied = Traits.None;    // ...and what it was told, so a pass only issues what changed
			internal bool PositionSettled;            // a placement has been verified (or given up on) once; see ApplyPosition
			internal FormWindowState? PendingWindowState; // maximize/minimize/restore to reassert via the backend
			internal bool PendingActivate;            // focus through the backend once mapped; a client cannot focus itself
			internal Action ReleaseFixedSize;         // undoes HoldFixedSizeUntilMapped once the map is past
			internal Point SurfaceOrigin;             // where the compositor last said this form's surface starts
			internal long SurfaceTick;                // ...and when, since the user can move the window at any time
			internal bool SurfaceKnown;               // false = the compositor could not say
			internal bool Mapped;                     // GTK has the window mapped, the only time the compositor has one
			internal int MapGeneration;               // counts maps, so a correlation is only ever for the current one
			internal bool CorrelationFailed;          // no compositor window was found on the last attempt
			internal long RetryCorrelationAt;         // a late compositor publication can recover on the same map
			internal bool Retired;
			internal readonly object Applying = new(); // held while telling the compositor, by the background pass or a caller

			// The traits the compositor is to be told, in the shape Applied records what it has been told.
			internal Traits Wanted => new(TargetX, TargetY, RemoveBorder, KeepAbove, SkipTaskbar, Opacity);
		}

		/// <summary>
		/// What a compositor window has already been told. Compared against the desired state so a pass issues only
		/// what differs, and paired with the handle it was told to: unmapping destroys the xdg-toplevel, so a window
		/// shown again is a different one and everything is pushed afresh with nothing to invalidate by hand.
		/// </summary>
		private readonly record struct Traits(int X, int Y, bool Border, bool Above, bool Taskbar, object Opacity)
		{
			internal static readonly Traits None = new(WindowInfoBase.Unchanged, WindowInfoBase.Unchanged, false, false, false, null);
		}

		private static readonly object sync = new();
		private static readonly Dictionary<nint, FormState> states = new();
		private static readonly HashSet<string> claimedIds = new();
		private readonly record struct EventAlias(nint FormHandle, ulong ServiceHandle, string CompositorId);
		private static readonly Dictionary<nint, EventAlias> eventAliases = new();
		//The app_id a form is being correlated under, while that is in flight. See CurrentAppId.
		private static readonly Dictionary<nint, string> correlationAppIds = new();
		//Forms with a reservation the compositor accepted and Correlate has not yet resolved, with the tick it
		//expires compositor-side. Correlation waits for the reservation (and its grace) for these -
		//and only while the record can still answer; a plain Show whose form is never correlated must not tax
		//a much later window op. Every other window keeps the plain search.
		private static readonly Dictionary<nint, long> pendingReservations = new();
		private static int prewarmed;

		// Mapping and compositor publication are asynchronous; wait for their state updates within one budget.
		private const int CorrelateTimeoutMs = 1000;
		private const int CorrelateRetryMs = 20;
		private const int CorrelateMissRetryMs = 250;
		private const int ReservedGeometryRetryMs = 4;
		// How long a reservation is given to be consumed before the app_id/metadata search starts alongside it.
		private const int ReservationGraceMs = 250;
		//A reservation only has to outlive the Show that follows it; anything longer is a stale entry waiting
		//to capture an unrelated window of ours.
		private const int ReservationTtlMs = 2000;
		// Allow the frame (which includes server-side decorations) to be larger than the requested
		// client size when matching by size.
		private const int SizeTolerance = 120;
		// A just-mapped window is still subject to the compositor's OWN initial placement, which can land after
		// our first move and silently overwrite it, so verify the move actually stuck and re-issue while it
		// hasn't. Bounded: a compositor that genuinely can't move windows costs this fixed delay once, not a spin.
		private const int PositionVerifyAttempts = 8;
		private const int PositionVerifyDelayMs = 50;
		// Longer than the compositor's own placement takes to land after map (~150 ms measured on Muffin).
		private const int PositionHoldMs = 250;
		private const int SelfResizeWaitMs = 500;
		private const int PositionTolerance = 2;

		internal static bool IsSupported => Platform.Desktop.IsWaylandSession && WaylandBackend.Current != null;

		internal static void Reset()
		{
			lock (sync)
			{
				// Retired first, so a pass still running for one of them cannot claim an id again afterwards.
				foreach (var state in states.Values)
					RetireStateLocked(state);

				states.Clear();
				claimedIds.Clear();
				correlationAppIds.Clear();
				pendingReservations.Clear();
				eventAliases.Clear();
			}
		}

		internal static Eto.Forms.Window GetTrackedWindow(nint handle)
		{
			lock (sync)
				return states.TryGetValue(handle, out var state) && state.Form is { IsDisposed: false }
					? state.Form : null;
		}

		/// <summary>
		/// The app_id a form should be carrying right now: the caller's value, unless a correlation is matching
		/// this window, in which case its unique token wins until it is done.
		/// <para>
		/// The Wayland app_id is single-valued and has two writers: the taskbar icon wants <c>keysharp</c> on every
		/// window, and correlation needs something unique on one. The icon's write is deferred to an AsyncInvoke
		/// while the window is still unmapped, which is the normal case at Shown, so it can land in the middle of
		/// a correlation. Routing both writers through here keeps the token in place until the match is done.
		/// </para>
		/// </summary>
		internal static string CurrentAppId(Eto.Forms.Window form, string baseAppId)
		{
			var formHandle = form is { IsDisposed: false } ? form.Handle : 0;

			if (formHandle == 0)
				return baseAppId;

			lock (sync)
				return correlationAppIds.TryGetValue(formHandle, out var token) ? token : baseAppId;
		}

		/// <summary>
		/// Claim the next window this process creates, so the compositor can name it for us afterwards instead of
		/// our having to recognise it - and place it, if a position is given, before it is ever painted.
		/// <para>
		/// A client cannot tell which compositor window is its own: at creation the window has no title, no app_id
		/// and no geometry, and stamping a temporary app_id to find it afterwards is both slow and defeated by
		/// anything else writing that value. Reserving BEFORE the window is shown sidesteps all of it - the process
		/// id is enough for the compositor to know the window is ours, and it hands back the cookie we chose.
		/// </para>
		/// <para>
		/// Best-effort: false on a compositor with no such support, leaving <see cref="Correlate"/> to search for
		/// the window.
		/// </para>
		/// </summary>
		internal static bool ReserveWindow(Eto.Forms.Window form, int x, int y)
		{
			//IsSupported before the handle: reading form.Handle on X11 forces a native window id.
			if (!IsSupported)
				return false;

			//FIFO pairing gives the oldest reservation to the next window this process maps, which is only
			//sound while three things hold: reservations are issued on the UI thread, immediately before the
			//Show that maps the window with no pump point between, and the bridge call waits WITHOUT
			//interruption (a hotkey pseudo-thread launched mid-wait could Show a window of its own between
			//this call and ours). Off the UI thread the ordering guarantee is gone, so do not reserve at all.
			if (Script.TheScript?.IsOnMainThread != true)
				return false;

			var formHandle = form?.Handle ?? 0;

			if (formHandle == 0
					|| WaylandBackend.Current?.TryReserveWindow((ulong)formHandle.ToInt64(), x, y, ReservationTtlMs) != true)
				return false;

			lock (sync)
				pendingReservations[formHandle] = Environment.TickCount64 + ReservationTtlMs;

			return true;
		}

		/// <summary>
		/// Shows a resizable window as fixed-size until the compositor has mapped it, then runs
		/// <paramref name="release"/> on the UI thread to make it resizable again.
		/// <para>
		/// A tiling compositor decides whether to tile a window when it maps it, and floats a fixed-size one at
		/// its own size. Keep-above is floating there, so an always-on-top window that maps resizable is first
		/// tiled and then floated with the tile's geometry, losing the size it was shown at. The reconcile pass
		/// that mapping the window starts releases the hold once correlation has found the mapped window or
		/// given up on it.
		/// </para>
		/// </summary>
		internal static void HoldFixedSizeUntilMapped(Eto.Forms.Window form, Action release)
		{
			if (!IsSupported || form is not { Resizable: true } || release == null)
				return;

			var formHandle = form.Handle;

			if (formHandle == 0)
				return;

			form.Resizable = false;
			var state = Track(form, formHandle, form.Title, 0, 0);

			lock (sync)
				state.ReleaseFixedSize = release;
		}

		/// <summary>
		/// Connects the window sessions on a background thread when the script creates its first window of its
		/// own, so the first <see cref="Position"/> does not pay for that while the window is already on screen
		/// in the wrong place. Only the connections are made; nothing is listed. No-op off Wayland.
		/// </summary>
		internal static void Prewarm()
		{
			if (!Platform.Desktop.IsWaylandSession || Interlocked.Exchange(ref prewarmed, 1) != 0)
				return;

			new Thread(() =>
			{
				try
				{
					// Each connection reports the backend as it opens, so resolving it afterwards costs no probe.
					_ = DesktopClient.Current.OpenSession(LinuxPermissionScope.WindowMonitoring);
					_ = DesktopClient.Current.OpenSession(LinuxPermissionScope.WindowControl);
					_ = WaylandBackend.Current;
				}
				catch
				{
				}
			}) { IsBackground = true, Name = "Keysharp desktop prewarm" }.Start();
		}

		/// <summary>
		/// Request that our own window (identified by <paramref name="form"/>) be
		/// moved so its top-left sits at screen (<paramref name="x"/>, <paramref name="y"/>). Either
		/// coordinate may be <see cref="WindowInfoBase.Unchanged"/> to leave it untouched.
		/// <paramref name="title"/> and the match size are used only to correlate the window. <paramref name="activate"/>
		/// asks the compositor to focus it as well, once.
		/// Returns immediately; the move runs asynchronously, or once the window is mapped. No-op off
		/// Wayland or when there is no capable backend.
		/// </summary>
		internal static void Position(Eto.Forms.Window form, string title, int x, int y, int matchW, int matchH, bool removeBorder = false, bool keepAbove = false, bool skipTaskbar = false, bool activate = false)
		{
			var formHandle = form?.Handle ?? 0;

			if (formHandle == 0 || !IsSupported)
				return;

			var asserts = x != WindowInfoBase.Unchanged || y != WindowInfoBase.Unchanged
						  || removeBorder || keepAbove || skipTaskbar || activate;

			// Registration is local; a plain Show starts no compositor work until a query needs it.
			var state = Track(form, formHandle, title, matchW, matchH);

			// A later Show that does not activate withdraws the focus an earlier one asked for and has yet to get.
			if (!activate)
				lock (sync)
					state.PendingActivate = false;

			if (!asserts)
				return;

			lock (sync)
			{
				if (x != WindowInfoBase.Unchanged) state.TargetX = x;
				if (y != WindowInfoBase.Unchanged) state.TargetY = y;
				if (removeBorder) state.RemoveBorder = true;
				if (keepAbove) state.KeepAbove = true;
				if (skipTaskbar) state.SkipTaskbar = true;
				if (activate) state.PendingActivate = true;

				if (state.Mapped)
					Reconcile(state);
			}
		}

		/// <summary>
		/// The handle one of our own windows is known by in Eto/GTK, given the handle the compositor knows it by.
		/// <para>
		/// Every window of ours ends up with BOTH, because a client cannot place itself on Wayland and so has to
		/// be correlated to its compositor window to be moved at all. Only the compositor's handle reaches the
		/// window enumeration, though, and a script never sees that one - <c>Gui.Hwnd</c>, and therefore every
		/// comparison a script makes against it, is the Eto handle. So the enumeration has to hand back the Eto
		/// handle for a window of ours, which is what this resolves.
		/// </para>
		/// <para>
		/// Reads only what correlation has already cached, so it costs no IPC and cannot itself correlate: a
		/// window that has never been shown simply is not found, and the caller leaves the compositor's handle
		/// alone.
		/// </para>
		/// </summary>
		internal static bool TryGetFormHandle(nint compositorHandle, out nint formHandle)
		{
			formHandle = 0;

			if (compositorHandle == 0 || !IsSupported)
				return false;

			lock (sync)
			{
				foreach (var state in states.Values)
				{
					if (state.CompositorHandle != compositorHandle)
						continue;

					if (!IsCurrentLocked(state) || !state.Mapped || state.FormHandle == 0)
						return false;

					formHandle = state.FormHandle;
					return true;
				}
			}

			return false;
		}

		/// <summary>
		/// The form a compositor window belongs to, for a query that holds only the window: the active window, or one
		/// in a listing. <paramref name="attempted"/> is shared by every window of one listing, so a listing costs
		/// each form at most one correlation; across listings, which are polled, a miss backs off as any other does.
		/// </summary>
		internal static bool TryResolveFormHandle(WaylandWindowInfo window, HashSet<nint> attempted, out nint formHandle)
		{
			if (TryGetFormHandle(window.Handle, out formHandle))
				return true;

			if (Keysharp.Internals.Input.Hooks.HookThread.InHookCallback || !MayBeUnboundOwn(window) || !IsSupported)
				return false;

			// A query with no form left to correlate does not wait for the UI thread.
			lock (sync)
				if (!states.Values.Any(state => IsQueryCorrelatableLocked(state) && !attempted.Contains(state.FormHandle)))
					return false;

			var app = Eto.Forms.Application.Instance;
			var backend = WaylandBackend.Current;
			if (app == null || backend == null)
				return false;

			formHandle = app.IsUIThread ? ResolveFormHandle(backend, window, attempted)
				: app.Invoke(() => ResolveFormHandle(backend, window, attempted));
			return formHandle != 0;
		}

		// A reported foreign owner is definitive, while an unknown one can still be ours. A window without a
		// readable frame cannot be bound yet.
		private static bool MayBeUnboundOwn(WaylandWindowInfo window)
			=> (window.PID <= 0 || window.PID == Environment.ProcessId) && window.HasFrame;

		internal static nint ResolveEventHandle(nint compositorHandle)
		{
			lock (sync)
				return eventAliases.TryGetValue(compositorHandle, out var alias) ? alias.FormHandle : compositorHandle;
		}

		internal static nint ResolveEventHandle(WaylandWindowInfo window)
		{
			bool Matches(EventAlias alias) => alias.ServiceHandle == window.ServiceHandle
				&& (!window.HasKnownField(WaylandWindowFields.CompositorId) || alias.CompositorId == window.CompositorId);

			lock (sync)
			{
				if (eventAliases.TryGetValue(window.Handle, out var current) && Matches(current))
					return current.FormHandle;

				// Snapshot queries can prune a closed window's synthetic handle before its event reaches us.
				foreach (var alias in eventAliases.Values)
					if (Matches(alias)) return alias.FormHandle;
			}

			return window.Handle;
		}

		internal static void RetireEventAlias(WaylandWindowInfo window)
		{
			lock (sync)
				foreach (var handle in eventAliases.Where(pair => pair.Value.ServiceHandle == window.ServiceHandle
					&& pair.Value.CompositorId == window.CompositorId).Select(pair => pair.Key).ToArray())
					eventAliases.Remove(handle);
		}

		private static nint ResolveFormHandle(IWaylandBackend backend, WaylandWindowInfo window, HashSet<nint> attempted)
		{
			if (TryGetFormHandle(window.Handle, out var formHandle))
				return formHandle;

			if (!MayBeUnboundOwn(window))
				return 0;

			FormState[] pending;
			lock (sync)
				pending = states.Values.Where(IsQueryCorrelatableLocked).ToArray();

			foreach (var state in pending)
			{
				// Claimed before correlating, since a query nested in its pumping must not start another.
				if (state.Form is not { IsDisposed: false, Visible: true } form || !attempted.Add(state.FormHandle))
					continue;

				var size = form.GetSize();
				_ = Track(form, state.FormHandle, form.Title, size.Width, size.Height);

				if (Correlate(backend, state)?.Handle == window.Handle)
					return TryGetFormHandle(window.Handle, out formHandle) ? formHandle : 0;
			}

			return 0;
		}

		private static bool IsQueryCorrelatableLocked(FormState state)
			=> IsCurrentLocked(state) && state.Mapped && state.CompositorHandle == 0 && !IsBackingOffLocked(state);

		private static bool IsBackingOffLocked(FormState state)
			=> state.CorrelationFailed && Environment.TickCount64 < state.RetryCorrelationAt;

		//The window can be dragged, tiled or maximized at any moment and a Wayland client is never told, so the
		//origin is only ever a snapshot; one frame is as current as anything on screen can be. A form nothing can
		//answer for is re-asked far less often, since that only changes when it is correlated.
		private const long surfaceOriginValidMs = 16;
		private const long surfaceOriginMissMs = 500;

		/// <summary>
		/// Where the form's surface starts, which is what its own toolkit coordinates are relative to: a Wayland
		/// client is never told where it sits, so only the compositor can say.
		/// <para>
		/// Reads the correlation already cached and never starts one. Correlation pumps the message loop, and this
		/// is reached from hit tests and from pointer motion, where dispatching an event mid-read would re-enter.
		/// An uncorrelated form is simply not found, leaving the caller uncorrected.
		/// </para>
		/// </summary>
		internal static bool TryGetSurfaceOrigin(Eto.Forms.Window form, out Point origin)
		{
			origin = default;
			//Asking a disposed form for its handle throws rather than answering.
			var formHandle = form is { IsDisposed: false } ? form.Handle : 0;

			if (formHandle == 0 || !IsSupported)
				return false;

			FormState state;
			nint compositorHandle;
			int generation;

			lock (sync)
			{
				if (!states.TryGetValue(formHandle, out state) || !state.Mapped)
					return false;

				if (Environment.TickCount64 - state.SurfaceTick < (state.SurfaceKnown ? surfaceOriginValidMs : surfaceOriginMissMs))
				{
					origin = state.SurfaceOrigin;
					return state.SurfaceKnown;
				}

				compositorHandle = state.CompositorHandle;
				generation = state.MapGeneration;
			}

			//Outside the lock: this is IPC, and every other holder of it is on the placement path.
			var backend = WaylandBackend.Current;
			var known = false;

			if (compositorHandle != 0 && backend != null)
			{
				if (backend.TryGetWindow(compositorHandle, out var info, out var notFound))
					known = TryGetSurfaceOrigin(form, info, out origin);
				else if (notFound)
					Unbind(state, generation, compositorHandle);
			}

			lock (sync)
			{
				if (!IsBoundLocked(state, generation, compositorHandle))
					return false;

				// Timestamp after the round trip so a slow answer is not already expired.
				state.SurfaceOrigin = origin;
				state.SurfaceTick = Environment.TickCount64;
				state.SurfaceKnown = known;
			}

			return known;
		}

		internal static bool TryGetSurfaceOrigin(Eto.Forms.Window form, WaylandWindowInfo info, out Point origin)
		{
			var surface = info?.SurfaceGeometry ?? Rectangle.Empty;
			origin = new Point(surface.X, surface.Y);

			if (surface.Width > 0 && surface.Height > 0)
				return true;

			if (info?.HasFrame != true
				|| form is not { IsDisposed: false } || Eto.Forms.Application.Instance?.IsUIThread != true
				|| form.ToNative() is not Gtk.Window { IsMapped: true } gtkWindow
				|| gtkWindow.Gravity != Gdk.Gravity.NorthWest
				|| !GLib.GType.FromName("GdkWaylandWindow").IsInstance(gtkWindow.Window.Handle))
				return false;

			// GTK's Wayland position is the frame's shadow inset within the surface.
			gtkWindow.GetPosition(out var x, out var y);
			origin = new Point(info.FrameGeometry.X - x, info.FrameGeometry.Y - y);
			return true;
		}

		/// <summary>
		/// Resolves the form's compositor identity when necessary, then returns the surface origin. This may
		/// pump while correlation completes, so callers use it only for an explicit screen-coordinate query;
		/// pointer and event paths continue to use the cached-only <see cref="TryGetSurfaceOrigin"/>.
		/// </summary>
		internal static bool TryResolveSurfaceOrigin(Eto.Forms.Window form, out Point origin)
		{
			if (TryGetSurfaceOrigin(form, out origin))
				return true;

			origin = default;
			return TryGetOwnWindow(form, out var info) && TryGetSurfaceOrigin(form, info, out origin);
		}

		/// <summary>Queries a mapped form's compositor window, correlating it until bound for the current map.
		/// False when its global geometry cannot be queried.</summary>
		internal static bool TryGetOwnWindow(Eto.Forms.Window form, out WaylandWindowInfo info)
		{
			info = null;
			var backend = WaylandBackend.Current;
			var formHandle = IsSupported && form is { IsDisposed: false } ? form.Handle : 0;

			if (formHandle == 0 || backend == null)
				return false;

			var size = form.GetSize();
			var state = Track(form, formHandle, form.Title, size.Width, size.Height);
			nint handle;
			int generation;

			lock (sync)
			{
				if (!IsCurrentLocked(state) || !state.Mapped)
					return false;

				handle = state.CompositorHandle;
				generation = state.MapGeneration;
			}

			if (handle != 0)
			{
				if (backend.TryGetWindow(handle, out info, out var notFound))
					lock (sync)
						return IsBoundLocked(state, generation, info.Handle);

				if (!notFound)
					return false;

				Unbind(state, generation, handle);
			}

			// Correlation picks from the window list, whose geometry can predate the compositor's placement of a
			// new window, so answer with an explicit query as for a window already bound.
			if (CorrelateCore(backend, state, retryNow: true) is not { } correlated
					|| !backend.TryGetWindow(correlated.Handle, out info))
				return false;

			lock (sync)
				return IsBoundLocked(state, generation, info.Handle);
		}

		/// <summary>
		/// Reassert a window state (maximize / minimize / restore) on our own window through the compositor
		/// backend. Eto's <c>WindowState</c> setter (gtk_window_(un)maximize / iconify, i.e. an xdg-toplevel
		/// request) is the primary path and works on most compositors, but some drop a client's request, so
		/// driving the backend too makes it stick. Best-effort and asynchronous; no-op off Wayland or without
		/// a capable backend. <paramref name="title"/> and the match size correlate the window, exactly like
		/// <see cref="Position"/>.
		/// </summary>
		internal static void SetWindowState(Eto.Forms.Window form, string title, int matchW, int matchH, FormWindowState windowState)
		{
			var formHandle = form?.Handle ?? 0;

			if (formHandle == 0 || !IsSupported)
				return;

			var state = Track(form, formHandle, title, matchW, matchH);

			lock (sync)
			{
				state.PendingWindowState = windowState;

				if (state.Mapped)
					Reconcile(state);
			}
		}

		/// <summary>
		/// Set whole-window opacity on one of our own windows (AHK alpha: 0 transparent, 255 opaque, "Off" opaque).
		/// A Wayland client cannot make its own surface translucent, so the request goes through the compositor
		/// backend. Returns false only when the compositor cannot do this at all, which is what makes
		/// <c>WinSetTransparent</c> raise its OSError there.
		/// </summary>
		internal static bool SetTransparency(Eto.Forms.Window form, string title, int matchW, int matchH, object alpha)
		{
			var formHandle = form?.Handle ?? 0;
			var backend = WaylandBackend.Current;

			if (formHandle == 0 || !IsSupported || backend?.SupportsTransparency != true)
				return false;

			var state = Track(form, formHandle, title, matchW, matchH);
			nint handle;

			lock (sync)
			{
				state.Opacity = alpha;
				handle = state.CompositorHandle;

				// Not bound yet: the pass started here, or the map of a form not yet shown, applies it. Setting
				// transparency before Show is ordinary usage.
				if (handle == 0)
				{
					if (state.Mapped)
						Reconcile(state);

					return true;
				}
			}

			// Issued here when the compositor already knows the window, so the caller gets the real result and a
			// WinGetTransparent straight after reads back what was just set rather than racing a background pass.
			lock (state.Applying)
			{
				int generation;
				lock (sync)
				{
					if (!IsCurrentLocked(state) || !state.Mapped || state.CompositorHandle != handle)
						return false;
					generation = state.MapGeneration;
				}

				if (!backend.TrySetTransparency(handle, alpha))
					return false;

				lock (sync)
				{
					if (IsBoundLocked(state, generation, handle))
					{
						state.Applied = (state.AppliedTo == handle ? state.Applied : Traits.None) with { Opacity = alpha };
						state.AppliedTo = handle;
					}
				}

				return true;
			}
		}

		/// <summary>
		/// Moves and sizes one of our own windows for <c>Gui.Move</c> and <c>WinMove</c>, after the toolkit has been
		/// asked for the size. A client cannot place its toplevel on Wayland, and a compositor may ignore it resizing
		/// itself, as Hyprland does for a floating window. The position becomes the target, so a window not mapped
		/// yet is placed when it is. A mapped one is changed now, on the calling thread, so a read straight after
		/// sees the result, as in AutoHotkey. False when a requested position could not be applied.
		/// </summary>
		internal static bool MoveResize(Eto.Forms.Window form, Rectangle bounds, bool setPos, bool setSize)
		{
			var formHandle = form?.Handle ?? 0;
			var backend = WaylandBackend.Current;

			if (formHandle == 0 || !IsSupported || backend == null)
				return false;

			var size = form.GetSize();
			var state = Track(form, formHandle, form.Title, size.Width, size.Height);

			lock (sync)
			{
				if (setPos && bounds.X != WindowInfoBase.Unchanged) state.TargetX = bounds.X;
				if (setPos && bounds.Y != WindowInfoBase.Unchanged) state.TargetY = bounds.Y;

				if (!state.Mapped)
					return true;
			}

			if (!backend.SupportsWindowMove || !TryBind(backend, state, out var handle))
				return !setPos;

			lock (state.Applying)
			{
				int generation;
				lock (sync)
				{
					if (!IsCurrentLocked(state) || !state.Mapped || state.CompositorHandle != handle)
						return !setPos;
					generation = state.MapGeneration;
				}

				var resize = setSize && form.Resizable;
				var place = setPos;
				var rect = bounds;

				// A fixed-size window resizes itself on the toolkit's next frame, and a compositor that keeps a floating
				// window's centre as it resizes (Hyprland) would carry it off its corner, so it is placed again once
				// that has landed, where AutoHotkey keeps it.
				if (setSize && !resize)
				{
					if (backend.TryGetWindow(handle, out var own, out var gone))
					{
						var frame = own.FrameGeometry;

						if (own.HasKnownField(WaylandWindowFields.Frame)
								&& ((bounds.Width != WindowInfoBase.Unchanged && bounds.Width != frame.Width)
									|| (bounds.Height != WindowInfoBase.Unchanged && bounds.Height != frame.Height)))
						{
							WaitForSelfResize(backend, state, generation, handle, frame.Width, frame.Height);
							place = true;
							if (rect.X == WindowInfoBase.Unchanged) rect.X = frame.X;
							if (rect.Y == WindowInfoBase.Unchanged) rect.Y = frame.Y;
						}
					}
					else if (gone)
					{
						Unbind(state, generation, handle);
						return !setPos;
					}
				}

				if (!place && !resize)
					return true;

				if (!backend.TryMoveResizeWindow(handle, rect, place, resize))
					return !setPos;

				ForgetSurfaceOrigin(state, generation, handle);

				if (place)
				{
					lock (sync)
					{
						if (IsBoundLocked(state, generation, handle))
						{
							// A window's first placement can still lose to the compositor's own, so the background pass
							// verifies it. After that the move stands, and the pass is told it need not repeat it.
							if (!state.PositionSettled)
								Reconcile(state);
							else
							{
								state.Applied = (state.AppliedTo == handle ? state.Applied : Traits.None)
									with { X = state.TargetX, Y = state.TargetY };
								state.AppliedTo = handle;
							}
						}
					}
				}

				return true;
			}
		}

		// Caller holds sync. Mark dirty before testing Busy so a running pass sees the new request.
		private static void Reconcile(FormState state)
		{
			state.Dirty = true;

			if (state.Busy)
				return;

			state.Busy = true;
			new Thread(() => Worker(state)) { IsBackground = true, Name = "Keysharp own window" }.Start();
		}

		// Refresh correlation metadata and watch newly tracked forms.
		private static FormState Track(Eto.Forms.Window form, nint formHandle, string title, int matchW, int matchH)
		{
			FormState state;
			bool created;

			lock (sync)
			{
				created = !states.TryGetValue(formHandle, out state);

				if (created)
					states[formHandle] = state = new FormState { FormHandle = formHandle, Form = form };

				state.Title = title ?? "";
				if (matchW > 0) state.MatchW = matchW;
				if (matchH > 0) state.MatchH = matchH;
			}

			if (created)
				Watch(state, form);

			return state;
		}

		// Watch GTK so hiding or disposing through any caller invalidates the compositor binding.
		private static void Watch(FormState state, Eto.Forms.Window form)
		{
			var app = Eto.Forms.Application.Instance;

			if (app != null && !app.IsUIThread)
			{
				app.Invoke(() => Watch(state, form));
				return;
			}

			if (form.IsDisposed || form.ToNative() is not Gtk.Window window)
			{
				Retire(state);
				return;
			}

			window.Mapped += (_, _) => OnMapped(state);
			window.Unmapped += (_, _) => OnUnmapped(state);
			window.Destroyed += (_, _) => Retire(state);
			form.Closed += (_, _) => Retire(state);

			if (window.IsMapped)
				OnMapped(state);
		}

		private static void OnMapped(FormState state)
		{
			lock (sync)
			{
				if (!IsCurrentLocked(state))
					return;

				state.Mapped = true;
				state.MapGeneration++;
				state.CorrelationFailed = false;
				state.RetryCorrelationAt = 0;

				// Whatever the compositor was told went with the window the last unmap destroyed.
				if (state.Wanted != Traits.None || state.PendingWindowState.HasValue || state.PendingActivate
						|| state.ReleaseFixedSize != null)
					Reconcile(state);
			}
		}

		private static void OnUnmapped(FormState state)
		{
			lock (sync)
			{
				if (!IsCurrentLocked(state))
					return;

				state.Mapped = false;
				// The Show that asked for focus is over with its window; a later one asks for itself.
				state.PendingActivate = false;
				UnbindLocked(state);
			}
		}

		private static void Retire(FormState state)
		{
			lock (sync)
			{
				if (state.Retired)
					return;

				if (states.TryGetValue(state.FormHandle, out var current) && ReferenceEquals(current, state))
				{
					_ = states.Remove(state.FormHandle);
					_ = pendingReservations.Remove(state.FormHandle);
				}

				RetireStateLocked(state);
			}
		}

		// The compositor's window is gone, so the next request correlates the form afresh, and the first placement
		// of the window it gets next can lose to the compositor's own again.
		private static void UnbindLocked(FormState state)
		{
			if (state.CompositorId.Length > 0)
				_ = claimedIds.Remove(state.CompositorId);

			state.CompositorHandle = 0;
			state.CompositorId = "";
			state.AppliedTo = 0;
			state.Applied = Traits.None;
			state.PositionSettled = false;
			state.SurfaceKnown = false;
			state.SurfaceTick = 0;
		}

		private static void Unbind(FormState state, int generation, nint handle)
		{
			lock (sync)
				if (IsBoundLocked(state, generation, handle))
					UnbindLocked(state);
		}

		/// <summary>The compositor's handle for a mapped form, correlating it once per map. A bound form costs no
		/// request: the binding is dropped when the form is unmapped or a query reports the window gone.</summary>
		private static bool TryBind(IWaylandBackend backend, FormState state, out nint handle)
		{
			int generation;
			lock (sync)
			{
				handle = state.CompositorHandle;
				generation = state.MapGeneration;

				if (!IsCurrentLocked(state) || !state.Mapped)
					return false;

				if (handle != 0)
					return true;
			}

			handle = Correlate(backend, state)?.Handle ?? 0;
			lock (sync)
				return handle != 0 && IsBoundLocked(state, generation, handle);
		}

		private static bool IsCurrentLocked(FormState state)
			=> state is { Retired: false };

		private static bool IsBindableLocked(FormState state, int mapGeneration)
			=> IsCurrentLocked(state) && state.Mapped && state.MapGeneration == mapGeneration;

		private static bool IsBoundLocked(FormState state, int mapGeneration, nint handle)
			=> IsBindableLocked(state, mapGeneration) && state.CompositorHandle == handle;

		private static void RetireStateLocked(FormState state)
		{
			if (state == null)
				return;

			state.Retired = true;
			UnbindLocked(state);

			if (correlationAppIds.TryGetValue(state.FormHandle, out var token)
				&& token.StartsWith(CorrelationAppIdPrefix, StringComparison.Ordinal))
				_ = correlationAppIds.Remove(state.FormHandle);
		}

		// Drive the form's desired state into the compositor until it is up to date and nothing new has arrived.
		private static void Worker(FormState state)
		{
			try
			{
				while (true)
				{
					lock (sync)
					{
						if (!IsCurrentLocked(state))
							return;

						state.Dirty = false;
					}

					var backend = WaylandBackend.Current;
					var live = backend != null && TryBind(backend, state, out _);

					// Correlation waits for the compositor to list the window, which it does once mapped, so the
					// tiling decision is behind us whether it found the window or gave up.
					ReleaseFixedSize(state);

					if (live)
						lock (state.Applying)
							Push(backend, state);

					lock (sync)
					{
						if (!IsCurrentLocked(state))
							return;

						if (!state.Dirty)
						{
							state.Busy = false;
							return;
						}
					}
				}
			}
			catch
			{
				ReleaseFixedSize(state);

				lock (sync)
					if (IsCurrentLocked(state))
						state.Busy = false;
			}
		}

		// Push changed traits while holding state.Applying. Unmapping invalidates the applied state.
		private static void Push(IWaylandBackend backend, FormState state)
		{
			nint handle;
			FormWindowState? ws;
			bool activate;
			Traits want, have;
			int generation;

			lock (sync)
			{
				if (!IsCurrentLocked(state) || !state.Mapped || state.CompositorHandle == 0)
					return;

				handle = state.CompositorHandle;
				generation = state.MapGeneration;
				ws = state.PendingWindowState;
				// A state change is a one-shot reassert; repeating it would undo a later user action.
				state.PendingWindowState = null;
				activate = state.PendingActivate;
				state.PendingActivate = false;
				want = state.Wanted;
				have = state.AppliedTo == handle ? state.Applied : Traits.None;
			}

			// Reassert maximize/minimize/restore via the backend (Eto already issued the GTK request; this makes it
			// stick on compositors that drop a client's xdg-toplevel state request).
			if (ws.HasValue && !backend.TrySetWindowState(handle, ws.Value))
				lock (sync)
					if (IsBoundLocked(state, generation, handle)
						&& !state.PendingWindowState.HasValue)
						state.PendingWindowState = ws;

			var applied = have;

			if ((want.X != WindowInfoBase.Unchanged || want.Y != WindowInfoBase.Unchanged)
					&& (want.X != have.X || want.Y != have.Y) && backend.SupportsWindowMove)
				if (ApplyPosition(backend, state, generation, handle, want.X, want.Y))
					applied = applied with { X = want.X, Y = want.Y };

			// The traits GTK cannot express on Wayland go AFTER the move: a freshly mapped window may not be fully
			// decorated at correlation time, so removing the border before it is drawn doesn't stick, while doing it
			// once the move round-trip has settled does.
			if (want.Border && !have.Border)
				if (backend.TrySetNoBorder(handle, true))
					applied = applied with { Border = true };

			// GTK's skip-taskbar hint only exists on X11, so a +ToolWindow overlay is listed in the
			// taskbar/pager/switcher like a normal window here until the compositor is told otherwise.
			if (want.Taskbar && !have.Taskbar)
				if (backend.TrySetSkipTaskbar(handle, true))
					applied = applied with { Taskbar = true };

			// Eto's +AlwaysOnTop (gtk keep-above) is a no-op on Wayland — a client can't keep itself above.
			if (want.Above && !have.Above)
				if (backend.TrySetAlwaysOnTop(handle, true))
					applied = applied with { Above = true };

			// Nor can a client make its own surface translucent.
			if (want.Opacity != null && !Equals(want.Opacity, have.Opacity))
				if (backend.TrySetTransparency(handle, want.Opacity))
					applied = applied with { Opacity = want.Opacity };

			// Focus goes last, once the window is where and how it was asked for. A client cannot focus itself on
			// Wayland, and Mutter refuses focus on map to a window that an always-on-top window overlaps. The request
			// is not retried, so a refusal cannot surface as focus on a later, unrelated pass such as a WinMove.
			if (activate)
				_ = backend.TryActivateWindow(handle);

			lock (sync)
			{
				if (IsBoundLocked(state, generation, handle))
				{
					state.AppliedTo = handle;
					state.Applied = applied;
				}
			}
		}

		// Move the window and make the move STICK. The compositor's initial placement for a freshly mapped
		// window can be applied AFTER ours: the move round-trip reports success, or a reservation has already put
		// the window there, yet it ends up at the compositor's default spot (Muffin moves a window mapped at its
		// reserved position there about 100 ms later). So the first placement is held for a while, re-issued
		// whenever the frame leaves the target. Only the axes actually requested are checked, so a one-axis move
		// isn't retried forever over the axis we never set.
		private static bool ApplyPosition(IWaylandBackend backend, FormState state, int generation,
			nint handle, int tx, int ty)
		{
			bool settled;

			lock (sync)
			{
				if (!IsBoundLocked(state, generation, handle))
					return false;

				settled = state.PositionSettled;
			}

			var rect = new Rectangle(tx, ty, WindowInfoBase.Unchanged, WindowInfoBase.Unchanged);

			// A window a reservation placed before it was painted needs no move, but still needs the hold.
			if (settled || !TryAtTarget(backend, state, generation, handle, tx, ty, out var placed) || !placed)
			{
				var moved = backend.TryMoveResizeWindow(handle, rect, true, false);

				if (moved)
					ForgetSurfaceOrigin(state, generation, handle);

				// Later drag frames need only the mutation acknowledgement.
				if (settled || !moved)
					return moved;
			}

			var deadline = Environment.TickCount64 + PositionVerifyAttempts * PositionVerifyDelayMs;
			var heldSince = Environment.TickCount64;

			while (Environment.TickCount64 - heldSince < PositionHoldMs && Environment.TickCount64 < deadline)
			{
				// A newer target (the next frame of a drag) supersedes this placement: leave it unsettled and let
				// the worker loop re-read the target, so the move that actually matters is the one we verify.
				lock (sync)
				{
					if (!IsBoundLocked(state, generation, handle)
						|| tx != state.TargetX || ty != state.TargetY)
						return false;
				}

				_ = DesktopClient.Current.WindowChangeSignal.WaitWithoutInterruption(PositionVerifyDelayMs);

				if (!TryAtTarget(backend, state, generation, handle, tx, ty, out var atTarget))
					break;

				if (atTarget)
					continue;

				heldSince = Environment.TickCount64;

				if (backend.TryMoveResizeWindow(handle, rect, true, false))
					ForgetSurfaceOrigin(state, generation, handle);
			}

			// Settled on success, on an unreadable frame, and on exhausting the budget alike: it is spent once per
			// window either way, so a compositor whose reported geometry never matches (a frame origin we measure
			// differently) can't make every later move pay for it.
			lock (sync)
				if (IsBoundLocked(state, generation, handle))
					state.PositionSettled = true;

			return true;
		}

		// The origin cached before our own move would place the window's controls where it was.
		private static void ForgetSurfaceOrigin(FormState state, int generation, nint handle)
		{
			lock (sync)
				if (IsBoundLocked(state, generation, handle))
					state.SurfaceTick = 0;
		}

		private static bool TryAtTarget(IWaylandBackend backend, FormState state, int generation, nint handle,
			int tx, int ty, out bool atTarget)
		{
			atTarget = false;

			if (!backend.TryGetWindow(handle, out var info, out var notFound) || info == null)
			{
				if (notFound)
					Unbind(state, generation, handle);

				return false;
			}

			var frame = info.FrameGeometry;
			atTarget = (tx == WindowInfoBase.Unchanged || Math.Abs(frame.X - tx) <= PositionTolerance)
				&& (ty == WindowInfoBase.Unchanged || Math.Abs(frame.Y - ty) <= PositionTolerance);
			return true;
		}

		// Locate our mapped window in the compositor's list. A miss can be late publication, so background
		// attempts back off briefly while explicit queries may retry at once.
		private static WaylandWindowInfo Correlate(IWaylandBackend backend, FormState state)
			=> CorrelateCore(backend, state, retryNow: false);

		private static WaylandWindowInfo CorrelateCore(IWaylandBackend backend, FormState state, bool retryNow)
		{
			TaskCompletionSource<WaylandWindowInfo> completion;
			int mapGeneration;
			var ownsAttempt = false;

			lock (sync)
			{
				if (!IsCurrentLocked(state) || !state.Mapped || (!retryNow && IsBackingOffLocked(state)))
					return null;

				state.CorrelationFailed = false;
				mapGeneration = state.MapGeneration;
				completion = state.CorrelationCompletion;

				// An attempt for an earlier map ends when it next observes the form state.
				if (completion == null || state.CorrelationGeneration != mapGeneration)
				{
					completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
					state.CorrelationCompletion = completion;
					state.CorrelationGeneration = mapGeneration;
					ownsAttempt = true;
				}
			}

			if (!ownsAttempt)
			{
				// The owner can need the UI thread to stamp the temporary app id. Pumping here lets a
				// synchronous UI caller join the attempt without deadlocking that dispatch.
				var deadline = Environment.TickCount64 + CorrelateTimeoutMs + 1000;
				while (!completion.Task.IsCompleted && Environment.TickCount64 < deadline)
					WaitForWindowChange(completion.Task, deadline, CorrelateRetryMs);
				return completion.Task.IsCompleted ? completion.Task.GetAwaiter().GetResult() : null;
			}

			WaylandWindowInfo result = null;
			var listed = false;

			try
			{
				result = CorrelateExclusive(backend, state, mapGeneration, out listed);
				return result;
			}
			finally
			{
				_ = completion.TrySetResult(result);

				lock (sync)
				{
					if (ReferenceEquals(state.CorrelationCompletion, completion))
						state.CorrelationCompletion = null;

					if (result == null && listed && IsBindableLocked(state, mapGeneration))
					{
						state.CorrelationFailed = true;
						state.RetryCorrelationAt = Environment.TickCount64 + CorrelateMissRetryMs;
					}
				}
			}
		}

		// listed: whether the compositor's list was read at all, which is what makes a miss mean anything.
		private static WaylandWindowInfo CorrelateExclusive(IWaylandBackend backend, FormState state, int mapGeneration,
			out bool listed)
		{
			listed = false;
			var pid = (long)Environment.ProcessId;
			string title, token;
			Eto.Forms.Window form;
			int mw, mh;
			bool reserved;
			long reservationExpiry;

			lock (sync)
			{
				form = state.Form;

				if (!IsBindableLocked(state, mapGeneration) || form is not { IsDisposed: false })
					return null;

				title = state.Title;
				mw = state.MatchW;
				mh = state.MatchH;
				token = $"{CorrelationAppIdPrefix}{pid}.{state.FormHandle.ToInt64():x}.{Guid.NewGuid():N}";
				//Claim the app_id for the whole attempt, so the icon's deferred write re-applies the token
				//rather than erasing it. See CurrentAppId.
				correlationAppIds[state.FormHandle] = token;
				reserved = pendingReservations.TryGetValue(state.FormHandle, out reservationExpiry)
						   && Environment.TickCount64 < reservationExpiry;

				if (!reserved)
					_ = pendingReservations.Remove(state.FormHandle);
			}

			var deadline = Environment.TickCount64 + CorrelateTimeoutMs;
			var graceUntil = reserved ? Environment.TickCount64 + ReservationGraceMs : 0;
			var stamped = false;

			try
			{
				while (true)
				{
					var change = DesktopClient.Current.WindowChangeSignal;
					lock (sync)
						if (!IsBindableLocked(state, mapGeneration))
							return null;

					// The compositor publishes the consumed reservation when it creates the window.
					if (reserved && TryClaimReserved(backend, state, mapGeneration, deadline) is { } claimed)
						return claimed;

					// Give the reservation a grace period before stamping an app_id and matching metadata.
					if (Environment.TickCount64 < graceUntil)
					{
						WaitForWindowChange(change, graceUntil, CorrelateRetryMs);
						continue;
					}

					// Retry the stamp only until the UI thread accepts it.
					if (!stamped)
						stamped = TrySetAppIdOnUiThread(form, token);

					if (backend.TryListWindows(true, out var windows) && windows != null)
					{
						listed = true;

						if (Pick(windows, pid, title, mw, mh, stamped ? token : "") is { } pick
							&& Claim(state, mapGeneration, pick) is { } bound)
							return bound;
					}

					if (Environment.TickCount64 >= deadline)
					{
						// If the client accepted the temporary app_id but this backend doesn't expose it, allow one
						// final conservative metadata match before giving up. During correlation, an
						// accepted app_id disables fallback so we don't race app_id propagation and pick the wrong
						// same-title/same-size window.
						if (stamped && backend.TryListWindows(true, out windows) && windows != null
							&& Pick(windows, pid, title, mw, mh, "") is { } fallback)
						{
							return Claim(state, mapGeneration, fallback);
						}

						return null;
					}

					WaitForWindowChange(change, deadline, CorrelateRetryMs);
				}
			}
			finally
			{
				var restoreAppId = false;

				lock (sync)
				{
					if (correlationAppIds.TryGetValue(state.FormHandle, out var currentToken)
						&& currentToken == token)
					{
						_ = correlationAppIds.Remove(state.FormHandle);
						restoreAppId = true;
					}

					//Only when this correlate actually serviced it: one already in flight when Show armed the
					//flag must leave it for the next correlate, which can still claim the record exactly.
					if (reserved && state.MapGeneration == mapGeneration
						&& pendingReservations.TryGetValue(state.FormHandle, out var expires)
						&& expires == reservationExpiry)
						_ = pendingReservations.Remove(state.FormHandle);
				}

				if (stamped && restoreAppId)
					_ = TrySetAppIdOnUiThread(form, NormalAppId);
			}
		}

		// A reservation the compositor has consumed names our window outright: exact, with no app_id stamp and
		// no chance of matching another window of the same title and size.
		private static WaylandWindowInfo TryClaimReserved(IWaylandBackend backend, FormState state, int mapGeneration, long deadline)
		{
			if (!backend.TryGetReservedWindow((ulong)state.FormHandle.ToInt64(), out var reserved, out _)
					|| reserved == 0)
				return null;

			// The window is named as it is CREATED, which is before it has committed a buffer, so for a frame or
			// two the compositor can report no geometry for it. Correlating that early hands the caller a window
			// it cannot read - and the caller that asked for a position reads it straight after. Polled tighter
			// than the correlation loop (one cheap query, only the first buffer is being waited for), but never
			// past the caller's own deadline.
			var readable = false;
			WaylandWindowInfo info = null;

			while (Environment.TickCount64 < deadline)
			{
				var change = DesktopClient.Current.WindowChangeSignal;
				if (readable = backend.TryGetWindow(reserved, out info) && info?.HasFrame == true) break;
				WaitForWindowChange(change, deadline, ReservedGeometryRetryMs);
			}

			//A window that never became readable is gone (destroyed before committing) or unreadable to this
			//backend; claiming it would hand the caller a handle that answers nothing.
			return readable ? Claim(state, mapGeneration, info) : null;
		}

		// Waits briefly for one of our own windows to stop reporting width x height.
		private static void WaitForSelfResize(IWaylandBackend backend, FormState state, int generation, nint compositorHandle, int width, int height)
		{
			var deadline = Environment.TickCount64 + SelfResizeWaitMs;

			while (Environment.TickCount64 < deadline)
			{
				var change = DesktopClient.Current.WindowChangeSignal;

				if (!backend.TryGetWindow(compositorHandle, out var info, out var notFound))
				{
					if (notFound)
						Unbind(state, generation, compositorHandle);

					return;
				}

				if (info.FrameGeometry.Width != width || info.FrameGeometry.Height != height)
					return;
				WaitForWindowChange(change, deadline, CorrelateRetryMs);
			}
		}

		private static void WaitForWindowChange(Task change, long deadline, int retryMs)
		{
			// A freshly mapped surface can appear before its state notification reaches the lease.
			var waitMs = (int)Math.Min(retryMs, Math.Max(1, deadline - Environment.TickCount64));
			var app = Eto.Forms.Application.Instance;
			var canPump = Script.TheScript?.CanPumpTaskWait == true;

			if (!canPump && app?.IsUIThread == true)
			{
				// GTK can need to commit the surface before a script scheduler exists on this thread.
				app.RunIteration();
				var until = Environment.TickCount64 + waitMs;
				while (!change.IsCompleted && Environment.TickCount64 < until)
				{
					app.RunIteration();
					_ = change.Wait(1);
				}
				return;
			}

			// A completed state signal skips the task wait's pump, but GTK still needs to draw and commit.
			if (canPump)
				Keysharp.Internals.Flow.SleepWithoutInterruption();

			_ = change.WaitWithoutInterruption(waitMs);
		}

		private static WaylandWindowInfo Claim(FormState state, int mapGeneration, WaylandWindowInfo pick)
		{
			// Metadata can identify a toplevel before its first buffer commits. Keep correlating until
			// geometry is readable, as callers query its position immediately after binding.
			if (!pick.HasFrame)
				return null;

			lock (sync)
			{
				if (!IsBindableLocked(state, mapGeneration) || claimedIds.Contains(pick.CompositorId))
					return null;

				state.CompositorHandle = pick.Handle;
				state.CompositorId = pick.CompositorId;
				eventAliases[pick.Handle] = new(state.FormHandle, pick.ServiceHandle, pick.CompositorId);
				SetSurfaceOriginLocked(state, pick);
				_ = claimedIds.Add(pick.CompositorId);
				return pick;
			}
		}

		private static void SetSurfaceOriginLocked(FormState state, WaylandWindowInfo info)
		{
			state.SurfaceKnown = TryGetSurfaceOrigin(state.Form, info, out state.SurfaceOrigin);
			// A worker cannot read GTK's inset; let the next UI query fill the cache.
			state.SurfaceTick = state.SurfaceKnown ? Environment.TickCount64 : 0;
		}

		private static void ReleaseFixedSize(FormState state)
		{
			Action release;

			lock (sync)
			{
				release = state.ReleaseFixedSize;
				state.ReleaseFixedSize = null;
			}

			if (release == null)
				return;

			try
			{
				var app = Eto.Forms.Application.Instance;

				if (app == null || app.IsUIThread)
					release();
				else
					app.AsyncInvoke(release);
			}
			catch
			{
			}
		}

		private static bool TrySetAppIdOnUiThread(Eto.Forms.Window form, string appId)
		{
			if (form == null || string.IsNullOrEmpty(appId))
				return false;

			try
			{
				var app = Eto.Forms.Application.Instance;
				bool SetAppId() => Eto.Forms.EtoExtensions.SetWaylandAppId(form, CurrentAppId(form, appId));

				return app == null || app.IsUIThread ? SetAppId() : app.Invoke(SetAppId);
			}
			catch
			{
				return false;
			}
		}

		private static WaylandWindowInfo Pick(IReadOnlyList<WaylandWindowInfo> windows,
			long pid, string title, int matchW, int matchH, string appIdToken)
		{
			List<WaylandWindowInfo> candidates;

			lock (sync)
				candidates = windows.Where(w => w != null
					&& !string.IsNullOrEmpty(w.CompositorId)
					// A reported foreign owner is definitive. An unknown owner remains eligible only for the
					// exact correlation token below, never for a title/geometry guess.
					&& (w.PID <= 0 || w.PID == pid)
					&& !claimedIds.Contains(w.CompositorId)).ToList();

			if (candidates.Count == 0)
				return null;

			WaylandWindowInfo Unique(Func<WaylandWindowInfo, bool> predicate)
			{
				WaylandWindowInfo match = null;

				foreach (var candidate in candidates)
				{
					if (!predicate(candidate))
						continue;

					if (match != null)
						return null;

					match = candidate;
				}

				return match;
			}

			if (!string.IsNullOrEmpty(appIdToken))
				return Unique(w => string.Equals(w.AppId, appIdToken, StringComparison.Ordinal));

			candidates = candidates.Where(w => w.PID == pid).ToList();

			if (candidates.Count == 0)
				return null;

			bool TitleMatch(WaylandWindowInfo w) =>
				!string.IsNullOrEmpty(title) && string.Equals(w.Title, title, StringComparison.Ordinal);

			bool SizeMatch(WaylandWindowInfo w) =>
				matchW > 0 && matchH > 0
				&& Math.Abs(w.FrameGeometry.Width - matchW) <= SizeTolerance
				&& Math.Abs(w.FrameGeometry.Height - matchH) <= SizeTolerance;

			return Unique(w => TitleMatch(w) && SizeMatch(w))
				?? Unique(TitleMatch)
				?? Unique(SizeMatch);
		}
	}
}
#endif
