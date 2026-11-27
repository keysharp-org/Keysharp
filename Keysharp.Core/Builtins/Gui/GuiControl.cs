using Keysharp.Runtime;

namespace Keysharp.Builtins
{
    internal class GuiTag
	{
		internal Gui.Control GuiControl { get; set; }
		internal int Index { get; set; }
	}

	public partial class Gui : KeysharpObject, I__Enum, IEnumerable<(object, object)>
	{
		public partial class Control : KeysharpObject
		{
			protected Control() { }

			internal string typename;
			private WeakReference<Gui> gui;
			private readonly CallbackRegistry clickHandlers = new(CallbackStop.NonEmpty, "Gui");
			private readonly CallbackRegistry doubleClickHandlers = new(CallbackStop.NonEmpty, "Gui");
			internal bool DpiScaling => ((Gui)Gui).DpiScale != 1.0;
			private Forms.Control _control;
			//What Hwnd reports, so that a hotkey criterion can read it without waiting for the UI thread it interrupts.
			private long cachedHwnd;

			// Normal event handlers can't be used because they need to return a value.
			// The returned values are then inspected to determine whether subsequent handlers should be called.
			private CallbackRegistry changeHandlers;
			private CallbackRegistry columnClickHandlers;
#if WINDOWS
			private ConcurrentDictionary<int, CallbackRegistry> commandHandlers;
#endif
			//Run by KeysharpForm.RaiseContextMenu, ahead of the window's own.
			internal CallbackRegistry contextMenuChangedHandlers;
			private CallbackRegistry focusedItemChangedHandlers;
			private CallbackRegistry focusHandlers;
			private CallbackRegistry itemCheckHandlers;
			private CallbackRegistry itemEditHandlers;
			private CallbackRegistry itemExpandHandlers;
			private CallbackRegistry lostFocusHandlers;
			//Keyed by window message number, for OnMessage(). Separate from commandHandlers/notifyHandlers
			//because those key on a WM_COMMAND notification code / WM_NOTIFY code, not on the message itself.
			private ConcurrentDictionary<int, CallbackRegistry> messageHandlers;
#if WINDOWS
			private ConcurrentDictionary<int, CallbackRegistry> notifyHandlers;
#endif
			private CallbackRegistry selectedItemChangedHandlers;
			internal Size requestedSize = new (int.MinValue, int.MinValue);
			internal bool eventHandlerActive = true;
			//"+/-DPIResize": whether this control is re-laid out when the GUI's DPI changes. Seeded from the
			//GUI's default when the control is added, so a later change to that default leaves this one alone.
			internal bool dpiResize = true;

			internal bool RemoveOwnedHandlers(ScriptEventScheduler scheduler)
			{
				var removedAny = clickHandlers.RemoveOwned(scheduler);
				removedAny |= doubleClickHandlers.RemoveOwned(scheduler);
				removedAny |= changeHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= columnClickHandlers?.RemoveOwned(scheduler) == true;
#if WINDOWS
				removedAny |= CallbackRegistry.RemoveOwned(commandHandlers, scheduler);
#endif
				removedAny |= contextMenuChangedHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= focusedItemChangedHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= focusHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= itemCheckHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= itemEditHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= itemExpandHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= lostFocusHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= CallbackRegistry.RemoveOwned(messageHandlers, scheduler);
#if WINDOWS
				removedAny |= CallbackRegistry.RemoveOwned(notifyHandlers, scheduler);
#endif
				removedAny |= selectedItemChangedHandlers?.RemoveOwned(scheduler) == true;
				removedAny |= (this as WebView)?.RemoveOwnedWebViewHandlers(scheduler) == true;
				removedAny |= (this as RichEdit)?.RemoveOwnedRichEditHandlers(scheduler) == true;

#if WINDOWS
				if (_control is StatusStrip ss)
				{
					foreach (var item in ss.Items)
					{
						if (item is KeysharpToolStripStatusLabel tssl)
							removedAny |= tssl.doubleClickHandlers.RemoveOwned(scheduler);
					}
				}
#endif

				return removedAny;
			}

			/// <summary>
			/// Whether this control type raises the named event, per the "Applies to" lists in the AHK OnEvent
			/// documentation. AHK throws for an unsupported pair and scripts rely on that: FindText registers
			/// "Click" in a Try and falls back to "Change" in the Catch, so accepting the pair silently left
			/// Change-only controls (sliders, list boxes, drop-downs) with no handler at all. Tested against
			/// the holder type because the widgets are not one-per-control-type (DDL and ComboBox share one).
			/// </summary>
			private bool SupportsEvent(string e) =>
				//No AHK counterpart, so no documented event set to hold them to.
				this is ActiveX
#if WINDOWS
				|| this is Custom
#endif
				|| e switch
			{
				//A WebView's own events, which no other control raises. Its clicks belong to the page, so it
				//is absent from the click/doubleclick sets below.
				_ when WebView.IsWebViewEvent(e) => this is WebView,
				//A RichEdit's own events; no other control has a caret to move or a link to click.
				_ when RichEdit.IsRichEditEvent(e) => this is RichEdit,
				"change" => this is ComboBox or DDL or ListBox or Tab or Edit or RichEdit or DateTime or MonthCal or Hotkey or UpDown or Slider,
				//Gui.Text spelled out: a bare "Text" binds to the Control.Text property instead.
				"click" => this is Keysharp.Builtins.Gui.Text or Pic or Button or CheckBox or Radio or ListView or TreeView or Link or StatusBar,
				"doubleclick" => this is Keysharp.Builtins.Gui.Text or Pic or Button or CheckBox or Radio or ComboBox or ListBox or ListView or TreeView or StatusBar,
				"colclick" => this is ListView,
				//"All controls except Edit and MonthCal, which have their own standard context menu."
				"contextmenu" => this is not (Edit or RichEdit or MonthCal),
				//Only the four the documentation rejects outright; the rest accept and may simply never fire.
				"focus" or "losefocus" => this is not (Hotkey or Slider or Tab or Link),
				"itemcheck" or "itemedit" or "itemselect" => this is ListView or TreeView,
				"itemexpand" => this is TreeView,
				"itemfocus" => this is ListView,
				_ => false,//An event name that is not one of AHK's at all, rejected as AHK does.
			};

			// The arguments each event passes its callback, which a function object is checked against, as AHK counts them.
			private int EventArgCount(string e) => e switch
			{
				"itemcheck" or "itemexpand" or "selectionchange" or "documentloading" or "opennewwindow" => 3,
				"itemselect" => this is TreeView ? 2 : 3,
				"click" => this is Link ? 3 : 2,
				"linkclick" => 4,
				"contextmenu" => 5,
				_ => 2
			};

			/// <summary>
			/// Registers a function to be called when the control raises the named event.
			/// </summary>
			[RequiresUIThread]
			public object OnEvent(object eventName, object callback, object addRemove = null)
			{
				ThrowIfDestroyed();

				if (!eventName.CoerceString(out var eventText))
					return DefaultObject;

				var e = eventText.ToLower();

				if (gui == null || !gui.TryGetTarget(out var g))
					return Errors.ErrorOccurred("GUI control's parent GUI is no longer available.");

				//Checked once here rather than per branch, so the branches below can assume the pair is valid.
				if (!SupportsEvent(e))
				{
					string[] eventNames = ["Change", "Click", "DoubleClick", "ColClick", "ContextMenu", "Focus", "LoseFocus",
						"ItemCheck", "ItemEdit", "ItemSelect", "ItemExpand", "ItemFocus", "SelectionChange", "LinkClick",
						"Navigated", "DocumentLoaded", "DocumentLoading", "OpenNewWindow", "DocumentTitleChanged", "MessageReceived"];
					var supported = string.Join(", ", eventNames.Where(name => SupportsEvent(name.ToLowerInvariant())));
					return Errors.ValueErrorOccurred($"A {Type} control does not support the {Errors.Describe(eventName)} event. Expected {supported}.");
				}

				if (KeysharpForm.CheckedHandler(callback, g.form, addRemove, EventArgCount(e), out var i) is not { } del)
					return DefaultObject;

#if WINDOWS
				if (i != 0 && e is "click" or "doubleclick")
				{
					if (_control is KeysharpLabel label)
						label.EnableNotify();
					else if (_control is KeysharpPictureBox picture)
						picture.EnableNotify();
				}

#endif
				if (this is WebView wv && WebView.IsWebViewEvent(e))
				{
					wv.ModifyEventHandlers(e, del, i);
				}
				else if (this is RichEdit re && RichEdit.IsRichEditEvent(e))
				{
					re.ModifyEventHandlers(e, del, i);
				}
				else if (e == "change")
				{
					if (changeHandlers == null)
						changeHandlers = new(CallbackStop.NonEmpty, "Gui");

					changeHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "click")
				{
					if (_control is KeysharpLinkLabel ll && !ll.clickSet)
					{
						ll.clickSet = true;
						clickHandlers.Clear();
					}

					clickHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "doubleclick")
				{
#if WINDOWS

					//A StatusBar raises its double-click per part rather than on the strip itself.
					if (_control is ToolStrip ts)
					{
						foreach (var item in ts.Items)
							if (item is KeysharpToolStripStatusLabel tssl)
								tssl.doubleClickHandlers.ModifyEventHandlers(del, i);
					}
					else
						doubleClickHandlers.ModifyEventHandlers(del, i);

#else
					doubleClickHandlers.ModifyEventHandlers(del, i);
#endif
				}
				else if (e == "focus")
				{
					if (focusHandlers == null)
						focusHandlers = new(CallbackStop.NonEmpty, "Gui");

					focusHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "losefocus")
				{
					if (lostFocusHandlers == null)
						lostFocusHandlers = new(CallbackStop.NonEmpty, "Gui");

					lostFocusHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "colclick")
				{
					if (columnClickHandlers == null)
						columnClickHandlers = new(CallbackStop.NonEmpty, "Gui");

					columnClickHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "itemcheck")
				{
					if (itemCheckHandlers == null)
						itemCheckHandlers = new(CallbackStop.NonEmpty, "Gui");

					itemCheckHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "itemedit")
				{
					if (itemEditHandlers == null)
						itemEditHandlers = new(CallbackStop.NonEmpty, "Gui");

					itemEditHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "itemexpand")
				{
					if (itemExpandHandlers == null)
						itemExpandHandlers = new(CallbackStop.NonEmpty, "Gui");

					itemExpandHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "itemfocus")
				{
					if (focusedItemChangedHandlers == null)
						focusedItemChangedHandlers = new(CallbackStop.NonEmpty, "Gui");

					focusedItemChangedHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "itemselect")
				{
					if (selectedItemChangedHandlers == null)
						selectedItemChangedHandlers = new(CallbackStop.NonEmpty, "Gui");

					selectedItemChangedHandlers.ModifyEventHandlers(del, i);
				}
				else if (e == "contextmenu")
				{
					if (contextMenuChangedHandlers == null)
						contextMenuChangedHandlers = new(CallbackStop.NonEmpty, "Gui");

					contextMenuChangedHandlers.ModifyEventHandlers(del, i);
				}

				return DefaultObject;
			}

			/// <summary>
			/// Registers a function to be called when the control receives the specified window message.
			/// </summary>
			/// <param name="msgNumber">The number of the message to monitor.</param>
			/// <param name="callback">The function to call, as <c>Callback(GuiCtrlObj, wParam, lParam, Msg)</c>.
			/// If it returns a non-empty value, that value becomes the message's result and no further
			/// handlers (or default processing) run.</param>
			/// <param name="addRemove">If omitted, defaults to 1. Otherwise 1 to call this callback after any
			/// previously registered ones, -1 to call it before them, or 0 to unregister it.</param>
			/// <remarks>
			/// Off Windows there is no native message queue, so only the input messages EtoMessageSource
			/// synthesizes, and those SendMessage and PostMessage address to this control, are ever delivered
			/// here; see OnMessage() for the first set.
			/// </remarks>
			[RequiresUIThread]
			public object OnMessage(object msgNumber, object callback, object addRemove = null)
			{
				ThrowIfDestroyed();

				if (!msgNumber.CoerceLong(out var msg))
					return DefaultObject;

				var result = HandleOnCommandNotify(msg, callback, addRemove, 4, ref messageHandlers);
#if !WINDOWS

				//Pointer motion is only watched for while something is listening; see SyncMotionHooks().
				if (msg == Keysharp.Internals.Os.Windows.WindowsAPI.WM_MOUSEMOVE)
					Keysharp.Internals.Window.Unix.EtoMessageSource.SyncMotionHooks(Script.TheScript);

#endif
				return result;
			}

			/// <param name="argCount">The arguments the registration's callback is called with: OnMessage 4, OnNotify 2,
			/// OnCommand 1.</param>
			internal object HandleOnCommandNotify(long code, object callback, object addRemove, int argCount, ref ConcurrentDictionary<int, CallbackRegistry> handlers)
			{
				if (gui == null || !gui.TryGetTarget(out var g))
					return Errors.ErrorOccurred("GUI control's parent GUI is no longer available.");

				if (KeysharpForm.CheckedHandler(callback, g.form, addRemove, argCount, out var addremove) is not { } del)
					return DefaultObject;

				if (handlers == null)
					handlers = new();

				var h = handlers.GetOrAdd((int)code, static _ => new(CallbackStop.NonEmpty, "Gui"));
				h.ModifyEventHandlers(del, addremove);
				return DefaultObject;
			}

			/// <summary>
			/// Whether this control has an OnMessage() handler for the given message. Lets the off-Windows
			/// message source decide whether a toolkit event is worth subscribing to at all.
			/// </summary>
			internal bool HasWindowMessageHandler(int msg)
				=> messageHandlers != null && messageHandlers.TryGetValue(msg, out var handler) && handler?.IsEmpty == false;

			/// <summary>
			/// Runs any OnMessage() handlers registered for this control.
			/// </summary>
			/// <returns>True if a handler claimed the message and supplied its result.</returns>
			internal bool InvokeWindowMessageHandlers(ref Message m)
			{
				//OnMessage() monitors run before the WM_COMMAND/WM_NOTIFY reflection in the caller and before
				//default processing, mirroring AHK's ControlWindowProc (which checks its message monitors ahead
				//of DefSubclassProc). A non-empty return marks the message handled and supplies its result.
				//"Claimed" must be the same test the chain broke on, so reuse that predicate rather than
				//restating it: a NON-EMPTY return claims the message (an explicit 0 replies 0 and suppresses
				//default processing), while "" or no return at all falls through to the next handler and then
				//to the reflection/default handling in the caller.
				if (messageHandlers != null && messageHandlers.TryGetValue(m.Msg, out var msgHandler))
				{
					var msgResult = msgHandler?.InvokeWindowMessageHandlers(skipUninterruptible: true, this, m.WParam.ToInt64(), m.LParam.ToInt64(), (long)m.Msg);

					if (CallbackStop.NonEmpty(msgResult))
					{
						_ = msgResult.TryCoerceLong(out var resultCode);
						m.Result = (nint)resultCode;
						return true;
					}
				}

				return false;
			}

			public bool AltSubmit { get; internal set; } = false;
			internal Forms.Control Ctrl => _control;

			/// <summary>
			/// The backing toolkit control as an ordinary <c>Ks.Clr</c> object. Its concrete type is
			/// platform-dependent and unspecified; changes made through it bypass this class's own state and
			/// event wiring.
			/// </summary>
			public object ToClr() => ManagedInvoke.WrapManaged(_control);

			[RequiresUIThread]
			public object Enabled
			{
				get { ThrowIfDestroyed(); return _control.Enabled; }
				set { ThrowIfDestroyed(); _control.Enabled = Options.OnOff(value) ?? false; }
			}

			[RequiresUIThread]
			public object Focused { get { ThrowIfDestroyed(); return _control.Focused; } }


			[RequiresUIThread]
			public object Name
			{
				get => _control.Name;
				set { ThrowIfDestroyed(); _control.Name = value.ToString(); }
			}

			internal KeysharpForm ParentForm => _control?.FindParent<KeysharpForm>();

			// Raises the error AutoHotkey raises from the members of a destroyed control.
			protected void ThrowIfDestroyed()
			{
				if (_control is not { IsDisposed: false }
					|| (ParentForm ?? (gui != null && gui.TryGetTarget(out var owner) ? owner.form : null)) is not { IsDestroyed: false })
					_ = Errors.ErrorOccurred("The control is destroyed.");
			}

			private static void SetTabValue(KeysharpTabControl tab, object value)
			{
				if (!(value is "" ? null : value).CoerceInt(out var position, allowFloat: false))
					return;

				if (position < 0 || position > tab.TabPages.Count)
				{
					_ = Errors.ValueErrorOccurred("Tab index is out of range.", value);
					return;
				}

				tab.SelectedIndex = position - 1;
			}

			// A check state is 0 or 1, and -1 where the control has an indeterminate one.
			private static bool TryGetCheckValue(object value, bool allowIndeterminate, out int state)
			{
				if (!value.CoerceInt(out state))
					return false;

				if (state is 0 or 1 || (allowIndeterminate && state == -1))
					return true;

				_ = Errors.ValueErrorOccurred("Invalid value.", value);
				return false;
			}

			private static bool TryGetUpDownValue(object value, out double number)
			{
				if (!value.CoerceDouble(out number))
					return false;

				if (!double.IsNaN(number))
					return true;

				_ = Errors.ValueErrorOccurred("Invalid UpDown value.", value);
				return false;
			}

			private static bool TryGetDateValue(string text, object value, out System.DateTime date)
			{
				date = Conversions.ToDateTime(text);

				if (date.Year >= 1601)
					return true;

				_ = Errors.ValueErrorOccurred("Invalid date/time value.", value);
				return false;
			}

			private static bool TryGetCalendarValue(string text, object value, out System.DateTime start, out System.DateTime end)
			{
				var separator = text.IndexOf('-');
				var first = separator < 0 ? text : text[..separator];
				var last = separator < 0 ? "" : text[(separator + 1)..];
				start = end = default;

				if (first.Length == 0 && last.Length == 0)
				{
					_ = Errors.ValueErrorOccurred("Invalid calendar value.", value);
					return false;
				}

				if (first.Length != 0 && !TryGetDateValue(first, value, out start))
					return false;

				if (last.Length != 0 && !TryGetDateValue(last, value, out end))
					return false;

				if (first.Length == 0)
					start = end;
				else if (last.Length == 0)
					end = start;

				return true;
			}

			public string Type => typename;

			[RequiresUIThread]
			public object Visible
			{
				get { ThrowIfDestroyed(); return _control.Visible; }
				set { ThrowIfDestroyed(); _control.Visible = Options.OnOff(value) ?? false; }
			}

			[RequiresUIThread]
			public object BackColor
			{
				get { ThrowIfDestroyed(); return (_control.BackColor.ToArgb() & 0x00FFFFFF).ToString("X6"); }

				set
				{
					ThrowIfDestroyed();

					if (value is string s)
					{
						if (Conversions.TryParseColor(s, out var c))
							_control.BackColor = c;
					}
					else if (value.CoerceLong(out var l))
						_control.BackColor = Color.FromArgb((int)(l | 0xFF000000));

					if (ParentForm is { Visible: true })
						_control.Refresh();
				}
			}

			[RequiresUIThread]
			public object Focus()
			{
				ThrowIfDestroyed();

				_control?.Focus();
				return DefaultObject;
			}

			[RequiresUIThread]
			public object GetClientPos([Optional()][DefaultParameterValue(null)] object outX,
									   [Optional()][DefaultParameterValue(null)] object outY,
									   [Optional()][DefaultParameterValue(null)] object outWidth,
									   [Optional()][DefaultParameterValue(null)] object outHeight)
			{
				ThrowIfDestroyed();

				GetClientPos(_control, ((Gui)Gui).DpiScale, outX, outY, outWidth, outHeight);
				return DefaultObject;
			}

			[RequiresUIThread]
			public object GetPos([Optional()][DefaultParameterValue(null)] object outX,
								 [Optional()][DefaultParameterValue(null)] object outY,
								 [Optional()][DefaultParameterValue(null)] object outWidth,
								 [Optional()][DefaultParameterValue(null)] object outHeight)
			{
				ThrowIfDestroyed();

				GetPos(_control, ((Gui)Gui).DpiScale, outX, outY, outWidth, outHeight);
				return DefaultObject;
			}

			/// <summary>
			/// This control's font as a <see cref="Ks.Font"/>. Reading returns a detached copy; assigning
			/// applies only the properties the font sets. See <see cref="Gui.Font"/>.
			/// </summary>
			[RequiresUIThread]
			public object Font
			{
				get { ThrowIfDestroyed(); return Ks.Font.FromControl(_control); }

				set
				{
					ThrowIfDestroyed();

					if (value is Ks.Font f)
						_control.SetFont(f.fontOptions);
					else
						_ = Errors.TypeErrorOccurred(value, typeof(Ks.Font));
				}
			}

			[RequiresUIThread]
			public object SetFont(object options = null, object fontName = null)
			{
				ThrowIfDestroyed();

				if (Conversions.ParseFontOptions(options is Ks.Font f ? f.fontOptions : options, fontName) is { } fontOptions)
					_control.SetFont(fontOptions);

				return DefaultObject;
			}

			/// <summary>
			/// Converts each item to a string as CoerceString does, leaving an omitted item null. False means one raised a
			/// TypeError which the script continued, and the caller then returns at once.
			/// </summary>
			private protected static bool CoerceStrings(object[] items, out string[] texts)
			{
				texts = items.Length == 0 ? [] : new string[items.Length];

				for (var i = 0; i < items.Length; i++)
					if (items[i] is not null && !items[i].CoerceString(out texts[i]))
						return false;

				return true;
			}

			/// <summary>
			/// The script object standing for a toolkit parent: the wrapping <see cref="Gui.Control"/> when the
			/// parent is a container control (a GroupBox or Tab page), or the owning <see cref="Gui"/> when it is
			/// the window itself. Used by the platform <c>Parent</c> property so that reading it yields a value a
			/// script can use and assign back, rather than the underlying toolkit control.
			/// </summary>
			/// <param name="parent">The toolkit parent, which may be null.</param>
			/// <returns>The Gui.Control or Gui for parent, or an empty value when it maps to neither.</returns>
			internal static object ParentObject(Forms.Control parent)
			{
				for (; parent != null; parent = parent.GetLogicalParent())
				{
					if (parent.GetGuiControl() is Gui.Control gc)
						return gc;

					if (parent is KeysharpForm form && form.Tag is WeakReference<Gui> wr && wr.TryGetTarget(out var gui))
						return gui;
				}

				return DefaultObject;
			}

			/// <summary>
			/// Sets a Picture's image from a Value: "" clears it, and otherwise *wN, *hN and *IconN may precede the source.
			/// The box keeps its size and the picture is centered in it; an omitted *w or *h is the box's, w0/h0 keeps the
			/// source's own size and -1 follows the aspect ratio, as when the Picture is added.
			/// </summary>
			private static void SetPicture(KeysharpPictureBox pic, string val)
			{
				if (val == "")
				{
					var cleared = pic.Image;
					pic.Image = null;

					if (cleared is Bitmap clearedBmp)
						clearedBmp.Dispose();

					return;
				}

				var width = int.MinValue;
				var height = int.MinValue;
				var icon = "";
				object iconnumber = 0L;
				var filename = "";

				foreach (Range r in val.AsSpan().SplitAny(SpaceTabSv))
				{
					var opt = val.AsSpan(r).Trim();

					if (opt.Length > 0)
					{
						if (Options.TryParse(opt, "*w", ref width)) { }
						else if (Options.TryParse(opt, "*h", ref height)) { }
						else if (Options.TryParseString(opt, "*icon", ref icon)) { iconnumber = ImageHelper.PrepareIconNumber(icon); }
						else
						{
							filename = val.Substring(r.Start.Value);
							break;
						}
					}
				}

				if (pic.SizeMode != PictureBoxSizeMode.CenterImage)
					pic.SizeMode = PictureBoxSizeMode.CenterImage;

				// The assigned size, since GTK allocates 1x1 before layout.
				var size = pic.GetSize();

				if (width == int.MinValue)
					width = size.Width;

				if (height == int.MinValue)
					height = size.Height;

				var (bmp, source, _) = ImageHelper.LoadDisplayImage(filename, width, height, iconnumber);
				(source as IDisposable)?.Dispose();

				if (bmp == null)
				{
					_ = Errors.ValueErrorOccurred("Invalid value.", filename);
					return;
				}

				var oldimage = pic.Image;
				pic.Image = bmp;

				if (oldimage is Bitmap oldbmp)
					oldbmp.Dispose();
			}

			internal static void GetClientPos(Forms.Control control, double scale, [ByRef] object outX, [ByRef] object outY, [ByRef] object outWidth, [ByRef] object outHeight) => GetPosHelper(control, scale, true, outX, outY, outWidth, outHeight);

			internal static void GetPos(Forms.Control control, double scale, [ByRef] object outX, [ByRef] object outY, [ByRef] object outWidth, [ByRef] object outHeight) => GetPosHelper(control, scale, false, outX, outY, outWidth, outHeight);

			internal static void GetPosHelper(Forms.Control control, double scale, bool client, [ByRef] object outX, [ByRef] object outY, [ByRef] object outWidth, [ByRef] object outHeight)
			{
				Rectangle rect;
				if (client)
				{
					// The client area's on-screen rectangle (client origin mapped to the screen, plus the client
					// size). Mirrors AHK's GetClientPos. The per-toolkit mapping lives in GetClientScreenRect.
#if LINUX
					if (control is Form form && Keysharp.Internals.Window.Linux.Wayland.WaylandOwnToplevels.IsSupported
						&& Platform.Window.TryGetBounds(form.Handle, true, out var bounds))
						rect = bounds;
					else
#endif
					rect = control.GetClientScreenRect(true);
#if WINDOWS
					//As AHK reports it, a child window's client area is relative to its parent's, like its position.
					if (control is Form { TopLevel: false } child)
					{
						var origin = new POINT(rect.Location);
						_ = WindowsAPI.ScreenToClient(WindowsAPI.GetParent(child.Handle), ref origin);
						rect.Location = new Point(origin.X, origin.Y);
					}
#endif
				}
				else
				{
					rect = control.GetBounds();
					if (control?.Parent != null)
					{
						Point p = control.Parent.GetLocationRelativeToForm();
						rect.X += p.X; rect.Y += p.Y;
					}
				}

				if (Math.Abs(scale - 1.0) < 0.0001)
				{
					if (outX != null) Refs.SetValue(outX, (long)rect.X);
					if (outY != null) Refs.SetValue(outY, (long)rect.Y);
					if (outWidth != null) Refs.SetValue(outWidth, (long)rect.Width);
					if (outHeight != null) Refs.SetValue(outHeight, (long)rect.Height);
				}
				else
				{
					var inverse = 1.0 / scale;
					// Screen positions stay in the platform's native virtual-desktop space. Only control-local authored
					// positions and GUI sizes use the window's per-monitor scale.
					var localPosition = !client && control?.Parent != null;
					if (outX != null) Refs.SetValue(outX, localPosition
						? (long)Math.Ceiling(rect.X * inverse) : (long)rect.X);
					if (outY != null) Refs.SetValue(outY, localPosition
						? (long)Math.Ceiling(rect.Y * inverse) : (long)rect.Y);
					if (outWidth != null) Refs.SetValue(outWidth, (long)Math.Ceiling(rect.Width * inverse));
					if (outHeight != null) Refs.SetValue(outHeight, (long)Math.Ceiling(rect.Height * inverse));
				}
			}

			internal void _control_DoubleClick(object sender, EventArgs e)
			{
				if (!eventHandlerActive)
					return;

				if (_control is KeysharpTreeView tv)
					doubleClickHandlers.InvokeEventHandlers(this, tv.SelectedNode?.Handle.ToInt64() ?? 0L);
				else if (_control is KeysharpListView lv)
				{
					if (lv.SelectedIndices.Count > 0)
						doubleClickHandlers.InvokeEventHandlers(this, lv.SelectedIndices[0] + 1L);
					else
						doubleClickHandlers.InvokeEventHandlers(this, 0L);
				}
				else if (_control is KeysharpListBox lb)
					doubleClickHandlers.InvokeEventHandlers(this, lb.SelectedIndex + 1L);
#if !WINDOWS
				//Off Windows a StatusBar is one control whose parts are child controls, so the part has to be
				//resolved from where the click landed. On Windows each part raises its own event instead - see
				//the note below.
				else if (_control is KeysharpStatusStrip sbar)
					doubleClickHandlers.InvokeEventHandlers(this, sbar.PartFromPoint());

#endif
				else
					doubleClickHandlers.InvokeEventHandlers(this, 0L);

				//Status strip items are handled in a separate special handler contained within each item.
			}

			internal void _control_GotFocus(object sender, EventArgs e)
			{
				if (eventHandlerActive)
					focusHandlers?.InvokeEventHandlers(this, 0L);
			}

			internal void _control_LostFocus(object sender, EventArgs e)
			{
				if (eventHandlerActive)
					lostFocusHandlers?.InvokeEventHandlers(this, 0L);
			}

			internal void Cmb_SelectedIndexChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpComboBox)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}

			internal void Dtp_ValueChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpDateTimePicker)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}
			internal void Hkb_TextChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is HotkeyBox)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}
			internal void Lb_SelectedIndexChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpListBox)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}

			internal void Lv_SelectedIndexChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpListView lv)
					focusedItemChangedHandlers?.InvokeEventHandlers(this, lv.SelectedIndices.Count > 0 ? lv.SelectedIndices[0] + 1L : 0L);
			}

			internal void Nud_ValueChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpNumericUpDown or KeysharpUpDown)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}

			internal void Tb_MouseCaptureChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTrackBar && !AltSubmit)
					changeHandlers?.InvokeEventHandlers(this, 0L);//Winforms doesn't support the ability to pass the method by which the slider was changed.
			}

			internal void Tb_ValueChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTrackBar && AltSubmit)
					changeHandlers?.InvokeEventHandlers(this, 0L);//Winforms doesn't support the ability to pass the method by which the slider was changed.
			}


			internal void Tc_Selected(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpTabControl)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}

			internal void Mc_DateChanged(object sender, EventArgs e)
			{
				if (eventHandlerActive && _control is KeysharpMonthCalendar)
					changeHandlers?.InvokeEventHandlers(this, 0L);
			}
		}
	}
}
