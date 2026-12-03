using Keysharp.Runtime;

namespace Keysharp.Builtins
{
	public class KeysharpForm : Form
	{
		internal Script OwnerScript { get; }
		private long cachedHwnd;
		internal long CachedHwnd => Volatile.Read(ref cachedHwnd);

		public bool AllowShowDisplay = true;
		internal CallbackRegistry closedHandlers;
		internal CallbackRegistry contextMenuChangedHandlers;
		internal CallbackRegistry dpiChangeHandlers;
		internal CallbackRegistry dropFilesHandlers;
		internal CallbackRegistry escapeHandlers;
		internal object eventObj;
		internal bool showWithoutActivation;
		internal CallbackRegistry sizeHandlers;
		private readonly int addStyle, removeStyle;
		private int addExStyle, removeExStyle;
		internal bool beenShown = false;
		internal bool beenConstructed = false;
		internal bool clickThrough;
		internal bool roundedCorners;
		private bool toolWindow;
		private bool closingFromDestroy;
		internal bool IsDestroyed => closingFromDestroy || IsDisposed;
		private nint ownerHwnd;
#if WINDOWS
		private bool sizingBorder;
#else
		private long lastDpi = 96;
#endif
#if OSX
		private uint mouseTransparentWindow;
#endif
		internal bool BeenShown => beenShown;
		internal bool IsToolWindow => toolWindow;

#if WINDOWS
		private KeysharpContentPanel contentPanel;

		/// <summary>
		/// What holds the window's controls and is the origin of its client coordinates: the window itself, as in
		/// AutoHotkey, or the panel below a menu bar once it has had one. See <see cref="SetMenuStrip"/>.
		/// </summary>
		internal ScrollableControl ContentContainer => contentPanel ?? (ScrollableControl)this;

		/// <summary>
		/// Shows a menu bar in place of any other, or removes it given null. The window keeps its size and the menu bar
		/// takes its height from the client area, as a native one does.
		/// A WinForms menu bar is a control within the client area, so the first one moves the window's controls, with
		/// their handles, into a panel docked below it, which from then on stands in for the client area.
		/// </summary>
		internal void SetMenuStrip(MenuStrip strip)
		{
			var clientSize = GuiClientSize;
			SuspendLayout();

			if (MainMenuStrip != strip)
				Controls.Remove(MainMenuStrip);

			MainMenuStrip = strip;

			if (strip != null)
			{
				if (contentPanel == null)
				{
					var children = Controls.Cast<Control>().Where(c => c != strip).ToArray();
					contentPanel = new KeysharpContentPanel { Dock = DockStyle.Fill, AutoScroll = AutoScroll };
					AutoScroll = false;
					Controls.Add(contentPanel);

					foreach (var child in children)
						contentPanel.Controls.Add(child);
				}

				Controls.Add(strip);
				strip.SendToBack();//Docked first, so that the panel fills what is left below it.
				//Pin the menu font before handle creation so WinForms scales it with the window.
				strip.Font = strip.Font;
				strip.EnsureHandle();
			}

			ResumeLayout();

			if (beenShown && GuiClientSize != clientSize)
				OnResize(EventArgs.Empty);//The client area has changed size, though the window has not.
		}

		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		internal Size GuiClientSize
		{
			get => ContentContainer.ClientSize;
			set => ClientSize += value - ContentContainer.ClientSize;
		}

		internal Point PointToGuiClient(Point screen) => ContentContainer.PointToClient(screen);
#else
		internal Forms.Control ContentContainer => this;
		internal Size GuiClientSize => ClientSize;

		internal Point PointToGuiClient(PointF screen)
		{
			var anchor = Content as Forms.Control ?? this;
			var client = anchor.PointFromScreen(screen);
			return new Point(Convert.ToInt32(client.X), Convert.ToInt32(client.Y));
		}
#endif

#if WINDOWS
		protected override CreateParams CreateParams
		{
			get
			{
				var cp = base.CreateParams;

				//The WS_EX_APPWINDOW WinForms adds would give a tool or owned window back the taskbar button it lacks; one the
				//script asks for is kept.
				if (!HasTaskbarButton)
					cp.ExStyle &= ~WindowsAPI.WS_EX_APPWINDOW;

				//cp.ExStyle |= 0x02000000; // Add WS_EX_COMPOSITED
				//Script GUIs repaint beneath their controls, as AutoHotkey does.
				if (this is not MainWindow)
					cp.Style &= ~WindowsAPI.WS_CLIPCHILDREN;

				cp.Style |= addStyle;
				cp.ExStyle |= addExStyle;
				cp.Style &= ~removeStyle;

				if (toolWindow)
					cp.ExStyle |= WindowsAPI.WS_EX_TOOLWINDOW;

				//FormBorderStyle.None has no sizing border, which AHK keeps for "-Caption +Resize".
				if (sizingBorder)
					cp.Style |= WindowsAPI.WS_THICKFRAME;

				cp.ExStyle &= ~removeExStyle;

				//A +Parent child window is created in its parent rather than in the WinForms parking window.
				if (!TopLevel)
					cp.Parent = ownerHwnd;

				return cp;
			}
		}

		/// <summary>
		/// Whether the window has a taskbar button, which a tool or owned window lacks, as in AutoHotkey. Derived from the
		/// styles rather than set through ShowInTaskbar, whose setter recreates the window and changes the Gui's Hwnd.
		/// </summary>
		internal bool HasTaskbarButton => ShowInTaskbar && !toolWindow && ownerHwnd == 0;

		internal void SetSizingBorder(bool enable) => SetStyleFlag(ref sizingBorder, enable);

		protected override void CreateHandle()
		{
			//A destroyed Gui's window is not made again, whether Destroy closed it or Windows destroyed it.
			if (IsDestroyed || IsHandleCreated) return;
			base.CreateHandle();

			//Form.CreateHandle resets the owner to its own Owner, which a Gui never sets.
			if (ownerHwnd != 0 && TopLevel)
				_ = WindowsAPI.SetWindowLongPtr(Handle, WindowsAPI.GWLP_HWNDPARENT, ownerHwnd);

			beenConstructed = true;
		}

		protected override void WndProc(ref Message m)
		{
			// On Windows, queued messages (e.g. PostMessage) are retrieved with GetMessage or PeekMessage.
			// In the WinForms loop, MessageFilter runs before TranslateMessage and DispatchMessage; WndProc
			// then receives messages not consumed by filtering or preprocessing. TranslateMessage can post
			// a separate WM_CHAR message for a WM_KEYDOWN; it does not replace the original message.
			// Non-queued messages (e.g. SendMessage) arrive directly in WndProc. Some native modal loops
			// also dispatch queued messages without passing through the WinForms filter.
			// Global OnMessage monitors therefore have entry points in both MessageFilter and WndProc,
			// so we must distinguish a filtered message from one whose monitors have not yet run.
			// MessageFilter records the unclaimed message after invoking callbacks, since callbacks can
			// pump or send other messages. MessageClaimed consumes a matching record instead of invoking
			// the monitors again; it also serves the main and tray notification windows.
			// Comparing the full message instead of a Boolean flag avoids confusing a WM_CHAR or another
			// intervening message with the message already handled by the filter.
			var msgFilter = OwnerScript.msgFilter;

			if (m.Msg == WindowsAPI.WM_COMMNOTIFY)
				_ = Dialogs.HandleDialogNotification((uint)m.WParam.ToInt64(), m.LParam);

			if (msgFilter?.MessageClaimed(ref m, beenConstructed) == true)
				return;

			//GuiObj.OnMessage() monitors run ahead of default processing, the same way AHK's GuiWindowProc
			//consults its message monitors before handing off to DefDlgProc.
			if (beenConstructed && Tag is WeakReference<Gui> guiRef && guiRef.TryGetTarget(out var owningGui)
					&& owningGui.InvokeWindowMessageHandlers(ref m))
				return;

			if (beenConstructed && m.Msg == WindowsAPI.WM_CONTEXTMENU && OnContextMenu(ref m))
				return;

			//Native dialogs do not capture background clicks. WinForms' automatic capture would undo a
			//monitor's ReleaseCapture before its posted WM_NCLBUTTONDOWN can start a captionless drag.
			var releaseCapture = this is not MainWindow && m.Msg is
				(WindowsAPI.WM_LBUTTONDOWN or WindowsAPI.WM_LBUTTONDBLCLK
				or WindowsAPI.WM_RBUTTONDOWN or WindowsAPI.WM_RBUTTONDBLCLK
				or WindowsAPI.WM_MBUTTONDOWN or WindowsAPI.WM_MBUTTONDBLCLK
				or WindowsAPI.WM_XBUTTONDOWN or WindowsAPI.WM_XBUTTONDBLCLK)
				&& !Capture;

			base.WndProc(ref m);

			if (releaseCapture && !IsDisposed && Capture)
				Capture = false;
		}

		[Browsable(false)]
		protected override bool ShowWithoutActivation => showWithoutActivation;
#else
		[Browsable(false)]
		protected bool ShowWithoutActivation => showWithoutActivation;

		[Browsable(false)]
		protected new bool ShowActivated => !showWithoutActivation;

		public override bool Visible
		{
			get => base.Visible;
			set
			{
				var prev = base.Visible;
				base.Visible = value;
				if (beenShown && !value && prev != value)
					Form_VisibleChanged(this, EventArgs.Empty);
			}
		}
#endif

		public KeysharpForm(int _addStyle = 0, int _addExStyle = 0, int _removeStyle = 0, int _removeExStyle = 0)
			: this(Script.TheScript, _addStyle, _addExStyle, _removeStyle, _removeExStyle) { }

		internal KeysharpForm(Script owner, int _addStyle = 0, int _addExStyle = 0, int _removeStyle = 0, int _removeExStyle = 0)
		{
			OwnerScript = owner ?? throw new ArgumentNullException(nameof(owner));
			addStyle = _addStyle;
			addExStyle = _addExStyle;
			removeStyle = _removeStyle;
			removeExStyle = _removeExStyle;
#if WINDOWS
			//Keysharp does all of its own DPI scaling (Gui.DpiScale on the way in, Gui.RescaleForDpi when the DPI
			//changes), so WinForms must not scale as well: it would fight the raw pixels a "-DPIScale" GUI supplies,
			//and it rescales every child unconditionally, which cannot honor a per-control "-DPIResize".
			AutoScaleMode = AutoScaleMode.None;
			//Gui.Show positions the window; initial layout must not depend on the mouse's monitor.
			StartPosition = FormStartPosition.Manual;
			KeyPreview = true;
			DoubleBuffered = true;
			SetStyle(ControlStyles.StandardClick, true);
			SetStyle(ControlStyles.StandardDoubleClick, true);
#endif

            if (this is not MainWindow)
			{
				this.Font = MainWindow.OurDefaultFont;
#if WINDOWS
				FormClosing += Form_FormClosing;
				DpiChanged += Form_DpiChanged;
				Resize += Form_Resize;
				VisibleChanged += Form_VisibleChanged;
#else
				Closing += Form_FormClosing;
				LogicalPixelSizeChanged += Form_LogicalPixelSizeChanged;
				SizeChanged += Form_Resize;
				Shown += Form_VisibleChanged;
#endif
				DragDrop += Form_DragDrop;
				KeyDown += Form_KeyDown;
#if !WINDOWS
				MouseDown += Form_MouseDown;

				//On X11 the handle a window answers with changes the first time it is realized (widget pointer
				//before, XID after), so the key it is registered under has to follow. Re-homed at realize
				//rather than at Shown because the two are not adjacent: in between, a window query from another
				//thread enumerates, gets the XID, and fails to recognise a window of ours still keyed by the
				//pointer - and that lookup gates most of the Linux window service.
				this.OnRealized(() =>
				{
					if (Tag is WeakReference<Gui> realizedGui && realizedGui.TryGetTarget(out var rg))
						Register(rg);
				});

#endif
#if LINUX
				// Scripts that create no window of their own do not need a compositor connection.
				Keysharp.Internals.Window.Linux.Wayland.WaylandOwnToplevels.Prewarm();
#endif
			}

			Shown += (o, e) =>
			{
				beenShown = true;
#if WINDOWS
#else
				lastDpi = CurrentDpi;
				_ = this.Handle;
				#if LINUX
				// On Wayland the titlebar/taskbar icon is resolved from the window's app_id (matched to the
				// application ID's desktop file), not from the Window.Icon pixbuf. Use the same identity as
				// LauncherEntry so a packaged script can own its icon and taskbar state. The GdkWindow may
				// still be unmapped at Shown, so retry once the map has settled.
				var waylandAppId = Keysharp.Internals.LinuxDesktopIdentity.ApplicationId;

				if (!Eto.Forms.EtoExtensions.SetWaylandAppId(this, waylandAppId))
					Eto.Forms.Application.Instance.AsyncInvoke(() => Eto.Forms.EtoExtensions.SetWaylandAppId(this, waylandAppId));
				#endif
				// The GTK input shape needs a realized GdkWindow, which only exists once the window has
				// been shown, so (re)apply any requested click-through here.
				if (clickThrough)
				{
					ApplyClickThrough(true);
					// On Wayland the GdkWindow is often still unmapped at Shown (so the call above no-ops)
					// and the input region is pushed to the surface only on a later frame, so reapply once
					// the map has settled.
					Eto.Forms.Application.Instance.AsyncInvoke(() =>
					{
						if (!IsDisposed && clickThrough)
							ApplyClickThrough(true);
					});
				}
#endif
			};
#if OSX
			Closed += (o, e) => ApplyClickThrough(false);
#endif
		}

		// Makes the whole window transparent to mouse input so clicks pass through to whatever is beneath
		// it. Combine with a transparent background (e.g. WinSetTransColor on Windows) for a visible but
		// non-interactive overlay such as a region highlight. Exposed to scripts as the Gui
		// "+ClickThrough" / "-ClickThrough" option.
		internal void SetClickThrough(bool enable)
		{
			clickThrough = enable;
#if WINDOWS
			if (!IsHandleCreated)
				_ = Handle;

			var ex = WindowsAPI.GetWindowLongPtr(Handle, WindowsAPI.GWL_EXSTYLE).ToInt64();

			if (enable)
			{
				// WS_EX_LAYERED keeps the window composited so the DWM hit-tests transparent pixels
				// correctly; WS_EX_TRANSPARENT passes the mouse through. Together they are the standard
				// click-through overlay recipe.
				var wasLayered = (ex & WindowsAPI.WS_EX_LAYERED) != 0;
				_ = WindowsAPI.SetWindowLongPtr(Handle, WindowsAPI.GWL_EXSTYLE,
						new nint(ex | WindowsAPI.WS_EX_LAYERED | WindowsAPI.WS_EX_TRANSPARENT));

				// Turning on WS_EX_LAYERED for a window with no layered attributes leaves it blank, so seed
				// it fully opaque; a later WinSetTransColor/WinSetTransparent overrides this.
				if (!wasLayered)
					_ = WindowsAPI.SetLayeredWindowAttributes(Handle, 0, 255, (uint)WindowsAPI.LWA_ALPHA);
			}
			else
			{
				// Only drop WS_EX_TRANSPARENT; leave WS_EX_LAYERED intact so any transparency applied via
				// WinSetTransColor/WinSetTransparent keeps working.
				_ = WindowsAPI.SetWindowLongPtr(Handle, WindowsAPI.GWL_EXSTYLE,
						new nint(ex & ~(long)WindowsAPI.WS_EX_TRANSPARENT));
			}
#else
			// Eto exposes no cross-platform click-through option, so reach the native window. The GTK
			// input shape only exists once the window is realized, so this is also reapplied from Shown.
			ApplyClickThrough(enable);
#endif
		}

		// Rounds the window's outer corners, for a borderless window drawing its own chrome. Exposed to
		// scripts as the Gui "+Round" / "-Round" option.
		//
		// Windows 11 only: corner shape is a compositor decision and neither of the other two platforms
		// exposes one to ask. GTK rounds a client-side-decorated window from the theme and leaves a
		// borderless one square unless the GdkWindow is shaped (which gives aliased corners); Cocoa rounds a
		// titled NSWindow and leaves a borderless one square unless the content view is layer-masked. So off
		// Windows this is an accepted no-op rather than an error, and the script still runs unchanged.
		internal void SetRoundedCorners(bool enable)
		{
			roundedCorners = enable;
#if WINDOWS
			ApplyRoundedCorners(enable);
#endif
		}

		internal void SetAlwaysOnTop(bool enable)
		{
#if WINDOWS
			//Form.TopMost can activate the window; keep its style and z-order changes from affecting focus.
			addExStyle = enable ? addExStyle | WindowsAPI.WS_EX_TOPMOST : addExStyle & ~WindowsAPI.WS_EX_TOPMOST;
			removeExStyle = enable ? removeExStyle & ~WindowsAPI.WS_EX_TOPMOST : removeExStyle | WindowsAPI.WS_EX_TOPMOST;

			if (IsHandleCreated)
				_ = Platform.Window.TrySetAlwaysOnTop(Handle, enable);
#else
			Topmost = enable;
#endif
		}

		internal void SetToolWindow(bool enable)
		{
			SetStyleFlag(ref toolWindow, enable);
#if !WINDOWS
			UpdateTaskbarButton();
#endif
		}

		/// <summary>
		/// Makes <paramref name="owner"/> own the window in place, or no window for 0, as AutoHotkey's +/-Owner does. With
		/// <paramref name="asParent"/>, as for +/-Parent, the window becomes a child within that window's client area, or a
		/// top-level window again for 0. Off Windows the parent owns the window instead.
		/// </summary>
		internal void SetOwnerWindow(nint owner, bool asParent = false)
		{
#if WINDOWS
			//-Parent changes only a child window.
			if (asParent && owner == 0 && TopLevel)
				return;

			ownerHwnd = owner;
			//Either change keeps the handle: WinForms parks a form leaving the top level until SetParent places it, and
			//moves one returning to it back onto the desktop.
			TopLevel = !asParent || owner == 0;

			if (!IsHandleCreated)
				return;

			if (!TopLevel)
				_ = WindowsAPI.SetParent(Handle, owner);
			else
			{
				UpdateStyles();
				_ = WindowsAPI.SetWindowLongPtr(Handle, WindowsAPI.GWLP_HWNDPARENT, owner);
			}
#else
			ownerHwnd = owner;
			Owner = owner != 0 ? Forms.Control.FromHandle(owner) as Form : null;
			UpdateTaskbarButton();
#endif
		}

#if !WINDOWS
		// A tool or owned window has no taskbar button, as in AutoHotkey.
		private void UpdateTaskbarButton() => ShowInTaskbar = !toolWindow && ownerHwnd == 0;
#endif

		private void SetStyleFlag(ref bool flag, bool enable)
		{
			if (flag == enable)
				return;

			flag = enable;
#if WINDOWS
			if (IsHandleCreated)
				UpdateStyles();
#endif
		}

#if WINDOWS
		// The corner preference lives on the HWND, so every recreation drops it (RecreateHandle, e.g. a title change under
		// -SysMenu). Riding HandleCreated catches all of them, including the ones after the window is already up.
		protected override void OnHandleCreated(EventArgs e)
		{
			Volatile.Write(ref cachedHwnd, Handle.ToInt64());
			base.OnHandleCreated(e);

			//Set accelerator visibility before the first paint to avoid repainting overlapped labels.
			if (!SystemInformation.MenuAccessKeysUnderlined)
				_ = WindowsAPI.SendMessage(Handle, WM_CHANGEUISTATE, (nint)(UIS_SET | (UISF_HIDEACCEL << 16)), 0);

			if (roundedCorners)
				ApplyRoundedCorners(true);
		}

		private const uint WM_CHANGEUISTATE = 0x0127;
		private const int UIS_SET = 1, UISF_HIDEACCEL = 0x2;

		// Windows destroys an owned or child window along with its owner or parent, sending it no WM_CLOSE for Destroy to
		// act on, so the Gui is let go of here, as AHK's GuiWindowProc lets it go on WM_DESTROY. The form is disposed once
		// its window is gone, as a destroyed Gui's form is, since disposing it in the middle of its destruction is not safe.
		protected override void OnHandleDestroyed(EventArgs e)
		{
			// A recreated window keeps its Gui, so a reader on another thread must not see it as destroyed meanwhile.
			if (!RecreatingHandle)
				Volatile.Write(ref cachedHwnd, 0L);

			base.OnHandleDestroyed(e);

			if (closingFromDestroy || RecreatingHandle || Disposing || OwnerScript.IsTearingDown || Tag is not WeakReference<Gui>)
				return;

			closingFromDestroy = true;
			ClearThis();
			OwnerScript.PostToUIThread(Dispose);
		}

		private void ApplyRoundedCorners(bool enable)
		{
			if (!IsHandleCreated)
				_ = Handle;

			// DWMWCP_DEFAULT rather than DWMWCP_DONOTROUND for "-Round": stop overriding, do not force square
			// corners on a window the system would have rounded anyway.
			var pref = (int)(enable ? DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND
						   : DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DEFAULT);
			// Fails with E_INVALIDARG on Windows 10; a square window there is the correct outcome.
			_ = WindowsAPI.DwmSetWindowAttribute(Handle, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
		}
#endif

#if !WINDOWS
		private void ApplyClickThrough(bool enable)
		{
			Eto.Forms.EtoExtensions.SetFormClickThrough(this, enable);
#if OSX
			var current = enable && ControlObject is MonoMac.AppKit.NSWindow window && window.WindowNumber > 0
				? (uint)window.WindowNumber : 0;
			if (mouseTransparentWindow != 0 && current != mouseTransparentWindow)
				MacNativeWindows.SetMouseTransparentWindow(mouseTransparentWindow, false);
			mouseTransparentWindow = current;
			if (current != 0)
				MacNativeWindows.SetMouseTransparentWindow(current, true);
#endif
		}
#endif

		internal bool RemoveOwnedHandlers(ScriptEventScheduler scheduler)
			=> (closedHandlers?.RemoveOwned(scheduler) == true)
				| (contextMenuChangedHandlers?.RemoveOwned(scheduler) == true)
				| (dpiChangeHandlers?.RemoveOwned(scheduler) == true)
				| (dropFilesHandlers?.RemoveOwned(scheduler) == true)
				| (escapeHandlers?.RemoveOwned(scheduler) == true)
				| (sizeHandlers?.RemoveOwned(scheduler) == true);

		/// <summary>Queues the control and window ContextMenu handlers as one event.</summary>
		internal void RaiseContextMenu(Gui.Control ctrl, long item, bool isRightClick, long x, long y)
		{
			var ctrlHandlers = ctrl?.contextMenuChangedHandlers;
			var guiHandlers = contextMenuChangedHandlers;

			if ((ctrlHandlers == null || ctrlHandlers.IsEmpty) && (guiHandlers == null || guiHandlers.IsEmpty)
					|| Tag is not WeakReference<Gui> wrg || !wrg.TryGetTarget(out var g) || OwnerScript.EventScheduler is not { } scheduler)
				return;

			var rightClick = isRightClick ? 1L : 0L;

			_ = scheduler.Enqueue(ScriptEventQueue.Normal, 0, () =>
			{
				var ran = false;

				if (ctrlHandlers?.IsEmpty == false)
				{
					var status = ctrlHandlers.InvokeQueuedEventHandlers([ctrl, item, rightClick, x, y], out var result);

					//Nothing ran, so the queue may retry the whole event.
					if (status is ScriptEventExecutionResult.GlobalBlocked or ScriptEventExecutionResult.LocalBlocked)
						return status;

					if (CallbackStop.NonEmpty(result) || IsDisposed)
						return ScriptEventExecutionResult.Executed;

					ran = true;
				}

				var guiStatus = guiHandlers?.InvokeQueuedEventHandlers([g, (object)ctrl ?? "", item, rightClick, x, y], out _)
								?? ScriptEventExecutionResult.Executed;
				return ran ? ScriptEventExecutionResult.Executed : guiStatus;
			});
		}

#if WINDOWS
		/// <summary>Handles AHK-compatible mouse and keyboard context-menu messages.</summary>
		private bool OnContextMenu(ref Message m)
		{
			if (Tag is not WeakReference<Gui>)//The main window and other forms which are not a Gui's.
				return false;

			var fromKeyboard = m.LParam == -1;
			var hwnd = m.WParam;
			Point screenPoint;

			if (!fromKeyboard)
			{
				var lp = m.LParam.ToInt64();
				screenPoint = new Point(unchecked((short)lp), unchecked((short)(lp >> 16)));

				if (PointToClient(screenPoint).Y < 0)
					return false;

				//A click the window receives itself, as on a disabled control or on a Text or Picture which lets clicks
				//through, goes to the control under it, and so does a click on a panel or tab page holding controls.
				if (hwnd == Handle || Forms.Control.FromHandle(hwnd) is { } holder && holder.GetGuiControl() == null && holder is not MenuStrip)
				{
					var pah = new PointAndHwnd(screenPoint);
					Platform.Window.ChildFindPoint(hwnd, pah);

					if (pah.hwndFound != 0 || hwnd == Handle)
						hwnd = pah.hwndFound;
				}
			}
			else
			{
				_ = GetCursorPos(out POINT cursor);
				screenPoint = new Point(cursor.X, cursor.Y);
			}

			var target = hwnd != 0 ? Forms.Control.FromHandle(hwnd) ?? FromChildHandle(hwnd) : null;

			if (target is MenuStrip)
				return false;

			Gui.Control ctrl = null;

			for (; target != null && target is not Form && ctrl == null; target = target.Parent)
				ctrl = target.GetGuiControl();

			var (item, at) = ctrl != null ? ctrl.ContextMenuTarget(fromKeyboard, screenPoint) : (0L, screenPoint);
			var client = PointToGuiClient(at);
			RaiseContextMenu(ctrl, item, !fromKeyboard, client.X, client.Y);
			m.Result = 0;
			return true;
		}
#else
		//Eto has no WM_CONTEXTMENU: a control and its window can each see one right-click or key, in an order which
		//varies by backend, so the first to see it raises the event and the other stands down until the loop idles.
		private bool contextMenuRaised;

		internal bool TryBeginContextMenu()
		{
			if (contextMenuRaised)
				return false;

			contextMenuRaised = true;
			Eto.Forms.Application.Instance.AsyncInvoke(() => contextMenuRaised = false);
			return true;
		}
#endif

		//The key this window is registered under, so a re-home drops the old one instead of searching for it:
		//on X11 the handle changes the first time the window is realized.
		private long registeredHwnd;

		/// <summary>Points allGuiHwnds at this window's current handle, dropping the key it last used.</summary>
		internal void Register(Gui gui)
		{
			var allGuiHwnds = OwnerScript.GuiData.allGuiHwnds;
			var handle = this.Handle.ToInt64();

			if (registeredHwnd != 0 && registeredHwnd != handle)
				_ = allGuiHwnds.TryRemove(registeredHwnd, out _);

			allGuiHwnds[handle] = gui;
			registeredHwnd = handle;
			Volatile.Write(ref cachedHwnd, handle);
		}

		internal void ClearThis(bool isClosing = true)
		{
			//This will be called when a window is either hidden or destroyed. In both cases,
			//we must check if there are any remaining visible windows. If not, and the script
			//has not been explicitly marked persistent, then exit the program.
			var handle = this.Handle.ToInt64();
			var script = OwnerScript;
			if (isClosing)
			{
				Volatile.Write(ref cachedHwnd, 0L);
				_ = script.GuiData.allGuiHwnds.TryRemove(handle, out _);
				registeredHwnd = 0;
				script.PostToUIThread(GC.Collect);
			}
			//AHK reports Close when a hide or destroy ends the script. The check is posted, so it runs after the
			//GC.Collect() above.
			script.ExitIfNotPersistent(Keysharp.Builtins.Flow.ExitReasons.Close);
		}

		internal object Destroy()
		{
			closingFromDestroy = true;

			//Do not close the window if the program is already exiting because it will throw
			//an enumeration modified exception because Winforms is internally already iterating over
			//all open windows to close them.
			if (!OwnerScript.IsTearingDown)
			{
				this.CheckedInvoke(Close, false);
#if !WINDOWS
				//GTK closes only a loaded window, so one never shown raises no Closing for Form_FormClosing to let its Gui go.
				if (!Loaded && CachedHwnd != 0 && this is not MainWindow && Tag is WeakReference<Gui>)
					ClearThis();
#endif
			}

			return DefaultObject;
		}

		internal void Form_DragDrop(object sender, DragEventArgs e)
		{
#if WINDOWS
			if (e.Data.GetDataPresent(DataFormats.FileDrop) && Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
			{
				var coords = PointToGuiClient(new Point(e.X, e.Y));
				var files = (string[])e.Data.GetData(DataFormats.FileDrop);
				dropFilesHandlers?.InvokeEventHandlers(g, ActiveControl, new Array(files), coords.X, coords.Y);
			}
#else
			if (e.Data.ContainsUris && Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
			{
				// Eto reports the drop point in the window's own coordinates, which start above a menu bar.
				var coords = PointToGuiClient(PointToScreen(e.Location));
				var files = e.Data.Uris.Select(uri => uri.IsFile ? uri.LocalPath : uri.ToString()).ToArray();
				dropFilesHandlers?.InvokeEventHandlers(g, sender, new Array(files), coords.X, coords.Y);
			}
#endif
		}

#if WINDOWS
		internal void Form_FormClosing(object sender, FormClosingEventArgs e)
#else
		internal void Form_FormClosing(object sender, CancelEventArgs e)
#endif
		{
			if (Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))//This will be null when the form is actually being destroyed.
			{
				if (!closingFromDestroy)
				{
					var result = closedHandlers?.InvokeSynchronousEventHandlers(g);
					e.Cancel = true;

					if (result.IsCallbackResultNonEmpty())
						return;

					this.Hide();
				}
				else
				{
					ClearThis();
				}
			}
		}

		internal void Form_KeyDown(object sender, KeyEventArgs e)
		{
#if WINDOWS
			//The Menu key and Shift+F10 arrive as WM_CONTEXTMENU; see OnContextMenu().
			if (e.KeyCode == Keys.Escape && Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
				escapeHandlers?.InvokeEventHandlers(g);
#else
#if !OSX
			// The Menu/context-menu key and Shift+F10 open the context menu on Windows and Linux.
			// macOS has no such key (and uses Ctrl+click, handled in Form_MouseDown), so it is omitted there.
			if (e.Key == Forms.Keys.ContextMenu || (e.Key == Forms.Keys.F10 && ((e.Modifiers & Forms.Keys.Shift) == Forms.Keys.Shift)))
			{
				//For the focused control, whose own KeyDown may come after this one or not at all.
				if (this.ActiveControl?.GetGuiControl() is Gui.Control focused)
					focused.RaiseContextMenu(true, default);
				else if (TryBeginContextMenu() && GetCursorPos(out POINT pt))
				{
					var client = PointToGuiClient(new PointF(pt.X, pt.Y));
					RaiseContextMenu(null, 0L, false, client.X, client.Y);
				}
			}
			else
#endif
			if (e.Key == Forms.Keys.Escape && Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
				escapeHandlers?.InvokeEventHandlers(g);
#endif
		}

#if !WINDOWS
		internal void Form_MouseDown(object sender, MouseEventArgs e)
		{
			//A right-click on a control reaches the control's MouseDown first, which raises the event for it.
			if (e.Buttons == MouseButtons.Alternate && TryBeginContextMenu())
			{
				var client = PointToGuiClient(PointToScreen(e.Location));
				RaiseContextMenu(null, 0L, true, client.X, client.Y);
			}
		}
#endif

		internal void Form_Resize(object sender, EventArgs e)
		{
			if (Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
			{
				long state;

				if (WindowState == FormWindowState.Maximized)
					state = 1L;
				else if (WindowState == FormWindowState.Minimized)
					state = -1L;
				else
					state = 0L;

				Size client = GuiClientSize;

				//Deferrable: a programmatic resize raises this inside the thread which asked for it, and that
				//thread is uninterruptible for its first 17ms and for as long as it is Critical.
				if (g.DpiScale != 1.0)
					sizeHandlers?.InvokeEventHandlers(g, state, (long)(client.Width / g.DpiScale), (long)(client.Height / g.DpiScale));
				else
					sizeHandlers?.InvokeEventHandlers(g, state, (long)client.Width, (long)client.Height);
			}

			UpdateStatusStripLayout();
#if !WINDOWS
			// A resize on Wayland can drop the click-through input region (e.g. the Highlight overlay
			// resizes on every update), so reapply it.
			if (clickThrough)
				ApplyClickThrough(true);
#endif
		}

#if WINDOWS
		//Scale the client area independently of the nonclient frame to match the controls' DPI scaling.
		protected override bool OnGetDpiScaledSize(int deviceDpiOld, int deviceDpiNew, ref Size desiredSize)
		{
			var client = Gui.ScaleForDpi(ClientSize, deviceDpiOld, deviceDpiNew);
			var rect = new RECT { Right = client.Width, Bottom = client.Height };
			var style = (uint)WindowsAPI.GetWindowLongPtr(Handle, WindowsAPI.GWL_STYLE);
			var exStyle = (uint)WindowsAPI.GetWindowLongPtr(Handle, WindowsAPI.GWL_EXSTYLE);

			if (!WindowsAPI.AdjustWindowRectExForDpi(ref rect, style, false, exStyle, (uint)deviceDpiNew))
				return false;

			//AdjustWindowRectExForDpi excludes scrollbars, which ClientSize also leaves out.
			var scrollWidth = (style & WindowsAPI.WS_VSCROLL) != 0 ? SystemInformation.GetVerticalScrollBarWidthForDpi(deviceDpiNew) : 0;
			var scrollHeight = (style & WindowsAPI.WS_HSCROLL) != 0 ? SystemInformation.GetHorizontalScrollBarHeightForDpi(deviceDpiNew) : 0;
			desiredSize = new Size(rect.Right - rect.Left + scrollWidth, rect.Bottom - rect.Top + scrollHeight);
			return true;
		}

		private void Form_DpiChanged(object sender, DpiChangedEventArgs e)
		{
			//Only the controls are re-laid out here; WinForms scales their fonts and applies the window rectangle Windows
			//suggests once this returns.
			if (Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
				g.RescaleForDpi(e.DeviceDpiOld, e.DeviceDpiNew);

			CallDpiChangeHandlers(e.DeviceDpiOld, e.DeviceDpiNew);
		}
#else
		private long CurrentDpi => Math.Max(1L, (long)Math.Round(LogicalPixelSize * 96.0));

		private void Form_LogicalPixelSizeChanged(object sender, EventArgs e)
		{
			var newDpi = CurrentDpi;
			var oldDpi = lastDpi;
			lastDpi = newDpi;

			if (oldDpi != newDpi)
				CallDpiChangeHandlers(oldDpi, newDpi);
		}
#endif

		internal void CallDpiChangeHandlers(long oldDpi, long newDpi)
		{
			if (Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
				dpiChangeHandlers?.InvokeEventHandlers(g, oldDpi, newDpi);
		}

		/// <summary>
		/// Resolves a handler for one of the Gui event registrations (OnEvent, OnMessage, OnNotify, OnCommand).
		/// A Gui built with an event sink (AutoHotkey's EventObj parameter) also takes the name of one of that
		/// sink's methods, which is the one place a callback is addressed by name; everywhere else, and at every
		/// other built-in, a callback is a function object.
		/// </summary>
		/// <param name="handler">A function object, or the name of a method on the Gui's event sink.</param>
		/// <param name="form">The Gui's window, which holds its event sink, if it has one.</param>
		/// <returns>The handler to register, or null once it has been refused.</returns>
		internal static object ResolveHandler(object handler, KeysharpForm form)
		{
			if (!IsMethodName(handler))
				return Functions.ToCallback(handler);

			// As AHK: a number names a method as its text does, and without a sink neither names anything.
			if (!handler.CoerceString(out var name))
				return null;

			if (form.eventObj != null && name.Length > 0)
				return form.SinkMethod(name);

			_ = Errors.ValueErrorOccurred(name.Length > 0 && handler is string
										  ? $"Cannot use the string \"{name}\" as a function, as this Gui has no event sink. Pass the function itself, or %\"{name}\"% to resolve a name at run time."
										  : "Parameter #2 invalid.");
			return null;
		}

		/// <summary>Whether a Gui event registration's handler is a method name, which only a sink resolves.</summary>
		internal static bool IsMethodName(object handler) => handler is not (Any or Delegate or null);

		/// <summary>
		/// The handler a method name registers, as AHK's: the method is looked up on the sink when the event fires and runs
		/// with the sink as <c>this</c> and the Gui or control first. Each name gives one handler, as AHK keeps the name
		/// itself, so a later registration or removal by the same name finds the one registered.
		/// </summary>
		internal KeysharpFunc SinkMethod(string name)
		{
			sinkMethods ??= new(StringComparer.OrdinalIgnoreCase);

			if (!sinkMethods.TryGetValue(name, out var method))
				sinkMethods[name] = method = Functions.ObjBindMethod(eventObj, name) as KeysharpFunc;

			return method;
		}

		private Dictionary<string, KeysharpFunc> sinkMethods;

		/// <summary>
		/// The AddRemove and handler of a Gui event registration, both checked as AHK's GuiType::OnEvent checks them:
		/// AddRemove must be 1, -1 or 0, and a function object being added must take the <paramref name="argCount"/>
		/// arguments the event passes. A sink method name and a removal are not checked. Null once refused.
		/// </summary>
		internal static object CheckedHandler(object handler, KeysharpForm form, object addRemove, int argCount, out long change)
		{
			if (!Functions.TryAddRemove(addRemove, out change) || ResolveHandler(handler, form) is not { } resolved)
				return null;

			return change == 0 || IsMethodName(handler) || Functions.ValidateFunctor(resolved, argCount) ? resolved : null;
		}

		internal object OnEvent(object obj0, object obj1, object obj2 = null)
		{
			if (!obj0.CoerceString(out var eventName))
				return DefaultObject;

			var e = eventName.ToLowerInvariant();

			// The arguments each event passes its callback.
			var argCount = e switch
			{
				"close" or "escape" => 1,
				"dpichanged" => 3,
				"size" => 4,
				"dropfiles" => 5,
				"contextmenu" => 6,
				_ => -1
			};

			if (argCount < 0)
				return Errors.ValueErrorOccurred($"Unknown EventName \"{Errors.Describe(obj0)}\". Expected Close, ContextMenu, DropFiles, DpiChanged, Escape or Size.", obj0);

			if (CheckedHandler(obj1, this, obj2, argCount, out var i) is not { } del)
				return DefaultObject;

			var registry = e switch
			{
				"close" => closedHandlers ??= new(CallbackStop.NonEmpty, "Gui"),
				"contextmenu" => contextMenuChangedHandlers ??= new(CallbackStop.NonEmpty, "Gui"),
				"dropfiles" => dropFilesHandlers ??= new(CallbackStop.NonEmpty, "Gui"),
				"dpichanged" => dpiChangeHandlers ??= new(CallbackStop.NonEmpty, "Gui"),
				"escape" => escapeHandlers ??= new(CallbackStop.NonEmpty, "Gui"),
				_ => sizeHandlers ??= new(CallbackStop.NonEmpty, "Gui")
			};

			_ = registry.ModifyEventHandlers(del, i);
			return DefaultObject;
		}

#if WINDOWS
		protected override void SetVisibleCore(bool value)
		{
			base.SetVisibleCore(AllowShowDisplay ? value : AllowShowDisplay);
		}
#endif

        private void Form_VisibleChanged(object sender, EventArgs e)
		{
			if (Visible)
			{
				if (Tag is WeakReference<Gui> wrg && wrg.TryGetTarget(out var g))
				{
					Register(g);
				}

				UpdateStatusStripLayout();
			}
			else
				ClearThis(false);
		}

		internal void UpdateStatusStripLayout()
		{
#if !WINDOWS
			if (IsDisposed || Content == null)
				return;

			KeysharpStatusStrip statusStrip = null;

			foreach (var ctrl in Content.Controls)
			{
				if (ctrl is KeysharpStatusStrip ss && ss.Visible)
				{
					statusStrip = ss;
					break;
				}
			}

			if (statusStrip == null)
				return;

			var client = ClientSize;
			var currentSize = statusStrip.GetSize();
			var height = currentSize.Height < 0 ? 1 : currentSize.Height;
			var padding = this.Padding;
			var width = Math.Max(1, client.Width);

			statusStrip.SetSize(new Size(width, height));
			statusStrip.SetLocation(new Point(0, client.Height - height));
#endif
		}

	}
}
