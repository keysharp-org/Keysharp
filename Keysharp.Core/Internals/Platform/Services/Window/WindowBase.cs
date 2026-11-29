namespace Keysharp.Internals
{

	/// <summary>
	/// Base for the per-OS <see cref="IWindow"/> implementations. Required query members throw until a platform
	/// implementation overrides them. Optional Try* capabilities return false by default so user-facing callers
	/// can report unsupported operations consistently.
	/// </summary>
	internal abstract class WindowBase : IWindow
	{
		private static T NotYet<T>([System.Runtime.CompilerServices.CallerMemberName] string m = "")
			=> throw new NotImplementedException($"Platform.Window.{m} is not routed through the host yet.");

		protected static bool Unsupported() => false;

#if !WINDOWS
		// Handle-based access bypasses the UI-thread dispatch that Gui members get, so callers marshal each
		// use of the returned control themselves; a RealThread worker can reach these paths.
		protected static bool TryOwnControl(nint h, out Control control)
		{
			control = h != 0 ? Control.FromHandle(h) : null;
			return control != null;
		}

		private static void VisitOwnChildren(Control root, bool detectHidden, Action<Control> visit)
		{
			if (!detectHidden)
				for (var ancestor = root; ancestor != null; ancestor = ancestor.Parent)
					if (!ancestor.HitTestable)
						return;

			var seen = new HashSet<Control>();

			void AddChildren(Control control)
			{
				foreach (var child in control.VisualControls)
				{
					if (!seen.Add(child) || (!detectHidden && !child.HitTestable))
						continue;

					if (child is not Layout)
						visit(child);

					AddChildren(child);
				}
			}

			AddChildren(root);
		}
#endif

		// --- query (item factories: build the neutral WindowInfo, seeded where the platform batches) ---
		public virtual Keysharp.Internals.Window.WindowInfoBase CreateWindow(nint id)
		{
#if !WINDOWS
			if (TryOwnControl(id, out var control))
				return control is Eto.Forms.Window ? new WindowInfo(id) : new ControlInfo(control);
#endif
			return NotYet<Keysharp.Internals.Window.WindowInfoBase>();
		}
		public virtual Keysharp.Internals.Window.WindowInfoBase ActiveWindow() => NotYet<Keysharp.Internals.Window.WindowInfoBase>();
		public virtual IEnumerable<Keysharp.Internals.Window.WindowInfoBase> Enumerate(bool includeHidden) => NotYet<IEnumerable<Keysharp.Internals.Window.WindowInfoBase>>();
		public virtual bool TryGetAt(int x, int y, out nint child) { child = default; return Unsupported(); }

		// At-point query returning the built item. Wayland overrides this to hand back the payload its
		// at-point IPC already parsed instead of re-fetching the same window by handle.
		public virtual Keysharp.Internals.Window.WindowInfoBase WindowAt(int x, int y)
			=> TryGetAt(x, y, out var child) ? CreateWindow(child) : null;

		// No native by-class fast path by default (X11/Wayland/macOS enumerate); Windows overrides this.
		public virtual bool TryFindWindow(string className, string title, out nint handle) { handle = default; return Unsupported(); }
		public virtual bool IsWindow(nint h)
		{
#if !WINDOWS
			return TryOwnControl(h, out _);
#else
			return NotYet<bool>();
#endif
		}
		public virtual nint GetForegroundHandle() => NotYet<nint>();
		public virtual bool TryGetParent(nint h, out nint parent)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				parent = control.CheckedInvoke(() =>
				{
					var form = control as Eto.Forms.Window ?? control.ParentWindow;
					return form != null && form.Handle != h ? form.Handle : default;
				}, true);
				return parent != 0;
			}
#endif
			parent = default;
			return Unsupported();
		}
		public virtual bool TryGetTopLevel(nint h, out nint top)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				top = control.CheckedInvoke(() => (control as Eto.Forms.Window ?? control.ParentWindow)?.Handle ?? default, true);
				return top != 0;
			}
#endif
			top = default;
			return Unsupported();
		}
		public virtual bool TryEnumerateChildren(nint h, out IReadOnlyList<nint> children)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				children = control.CheckedInvoke(() =>
				{
					if (control is MainWindow window)
						window.EnsureDebugUi();

					var handles = new List<nint>();
					VisitOwnChildren(control, true, child =>
					{
						var handle = child.Handle;
						if (handle != 0)
							handles.Add(handle);
					});
					return handles;
				}, true);
				return true;
			}
#endif
			children = [];
			return Unsupported();
		}
		public virtual bool TryClientToScreen(nint h, ref Point pt)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
			{
				var origin = ClientToScreen(h);
				pt = new Point(pt.X + origin.X, pt.Y + origin.Y);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual uint GetFocusedControlThread(nint window = 0) => NotYet<uint>();
		public virtual bool IncludeInGroups(nint h) => true;   // default: every window; Windows narrows it
		public virtual bool TryGetText(nint h, bool detectHidden, bool fast, out List<string> text)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				text = control.CheckedInvoke(() =>
				{
					var lines = new List<string>();

					VisitOwnChildren(control, detectHidden, child =>
					{
						var value = child.Text;

						if (!string.IsNullOrEmpty(value))
							lines.Add(value);
					});

					return lines;
				}, true);
				return true;
			}
#endif
			text = [];
			return Unsupported();
		}
		public virtual void ChildFindPoint(nint h, PointAndHwnd pah)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				_ = control.CheckedInvoke(() => ControlInfo.TryFindPoint(control, pah), true);
#endif
		}
		public virtual string GetTitle(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => control.Text ?? DefaultObject, true);
#endif
			return NotYet<string>();
		}
		public virtual string GetClassName(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.GetType().Name;
#endif
			return NotYet<string>();
		}
		public virtual long GetPid(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return Environment.ProcessId;
#endif
			return NotYet<long>();
		}
		public virtual Rectangle GetBounds(nint h)
		{
#if !WINDOWS
			// Screen-relative, like GetClientBounds below: own *windows* are resolved by the platform backend
			// before they reach here, so this branch is an own child control, whose Eto bounds are parent-relative.
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => control.GetScreenBounds(true), true);
#endif
			return NotYet<Rectangle>();
		}
		public virtual Rectangle GetClientBounds(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => control.GetClientScreenRect(true), true);
#endif
			return NotYet<Rectangle>();
		}
		public virtual bool TryGetBounds(nint h, bool client, out Rectangle bounds)
		{
			bounds = client ? GetClientBounds(h) : GetBounds(h);
			return true;
		}
		public virtual long GetStyle(nint h)
		{
#if !WINDOWS
			// Projects the toolkit's window/control state onto the Win32 WS_* bits scripts actually test.
			// (This used to hand back Eto's own WindowStyle enum value, where Default is 0 and None is 1 —
			// numbers that collide meaninglessly with the WS_* constants.)
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => EtoWindowStyles.For(control), true);
#endif
			return NotYet<long>();
		}
		public virtual long GetExStyle(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => EtoWindowStyles.ExFor(control), true);
#endif
			return NotYet<long>();
		}
		public virtual bool GetActive(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => control.HasFocus || control is Form form && form.ActiveControl != null, true);
#endif
			return NotYet<bool>();
		}
		public virtual bool GetVisible(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => control.Visible, true);
#endif
			return NotYet<bool>();
		}
		public virtual bool GetEnabled(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control.CheckedInvoke(() => control.Enabled, true);
#endif
			return NotYet<bool>();
		}
		public virtual bool GetHung(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return false;
#endif
			return NotYet<bool>();
		}
		public virtual bool GetExists(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return true;
#endif
			return NotYet<bool>();
		}
		public virtual FormWindowState GetWindowState(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control is Eto.Forms.Window form ? form.CheckedInvoke(() => form.WindowState, true) : FormWindowState.Normal;
#endif
			return NotYet<FormWindowState>();
		}
		public virtual bool GetAlwaysOnTop(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
				return control is Eto.Forms.Window form && form.CheckedInvoke(() => form.Topmost, true);
#endif
			return NotYet<bool>();
		}
		public virtual object GetTransparency(nint h)
		{
#if !WINDOWS
			// -1L is the cross-platform "no explicit transparency set" sentinel (WinGetTransparent maps it to "").
			// A fully-opaque own-GUI window that never had opacity assigned must report -1, not 255, to match the
			// Windows/X11 backends.
			if (TryOwnControl(h, out _))
				return -1L;
#endif
			return NotYet<object>();
		}
		public virtual object GetTransparentColor(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return 0L;
#endif
			return NotYet<object>();
		}
		public virtual POINT ClientToScreen(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				var client = control.CheckedInvoke(() => control.GetClientScreenRect(true), true);
				return new POINT(client.X, client.Y);
			}
#endif
			return NotYet<POINT>();
		}

		// --- control ---
		public virtual bool TrySetAlwaysOnTop(nint h, bool onTop)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control) && control is Eto.Forms.Window form)
			{
				form.CheckedInvoke(() => form.Topmost = onTop, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TryMoveResize(nint h, Rectangle bounds, bool setPos, bool setSize)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() =>
				{
					if (setSize)
					{
						var size = control.Size;

						if (bounds.Width != WindowInfoBase.Unchanged)
							size.Width = bounds.Width;

						if (bounds.Height != WindowInfoBase.Unchanged)
							size.Height = bounds.Height;

						control.SetSize(size);
					}

					if (setPos)
					{
						var location = control.GetLocation();

						if (bounds.X != WindowInfoBase.Unchanged)
							location.X = bounds.X;

						if (bounds.Y != WindowInfoBase.Unchanged)
							location.Y = bounds.Y;

						control.SetLocation(location);
					}
				}, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TrySetState(nint h, FormWindowState state)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control) && control is Eto.Forms.Window form)
			{
				form.CheckedInvoke(() => form.WindowState = state, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TryRestore(nint h)
			=> GetWindowState(h) == FormWindowState.Minimized ? TryUnminimize(h) : TrySetState(h, FormWindowState.Normal);

		public virtual bool TryUnminimize(nint h)
		{
#if LINUX
			if (TryOwnControl(h, out var control) && control is Eto.Forms.Window window)
			{
				// GTK deiconifies without clearing the maximized state.
				window.CheckedInvoke(window.BringToFront, true);
				return true;
			}
#elif OSX
			if (TryOwnControl(h, out var control) && control.ControlObject is MonoMac.AppKit.NSWindow window)
			{
				control.CheckedInvoke(() =>
				{
					if (window.IsMiniaturized)
						window.Deminiaturize(window);
				}, true);
				return true;
			}
#endif
			return Unsupported();
		}

		public bool TryRestoreAll(bool includeHidden)
		{
			var supported = true;

			foreach (var window in Enumerate(includeHidden))
				if (GetWindowState(window.Handle) == FormWindowState.Minimized && !TryUnminimize(window.Handle))
					supported = false;

			return supported;
		}

		public virtual bool TrySetStyle(nint h, long style)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return true;
#endif
			return Unsupported();
		}
		public virtual bool TrySetExStyle(nint h, long exStyle)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return true;
#endif
			return Unsupported();
		}
		public virtual bool TrySetTransparency(nint h, object alpha) => Unsupported();
		public virtual bool TryActivate(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() =>
				{
					if (control is Eto.Forms.Window window)
						window.Visible = true;

					control.Focus();
				}, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TrySetZOrder(nint h, ZOrder z) => Unsupported();
		public virtual bool TrySetZOrder(nint h, ZOrder z, out Exception failure)
		{
			failure = null;
			return TrySetZOrder(h, z);
		}
		public virtual bool TryClose(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control) && control is Eto.Forms.Window form)
			{
				form.CheckedInvoke(form.Close, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TryKill(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out _))
				return TryClose(h);
#endif
			return Unsupported();
		}
		public virtual bool TryHide(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() => control.Visible = false, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TryHide(nint h, out Exception failure)
		{
			failure = null;
			return TryHide(h);
		}
		public virtual bool TryShow(nint h, out Exception failure)
		{
			failure = null;
			return TryShow(h);
		}
		public virtual bool TryShow(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() => control.Visible = true, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TryRedraw(nint h)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(control.Invalidate, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TryClick(nint h, Point at, uint button, int count) => Unsupported();
		public virtual bool TryClick(nint h, Point at, uint button, int count, bool down, bool up) => down && up ? TryClick(h, at, button, count) : Unsupported();
		public virtual bool TryScroll(nint h, Point at, short delta, bool horizontal, int count) => Unsupported();
		public virtual bool TrySetTitle(nint h, string title)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() => control.Text = title, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TrySetVisible(nint h, bool visible)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() => control.Visible = visible, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TrySetEnabled(nint h, bool enabled)
		{
#if !WINDOWS
			if (TryOwnControl(h, out var control))
			{
				control.CheckedInvoke(() => control.Enabled = enabled, true);
				return true;
			}
#endif
			return Unsupported();
		}
		public virtual bool TrySetTransparentColor(nint h, object color) => Unsupported();
	}
}
