namespace Keysharp.Tests;

[Category("Internal")]
public class GuiTests : TestRunner
{
	private const string MsgBoxTitle = "this is a sample title";

#if WINDOWS

	private static void PrintClient(System.Windows.Forms.Control control, Graphics graphics)
	{
		var dc = graphics.GetHdc();
		try { _ = WindowsAPI.SendMessage(control.Handle, 0x0318, dc, (nint)0x0C); }
		finally { graphics.ReleaseHdc(dc); }
	}

	private static void PaintFromParent(System.Windows.Forms.Control control, Bitmap bitmap)
	{
		var parent = control.Parent;
		using var background = new Bitmap(parent.Width, parent.Height);
		parent.DrawToBitmap(background, parent.ClientRectangle);
		using var graphics = Graphics.FromImage(bitmap);
		graphics.DrawImageUnscaled(background, -control.Left, -control.Top);
	}

	private static void SimulateDpi(System.Windows.Forms.Control control, int dpi)
	{
		// WinForms accepts a test DPI in wParam without changing the display settings.
		_ = WindowsAPI.SendMessage(control.Handle, 0x02E2, (nint)dpi, (nint)0);
		Assert.That(control.DeviceDpi, Is.EqualTo(dpi));
	}

	[TestCase(0), TestCase(1), TestCase(2), Category("Gui"), Apartment(ApartmentState.STA)]
	public void GroupBoxCaptionRepaint(int background)
	{
		using var tile = new Bitmap(2, 2);
		tile.SetPixel(0, 0, Color.Blue);
		tile.SetPixel(1, 0, Color.Lime);
		tile.SetPixel(0, 1, Color.Yellow);
		tile.SetPixel(1, 1, Color.White);
		var color = background == 0 ? Color.White : background == 1 ? Color.FromArgb(32, 32, 32) : Color.Blue;
		using var parent = new KeysharpContentPanel { Size = new Size(240, 120), BackColor = color };
		if (background == 2)
			parent.BackgroundImage = tile;
		using var group = new KeysharpGroupBox { Bounds = new Rectangle(7, 9, 180, 80), BackColor = Color.Red, Text = "A much longer caption to clear" };
		parent.Controls.Add(group);
		using var actual = new Bitmap(group.Width, group.Height);
		using var expected = new Bitmap(group.Width, group.Height);
		using (var graphics = Graphics.FromImage(actual)) graphics.Clear(Color.Magenta);
		using (var graphics = Graphics.FromImage(expected)) graphics.Clear(Color.Magenta);

		parent.CreateControl();
		PaintFromParent(group, actual);
		var invalidated = false;
		parent.Invalidated += (_, _) => invalidated = true;
		group.Text = "Short";
		Assert.IsTrue(invalidated, "caption changes must erase the old parent background");
		PaintFromParent(group, actual);
		PaintFromParent(group, expected);
		for (var y = 0; y < group.Font.Height; y++)
			for (var x = 0; x < group.Width; x++)
				Assert.That(actual.GetPixel(x, y), Is.EqualTo(expected.GetPixel(x, y)), $"caption pixel {x},{y}");
		foreach (var point in new[] { new Point(group.Width - 3, 0), new Point(group.Width / 2, group.Height / 2) })
			Assert.That(actual.GetPixel(point.X, point.Y).ToArgb(),
				Is.EqualTo((background == 2 ? tile.GetPixel((group.Left + point.X) % 2, (group.Top + point.Y) % 2) : color).ToArgb()));
	}

	[TestCase(false), TestCase(true), Category("Gui"), Apartment(ApartmentState.STA)]
	public void GroupBoxSiblingBackground(bool dark)
	{
		var color = dark ? Color.FromArgb(32, 32, 32) : Color.White;
		using var parent = new KeysharpContentPanel { Size = new Size(240, 120), BackColor = color };
		using var group = new KeysharpGroupBox { Bounds = new Rectangle(7, 9, 180, 80), Text = "Group" };
		using var opaque = new KeysharpLabel { Bounds = new Rectangle(27, 39, 40, 20), BackColor = Color.Red };
		using var transparent = new KeysharpLabel(0, 0x20)
		{
			Bounds = new Rectangle(87, 39, 70, 20), BackColor = Color.Transparent,
			ForeColor = dark ? Color.White : Color.Black, Text = "Text"
		};
		using var uncreated = new KeysharpLabel(0, 0x20) { Bounds = new Rectangle(40, 55, 30, 12) };
		parent.Controls.AddRange([group, opaque, transparent, uncreated]);
		parent.CreateControl();
		using var bitmap = new Bitmap(group.Width, group.Height);
		PaintFromParent(group, bitmap);
		typeof(System.Windows.Forms.Control).GetMethod("DestroyHandle", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(uncreated, null);
		Assert.IsFalse(uncreated.IsHandleCreated);
		Assert.That(WindowsAPI.GetWindowLongPtr(transparent.Handle, WindowsAPI.GWL_EXSTYLE).ToInt64() & 0x20, Is.Not.Zero);
		Assert.That(transparent.Visible, Is.True);
		var invalidated = false;
		transparent.Invalidated += (_, _) => invalidated = true;
		using (var graphics = Graphics.FromImage(bitmap)) PrintClient(group, graphics);
		Assert.IsFalse(invalidated, "painting must not invalidate sibling controls");
		Assert.IsFalse(uncreated.IsHandleCreated, "painting must not create a sibling window");
		Assert.That(bitmap.GetPixel(30, 40).ToArgb(), Is.EqualTo(Color.Red.ToArgb()), "opaque sibling pixels");
		Assert.That(bitmap.GetPixel(transparent.Right - group.Left - 1, transparent.Bottom - group.Top - 1).ToArgb(), Is.EqualTo(color.ToArgb()), "transparent sibling background");
	}

	[TestCase(0, false), TestCase(0, true), TestCase(1, false), TestCase(1, true), TestCase(2, false), TestCase(2, true)]
	[Category("Gui"), Apartment(ApartmentState.STA)]
	public void GroupBoxNestedBackground(int background, bool reverse)
	{
		using var tile = new Bitmap(2, 2);
		tile.SetPixel(0, 0, Color.Blue);
		tile.SetPixel(1, 0, Color.Lime);
		tile.SetPixel(0, 1, Color.Yellow);
		tile.SetPixel(1, 1, Color.White);
		var color = background == 0 ? Color.White : Color.FromArgb(32, 32, 32);
		using var parent = new KeysharpContentPanel { Size = new Size(240, 160), BackColor = color };
		if (background == 2)
			parent.BackgroundImage = tile;
		using var outer = new KeysharpGroupBox { Bounds = new Rectangle(7, 9, 210, 140), BackColor = Color.Red, Text = "Outer" };
		using var middle = new KeysharpGroupBox { Bounds = new Rectangle(27, 39, 170, 95), BackColor = Color.Red, Text = "Middle" };
		using var inner = new KeysharpGroupBox { Bounds = new Rectangle(47, 69, 130, 50), BackColor = Color.Red, Text = "Inner" };
		KeysharpGroupBox[] groups = [outer, middle, inner];
		parent.Controls.AddRange(reverse ? groups.Reverse().ToArray() : groups);
		parent.CreateControl();
		var content = inner.DisplayRectangle;
		var sample = new Point(inner.Left + content.Left + content.Width / 2, inner.Top + content.Top + content.Height / 2);
		var frame = new Point(inner.Left + inner.Width / 2, inner.Top + 1);
		var expected = background == 2 ? tile.GetPixel(sample.X % 2, sample.Y % 2) : color;
		foreach (var group in groups)
		{
			using var bitmap = new Bitmap(group.Width, group.Height);
			using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.Magenta);
			for (var repaint = 0; repaint < 2; repaint++)
			{
				bitmap.SetPixel(sample.X - group.Left, sample.Y - group.Top, Color.Magenta);
				PaintFromParent(group, bitmap);
				if (group == outer)
					bitmap.SetPixel(frame.X - group.Left, frame.Y - group.Top, Color.Cyan);
				using (var graphics = Graphics.FromImage(bitmap)) PrintClient(group, graphics);
				Assert.That(bitmap.GetPixel(sample.X - group.Left, sample.Y - group.Top).ToArgb(), Is.EqualTo(expected.ToArgb()), "nested interior");
				if (group == outer)
					Assert.That(bitmap.GetPixel(frame.X - group.Left, frame.Y - group.Top).ToArgb(), Is.EqualTo(Color.Cyan.ToArgb()), "nested frame");
			}
		}
	}

	[TestCase(0), TestCase(1), TestCase(2), Category("Gui"), Apartment(ApartmentState.STA)]
	public void HwndCriterionDoesNotWaitForUi(int getterKind)
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();
		try
		{
			var expected = gui.form.Handle.ToInt64();
			Assert.That(expected, Is.Not.Zero);
			var property = typeof(Gui).GetProperty(nameof(Gui.Hwnd));
			var getter = getterKind == 1 ? new MethodPropertyHolder(property.GetMethod) : new MethodPropertyHolder(property);
			var criterion = new KeysharpFunc((Func<object, object>)(_ => getterKind == 0
				? Script.GetPropertyValue(gui, nameof(Gui.Hwnd)) : getter.CallFunc(gui, [])));
			using var executor = new HotCriterionExecutor(s, 1);
			// Execute waits without pumping the UI, so a marshalled getter would time out.
			var status = executor.Execute(criterion, HotCriterionEnum.IfCallback, "F24", null,
				Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2, out var handle, out var error);
			Assert.That(status, Is.EqualTo(CriterionExecutionStatus.Completed), error?.ToString());
			Assert.That(handle, Is.EqualTo(expected));
			var button = (Gui.Control)gui.AddButton();
			var controlCriterion = new KeysharpFunc((Func<object, object>)(_ => Script.GetPropertyValue(button, nameof(Gui.Control.Hwnd))));
			status = executor.Execute(controlCriterion, HotCriterionEnum.IfCallback, "F24", null,
				Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2, out handle, out error);
			Assert.That(status, Is.EqualTo(CriterionExecutionStatus.Completed), error?.ToString());
			Assert.That(handle, Is.EqualTo(button.Ctrl.Handle.ToInt64()));
			_ = gui.Hide();
			Assert.That(gui.Hwnd, Is.EqualTo(expected));
			var duringRecreate = 0L;
			gui.form.HandleDestroyed += (_, _) => duringRecreate = gui.form.CachedHwnd;
			typeof(System.Windows.Forms.Control).GetMethod("RecreateHandle", BindingFlags.Instance | BindingFlags.NonPublic)
				.Invoke(gui.form, null);
			Assert.That(duringRecreate, Is.EqualTo(expected));
			Assert.That(gui.Hwnd, Is.EqualTo(gui.form.Handle.ToInt64()));
		}
		finally { _ = gui.Destroy(); }

		using var scope = Keysharp.Runtime.Flow.EnterTry();
		Assert.IsInstanceOf<Error>(Assert.Throws<KeysharpException>(() =>
			Script.GetPropertyValue(gui, nameof(Gui.Hwnd))).UserError);
	}

	[TestCase(false), TestCase(true), Category("Gui"), Apartment(ApartmentState.STA)]
	public void TrayMenuLazyInitialization(bool allowMainWindow)
	{
		SkipIfUiInitializationBlocked("Building a tray menu needs a usable UI toolkit.");
		s.CreateTrayMenu();
		Assert.IsNull(s.Tray);
		Assert.IsNull(s.trayMenu);
		Accessors.A_AllowMainWindow = allowMainWindow;
		s.FlowData.suspended = s.showsPaused = true;
		using var icon = new NotifyIcon(); // No image or visibility: no icon is published on the desktop.
		var window = new TrayMessageWindow(s, icon);
		s.Tray = icon;
		s.trayMessageWindow = window;

		try
		{
			Assert.IsTrue(s.EnsureTrayIcon());
			window.DispatchNotification(WindowsAPI.WM_MOUSEMOVE);
			Assert.IsNull(s.trayMenu);
			window.DispatchNotification(WindowsAPI.WM_LBUTTONDOWN);
			var menu = s.trayMenu;
			Assert.IsNotNull(menu);
			Assert.AreSame(menu, Accessors.A_TrayMenu);
			Assert.AreSame(menu, icon.Tag);
			Assert.AreSame(menu.MenuItem, icon.ContextMenuStrip);
			Assert.IsTrue(s.suspendMenuItem.Checked);
			Assert.IsTrue(s.pauseMenuItem.Checked);
			Assert.That(s.openMenuItem != null, Is.EqualTo(allowMainWindow));
			var count = menu.MenuItem.Items.Count;
			window.DispatchNotification(WindowsAPI.WM_LBUTTONDOWN);
			Assert.AreSame(menu, s.trayMenu);
			Assert.That(menu.MenuItem.Items.Count, Is.EqualTo(count));
		}
		finally
		{
			s.Tray = null;
			s.trayMessageWindow = null;
			window.ReleaseHandle();
			s.trayMenu?.MenuItem.Dispose();
		}
	}
#endif

	[TestCase(false), TestCase(true), Category("Gui")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void MainWindowLazyContents(bool show)
	{
		SkipIfUiInitializationBlocked("Main window initialization requires a usable UI toolkit.");
		s.InvokeOnUIThread(() =>
		{
#if WINDOWS
			using var window = new Keysharp.Internals.UI.Windows.MainWindow(s);
			var handle = window.Handle;
			window.Text = "Lazy main window";
#else
			using var window = new Keysharp.Internals.UI.Unix.MainWindow(s);
			window.InitializeHidden();
			var handle = EtoExtensions.GetHandle(window);
			window.Title = "Lazy main window";
#endif
			s.mainWindow = window;
			s.mainWindowGui = new Gui(s, null, null, null, window);
			window.ClientSize = new Size(700, 400);
#if WINDOWS
			using var font = new System.Drawing.Font(FontFamily.GenericSansSerif, 13F);
			window.Font = font;
#else
			using var font = SystemFonts.Default(Conversions.ScaleFontSize(13F));
			window.Properties["Font"] = font;
#endif
			window.SetPauseState(true);
			window.SetSuspendState(true);
			s.DebugOutput.Append("Buffered before display");
			Assert.That(handle, Is.Not.EqualTo(nint.Zero));
			Assert.AreSame(s.mainWindowGui, GuiHelper.GuiFromHwnd(handle.ToInt64()));
			Assert.IsFalse(window.Visible);
#if WINDOWS
			Assert.That(window.Controls.Count, Is.Zero);
#else
			Assert.IsNull(window.Content);
			Assert.IsNull(window.Menu);
#endif
			if (show)
			{
#if WINDOWS
				_ = WindowsAPI.ShowWindow(handle, WindowsAPI.SW_SHOWNORMAL);
#else
				window.AllowShowDisplay = true;
				window.Show();
#endif
			}
			else
				_ = s.mainWindowGui.ToClr();

#if WINDOWS
			Assert.That(window.Controls.Count, Is.GreaterThan(0));
			Assert.IsTrue(window.PauseScriptToolStripMenuItem.Checked);
			Assert.IsTrue(window.SuspendHotkeysToolStripMenuItem.Checked);
			var content = window.Controls[0];
			var debugText = window.Controls.Find("txtDebug", true)[0];
#else
			Assert.That(window.Content, Is.InstanceOf<TabControl>());
			var items = window.Menu.Items.OfType<ButtonMenuItem>().SelectMany(item => item.Items).OfType<CheckMenuItem>();
			Assert.IsTrue(items.Single(item => item.Text.Contains("Pause")).Checked);
			Assert.IsTrue(items.Single(item => item.Text.Contains("Suspend")).Checked);
			var content = window.Content;
			var debugText = (TextArea)((TabControl)content).Pages[0].Content;
#endif
			if (show)
				Assert.IsTrue(Keysharp.Internals.Flow.WaitUntil(() => window.Visible && debugText.Text == "Buffered before display", 2000));

			Assert.That(window.Visible, Is.EqualTo(show));
			Assert.That(debugText.Text, Is.EqualTo(show ? "Buffered before display" : ""));
			window.EnsureDebugUi();
#if WINDOWS
			Assert.That(window.Handle, Is.EqualTo(handle));
			Assert.That(window.Text, Is.EqualTo("Lazy main window"));
			Assert.That(window.Font, Is.EqualTo(font));
			Assert.That(window.ClientSize, Is.EqualTo(new Size(700, 400)));
			Assert.AreSame(content, window.Controls[0]);
#else
			Assert.That(EtoExtensions.GetHandle(window), Is.EqualTo(handle));
			Assert.That(window.Title, Is.EqualTo("Lazy main window"));
			Assert.That(window.Properties["Font"], Is.EqualTo(font));
			Assert.AreSame(content, window.Content);
#endif
			window.Hide();
			_ = window.ShowDebug();
			Assert.IsTrue(Keysharp.Internals.Flow.WaitUntil(() => window.Visible, 2000), "A debug command must redisplay a hidden main window.");
#if WINDOWS
			Assert.That(window.Handle, Is.EqualTo(handle));
#else
			Assert.That(EtoExtensions.GetHandle(window), Is.EqualTo(handle));
#endif
			window.Hide();
			window.Dispose();
			window.SetPauseState(false);
			window.SetSuspendState(false);
			Assert.IsFalse(window.EnsureDebugUi());
		});
	}

	[Test, Category("Gui"), NonParallelizable]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void OwnWindowFromPoint()
	{
		SkipIfUiInitializationBlocked("Window point queries require a live GUI application.");
		Assert.IsTrue(TestScript("gui-window-from-point", false));
	}

	[Test, Category("Gui")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void InputBoxPosition()
	{
		SkipIfUiInitializationBlocked("InputBox positioning requires a usable UI toolkit.");
		if (Script.IsHeadless)
			Assert.Ignore("InputBox positioning requires a desktop session.");
#if LINUX
		if (Keysharp.Internals.Platform.Desktop.IsWaylandSession)
		{
			var desktop = s.LinuxServices.Desktop;
			if (!desktop.ProviderSupportsWindowList() || !desktop.ProviderSupportsWindowMove())
				Assert.Ignore("Wayland InputBox positioning requires window listing and movement through keysharp-desktop.");
			if (!desktop.OpenSession(LinuxPermissionScope.WindowMonitoring | LinuxPermissionScope.WindowControl))
				Assert.Ignore("Wayland InputBox positioning requires existing window monitoring and control permissions.");
		}
#endif
		Assert.IsTrue(TestScript("gui-inputbox-position", false));
	}

	[Test, Category("Gui")]
	public void DisplaySelection()
	{
		DisplayInfo[] displays =
		[
			new("primary", new ScreenRect(0, 0, 1920, 1080), new ScreenRect(0, 0, 1920, 1040), 1.0, true),
			new("left", new ScreenRect(-2560, 0, 2560, 1440), new ScreenRect(-2560, 0, 2560, 1400), 1.5, false),
			new("above", new ScreenRect(0, -1200, 1600, 1200), new ScreenRect(0, -1200, 1600, 1160), 2.0, false)
		];

		Assert.IsTrue(DisplayTopology.TryFind(displays, new ScreenRect(-300, 100, 400, 300), out var spanning));
		Assert.That(spanning.Name, Is.EqualTo("left"), "largest visible intersection should own a spanning overlay");

		Assert.IsTrue(DisplayTopology.TryFind(displays, new ScreenRect(100, -100, 0, 0), out var point));
		Assert.That(point.Name, Is.EqualTo("above"), "zero-size point lookup should honor negative monitor origins");

		Assert.IsTrue(DisplayTopology.TryFind(displays, new ScreenRect(4000, 100, 20, 20), out var nearest));
		Assert.That(nearest.Name, Is.EqualTo("primary"), "off-desktop placement should use the nearest display deterministically");

		DisplayInfo[] unequalDisplays =
		[
			new("large", new ScreenRect(0, 0, 4000, 1000), new ScreenRect(0, 0, 4000, 1000), 1, true),
			new("small", new ScreenRect(4200, 0, 100, 1000), new ScreenRect(4200, 0, 100, 1000), 1, false)
		];
		Assert.IsTrue(DisplayTopology.TryFind(unequalDisplays, new ScreenRect(4050, 500, 0, 0), out var edgeNearest));
		Assert.That(edgeNearest.Name, Is.EqualTo("large"), "nearest lookup must compare display edges, not centres");
	}

	[Test, Category("Gui")]
	public void ExtremeDisplayInput()
	{
		DisplayInfo[] displays =
		[
			new("left", new ScreenRect(int.MinValue, -10, 100, 20), new ScreenRect(int.MinValue, -10, 100, 20), 1, false),
			new("right", new ScreenRect(int.MaxValue - 99, -10, 100, 20), new ScreenRect(int.MaxValue - 99, -10, 100, 20), 1, true)
		];

		Assert.IsTrue(DisplayTopology.TryFind(displays, new ScreenRect(int.MinValue, 0, int.MaxValue, 1), out var selected));
		Assert.That(selected.Name, Is.EqualTo("left"));
		Assert.That(new ScreenRect(int.MaxValue, 0, 1, 1).Right, Is.EqualTo((long)int.MaxValue + 1));
	}

	[Test, Category("Gui")]
	public void WindowsCaptureScale()
	{
		// PMv2 Windows exposes both monitors in physical desktop pixels. A 1920-wide 100% display followed
		// by a 2560-wide 150% display is therefore one 4480-pixel-wide capture; UI scale is not applied here.
		var desktop = new ScreenRect(0, 0, 4480, 1440);
		var pixels = new PixelSize(4480, 1440);

		Assert.That(desktop.PixelToScreen(new Point(2920, 700), pixels), Is.EqualTo(new Point(2920, 700)));
		Assert.That(desktop.ScreenToPixel(2920, 700, pixels), Is.EqualTo(new Point(2920, 700)));
	}

	[Test, Category("Gui")]
	public void DenseCaptureScale()
	{
		var twice = new ScreenRect(10, 20, 2, 1);
		var fractional = new ScreenRect(10, 20, 2, 2);
		var fiveForFour = new ScreenRect(10, 20, 4, 1);
		var fractionalSeam = new ScreenRect(0, 0, 6, 1);
		var roundedCanvasSeam = new ScreenRect(0, 0, 5, 1);
		// A 1920-point non-Retina display beside a 1440-point Retina display is flattened to a
		// 6720-pixel 2x canvas. X=4840 is 500 logical points into the second display.
		var mixedMacDesktop = new ScreenRect(0, 0, 3360, 1080);

		Assert.That(twice.PixelToScreen(new Point(3, 1), new PixelSize(4, 2)), Is.EqualTo(new Point(11, 20)));
		Assert.That(fractional.PixelToScreen(new Point(1, 1), new PixelSize(3, 3)), Is.EqualTo(new Point(11, 21)));
		Assert.That(fractional.PixelToScreen(new Point(2, 2), new PixelSize(3, 3)), Is.EqualTo(new Point(11, 21)));
		Assert.That(fractional.PixelToScreen(
			fractional.ScreenToPixel(11, 21, new PixelSize(3, 3)), new PixelSize(3, 3)), Is.EqualTo(new Point(11, 21)));
		Assert.That(fiveForFour.PixelToScreen(
			fiveForFour.ScreenToPixel(13, 20, new PixelSize(5, 1)), new PixelSize(5, 1)), Is.EqualTo(new Point(13, 20)));
		Assert.That(fractionalSeam.PixelToScreen(new Point(4, 0), new PixelSize(9, 1)), Is.EqualTo(new Point(3, 0)));
		Assert.That(roundedCanvasSeam.PixelToScreen(new Point(4, 0), new PixelSize(8, 1)), Is.EqualTo(new Point(2, 0)));
		Assert.That(roundedCanvasSeam.PixelToScreen(new Point(5, 0), new PixelSize(8, 1)), Is.EqualTo(new Point(3, 0)));
		Assert.That(mixedMacDesktop.PixelToScreen(
			new Point(4840, 600), new PixelSize(6720, 2160)), Is.EqualTo(new Point(2420, 300)));
	}

	[Test, Category("Gui")]
	public void HiddenOverlaySetImage()
	{
		using var image = KeysharpImage.Create(null, 20, 12, "0xFF204060") as KeysharpImage;
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(1L, 2L, 20L, 12L);

		try
		{
			_ = overlay.SetImage(image, 31L, 42L, 30L, 18L);

			Assert.That(overlay.X, Is.EqualTo(31L));
			Assert.That(overlay.Y, Is.EqualTo(42L));
			Assert.That(overlay.Width, Is.EqualTo(30L));
			Assert.That(overlay.Height, Is.EqualTo(18L));
			Assert.That(overlay.IsVisible, Is.False);
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

	[Test, Category("Gui")]
	public void OverlayRedraw()
	{
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(1L, 2L, 10L, 10L);

		try
		{
			var callback = new KeysharpFunc((Func<object, object>)(target =>
			{
				_ = ((Ks.KeysharpImage)target).Clear("0xFF204060");
				return 0L;
			}));
			_ = overlay.Redraw(callback, 31L, 42L, 30L, 18L);

			Assert.That(overlay.X, Is.EqualTo(31L));
			Assert.That(overlay.Y, Is.EqualTo(42L));
			Assert.That(overlay.Width, Is.EqualTo(30L));
			Assert.That(overlay.Height, Is.EqualTo(18L));
			Assert.That(overlay.IsVisible, Is.False);
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

	[Test, Category("Gui")]
	public void OverlayRedrawPreservesAutoSize()
	{
		using var small = KeysharpImage.Create(null, 10L, 6L, "0xFF204060") as KeysharpImage;
		using var large = KeysharpImage.Create(null, 20L, 12L, "0xFF406080") as KeysharpImage;
		var overlay = Ks.KeysharpOverlay.FromImage(null, small) as Ks.KeysharpOverlay;
		Assert.That(overlay, Is.Not.Null);
		var callback = new KeysharpFunc((Func<object, object>)(target =>
		{
			_ = ((Ks.KeysharpImage)target).Clear("0xFF204060");
			return 0L;
		}));

		try
		{
			_ = overlay.Redraw(callback);
			Assert.That(overlay.Width, Is.EqualTo(10L));
			Assert.That(overlay.Height, Is.EqualTo(6L));

			_ = overlay.SetImage(large);
			Assert.That(overlay.Width, Is.EqualTo(20L), "an auto width must follow the next source image");
			Assert.That(overlay.Height, Is.EqualTo(12L), "an auto height must follow the next source image");

			var surface = overlay.SurfaceForTests;
			var error = Assert.Throws<KeysharpException>(() => overlay.Redraw(callback, null, null, -1L));
			Assert.IsInstanceOf<ValueError>(error.UserError);
			Assert.That(overlay.SurfaceForTests, Is.SameAs(surface), "invalid geometry must not replace the canvas");
			Assert.That(overlay.Width, Is.EqualTo(20L));
			Assert.That(overlay.Height, Is.EqualTo(12L));
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

	[Test, Category("Gui")]
	public void OverlayImageSize()
	{
		using var image = KeysharpImage.Create(null, 20, 12, "0xFF204060", 2.0) as KeysharpImage;
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New();

		try
		{
			_ = overlay.SetImage(image, 1L, 2L);
			Assert.That(overlay.Width, Is.EqualTo(40L));
			Assert.That(overlay.Height, Is.EqualTo(24L));
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

	/// <summary>
	/// One Overlay event's handlers run as one chain, as a Gui event's do: a non-empty return (0 included) or an
	/// uncaught error stops the rest, while "" or no return passes the event on.
	/// </summary>
	[Test, Category("Gui")]
	public void OverlayEventChainStopsOnNonEmptyReturn()
	{
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(1L, 2L, 10L, 10L);
		var throws = new object();

		try
		{
			foreach (var (firstReturns, secondRuns) in new (object, bool)[] { ("", true), (null, true), (0L, false), ("abc", false), (throws, false) })
			{
				var what = ReferenceEquals(firstReturns, throws) ? "an error" : firstReturns == null ? "no return" : $"a return of '{firstReturns}'";
				var order = new List<string>();
				var first = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) =>
				{
					order.Add("first");
					return ReferenceEquals(firstReturns, throws) ? throw new Keysharp.Builtins.Error("handler failed") : firstReturns;
				}));
				var second = new KeysharpFunc((Func<object, object, object, object>)((_, x, y) => { order.Add($"second {x},{y}"); return ""; }));
				_ = overlay.OnEvent("Click", first);
				_ = overlay.OnEvent("Click", second);
				overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.Click, 3, 4));
				Keysharp.Internals.Flow.TryDoEvents(Script.TheScript.EventScheduler, propagateExit: false, pumpUi: false);
				Assert.That(order, Is.EqualTo(secondRuns ? new[] { "first", "second 3,4" } : ["first"]).AsCollection, $"Click after {what}");
				_ = overlay.OnEvent("Click", first, 0L);
				_ = overlay.OnEvent("Click", second, 0L);
			}
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

	/// <summary>
	/// MouseMove events raised while one is still queued collapse into it, and it reports the latest position;
	/// a move after it ran is queued again.
	/// </summary>
	[Test, Category("Gui"), Category("Internal"), Category("Curated")]
	public void OverlayMouseMoveCoalesces()
	{
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(1L, 2L, 10L, 10L);
		var moves = new List<string>();
		var threads = s.Threads;
		var allowInterruption = threads.allowInterruption;
		var handler = new KeysharpFunc((Func<object, object, object, object>)((_, x, y) => { moves.Add($"{x},{y}"); return ""; }));

		static void Pump() => Keysharp.Internals.Flow.TryDoEvents(Script.TheScript.EventScheduler, propagateExit: false, pumpUi: false);

		try
		{
			_ = overlay.OnEvent("MouseMove", handler);
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 1, 1));
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 2, 2));
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 3, 4));
			Pump();
			Assert.That(moves, Is.EqualTo(["3,4"]).AsCollection);

			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 5, 6));
			Pump();
			Assert.That(moves, Is.EqualTo(["3,4", "5,6"]).AsCollection);

			moves.Clear();
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 7, 8));
			_ = overlay.Destroy();
			_ = overlay.OnEvent("MouseMove", handler);
			Pump();
			Assert.IsEmpty(moves, "Destroy cancels queued moves before new handlers are registered");

			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 9, 10));
			_ = overlay.Destroy();
			_ = overlay.OnEvent("MouseMove", handler);
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 11, 12));
			Pump();
			Assert.That(moves, Is.EqualTo(["11,12"]).AsCollection);

			moves.Clear();
			_ = overlay.OnEvent("Click", handler);
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 13, 14));
			_ = overlay.OnEvent("MouseMove", handler, 0L);
			_ = overlay.OnEvent("MouseMove", handler);
			Pump();
			Assert.IsEmpty(moves, "Removing the last move handler cancels queued moves");

			threads.allowInterruption = false;
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 15, 16));
			Pump();
			Assert.IsEmpty(moves);
			Assert.IsTrue(s.EventScheduler.HasBlockedQueuedWork);
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 17, 18));
			Pump();
			Assert.IsEmpty(moves);
			threads.allowInterruption = allowInterruption;
			Pump();
			Assert.That(moves, Is.EqualTo(["17,18"]).AsCollection);

			moves.Clear();
			_ = overlay.OnEvent("MouseMove", handler, 0L);
			Task.Run(() =>
			{
				var context = SynchronizationContext.Current;
				var scheduler = s.ThreadScheduler;

				try
				{
					SynchronizationContext.SetSynchronizationContext(scheduler.DispatchContext);
					_ = overlay.OnEvent("MouseMove", handler);
					SynchronizationContext.SetSynchronizationContext(null);
					overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 19, 20));
				}
				finally
				{
					scheduler.DisposeWorker();
					SynchronizationContext.SetSynchronizationContext(context);
				}
			}).GetAwaiter().GetResult();
			_ = overlay.OnEvent("MouseMove", handler);
			Pump();
			Assert.IsEmpty(moves, "Owner teardown cancels queued moves while another event remains registered");
			overlay.HandlePointerEvent(new OverlayPointerEvent(OverlayPointerKind.MouseMove, 21, 22));
			Pump();
			Assert.That(moves, Is.EqualTo(["21,22"]).AsCollection);
		}
		finally
		{
			threads.allowInterruption = allowInterruption;
			_ = overlay.Destroy();
		}
	}

	// Script-visible canvas behaviour: what Canvas is, what it refuses, and that Copy escapes the refusals; then
	// the shown surfaces built on it (Overlay, Highlight, ToolTip) across Hide, Show and Destroy.
	[Test, Category("Gui"), Category("Curated"), NonParallelizable]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void OverlayCanvas()
	{
		if (Script.IsHeadless)
			Assert.Ignore("Overlay surfaces need an initialized graphics backend.");

		Assert.IsTrue(TestScript("overlay-canvas", false));
	}

#if LINUX
	[Test, Category("Gui"), Category("Curated")]
	public void PictureBeforeShow()
	{
		SkipIfUiInitializationBlocked("Pictures need a GTK backend.");
		Assert.IsTrue(TestScript("gui-picture", false));
	}

	[TestCase(true), TestCase(false), Category("Gui")]
	public void WaylandSurfaceOrigin(bool decorated)
	{
		SkipIfUiInitializationBlocked("Surface coordinates require a GTK window.");
		s.InvokeOnUIThread(() =>
		{
			var frame = new Rectangle(-240, 180, 300, 200);
			var info = new WaylandWindowInfo(1, frameGeometry: frame);
			var reported = new WaylandWindowInfo(1,
				frameGeometry: frame, surfaceGeometry: new Rectangle(-252, 168, 324, 224));
			Assert.IsTrue(WaylandOwnToplevels.TryGetSurfaceOrigin(null, reported, out var origin));
			Assert.AreEqual(new Point(-252, 168), origin);
			Assert.IsFalse(WaylandOwnToplevels.TryGetSurfaceOrigin(null, info, out _));
			using var form = new Eto.Forms.Form
			{
				Content = new PixelLayout(), ClientSize = new Size(300, 200),
				WindowStyle = decorated ? WindowStyle.Default : WindowStyle.None
			};
			var native = (Gtk.Window)form.ToNative();
			// An empty title bar leaves the content origin at the frame's top-left.
			if (decorated)
				native.Titlebar = new Gtk.Box(Gtk.Orientation.Horizontal, 0);
			Assert.IsFalse(WaylandOwnToplevels.TryGetSurfaceOrigin(form, info, out _));
			form.Show();
			Application.Instance.RunIteration();
			Assert.IsTrue(native.IsMapped);

			if (!GLib.GType.FromName("GdkWaylandWindow").IsInstance(native.Window.Handle))
			{
				Assert.IsFalse(WaylandOwnToplevels.TryGetSurfaceOrigin(form, info, out _));
				return;
			}

			Assert.IsTrue(WaylandOwnToplevels.TryGetSurfaceOrigin(form, info, out origin));
			var content = form.Content.PointToScreen(Point.Empty);
			Assert.AreEqual(new Point(frame.X - (int)content.X, frame.Y - (int)content.Y), origin);
			Assert.IsFalse(System.Threading.Tasks.Task.Run(() =>
				WaylandOwnToplevels.TryGetSurfaceOrigin(form, info, out _)).GetAwaiter().GetResult());
			native.Gravity = Gdk.Gravity.Center;
			Assert.IsFalse(WaylandOwnToplevels.TryGetSurfaceOrigin(form, info, out _));
			native.Gravity = Gdk.Gravity.NorthWest;
			form.Hide();
			Assert.IsFalse(WaylandOwnToplevels.TryGetSurfaceOrigin(form, info, out _));
		});
	}

	// GTK unmap invalidates bindings even when hiding bypasses Gui.Hide.
	[Test, Category("Gui")]
	public void WaylandOwnToplevelFollowsWindowLifecycle()
	{
		SkipIfUiInitializationBlocked("The lifecycle comes from a GTK window.");
		s.InvokeOnUIThread(() =>
		{
			var states = (IDictionary)OwnToplevelsField("states");
			var claimedIds = (HashSet<string>)OwnToplevelsField("claimedIds");
			var form = new Eto.Forms.Form { Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			var handle = EtoExtensions.GetHandle(form);
			var state = TrackOwnToplevel(form, handle);

			void Bind()
			{
				SetOwnToplevelField(state, "CompositorHandle", (nint)42);
				SetOwnToplevelField(state, "AppliedTo", (nint)42);
				SetOwnToplevelField(state, "CompositorId", "lifecycle");
				_ = claimedIds.Add("lifecycle");
			}

			try
			{
				Assert.IsTrue(states.Contains(handle));
				Assert.IsFalse(OwnToplevelField<bool>(state, "Mapped"));
				form.Show();
				Application.Instance.RunIteration();
				Assert.IsTrue(OwnToplevelField<bool>(state, "Mapped"));
				var generation = OwnToplevelField<int>(state, "MapGeneration");
				Bind();
				form.Visible = false;
				Assert.IsFalse(OwnToplevelField<bool>(state, "Mapped"));
				Assert.AreEqual((nint)0, OwnToplevelField<nint>(state, "CompositorHandle"));
				Assert.AreEqual((nint)0, OwnToplevelField<nint>(state, "AppliedTo"));
				Assert.IsFalse(claimedIds.Contains("lifecycle"));
				form.Show();
				Application.Instance.RunIteration();
				Assert.AreEqual(generation + 1, OwnToplevelField<int>(state, "MapGeneration"));
				Bind();
			}
			finally
			{
				form.Dispose();
			}

			Assert.IsTrue(OwnToplevelField<bool>(state, "Retired"));
			Assert.IsFalse(states.Contains(handle));
			Assert.IsFalse(claimedIds.Contains("lifecycle"));
		});
	}

	[Test, Category("Gui"), Category("Internal")]
	public void WaylandOwnEventsPreserveIdentityThroughCloseAndRemap()
	{
		SkipIfUiInitializationBlocked("Own-window lifecycle tracking requires GTK.");
		s.InvokeOnUIThread(() =>
		{
			using var first = new Eto.Forms.Form { Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			using var second = new Eto.Forms.Form { Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			var firstHandle = EtoExtensions.GetHandle(first);
			var secondHandle = EtoExtensions.GetHandle(second);
			var firstState = TrackOwnToplevel(first, firstHandle);
			var secondState = TrackOwnToplevel(second, secondHandle);
			var claim = typeof(WaylandOwnToplevels).GetMethod("Claim", BindingFlags.NonPublic | BindingFlags.Static);
			var unmap = typeof(WaylandOwnToplevels).GetMethod("OnUnmapped", BindingFlags.NonPublic | BindingFlags.Static);
			WaylandWindowInfo Bind(object state, string id, ulong serviceHandle)
			{
				SetOwnToplevelField(state, "Mapped", true);
				SetOwnToplevelField(state, "MapGeneration", 1);
				var window = new WaylandWindowInfo(42, id, pid: Environment.ProcessId,
					frameGeometry: new Rectangle(10, 20, 200, 100), serviceHandle: serviceHandle);
				Assert.AreSame(window, claim.Invoke(null, [state, 1, window]));
				return window;
			}

			var original = Bind(firstState, "event-first-map", 4200);
			var source = new ListingBackend(false);
			using var adapter = new WaylandWindowEventBackend(s, source);
			using var entered = new ManualResetEventSlim();
			using var release = new ManualResetEventSlim();
			using var delivered = new ManualResetEventSlim();
			var events = new ConcurrentQueue<WindowEventRaw>();
			adapter.Sink = raw =>
			{
				events.Enqueue(raw);
				if (raw.Type == WindowEventType.TitleChange && raw.Hwnd == firstHandle)
				{
					entered.Set();
					release.Wait(2000);
				}
				else delivered.Set();
			};
			adapter.Start(WindowEventMask.TitleChange | WindowEventMask.Close);
			try
			{
				source.EventSink(new(WaylandWindowEventKind.TitleChanged, 42));
				Assert.IsTrue(entered.Wait(2000));
				unmap.Invoke(null, [firstState]);
				Assert.AreEqual((nint)0, OwnToplevelField<nint>(firstState, "CompositorHandle"));
				source.EventSink(new(WaylandWindowEventKind.Closed, 42));
				WaylandOwnToplevels.RetireEventAlias(original);
				var remapped = Bind(secondState, "event-second-map", 4201);
				WaylandOwnToplevels.RetireEventAlias(original);
				Assert.AreEqual(secondHandle, WaylandOwnToplevels.ResolveEventHandle(42));
				release.Set();
				Assert.IsTrue(delivered.Wait(2000));
				Assert.AreEqual(new[] { firstHandle, firstHandle }, events.Select(item => item.Hwnd).ToArray());
				Assert.IsTrue(events.Last().DestroyConfirmed);

				adapter.Stop(WindowEventMask.Close);
				delivered.Reset();
				source.EventSink(new(WaylandWindowEventKind.Closed, 42));
				WaylandOwnToplevels.RetireEventAlias(remapped);
				source.EventSink(new(WaylandWindowEventKind.TitleChanged, 99));
				Assert.IsTrue(delivered.Wait(2000));
				Assert.AreEqual(3, events.Count, "a masked close must still retire the alias");
				Assert.AreEqual((nint)99, events.Last().Hwnd);
				Assert.AreEqual((nint)42, WaylandOwnToplevels.ResolveEventHandle(42));
				Bind(secondState, "event-after-close", 4202);
				WaylandOwnToplevels.Reset();
				Assert.AreEqual((nint)42, WaylandOwnToplevels.ResolveEventHandle(42));
			}
			finally { release.Set(); }
		});
	}

	// An explicit query can retry a listed miss before the background retry delay ends.
	[Test, Category("Gui")]
	public void WaylandCorrelationFailsOnlyOnAListWithoutTheWindow()
	{
		SkipIfUiInitializationBlocked("Correlation needs a GTK window.");
		s.InvokeOnUIThread(() =>
		{
			var form = new Eto.Forms.Form { Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			var correlate = typeof(WaylandOwnToplevels).GetMethod("Correlate", BindingFlags.NonPublic | BindingFlags.Static);
			var correlateNow = typeof(WaylandOwnToplevels).GetMethod("CorrelateCore", BindingFlags.NonPublic | BindingFlags.Static);

			try
			{
				var state = TrackOwnToplevel(form, EtoExtensions.GetHandle(form));
				SetOwnToplevelField(state, "Mapped", true);
				SetOwnToplevelField(state, "MapGeneration", 1);
				Assert.IsNull(correlate.Invoke(null, [new ListingBackend(false), state]));
				Assert.IsFalse(OwnToplevelField<bool>(state, "CorrelationFailed"));
				Assert.IsNull(correlate.Invoke(null, [new ListingBackend(true), state]));
				Assert.IsTrue(OwnToplevelField<bool>(state, "CorrelationFailed"));
				SetOwnToplevelField(state, "RetryCorrelationAt", Environment.TickCount64 + 60_000);
				var published = new WaylandWindowInfo(42, "correlation-recovered", "own toplevel",
					pid: Environment.ProcessId, frameGeometry: new Rectangle(10, 20, 200, 100));
				var recovered = new ListingBackend(true) { Windows = [published] };
				Assert.IsNull(correlate.Invoke(null, [recovered, state]));
				Assert.AreEqual(0, recovered.ListCalls);
				Assert.AreSame(published, correlateNow.Invoke(null, [recovered, state, true]));
				Assert.IsFalse(OwnToplevelField<bool>(state, "CorrelationFailed"));
				Assert.AreEqual((nint)42, OwnToplevelField<nint>(state, "CompositorHandle"));
			}
			finally
			{
				form.Dispose();
			}
		});
	}

	[Test, Category("Gui")]
	public void WaylandCorrelationWaitsForFirstBuffer()
	{
		SkipIfUiInitializationBlocked("Correlation needs a GTK window.");
		s.InvokeOnUIThread(() =>
		{
			using var form = new Eto.Forms.Form { Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			var handle = EtoExtensions.GetHandle(form);
			var state = TrackOwnToplevel(form, handle);
			SetOwnToplevelField(state, "Mapped", true);
			SetOwnToplevelField(state, "MapGeneration", 1);
			var backend = new ListingBackend(true)
			{
				WindowsOnList = count =>
				{
					var appIds = (IDictionary)OwnToplevelsField("correlationAppIds");
					return [new WaylandWindowInfo(42, "first-buffer", "own toplevel",
						appId: (string)appIds[handle], pid: Environment.ProcessId,
						frameGeometry: count < 3 ? Rectangle.Empty : new Rectangle(10, 20, 200, 100))];
				}
			};
			var correlate = typeof(WaylandOwnToplevels).GetMethod("CorrelateCore", BindingFlags.NonPublic | BindingFlags.Static);
			var window = (WaylandWindowInfo)correlate.Invoke(null, [backend, state, true]);
			Assert.IsNotNull(window);
			Assert.AreEqual(new Rectangle(10, 20, 200, 100), window.FrameGeometry);
			Assert.GreaterOrEqual(backend.ListCalls, 3);
		});
	}

	[Test, Category("Gui"), Category("Internal")]
	public void WaylandEnumerationBoundsCorrelationRetries()
	{
		SkipIfUiInitializationBlocked("Correlation needs a GTK window.");
		if (!WaylandOwnToplevels.IsSupported)
			Assert.Ignore("Own-window correlation requires a Wayland backend.");

		s.InvokeOnUIThread(() =>
		{
			using var first = new Eto.Forms.Form { Title = "own toplevel", Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			using var second = new Eto.Forms.Form { Title = "second toplevel", Content = new PixelLayout(), ClientSize = new Size(200, 100) };
			var firstHandle = EtoExtensions.GetHandle(first);
			var secondHandle = EtoExtensions.GetHandle(second);
			var firstState = TrackOwnToplevel(first, firstHandle);
			var secondState = TrackOwnToplevel(second, secondHandle);
			first.Show();
			second.Show();
			Application.Instance.RunIteration();
			var readable = false;
			var frame = new Rectangle(10, 20, 200, 100);
			var backend = new ListingBackend(true)
			{
				WindowsOnList = _ =>
				{
					var appIds = (IDictionary)OwnToplevelsField("correlationAppIds");
					WaylandWindowInfo Own(nint handle, nint formHandle, string title) => new(handle, $"retry-{handle}", title,
						appId: appIds[formHandle] as string ?? "keysharp", pid: 0,
						frameGeometry: readable ? frame : Rectangle.Empty,
						knownFields: WaylandWindowFields.CompositorId | WaylandWindowFields.Title | WaylandWindowFields.AppId
							| (readable ? WaylandWindowFields.Frame : WaylandWindowFields.None));
					return [Own(42, firstHandle, "own toplevel"), Own(43, secondHandle, "second toplevel")];
				}
			};
			var resolve = typeof(WaylandOwnToplevels).GetMethod("ResolveFormHandle", BindingFlags.NonPublic | BindingFlags.Static);
			nint Resolve(WaylandWindowInfo window, HashSet<nint> attempted) => (nint)resolve.Invoke(null, [backend, window, attempted]);
			var batch = new HashSet<nint>();
			Assert.AreEqual((nint)0, Resolve(new(99, "unreadable-foreign", pid: 0,
				knownFields: WaylandWindowFields.CompositorId), batch));
			Assert.AreEqual(0, backend.ListCalls);
			Assert.AreEqual((nint)0, Resolve(new(100, "foreign-first", pid: 0, frameGeometry: frame), batch));
			Assert.IsTrue(batch.SetEquals([firstHandle, secondHandle]));
			var calls = backend.ListCalls;
			Assert.Greater(calls, 0);
			foreach (var handle in new nint[] { 101, 102, 103 })
				Assert.AreEqual((nint)0, Resolve(new(handle, $"foreign-{handle}", pid: 0, frameGeometry: frame), batch));
			Assert.AreEqual(calls, backend.ListCalls, "a listed batch must attempt each own form only once");
			foreach (var state in new[] { firstState, secondState })
			{
				Assert.IsTrue(OwnToplevelField<bool>(state, "CorrelationFailed"));
				Assert.AreEqual((nint)0, OwnToplevelField<nint>(state, "CompositorHandle"));
				SetOwnToplevelField(state, "RetryCorrelationAt", Environment.TickCount64 + 60_000);
			}
			Assert.AreEqual((nint)0, Resolve(new(104, "foreign-next-batch", pid: 0, frameGeometry: frame), []));
			Assert.AreEqual(calls, backend.ListCalls, "a new batch must respect correlation backoff");
			readable = true;
			SetOwnToplevelField(firstState, "RetryCorrelationAt", 0L);
			Assert.AreEqual(firstHandle, Resolve(new(42, "retry-42", pid: 0, frameGeometry: frame), []));
			Assert.IsFalse(OwnToplevelField<bool>(firstState, "CorrelationFailed"));
			calls = backend.ListCalls;
			Assert.AreEqual(firstHandle, Resolve(new(42, "retry-42", pid: 0), batch));
			Assert.AreEqual(calls, backend.ListCalls, "cached bindings must survive a consumed batch");
		});
	}

	private static object OwnToplevelsField(string name)
		=> typeof(WaylandOwnToplevels).GetField(name, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

	private static object TrackOwnToplevel(Eto.Forms.Form form, nint handle)
		=> typeof(WaylandOwnToplevels).GetMethod("Track", BindingFlags.NonPublic | BindingFlags.Static)
			.Invoke(null, [form, handle, "own toplevel", 200, 100]);

	private static T OwnToplevelField<T>(object state, string name)
		=> (T)state.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(state);

	private static void SetOwnToplevelField(object state, string name, object value)
		=> state.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(state, value);

	// A controllable window list and event source for compositor contracts.
	private sealed class ListingBackend(bool lists) : IWaylandBackend, IDisposable
	{
		public string BackendKey => "test";
		public string Name => "test";
		internal IReadOnlyList<WaylandWindowInfo> Windows { get; init; } = [];
		internal Func<int, IReadOnlyList<WaylandWindowInfo>> WindowsOnList { get; init; }
		internal int ListCalls { get; private set; }
		internal Action<WaylandWindowEvent> EventSink;
		public bool SupportsWindowEvents => true;
		public IDisposable SubscribeWindowEvents(Action<WaylandWindowEvent> sink)
		{
			EventSink = sink;
			return this;
		}
		public void Dispose() => EventSink = null;

		public bool TryGetCursorPos(out int x, out int y)
		{
			x = y = 0;
			return false;
		}

		public bool TryListWindows(bool includeHidden, out IReadOnlyList<WaylandWindowInfo> windows)
		{
			ListCalls++;
			windows = WindowsOnList?.Invoke(ListCalls) ?? Windows;
			return lists;
		}
	}

#endif

	// The canvas is the backing's presentable memory (on Windows the DIB the compositor reads), so no
	// operation may swap or free that bitmap out from under it.
	[Test, Category("Gui"), Category("Curated")]
	public void SurfaceCanvasOwnership()
	{
		using var surface = OverlaySurface.Plain(new PixelSize(8, 4));
		var canvas = surface.Image;
		var bitmap = surface.Bitmap;

		var before = canvas.PrepareForPixelAccess();
		_ = canvas.Clear();
		Assert.That(canvas.PrepareForPixelAccess(), Is.SameAs(before), "Clear must overwrite the surface, not replace it");
		_ = canvas.Clear("0xFF204060");
		Assert.That(canvas.PrepareForPixelAccess(), Is.SameAs(before), "clearing to a colour must not replace it either");

		_ = canvas.PrepareForRead();
		Assert.That(canvas.PrepareForPixelAccess(), Is.SameAs(bitmap), "materializing must not dispose or replace a borrowed base");

		// The live surface owns the canvas, so neither direct nor runtime disposal may release it.
		((IDisposable)canvas).Dispose();
		Keysharp.Internals.Scripting.DestructorPump.RunDestructor(canvas);
		Assert.That(canvas.HasFinalizer, Is.True);
		Assert.That(bitmap.Width, Is.EqualTo(8), "the borrowed bitmap must outlive the image that drew into it");
		Assert.That(bitmap.Height, Is.EqualTo(4));
		surface.Dispose();
		Assert.That(canvas.HasFinalizer, Is.False);
	}

	// Damage decides how much of a frame is transferred, so under-reporting is a stale pixel on screen.
	[Test, Category("Gui"), Category("Curated")]
	public void SurfaceDamage()
	{
		using var surface = OverlaySurface.Plain(new PixelSize(200, 100));
		var canvas = surface.Image;

		// A never-presented surface is entirely unpresented; starting at None is what let Redraw's
		// replacement transfer only the drawn part and leave the previous surface's pixels showing.
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.All), "a never-presented surface is fully damaged");
		surface.Damage.Reset();   // stand in for a successful present

		_ = canvas.FillRect(10L, 10L, 20L, 20L, "0xFF0000");
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.Region));
		var one = surface.Damage.Union();
		Assert.IsTrue(one.X <= 10 && one.Y <= 10 && one.Right >= 30 && one.Bottom >= 30,
					  $"rounded outward: damage {one.X},{one.Y} {one.Width}x{one.Height} must cover the fill");

		_ = canvas.FillRect(100L, 50L, 20L, 20L, "0x00FF00");
		var both = surface.Damage.Union();
		Assert.IsTrue(both.X <= 10 && both.Y <= 10 && both.Right >= 120 && both.Bottom >= 70,
					  $"a disjoint draw widens the region: got {both.X},{both.Y} {both.Width}x{both.Height}");

		for (var i = 0; i < 64; i++)
			_ = canvas.FillRect((long)i, (long)i, 4L, 4L, "0x0000FF");

		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.Region), "many draws stay one region");

		_ = canvas.Clear();
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.All), "the first clear establishes the background");
		surface.Damage.Reset();
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.None));

		_ = canvas.FillRect(10L, 10L, 20L, 20L, "Red");
		surface.Damage.Reset();
		_ = canvas.SetPixel(150L, 75L, "Blue");
		surface.Damage.Reset();
		_ = canvas.Clear();
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.Region));
		var erased = surface.Damage.Union();
		Assert.IsTrue(erased.X <= 10 && erased.Y <= 10 && erased.Right >= 151 && erased.Bottom >= 76,
			"Clear must include content from every present since the previous clear");
		Assert.IsTrue(erased.Width < 200 && erased.Height < 100);
		Assert.That(canvas.GetPixel(20L, 20L), Is.Zero);
		Assert.That(canvas.GetPixel(150L, 75L), Is.Zero);
		_ = canvas.FillRect(175L, 80L, 10L, 10L, "Red");
		Assert.IsTrue(surface.Damage.Union().Right >= 185, "new content joins the erased region");
		_ = canvas.Clear();
		surface.Damage.Reset();
		_ = canvas.Clear();
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.None), "clearing an unchanged background does no work");

		_ = canvas.Clear("Blue");
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.All), "changing background affects every pixel");
		surface.Damage.Reset();
		_ = canvas.ToClr();
		_ = canvas.Clear("Blue");
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.All), "an exposed bitmap can be modified outside drawing bounds");
	}

	[Test, Category("Gui"), Category("Curated")]
	public void VectorSurfaceDamage()
	{
		using var surface = OverlaySurface.Plain(new PixelSize(200, 100));
		var canvas = surface.Image;
		var transform = new KeysharpObject();
		transform.DefinePropInternal("OffsetX", new OwnPropsDesc(30L));
		transform.DefinePropInternal("SkewX", new OwnPropsDesc(0.5));
		canvas.Transform = transform;

		var path = new Ks.KeysharpImage.KeysharpPath();
		_ = path.AddRect(10L, 10L, 20L, 10L);
		surface.Damage.Reset();
		_ = canvas.FillPath(path, "Red");

		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.Region));
		var bounds = surface.Damage.Union();
		Assert.IsTrue(bounds.X <= 45 && bounds.Y <= 10 && bounds.Right >= 70 && bounds.Bottom >= 20,
			$"damage {bounds.X},{bounds.Y} {bounds.Width}x{bounds.Height} must cover the transformed path");
		Assert.IsTrue(bounds.Width < 200 && bounds.Height < 100);

		var empty = new Ks.KeysharpImage.KeysharpPath();
		_ = canvas.Clip(empty);
		surface.Damage.Reset();
		_ = canvas.FillPath(path, "Blue");
		Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.None), "an empty clip cannot damage the surface");
	}

	// Redraw builds a replacement surface and draws only part of it. If that surface were handed to a
	// backing carrying only the damage the callback produced, a dirty-rect present would top up the old
	// frame instead of replacing it, and everything the callback did not draw would keep showing the
	// previous content — a moving shape would leave a trail. The replacement must be fully damaged.
	[Test, Category("Gui"), Category("Curated")]
	public void RedrawFullDamage()
	{
		if (Script.IsHeadless)
			Assert.Ignore("Overlay surfaces need an initialized graphics backend.");

		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(0L, 0L, 64L, 32L);

		try
		{
			var callback = new KeysharpFunc((Func<object, object>)(target =>
			{
				_ = ((Ks.KeysharpImage)target).FillRect(2L, 2L, 4L, 4L, "0xFF0000");
				return 0L;
			}));
			_ = overlay.Redraw(callback);
			var surface = overlay.SurfaceForTests;
			Assert.That(surface, Is.Not.Null);
			Assert.That(surface.Damage.Kind, Is.EqualTo(DamageKind.All),
							"a Redraw replacement must repaint the whole surface, not just what was drawn");
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

	// Drawing stages; Present publishes. Nothing may reach the screen behind the script's back, and the
	// operations that are complete in themselves must still publish without a second call.
	[Test, Category("Gui"), Category("Curated")]
	public void ExplicitPresent()
	{
		if (Script.IsHeadless)
			Assert.Ignore("Overlay surfaces need an initialized graphics backend.");

		var context = UseQueuedMainContext();
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(0L, 0L, 64L, 32L);

		try
		{
			_ = overlay.Show();
			context.DrainAll();
			Assert.That(overlay.HasUnpresentedDamageForTests, Is.False, "Show uploads, so nothing is left over");

			for (var i = 0; i < 50; i++)
				_ = overlay.Canvas.FillRect((long)i, 0L, 4L, 4L, "0xFF0000");

			Assert.IsTrue(overlay.HasUnpresentedDamageForTests, "50 primitives, deliberately unshown");
			Assert.That(context.PendingCount, Is.Zero, "drawing must not schedule anything either");
			context.DrainAll();
			Assert.IsTrue(overlay.HasUnpresentedDamageForTests, "yielding must not upload");

			_ = overlay.Present();
			Assert.That(overlay.HasUnpresentedDamageForTests, Is.False, "Present uploads the frame");

			// Show and a resize are complete operations, so each publishes on its own. A pure move does not
			// (the window keeps its content across SWP_NOSIZE), which is why this uses Width.
			_ = overlay.Canvas.FillRect(0L, 0L, 4L, 4L, "0x00FF00");
			_ = overlay.Show();
			Assert.That(overlay.HasUnpresentedDamageForTests, Is.False, "Show publishes the current canvas");

			_ = overlay.Canvas.FillRect(0L, 0L, 2L, 2L, "0x0000FF");
			overlay.Width = 40L;
			Assert.That(overlay.HasUnpresentedDamageForTests, Is.False, "a resize republishes the surface");
		}
		finally
		{
			_ = overlay.Destroy();
		}
	}

#if LINUX
	// A compositor that paints on the thread that processes commits (KWin) can hold every pooled frame past the
	// release wait. A zero wait stands in for that; the pool then grows rather than dropping the frame, so an
	// explicit Present and a resize still publish.
	[Test, Category("Gui"), Category("Curated")]
	public void HeldFramesDoNotDropPresents()
	{
		if (Script.IsHeadless)
			Assert.Ignore("Overlay surfaces need an initialized graphics backend.");

		// Only the wlr-layer-shell backing (KWin, wlroots) pools frames; any other overlay would pass without reaching it.
		if (Keysharp.Internals.Window.Linux.Wayland.WaylandLayerShellClient.Current?.IsAvailable != true)
			Assert.Ignore("The frame pool belongs to the wlr-layer-shell overlay backing.");

		var context = UseQueuedMainContext();
		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(0L, 0L, 64L, 32L);
		var wait = Keysharp.Internals.Window.Linux.Wayland.WaylandImageOverlay.BufferReleaseWaitMsForTests;
		Keysharp.Internals.Window.Linux.Wayland.WaylandImageOverlay.BufferReleaseWaitMsForTests = 0;

		try
		{
			_ = overlay.Show();
			context.DrainAll();

			for (var i = 0; i < 3; i++)
			{
				_ = overlay.Canvas.FillRect((long)i, 0L, 4L, 4L, "0xFF0000");
				_ = overlay.Present();
				Assert.That(overlay.HasUnpresentedDamageForTests, Is.False, "Present uploads the frame without waiting for a release");
			}

			_ = overlay.Canvas.FillRect(0L, 0L, 2L, 2L, "0x0000FF");
			overlay.Width = 40L;
			Assert.That(overlay.HasUnpresentedDamageForTests, Is.False, "a resize republishes without waiting for a release");
		}
		finally
		{
			Keysharp.Internals.Window.Linux.Wayland.WaylandImageOverlay.BufferReleaseWaitMsForTests = wait;
			_ = overlay.Destroy();
		}
	}
#endif
	// Drawing interleaved with reads must fold into the same bitmap without replaying earlier operations.
	[Test, Category("Gui"), Category("Curated")]
	public void LazyDrawFold()
	{
		var image = KeysharpImage.Create(null, 40L, 20L, "0xFF000000") as KeysharpImage;

		try
		{
			_ = image.FillRect(0L, 0L, 10L, 10L, "0xFF0000");
			var first = image.PrepareForPixelAccess();
			Assert.That((uint)(long)image.GetPixel(2L, 2L), Is.EqualTo(0xFFFF0000));

			_ = image.FillRect(20L, 0L, 10L, 10L, "0x00FF00");
			Assert.That((uint)(long)image.GetPixel(22L, 2L), Is.EqualTo(0xFF00FF00));
			Assert.That((uint)(long)image.GetPixel(2L, 2L), Is.EqualTo(0xFFFF0000), "the earlier draw must survive");
			Assert.That(image.PrepareForPixelAccess(), Is.SameAs(first), "reads must not rebuild the surface");
		}
		finally
		{
			_ = image.Destroy();
		}
	}

	/// <summary>
	/// The RichEdit surface as a script reaches it. Driven from a script because its members live on the
	/// holder the binder hands back, and because character positions are only worth checking against the
	/// text a script sees. The script itself knows which parts of the surface each platform can serve.
	/// </summary>
	[Test, Category("Gui"), Category("Curated"), NonParallelizable]
#if WINDOWS
	//WinForms needs it; NUnit skips an apartment-bound test outright on the platforms that have no STA.
	[Apartment(ApartmentState.STA)]
#endif
	public void RichEditScriptSurface()
	{
		SkipIfUiInitializationBlocked("Creating an AppKit window requires OS thread 1.");
		Assert.IsTrue(TestScript("gui-richedit", false));
	}

	[Test, Category("Gui"), Category("Curated"), NonParallelizable]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void ControlCoordinates()
	{
		SkipIfUiInitializationBlocked("Control coordinates require a live GUI application.");
		Assert.IsTrue(TestScript("control-coordinates", false));
	}

	[Test, Category("Gui"), NonParallelizable]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void GuiWindow()
	{
		SkipIfUiInitializationBlocked("Control tests require a live GUI application.");
		Assert.IsTrue(TestScript("gui-window", false));
	}

	[Test, Category("Gui"), NonParallelizable]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void WindowFunctions()
	{
		SkipIfUiInitializationBlocked("Control tests require a live GUI application.");
		Assert.IsTrue(TestScript("window-functions", false));
	}

#if OSX
	[Test, Category("Gui"), NonParallelizable]
	public void ExternalMenuSelect()
	{
		SkipIfUiInitializationBlocked("External menus require a native AppKit application and existing Accessibility grants.");
		Assert.That(TestScript("mac-external-menu", false), Is.True);
	}

	[Test, Category("Gui"), NonParallelizable]
	public void OwnedControlSend()
	{
		SkipIfUiInitializationBlocked("ControlSend requires script-owned AppKit controls.");
		Assert.That(TestScript("mac-control-send-owned", false), Is.True);
	}

	[Test, Category("Gui"), NonParallelizable]
	public void ExternalControlSend()
	{
		SkipIfUiInitializationBlocked("External input requires a native AppKit application and existing Accessibility grants.");
		Assert.That(TestScript("mac-control-send-external", false), Is.True);
	}
#endif

#if WINDOWS
	[Test, Category("Internal")]
	public void WindowProcessImageLookupFailure()
	{
		// A window can disappear after it matches the search and before its owner is queried.
		using var scope = Keysharp.Runtime.Flow.EnterTry();
		var error = Assert.Throws<KeysharpException>(() => new WindowInfo(0).ProcessImageOrError(false));
		Assert.That(error.UserError, Is.InstanceOf<OSError>());
		Assert.That(((OSError)error.UserError).Number, Is.Positive);
	}

	// The whole zero-copy design rests on one property: GDI+ drawing through the Bitmap and GDI reading
	// through the DC address the same memory. If that ever stopped holding, presents would silently show
	// stale frames rather than fail, so assert it directly.
	[Test, Category("Gui"), Category("Curated")]
	public void DibSurfacePixelSharing()
	{
		using var canvas = DibOverlaySurface.TryCreate(new PixelSize(8, 4));
		Assert.That(canvas, Is.Not.Null, "a 32bpp DIB section should always be creatable");
		Assert.IsTrue(canvas.Premultiplied, "UpdateLayeredWindow consumes premultiplied alpha");
		Assert.That(canvas.SourceDC, Is.Not.Zero, "the DIB must be selected into a DC to be presentable");
		Assert.That(canvas.Bitmap.PixelFormat, Is.EqualTo(System.Drawing.Imaging.PixelFormat.Format32bppPArgb));

		_ = canvas.Image.FillRect(0L, 0L, 8L, 4L, "0xFF0000FF");
		Assert.That(canvas.PrepareForPresent(), Is.SameAs(canvas.Bitmap));

		Assert.IsTrue(canvas.TryAcquireSourceDC(out var dc));

		try
		{
			Assert.That(WindowsAPI.GetPixel(dc, 1, 1) & 0x00FFFFFFu, Is.EqualTo(0x00FF0000u),
							"GDI must see canvas drawing after the production present boundary (COLORREF is BGR)");
		}
		finally
		{
			canvas.ReleaseSourceDC();
		}

		_ = canvas.Image.FillRect(0L, 0L, 8L, 4L, "0xFF00FF00");
		_ = canvas.PrepareForPresent();
		Assert.IsTrue(canvas.TryAcquireSourceDC(out dc));

		try
		{
			Assert.That(WindowsAPI.GetPixel(dc, 1, 1) & 0x00FFFFFFu, Is.EqualTo(0x0000FF00u),
							"a later draw through the retained Graphics must also be visible through the DC");
		}
		finally
		{
			canvas.ReleaseSourceDC();
		}
	}

	// SetImage with same-sized content must keep the surface it already has. Allocating a new DIB and DC per
	// frame is what made a sequence-of-frames overlay (video, sprite animation) churn a screen-sized
	// platform buffer every frame.
	[Test, Category("Gui"), Category("Curated")]
	public void SetImageSurfaceReuse()
	{
		if (Script.IsHeadless)
			Assert.Ignore("Overlay surfaces need an initialized graphics backend.");

		var overlay = new Ks.KeysharpOverlay();
		_ = overlay.__New(0L, 0L, 32L, 16L);
		var frameA = KeysharpImage.Create(null, 32L, 16L, "0xFF0000") as KeysharpImage;
		// Transparent on purpose: reusing the surface must clear it before blitting. An opaque frame would
		// pass under plain source-over too, so it would not pin the behaviour that matters on the Eto
		// backends, where the previous frame would otherwise show through forever.
		var frameB = KeysharpImage.Create(null, 32L, 16L) as KeysharpImage;
		var frameC = KeysharpImage.Create(null, 40L, 20L, "0x0000FF") as KeysharpImage;

		try
		{
			_ = overlay.SetImage(frameA);
			var first = overlay.SurfaceForTests;
			Assert.That(first, Is.Not.Null, "SetImage must create a surface");

			_ = overlay.SetImage(frameB);
			Assert.That(overlay.SurfaceForTests, Is.SameAs(first), "a same-sized SetImage must reuse the surface");
			Assert.That((uint)(long)first.Image.GetPixel(4L, 4L), Is.Zero,
							"the reused surface must be wiped, not composited onto — red must not survive");

			// A different size has no choice but to build a new one.
			_ = overlay.SetImage(frameC);
			Assert.That(overlay.SurfaceForTests, Is.Not.SameAs(first), "a resize must build a new surface");
		}
		finally
		{
			_ = overlay.Destroy();
			_ = frameA.Destroy();
			_ = frameB.Destroy();
			_ = frameC.Destroy();
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void CaptionlessToolWindow()
	{
		foreach (var options in new[] { "-Caption +ToolWindow", "+ToolWindow -Caption" })
		{
			var gui = new Gui([options]);

			try
			{
				var exStyle = WindowsAPI.GetWindowLongPtr(gui.form.Handle, WindowsAPI.GWL_EXSTYLE).ToInt64();
				Assert.That(gui.form.FormBorderStyle, Is.EqualTo(FormBorderStyle.None));
				Assert.That(exStyle & WindowsAPI.WS_EX_APPWINDOW, Is.Zero);
				Assert.That(exStyle & WindowsAPI.WS_EX_TOOLWINDOW, Is.Not.Zero,
					$"+ToolWindow must survive -Caption in either option order ({options})");

				_ = gui.Opt("-ToolWindow");
				exStyle = WindowsAPI.GetWindowLongPtr(gui.form.Handle, WindowsAPI.GWL_EXSTYLE).ToInt64();
				Assert.That(gui.form.FormBorderStyle, Is.EqualTo(FormBorderStyle.None));
				Assert.That(exStyle & WindowsAPI.WS_EX_APPWINDOW, Is.Not.Zero, "-ToolWindow must restore the taskbar button in place");
				Assert.That(exStyle & WindowsAPI.WS_EX_TOOLWINDOW, Is.Zero,
					"-ToolWindow must remove the extended style from an existing captionless window");

				_ = gui.Opt("+ToolWindow");
				exStyle = WindowsAPI.GetWindowLongPtr(gui.form.Handle, WindowsAPI.GWL_EXSTYLE).ToInt64();
				Assert.That(exStyle & WindowsAPI.WS_EX_APPWINDOW, Is.Zero);
				Assert.That(exStyle & WindowsAPI.WS_EX_TOOLWINDOW, Is.Not.Zero,
					"+ToolWindow must restore the extended style on an existing captionless window");
			}
			finally
			{
				_ = gui.Destroy();
			}
		}
	}

	/// <summary>
	/// The WebView surface as a script reaches it. Driven from a script because the members live on the
	/// holder the binder hands back, and because OnEvent's per-control event set is only visible from there.
	/// </summary>
	[Test, Category("Gui"), NonParallelizable]
	[Apartment(ApartmentState.STA)]
	public void WebViewScriptSurface() => Assert.IsTrue(TestScript("gui-webview", false));

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void DpiResizeDefaults()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			// WinForms must never scale on its own, otherwise "-DPIScale" raw pixels get scaled anyway and
			// every child is resized regardless of its own "-DPIResize".
			Assert.That(gui.form.AutoScaleMode, Is.EqualTo(AutoScaleMode.None));
			_ = gui.Opt("-DPIScale");
			Assert.That(gui.form.AutoScaleMode, Is.EqualTo(AutoScaleMode.None));

			var inherited = (Gui.Control)gui.Add("Button", "x10 y10 w100 h30");
			var optedOut = (Gui.Control)gui.Add("Button", "x10 y50 w100 h30 -DPIResize");
			Assert.IsTrue(inherited.dpiResize, "controls should inherit the GUI's default");
			Assert.That(optedOut.dpiResize, Is.False, "a per-control -DPIResize should override the GUI default");

			// As in AHK, the GUI option only seeds controls added afterwards.
			_ = gui.Opt("-DPIResize");
			Assert.IsTrue(inherited.dpiResize, "changing the GUI default must not affect existing controls");
			var addedAfter = (Gui.Control)gui.Add("Button", "x10 y90 w100 h30");
			Assert.That(addedAfter.dpiResize, Is.False);

			// GuiCtrl.Opt() can flip it back on an existing control.
			_ = optedOut.Opt("+DPIResize");
			Assert.IsTrue(optedOut.dpiResize);
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void DpiOptOut()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var scaled = (Gui.Control)gui.Add("Button", "w100 h30");
			var unscaled = (Gui.Control)gui.Add("Button", "w100 h30 -DPIResize");
			// Bounds are assigned explicitly so the expected values don't depend on Keysharp's layout math.
			var original = new Rectangle(10, 10, 100, 30);
			scaled.Ctrl.Bounds = original;
			unscaled.Ctrl.Bounds = original;

			gui.RescaleForDpi(96, 144);
			Assert.That(scaled.Ctrl.Bounds, Is.EqualTo(new Rectangle(15, 15, 150, 45)));
			Assert.That(unscaled.Ctrl.Bounds, Is.EqualTo(original), "-DPIResize controls must keep their bounds");

			// Scaling back down must land on the original bounds rather than drifting.
			gui.RescaleForDpi(144, 96);
			Assert.That(scaled.Ctrl.Bounds, Is.EqualTo(original));
			Assert.That(unscaled.Ctrl.Bounds, Is.EqualTo(original));

			// A no-op transition must not touch anything.
			gui.RescaleForDpi(96, 96);
			Assert.That(scaled.Ctrl.Bounds, Is.EqualTo(original));
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui"), Apartment(ApartmentState.STA)]
	public void DpiFontRoundTrip()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			_ = gui.SetFont("s10", FontFamily.GenericSansSerif.Name);
			var control = (Gui.Control)gui.Add("Text", "w100 h30", "DPI");
			var dpi = control.Ctrl.DeviceDpi * 2;
			SimulateDpi(control.Ctrl, dpi);
			Assert.That(((Ks.Font)control.Font).Size, Is.EqualTo(10d).Within(0.001));

			_ = control.SetFont("s14");
			var nativeSize = 14d * dpi / Accessors.A_ScreenDPI;
			Assert.That(control.Ctrl.Font.Size, Is.EqualTo(nativeSize).Within(0.001));
			_ = control.SetFont("s14");
			Assert.That(control.Ctrl.Font.Size, Is.EqualTo(nativeSize).Within(0.001));
			_ = control.SetFont("italic");
			Assert.That(control.Ctrl.Font.Size, Is.EqualTo(nativeSize).Within(0.001));
			var font = (Ks.Font)control.Font;
			Assert.That(font.Size, Is.EqualTo(14d).Within(0.001));
			Assert.That(font.Italic, Is.EqualTo(true));
		}
		finally { _ = gui.Destroy(); }
	}

	[TestCase("DDL", "r5"), TestCase("ComboBox", "h200"), Category("Gui"), Apartment(ApartmentState.STA)]
	public void ComboBoxDropDownCreation(string type, string options)
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var creations = 0;
			gui.form.ControlAdded += (_, e) =>
			{
				if (e.Control is System.Windows.Forms.ComboBox combo)
				{
					creations += combo.IsHandleCreated ? 1 : 0;
					combo.HandleCreated += (_, _) => creations++;
				}
			};
			var control = (Gui.Control)gui.Add(type, options, new Keysharp.Builtins.Array(["one", "two", "three"]));
			var combo = (System.Windows.Forms.ComboBox)control.Ctrl;
			Assert.That(creations, Is.EqualTo(1), "drop-down sizing must keep its first native handle");
			Assert.IsFalse(combo.IntegralHeight);
			if (options == "r5")
			{
				Assert.That(combo.MaxDropDownItems, Is.EqualTo(5));
				Assert.That(combo.DropDownHeight, Is.GreaterThanOrEqualTo(combo.ItemHeight * 5));
			}
			else
				Assert.That(combo.DropDownHeight + combo.Height, Is.EqualTo(Convert.ToInt32(200 * gui.DpiScale)).Within(1),
					"native closed-field height rounding");
		}
		finally { _ = gui.Destroy(); }
	}

	[TestCase(true, true), TestCase(true, false), TestCase(false, true), TestCase(false, false)]
	[Category("Gui"), Apartment(ApartmentState.STA)]
	public void DpiStatusBarIcons(bool resize, bool scale)
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			if (!scale)
				_ = gui.Opt("-DPIScale");
			var control = (Gui.Control)gui.Add("StatusBar", resize ? "" : "-DPIResize");
			Assert.That(control.dpiResize, Is.EqualTo(resize));
			var strip = (KeysharpStatusStrip)control.Ctrl;
			var dpi = strip.DeviceDpi;
			var pixels = Convert.ToInt32(28 * gui.DpiScale);
			Assert.That(strip.ImageScalingSize, Is.EqualTo(new Size(pixels, pixels)));
			foreach (var nextDpi in new[] { dpi == 144 ? 192 : 144, dpi })
			{
				SimulateDpi(strip, nextDpi);
				if (resize)
					pixels = (int)Math.Round((double)pixels * nextDpi / dpi, MidpointRounding.AwayFromZero);
				Assert.That(strip.ImageScalingSize, Is.EqualTo(new Size(pixels, pixels)));
				dpi = nextDpi;
			}
		}
		finally { _ = gui.Destroy(); }
	}

	[Test, Category("Gui"), Apartment(ApartmentState.STA)]
	public void DpiScaledSizeKeepsScrollbars()
	{
		using var form = new KeysharpForm { ClientSize = new Size(600, 400), AutoScroll = true };
		_ = form.Handle;
		form.AutoScrollMinSize = new Size(1200, 800);
		form.PerformLayout();
		var style = WindowsAPI.GetWindowLongPtr(form.Handle, WindowsAPI.GWL_STYLE).ToInt64();
		Assert.That(style & WindowsAPI.WS_VSCROLL, Is.Not.Zero);
		Assert.That(style & WindowsAPI.WS_HSCROLL, Is.Not.Zero);

		var original = form.Size;
		var nativeFrame = new Size(form.Width - form.ClientSize.Width, form.Height - form.ClientSize.Height);
		var dpi = form.DeviceDpi;
		var exStyle = (uint)WindowsAPI.GetWindowLongPtr(form.Handle, WindowsAPI.GWL_EXSTYLE);
		var method = typeof(KeysharpForm).GetMethod("OnGetDpiScaledSize", BindingFlags.Instance | BindingFlags.NonPublic);
		foreach (var nextDpi in new[] { dpi == 144 ? 192 : 144, dpi })
		{
			var viewport = form.ClientSize;
			object[] args = [dpi, nextDpi, Size.Empty];
			Assert.That(method.Invoke(form, args), Is.EqualTo(true));
			var outer = (Size)args[2];
			var frame = new RECT();
			Assert.IsTrue(WindowsAPI.AdjustWindowRectExForDpi(ref frame, (uint)style, false, exStyle, (uint)nextDpi));
			var client = new Size(outer.Width - (frame.Right - frame.Left) - SystemInformation.GetVerticalScrollBarWidthForDpi(nextDpi),
				outer.Height - (frame.Bottom - frame.Top) - SystemInformation.GetHorizontalScrollBarHeightForDpi(nextDpi));
			var ratio = (double)nextDpi / dpi;
			Assert.That(client, Is.EqualTo(new Size((int)Math.Round(viewport.Width * ratio, MidpointRounding.AwayFromZero),
				(int)Math.Round(viewport.Height * ratio, MidpointRounding.AwayFromZero))), "visible viewport scales independently of the scrollbars");
			//The display DPI stays fixed; resize with its existing native frame and scrollbars.
			form.Size = new Size(client.Width + nativeFrame.Width, client.Height + nativeFrame.Height);
			Assert.That(form.ClientSize, Is.EqualTo(client));
			dpi = nextDpi;
		}
		Assert.That(form.Width, Is.EqualTo(original.Width).Within(1));
		Assert.That(form.Height, Is.EqualTo(original.Height).Within(1));
	}

	[TestCase(true), TestCase(false), Category("Gui"), Apartment(ApartmentState.STA)]
	public void DpiTextConstraints(bool width)
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var control = (Gui.Control)gui.Add("Text", "w100 h30", "one two");
			control.Ctrl.AutoSize = false;
			control.Ctrl.MinimumSize = width ? new Size(100, 0) : new Size(0, 30);
			control.Ctrl.MaximumSize = width ? new Size(100, int.MaxValue) : new Size(int.MaxValue, 30);
			var minimum = control.Ctrl.MinimumSize;
			Assert.That(width ? minimum.Width : minimum.Height, Is.GreaterThan(0));
			var original = new Rectangle(-10, -20, width ? minimum.Width : 100, width ? 30 : minimum.Height);
			control.Ctrl.Bounds = original;

			gui.RescaleForDpi(96, 192);
			Assert.That(control.Ctrl.Bounds, Is.EqualTo(new Rectangle(original.X * 2, original.Y * 2, original.Width * 2, original.Height * 2)));
			Assert.That(control.Ctrl.MinimumSize, Is.EqualTo(new Size(minimum.Width * 2, minimum.Height * 2)));
			Assert.That(width ? control.Ctrl.MaximumSize.Height : control.Ctrl.MaximumSize.Width, Is.EqualTo(int.MaxValue));
			gui.RescaleForDpi(192, 96);
			Assert.That(control.Ctrl.Bounds, Is.EqualTo(original));
			Assert.That(control.Ctrl.MinimumSize, Is.EqualTo(minimum));
		}
		finally { _ = gui.Destroy(); }
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void DpiChangeEvent()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();
		var callback = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => 0L));

		try
		{
			_ = gui.OnEvent("DpiChanged", callback);
			Assert.That(gui.form.dpiChangeHandlers.Count, Is.EqualTo(1));
			// Dispatch depends on the script thread scheduler; this verifies registration and the native event bridge.
			gui.form.CallDpiChangeHandlers(96, 144);
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	/// <summary>
	/// An <c>ObjBindMethod</c> handler carries no signature, which raised out of <c>IsClosure</c>, and its
	/// receiver was then cleared off the script's own function object. Registration must leave it as it was.
	/// </summary>
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void BoundEventHandler()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();
		var target = new Keysharp.Builtins.Array();
		var handler = (KeysharpFunc)Functions.ObjBindMethod(target, "Push");

		try
		{
			_ = gui.OnEvent("Close", handler);
			Assert.That(gui.form.closedHandlers.Count, Is.EqualTo(1));
			Assert.That(handler.Inst, Is.SameAs(target), "registration must not detach the receiver");
			_ = handler.Call("fired");
			Assert.That(target.Count, Is.EqualTo(1), "the handler must still reach its own receiver afterwards");
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void MessageHandlers()
	{
		const int msgId = 0x8123;
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var order = new List<string>();
			var control = (Gui.Control)gui.Add("Button", "w80 h24");
			// Returning "" (empty) is what lets the chain continue; see the explicit-0 case further down.
			var first = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { order.Add("first"); return ""; }));
			var second = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { order.Add("second"); return ""; }));

			// AddRemove is an ordering switch, not a thread count: AHK rejects anything outside -1..1.
			_ = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => gui.OnMessage(msgId, second, 5L));
			_ = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => control.OnMessage(msgId, second, -2L));

			_ = gui.OnMessage(msgId, second);        // default 1: append
			_ = gui.OnMessage(msgId, first, -1L);    // -1: run before the already-registered one

			var m = Message.Create(gui.form.Handle, msgId, 0, 0);
			Assert.That(gui.InvokeWindowMessageHandlers(ref m), Is.False, "handlers returning \"\" must not claim the message");
			Assert.That(order, Is.EqualTo(["first", "second"]).AsCollection);

			// A non-empty return claims the message and supplies its result, skipping later handlers.
			order.Clear();
			var claiming = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { order.Add("claim"); return 7L; }));
			_ = gui.OnMessage(msgId, claiming, -1L);
			m = Message.Create(gui.form.Handle, msgId, 0, 0);
			Assert.IsTrue(gui.InvokeWindowMessageHandlers(ref m));
			Assert.That(m.Result.ToInt64(), Is.EqualTo(7));
			Assert.That(order, Is.EqualTo(["claim"]).AsCollection);

			// 0 unregisters.
			order.Clear();
			_ = gui.OnMessage(msgId, claiming, 0L);
			_ = gui.OnMessage(msgId, first, 0L);
			_ = gui.OnMessage(msgId, second, 0L);
			m = Message.Create(gui.form.Handle, msgId, 0, 0);
			Assert.That(gui.InvokeWindowMessageHandlers(ref m), Is.False);
			Assert.That(order, Is.Empty);

			// Only an EMPTY return leaves the message unclaimed, per AHK. An empty string and no return at
			// all both let the next handler (and then the default window procedure) run.
			foreach (var inert in new object[] { "", null })
			{
				order.Clear();
				var quiet = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { order.Add("quiet"); return inert; }));
				_ = gui.OnMessage(msgId, quiet);
				_ = gui.OnMessage(msgId, second);
				m = Message.Create(gui.form.Handle, msgId, 0, 0);
				Assert.That(gui.InvokeWindowMessageHandlers(ref m), Is.False, $"a return of '{inert ?? "(no return)"}' must not claim the message");
				Assert.That(order, Is.EqualTo(["quiet", "second"]).AsCollection, "an unclaimed message must still reach later handlers");
				Assert.That(m.Result.ToInt64(), Is.Zero);
				_ = gui.OnMessage(msgId, quiet, 0L);
				_ = gui.OnMessage(msgId, second, 0L);
			}

			// An explicit 0 IS non-empty, so it claims the message and replies 0 — the distinction that
			// separates AHK's rule from a plain non-zero test.
			order.Clear();
			var repliesZero = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { order.Add("zero"); return 0L; }));
			_ = gui.OnMessage(msgId, repliesZero);
			_ = gui.OnMessage(msgId, second);
			m = Message.Create(gui.form.Handle, msgId, 0, 0);
			Assert.IsTrue(gui.InvokeWindowMessageHandlers(ref m), "an explicit 0 is non-empty and claims the message");
			Assert.That(m.Result.ToInt64(), Is.Zero, "the claimed message replies with the returned 0");
			Assert.That(order, Is.EqualTo(["zero"]).AsCollection, "claiming must skip the remaining handlers");
			_ = gui.OnMessage(msgId, repliesZero, 0L);
			_ = gui.OnMessage(msgId, second, 0L);

			// Controls keep their own registry, keyed by message rather than by notification code.
			var ctrlHits = 0;
			var ctrlHandler = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { ctrlHits++; return 3L; }));
			_ = control.OnMessage(msgId, ctrlHandler);
			var cm = Message.Create(control.Ctrl.Handle, msgId, 0, 0);
			Assert.IsTrue(control.InvokeMessageHandlers(ref cm).TryCoerceLong(out var handled) && handled == 1L);
			Assert.That(ctrlHits, Is.EqualTo(1));
			Assert.That(cm.Result.ToInt64(), Is.EqualTo(3));
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	/// <summary>
	/// Every GUI event chain stops on a non-empty return, as AHK's GUI MsgMonitorList does: 0 and a non-numeric
	/// string stop it, while "" or no return passes the event on. Close runs its chain inline and DpiChanged
	/// queues it, so both dispatch paths are covered.
	/// </summary>
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void EventChainStopsOnNonEmptyReturn()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			foreach (var (firstReturns, secondRuns) in new (object, bool)[] { ("", true), (null, true), (0L, false), ("abc", false) })
			{
				var what = firstReturns == null ? "(no return)" : $"'{firstReturns}'";
				var expected = secondRuns ? new[] { "first", "second" } : ["first"];
				var order = new List<string>();

				var firstClose = new KeysharpFunc((Func<object, object>)(_ => { order.Add("first"); return firstReturns; }));
				var secondClose = new KeysharpFunc((Func<object, object>)(_ => { order.Add("second"); return ""; }));
				_ = gui.OnEvent("Close", firstClose);
				_ = gui.OnEvent("Close", secondClose);
				var result = gui.form.closedHandlers.InvokeSynchronousEventHandlers(gui);
				Assert.That(order, Is.EqualTo(expected).AsCollection, $"Close after a return of {what}");

				// Close decides whether the window stays open from the value that stopped the chain.
				if (!secondRuns)
					Assert.That(result, Is.EqualTo(firstReturns));

				_ = gui.OnEvent("Close", firstClose, 0L);
				_ = gui.OnEvent("Close", secondClose, 0L);

				order.Clear();
				var firstDpi = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => { order.Add("first"); return firstReturns; }));
				var secondDpi = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => { order.Add("second"); return ""; }));
				_ = gui.OnEvent("DpiChanged", firstDpi);
				_ = gui.OnEvent("DpiChanged", secondDpi);
				gui.form.CallDpiChangeHandlers(96, 144);
				Keysharp.Internals.Flow.TryDoEvents(Script.TheScript.EventScheduler, propagateExit: false, pumpUi: false);
				Assert.That(order, Is.EqualTo(expected).AsCollection, $"DpiChanged after a return of {what}");
				_ = gui.OnEvent("DpiChanged", firstDpi, 0L);
				_ = gui.OnEvent("DpiChanged", secondDpi, 0L);
			}
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	/// <summary>
	/// A handler whose thread ends with an uncaught error ends the chain, as AHK's MsgMonitorList breaks on FAIL,
	/// while one which calls Exit (EARLY_EXIT) ends only itself and the next handler runs. Covers the inline
	/// (Close), queued (DpiChanged) and window-message (OnMessage) paths.
	/// </summary>
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void EventChainStopsOnErrorButNotExit()
	{
		const int msgId = 0x8124;
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			foreach (var (how, secondRuns) in new (string, bool)[] { ("throws", false), ("calls Exit", true) })
			{
				var expected = secondRuns ? new[] { "first", "second" } : ["first"];
				var order = new List<string>();

				object First()
				{
					order.Add("first");
					return secondRuns ? Keysharp.Builtins.Flow.Exit() : throw new Keysharp.Builtins.Error("handler failed");
				}

				var firstClose = new KeysharpFunc((Func<object, object>)(_ => First()));
				var secondClose = new KeysharpFunc((Func<object, object>)(_ => { order.Add("second"); return ""; }));
				_ = gui.OnEvent("Close", firstClose);
				_ = gui.OnEvent("Close", secondClose);
				var result = gui.form.closedHandlers.InvokeSynchronousEventHandlers(gui);
				Assert.That(order, Is.EqualTo(expected).AsCollection, $"Close when the first handler {how}");
				Assert.IsTrue(result.IsNullOrEmpty(), $"a chain whose first handler {how} must not keep the window open");
				_ = gui.OnEvent("Close", firstClose, 0L);
				_ = gui.OnEvent("Close", secondClose, 0L);

				order.Clear();
				var firstDpi = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => First()));
				var secondDpi = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => { order.Add("second"); return ""; }));
				_ = gui.OnEvent("DpiChanged", firstDpi);
				_ = gui.OnEvent("DpiChanged", secondDpi);
				gui.form.CallDpiChangeHandlers(96, 144);
				Keysharp.Internals.Flow.TryDoEvents(Script.TheScript.EventScheduler, propagateExit: false, pumpUi: false);
				Assert.That(order, Is.EqualTo(expected).AsCollection, $"DpiChanged when the first handler {how}");
				_ = gui.OnEvent("DpiChanged", firstDpi, 0L);
				_ = gui.OnEvent("DpiChanged", secondDpi, 0L);

				order.Clear();
				var firstMsg = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => First()));
				var secondMsg = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, _) => { order.Add("second"); return ""; }));
				_ = gui.OnMessage(msgId, firstMsg);
				_ = gui.OnMessage(msgId, secondMsg);
				var m = Message.Create(gui.form.Handle, msgId, 0, 0);
				Assert.That(gui.InvokeWindowMessageHandlers(ref m), Is.False, $"a message whose first handler {how} must stay unclaimed");
				Assert.That(order, Is.EqualTo(expected).AsCollection, $"OnMessage when the first handler {how}");
				_ = gui.OnMessage(msgId, firstMsg, 0L);
				_ = gui.OnMessage(msgId, secondMsg, 0L);
			}
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	/// <summary>
	/// ContextMenu follows AHK's dispatch: the control's handlers first, then the window's with that control as
	/// GuiCtrlObj, unless a control handler returned a non-empty value. Raised as the system raises it: a
	/// WM_CONTEXTMENU sent to the control, which its default procedure passes up to the window, and a ListView's
	/// NM_RCLICK, which carries the clicked row.
	/// </summary>
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void ContextMenuDispatch()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var btn = (Gui.Control)gui.Add("Button", "x10 y20 w80 h24", "OK");
			var lv = (Gui.ListView)gui.Add("ListView", "x10 y60 w200 h100", "Name");
			var hotkey = (Gui.Control)gui.Add("Hotkey", "x100 y20 w80 h24");
			_ = lv.Add("", "one");
			_ = lv.Add("", "two");
			var menu = new Keysharp.Builtins.MenuBar();
			_ = menu.Add("File", new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => "")));
			gui.MenuBar = menu;
			var calls = new List<(string Who, object[] Args)>();
			object ctrlReturns = "";
			var ctrlHandler = new KeysharpFunc((Func<object, object, object, object, object, object>)((c, item, right, x, y) =>
			{
				calls.Add(("ctrl", new object[] { c, item, right, x, y }));
				return ctrlReturns;
			}));
			var guiHandler = new KeysharpFunc((Func<object, object, object, object, object, object, object>)((g, c, item, right, x, y) =>
			{
				calls.Add(("gui", new object[] { g, c, item, right, x, y }));
				return "";
			}));
			_ = btn.OnEvent("ContextMenu", ctrlHandler);
			_ = lv.OnEvent("ContextMenu", ctrlHandler);
			_ = hotkey.OnEvent("ContextMenu", ctrlHandler);
			_ = gui.OnEvent("ContextMenu", guiHandler);

			//Shown once, offscreen: until then WinForms keeps the controls in its parking window, so a control's
			//WM_CONTEXTMENU would go up to that rather than to the Gui.
			_ = gui.Show("NoActivate x-20000 y-20000");
			_ = gui.Hide();

			void Send(nint hwnd, nint lParam)
			{
				calls.Clear();
				_ = WindowsAPI.SendMessage(hwnd, WindowsAPI.WM_CONTEXTMENU, hwnd, lParam);
			}

			//The event is queued, as AHK posts it, so nothing runs until the queue is pumped.
			string[] Pump()
			{
				Keysharp.Internals.Flow.TryDoEvents(Script.TheScript.EventScheduler, propagateExit: false, pumpUi: false);
				return calls.Select(c => c.Who).ToArray();
			}

			void AssertArgs(object[] actual, object[] expected, string what)
			{
				Assert.That(actual.Length, Is.EqualTo(expected.Length), what);

				for (var i = 0; i < expected.Length; i++)
				{
					if (expected[i] is KeysharpObject)
						Assert.That(actual[i], Is.SameAs(expected[i]), $"{what}: parameter {i + 1}");
					else
						Assert.That(actual[i], Is.EqualTo(expected[i]), $"{what}: parameter {i + 1}");
				}
			}

			//The Menu key (lParam -1): IsRightClick 0, and X/Y at the control's left edge 2px below its middle, in
			//the window's client coordinates.
			var b = btn.Ctrl.Bounds;
			long expectedX = b.Left, expectedY = b.Top + 2 + (b.Height / 2);
			Send(btn.Ctrl.Handle, -1);
			Assert.That(Pump(), Is.EqualTo(["ctrl", "gui"]).AsCollection, "the control's handler runs first, then the window's");
			AssertArgs(calls[0].Args, [btn, 0L, 0L, expectedX, expectedY], "the control's handler");
			AssertArgs(calls[1].Args, [gui, btn, 0L, 0L, expectedX, expectedY], "the window's handler");

			//A right-click reports the supplied screen point in the same menu-free client coordinates.
			var at = btn.Ctrl.PointToScreen(new Point(b.Width / 2, b.Height / 2));
			Send(btn.Ctrl.Handle, ((at.Y & 0xFFFF) << 16) | (at.X & 0xFFFF));
			Assert.That(Pump(), Is.EqualTo(["ctrl", "gui"]).AsCollection, "a right-click");
			Assert.That(calls[0].Args[2], Is.EqualTo(1L));
			Assert.That(calls[0].Args[3], Is.EqualTo((long)(b.Left + (b.Width / 2))));
			Assert.That(calls[0].Args[4], Is.EqualTo((long)(b.Top + (b.Height / 2))));
			Assert.That(calls[1].Args[1], Is.SameAs(btn));
			Assert.That(calls[1].Args[3], Is.EqualTo(1L));

			//Any non-empty return from the control's handler, 0 included, keeps the window's from running.
			foreach (var stop in new object[] { 0L, "abc" })
			{
				ctrlReturns = stop;
				Send(btn.Ctrl.Handle, -1);
				Assert.That(Pump(), Is.EqualTo(["ctrl"]).AsCollection, $"a control handler returning '{stop}'");
			}

			ctrlReturns = "";

			//On the window itself there is no control: GuiCtrlObj is "" and Item 0.
			Send(gui.form.Handle, -1);
			Assert.That(Pump(), Is.EqualTo(["gui"]).AsCollection, "the window itself");
			Assert.That(calls[0].Args[1], Is.Empty);
			Assert.That(calls[0].Args[2], Is.Zero);

			//A ListView's NM_RCLICK carries the clicked row, which both handlers receive as Item.
			var hdrSize = Marshal.SizeOf<NMHDR>();
			var nm = Marshal.AllocHGlobal(hdrSize + 64);

			try
			{
				for (var i = 0; i < hdrSize + 64; i++)
					Marshal.WriteByte(nm, i, 0);

				Marshal.StructureToPtr(new NMHDR { hwndFrom = lv.Ctrl.Handle, code = unchecked((uint)WindowsAPI.NM_RCLICK) }, nm, false);
				Marshal.WriteInt32(nm, hdrSize, 1);//NMITEMACTIVATE.iItem: the second row.
				calls.Clear();
				_ = WindowsAPI.SendMessage(gui.form.Handle, WindowsAPI.WM_NOTIFY, 0, nm);
				Assert.That(Pump(), Is.EqualTo(["ctrl", "gui"]).AsCollection, "a ListView row");
				Assert.That(calls[0].Args[0], Is.SameAs(lv));
				Assert.That(calls[0].Args[1], Is.EqualTo(2L));
				Assert.That(calls[0].Args[2], Is.EqualTo(1L));
				Assert.That(calls[1].Args[1], Is.SameAs(lv));
				Assert.That(calls[1].Args[2], Is.EqualTo(2L));
			}
			finally
			{
				Marshal.FreeHGlobal(nm);
			}

			//The Menu key on a ListView reports its focused row.
			((System.Windows.Forms.ListView)lv.Ctrl).Items[1].Focused = true;
			Send(lv.Ctrl.Handle, -1);
			Assert.That(Pump(), Is.EqualTo(["ctrl", "gui"]).AsCollection, "the Menu key on a ListView");
			Assert.That(calls[0].Args[1], Is.EqualTo(2L));
			Assert.That(calls[0].Args[2], Is.Zero);
			Assert.That(calls[1].Args[2], Is.EqualTo(2L));

			//The Hotkey control suppresses its native edit menu, but still forwards WM_CONTEXTMENU to the Gui.
			Send(hotkey.Ctrl.Handle, -1);
			Assert.That(Pump(), Is.EqualTo(["ctrl", "gui"]).AsCollection, "the Menu key on a Hotkey control");
			Assert.That(calls[0].Args[0], Is.SameAs(hotkey));
			Assert.That(calls[0].Args[2], Is.Zero);

			Send(gui.form.ContentContainer.Handle, -1);
			Assert.That(Pump(), Is.EqualTo(["gui"]).AsCollection, "the Menu key on the content background");
			Assert.That(calls[0].Args[1], Is.Empty);
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void MenuBarUsesClientCoordinates()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var button = (Gui.Control)gui.Add("Button", "x0 y0 w80 h24", "Top");
			var menu = new Keysharp.Builtins.MenuBar();
			_ = menu.Add("File", new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => "")));
			gui.MenuBar = menu;
			var status = (Gui.Control)gui.Add("StatusBar", null, "Ready");
			Assert.That(button.Ctrl.Parent, Is.SameAs(gui.form.ContentContainer));
			Assert.That(button.Parent, Is.SameAs(gui));
			Assert.That(status.Ctrl.Parent, Is.SameAs(gui.form.ContentContainer));
			Assert.That(button.Ctrl.Top, Is.Zero, "adding a menu leaves the control at the content origin");

			_ = gui.Show("NoActivate x-20000 y-20000 w200 h100");
			Assert.That(gui.form.ContentContainer.Top, Is.EqualTo(menu.MenuStrip.Bottom), "the content starts below the menu bar");
			Assert.That(gui.form.GuiClientSize.Height, Is.EqualTo((int)Math.Ceiling(100 * gui.DpiScale)));
			Assert.That(status.Ctrl.Bottom, Is.EqualTo(gui.form.GuiClientSize.Height), "the status bar is docked within the client area");

			var y = new VarRef(null);
			var height = new VarRef(null);
			_ = gui.GetClientPos(null, null, null, height);
			Assert.That(height.__Value, Is.EqualTo(100L));

			_ = button.GetPos(null, y, null, null);
			Assert.That(y.__Value, Is.Zero);
			_ = button.Move(null, 10L);
			_ = button.GetPos(null, y, null, null);
			Assert.That(y.__Value, Is.EqualTo(10L));

			var nativeOrigin = gui.form.ContentContainer.PointToScreen(Point.Empty);
			var publicOrigin = Platform.Window.ClientToScreen(gui.form.Handle);
			Assert.That(publicOrigin.Y, Is.EqualTo(nativeOrigin.Y), "CoordMode Client uses the content origin below the menu");
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	//As in AHK, the controls are children of the Gui window, which so gets their notifications and the mouse on its
	//background: a -Caption window answering WM_NCHITTEST with HTCAPTION there is dragged, and OnMessage sees Gui.Hwnd.
	//Only a menu bar, a control within the WinForms client area, moves them to a panel below it.
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void ControlsParentIsGuiWindowUntilMenuBar()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var button = (Gui.Control)gui.Add("Button", "x10 y10 w80 h24", "OK");
			var edit = (Gui.Control)gui.Add("Edit", "x10 y40 w80 h24");
			_ = gui.Show("NoActivate x-20000 y-20000 w200 h100");
			var buttonHwnd = button.Ctrl.Handle;

			Assert.That(gui.form.ContentContainer, Is.SameAs(gui.form));
			Assert.That(WindowsAPI.GetParent(buttonHwnd), Is.EqualTo(gui.form.Handle));
			var background = gui.form.PointToScreen(new Point(gui.form.ClientSize.Width - 2, gui.form.ClientSize.Height - 2));
			Assert.That(WindowsAPI.WindowFromPoint(new Keysharp.Internals.Window.POINT(background)), Is.EqualTo(gui.form.Handle), "the background");

			//Assigned to a window whose controls have their handles.
			var menu = NewMenuBar();
			gui.MenuBar = menu;

			Assert.That(gui.form.ContentContainer, Is.Not.SameAs(gui.form));
			Assert.That(button.Ctrl.Parent, Is.SameAs(gui.form.ContentContainer));
			Assert.That(button.Parent, Is.SameAs(gui));
			Assert.That(button.Ctrl.Handle, Is.EqualTo(buttonHwnd), "a moved control keeps its window");
			Assert.That(WindowsAPI.GetParent(buttonHwnd), Is.EqualTo(gui.form.ContentContainer.Handle));
			Assert.That(gui.form.ContentContainer.Top, Is.EqualTo(menu.MenuStrip.Bottom), "the content starts below the menu bar");
			Assert.Less(gui.form.ContentContainer.Controls.GetChildIndex(button.Ctrl), gui.form.ContentContainer.Controls.GetChildIndex(edit.Ctrl), "the Z order is kept");

			var y = new VarRef(null);
			_ = button.GetPos(null, y, null, null);
			Assert.That(y.__Value, Is.EqualTo(10L));

			var next = (Gui.Control)gui.Add("Button", "x10 y70 w80 h24", "Next");
			Assert.That(next.Ctrl.Parent, Is.SameAs(gui.form.ContentContainer));
			_ = next.GetPos(null, y, null, null);
			Assert.That(y.__Value, Is.EqualTo(70L));
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	private static Keysharp.Builtins.MenuBar NewMenuBar()
	{
		var menu = new Keysharp.Builtins.MenuBar();
		_ = menu.Add("File", new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => "")));
		return menu;
	}

	//The panel a menu bar puts the controls in is the toolkit's business: the margins, the section and the
	//container the next control goes to are the Gui's, and carry on across it.
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void MenuBarLeavesLayoutAlone()
	{
		static List<(long, long)> Build(bool menuFirst, bool menuBetween)
		{
			var gui = new Gui(System.Array.Empty<object>());
			_ = gui.__New();

			try
			{
				gui.MarginX = 30L;
				gui.MarginY = 40L;
				var controls = new List<Gui.Control>();

				if (menuFirst)
					gui.MenuBar = NewMenuBar();

				controls.Add((Gui.Control)gui.Add("Button", "w80 h24", "By the margins"));
				controls.Add((Gui.Control)gui.Add("Button", "x50 y90 w80 h24 Section", "Section"));

				if (menuBetween)
					gui.MenuBar = NewMenuBar();

				controls.Add((Gui.Control)gui.Add("Button", "xs w80 h24", "xs"));
				controls.Add((Gui.Control)gui.Add("Button", "ys w80 h24", "ys"));
				controls.Add((Gui.Control)gui.Add("Button", "xm w80 h24", "xm"));
				var tab = (Gui.Tab)gui.Add("Tab3", "x10 y260 w200 h80", new Keysharp.Builtins.Array(["One", "Two"]));
				controls.Add(tab);
				controls.Add((Gui.Control)gui.Add("Button", "w60 h24", "In the tab"));
				_ = tab.UseTab();
				controls.Add((Gui.Control)gui.Add("Button", "xs w60 h24", "After the tab"));

				return controls.Select(c =>
				{
					var x = new VarRef(null);
					var y = new VarRef(null);
					_ = c.GetPos(x, y, null, null);
					return ((long)x.__Value, (long)y.__Value);
				}).ToList();
			}
			finally
			{
				_ = gui.Destroy();
			}
		}

		var plain = Build(false, false);
		Assert.That(Build(true, false), Is.EqualTo(plain).AsCollection, "a menu bar assigned first");
		Assert.That(Build(false, true), Is.EqualTo(plain).AsCollection, "a menu bar assigned between controls");
	}

	//A native control keeps notifying the parent it was created under, so its window is created only once it has been
	//added to the Gui: OnMessage then sees an Edit's EN_CHANGE as in AHK, which WinForms' parking window would swallow.
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void ControlNotifiesGuiWindow()
	{
		const long WM_COMMAND = 0x111, EN_CHANGE = 0x300;
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var edit = (Gui.Control)gui.Add("Edit", "w100 r1");
			var codes = new List<long>();
			_ = gui.OnMessage(WM_COMMAND, new KeysharpFunc((Func<object, object, object, object, object>)((_, wParam, lParam, _) =>
			{
				if ((long)lParam == edit.Hwnd)
					codes.Add((long)wParam >> 16);

				return "";
			})));
			_ = gui.Show("NoActivate x-20000 y-20000");

			Assert.That(WindowsAPI.GetParent(edit.Ctrl.Handle), Is.EqualTo(gui.form.Handle));
			edit.Ctrl.Text = "changed";
			Assert.That(codes, Has.Member(EN_CHANGE));
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	//As in AHK, MarginX/MarginY are in the units of a control's position whatever the DPI, and default to 1.25 and
	//0.75 times the font's point size. The positions are the ones AHK gives for the same calls.
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void MarginsFollowDpi()
	{
		static (long, long) Pos(object control)
		{
			var x = new VarRef(null);
			var y = new VarRef(null);
			_ = ((Gui.Control)control).GetPos(x, y, null, null);
			return ((long)x.__Value, (long)y.__Value);
		}

		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			Assert.That(gui.MarginX, Is.EqualTo(10L), "the default for the 8 point font");
			Assert.That(gui.MarginY, Is.EqualTo(6L));
			Assert.That(Pos(gui.Add("Button", "w80 h24", "First")), Is.EqualTo((10L, 6L)));

			gui.MarginX = 30L;
			gui.MarginY = 40L;
			Assert.That(gui.MarginX, Is.EqualTo(30L));
			Assert.That(gui.MarginY, Is.EqualTo(40L));
			Assert.That(gui.form.Margin.Left, Is.EqualTo((int)Math.Round(30 * gui.DpiScale, MidpointRounding.AwayFromZero)), "kept in pixels");

			Assert.That(Pos(gui.Add("Button", "w80 h24", "Below")), Is.EqualTo((10L, 70L)));
			Assert.That(Pos(gui.Add("Button", "x+m w80 h24", "x+m")), Is.EqualTo((120L, 70L)));
			Assert.That(Pos(gui.Add("Button", "xm y+m w80 h24", "xm y+m")), Is.EqualTo((30L, 134L)));
			Assert.That(Pos(gui.Add("Button", "x+m5 w80 h24", "x+m5")), Is.EqualTo((145L, 134L)));

			_ = gui.Show("NoActivate x-20000 y-20000");
			var width = new VarRef(null);
			var height = new VarRef(null);
			_ = gui.GetClientPos(null, null, width, height);
			Assert.That(((long)width.__Value, (long)height.__Value), Is.EqualTo((255L, 198L)), "autosized to the controls plus a margin");
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	//As in AHK: a blank value removes the menu bar, anything else but a MenuBar is a TypeError, and the window keeps
	//its size while the bar comes out of, and goes back into, its client area.
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void MenuBarAssignment()
	{
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			_ = gui.Add("Button", "x10 y10 w80 h24", "OK");
			_ = gui.Show("NoActivate x-20000 y-20000 w200 h100");
			System.Windows.Forms.Application.DoEvents();//The window counts as shown once its posted Shown event has run.
			var windowSize = gui.form.Size;
			var clientSize = gui.form.GuiClientSize;

			var first = NewMenuBar();
			gui.MenuBar = first;
			Assert.That(gui.MenuBar, Is.SameAs(first));
			Assert.That(gui.form.Size, Is.EqualTo(windowSize));
			Assert.That(gui.form.GuiClientSize.Height, Is.EqualTo(clientSize.Height - first.MenuStrip.Height));

			var second = NewMenuBar();
			gui.MenuBar = second;
			Assert.That(gui.MenuBar, Is.SameAs(second));
			Assert.IsNull(first.MenuStrip.Parent, "the bar replaced leaves the window");
			Assert.That(gui.form.MainMenuStrip, Is.SameAs(second.MenuStrip));

			var error = Assert.Throws<KeysharpException>(() => gui.MenuBar = 0L);
			Assert.IsInstanceOf<TypeError>(error.UserError);
			Assert.That(error.UserError.Message, Is.EqualTo("Expected a MenuBar but got an Integer."));
			Assert.That(gui.MenuBar, Is.SameAs(second));

			gui.MenuBar = "";
			Assert.That(gui.MenuBar, Is.Empty);
			Assert.IsNull(second.MenuStrip.Parent);
			Assert.IsNull(gui.form.MainMenuStrip);
			Assert.That(gui.form.Size, Is.EqualTo(windowSize));
			Assert.That(gui.form.GuiClientSize, Is.EqualTo(clientSize));
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void ColumnedMenuSize()
	{
		// Mirrors guitest.ks's Presentation menu: a MenuBar submenu with radio items, a separator and two
		// column breaks. A columned menu is sized explicitly, so anything measured from the laid-out bounds
		// feeds back in and the menu grows a little every time it is shown.
		var callback = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => 0L));
		var menu = new Keysharp.Builtins.Menu();
		_ = menu.Add("Radio choice &1", callback, "Radio");
		_ = menu.Add("Radio choice &2", callback, "Radio");
		_ = menu.Add("Radio choice &3", callback, "Radio");
		_ = menu.Check("Radio choice &1");
		_ = menu.Add();
		var firstColumn = (ToolStripMenuItem)menu.Add("Toggle my chec&kmark", callback);
		_ = menu.Add("Break: column two", callback, "Break");
		_ = menu.Add("Second-column item", callback);
		// Deliberately the widest item in the menu, and in the last column rather than the first.
		var lastColumn = (ToolStripMenuItem)menu.Add("BarBreak: column three", callback, "BarBreak");
		_ = menu.Add("Third-column item", callback);

		var menuBar = new Keysharp.Builtins.MenuBar();
		var host = (ToolStripMenuItem)menuBar.Add("&Presentation", menu, "Right");
		var drop = host.DropDown;

		try
		{
			drop.Show(new Point(0, 0));
			drop.Close();
			var initial = drop.Size;

			// Each column is sized to its own widest item, not to the widest in the whole menu, so a column
			// whose longest label is shorter must come out narrower.
			Assert.Less(firstColumn.Width, lastColumn.Width,
				"columns must be sized independently, not all to the widest item in the menu.");

			// A separator belongs to one column, as a native menu draws it. WinForms stretches it across the
			// whole window regardless of the width it is given, so the renderer clips it to this width.
			var separator = drop.Items.OfType<ToolStripSeparator>().Single();
			Assert.That(Keysharp.Builtins.Menu.GetPresentation(separator).ColumnWidth, Is.EqualTo(firstColumn.Width),
				"a separator must be clipped to the column it sits in.");
			Assert.Greater(separator.Width, firstColumn.Width,
				"this assumes WinForms is still stretching separators; if not, the clipping is dead code.");

			for (var i = 0; i < 3; i++)
			{
				// What guitest.ks's PickPresentationRadio does on every selection.
				for (var n = 1; n <= 3; n++)
					_ = menu.UnCheck($"Radio choice &{n}");

				_ = menu.Check($"Radio choice &{(i % 3) + 1}");
				drop.Show(new Point(0, 0));
				drop.Close();
				Assert.That(drop.Size, Is.EqualTo(initial), $"the menu changed size on display {i + 2}.");
			}
		}
		finally
		{
			menuBar.MenuStrip.Dispose();
			menuBar.MenuItem.Dispose();
			menu.MenuItem.Dispose();
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void MenuOptions()
	{
		var callback = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => 0L));
		var menu = new Keysharp.Builtins.Menu();
		var plainMenu = new Keysharp.Builtins.Menu();
		var subMenu = new Keysharp.Builtins.Menu();
		var menuBar = new Keysharp.Builtins.MenuBar();

		try
		{
			var first = (ToolStripMenuItem)menu.Add("First", callback);
			var second = (ToolStripMenuItem)menu.Add("Second", callback, "Radio BarBreak RTL");
			_ = menu.Check("Second");

			Assert.IsTrue(second.Checked);
			Assert.That(second.RightToLeft, Is.EqualTo(RightToLeft.Yes));
			var presentation = Keysharp.Builtins.Menu.GetPresentation(second);
			Assert.IsTrue(presentation.Radio);
			Assert.IsTrue(presentation.BarBreak);
			Assert.IsTrue(presentation.StartsColumn);

			// Break and BarBreak are mutually exclusive; removing one must leave the other alone.
			_ = menu.Add("Second", callback, "Break");
			Assert.IsTrue(presentation.Break);
			Assert.That(presentation.BarBreak, Is.False);
			_ = menu.Add("Second", callback, "-BarBreak");
			Assert.IsTrue(presentation.Break, "-BarBreak must not clear Break.");

			// Columns are arranged when the drop-down opens, not on every Add, so drive a real open.
			var flow = (FlowLayoutSettings)menu.MenuItem.LayoutSettings;
			Assert.That(flow.GetFlowBreak(first), Is.False, "Adding items must not lay out a menu that is not shown.");
			OpenAndClose(menu.MenuItem);
			Assert.IsTrue(flow.GetFlowBreak(first), "A column break should begin a new column after the preceding item.");
			Assert.IsTrue(flow.WrapContents);
			Assert.Greater(second.Bounds.Left, first.Bounds.Left);

			// Losing the last column break must restore ordinary single-column autosizing.
			_ = menu.Add("Second", callback, "-Break");
			OpenAndClose(menu.MenuItem);
			Assert.That(flow.WrapContents, Is.False);
			Assert.IsTrue(menu.MenuItem.AutoSize);
			Assert.Greater(second.Bounds.Top, first.Bounds.Top);

			// A menu that never asks for columns must be left entirely to WinForms' own layout.
			var plainFirst = (ToolStripMenuItem)plainMenu.Add("First", callback);
			var plainSecond = (ToolStripMenuItem)plainMenu.Add("Second", callback);
			OpenAndClose(plainMenu.MenuItem);
			Assert.That(((FlowLayoutSettings)plainMenu.MenuItem.LayoutSettings).WrapContents, Is.False);
			Assert.Greater(plainSecond.Bounds.Top, plainFirst.Bounds.Top, "A normal popup menu should remain vertical.");

			// Right is a menu-bar-only option in AHK (MENU_TYPE_BAR), so a popup reports it as an invalid option.
			var right = (ToolStripMenuItem)menuBar.Add("Right", callback, "Right");
			Assert.That(right.Alignment, Is.EqualTo(ToolStripItemAlignment.Right));
			Assert.IsTrue(Keysharp.Builtins.Menu.GetPresentation(right).Right);
			var notRight = Assert.Throws<KeysharpException>(() => plainMenu.Add("NotRight", callback, "Right"));
			Assert.IsInstanceOf<ValueError>(notRight.UserError);

			// A submenu's drop-down is created on demand and must still get the Keysharp renderer. It reports
			// its owner's renderer rather than its own, so it also must not be mistaken for an already
			// initialized menu and left without column handling.
			var subFirst = (ToolStripMenuItem)subMenu.Add("First", callback);
			var subSecond = (ToolStripMenuItem)subMenu.Add("Second", callback, "BarBreak");
			var subItem = (ToolStripMenuItem)menuBar.Add("Sub", subMenu);
			Assert.That(subItem.DropDown.Renderer, Is.SameAs(menuBar.MenuStrip.Renderer));
			OpenAndClose(subItem.DropDown);
			Assert.IsTrue(((FlowLayoutSettings)subItem.DropDown.LayoutSettings).WrapContents);
			Assert.Greater(subSecond.Bounds.Left, subFirst.Bounds.Left, "A menu bar's submenu must get columns too.");
		}
		finally
		{
			menu.MenuItem.Dispose();
			plainMenu.MenuItem.Dispose();
			subMenu.MenuItem.Dispose();
			menuBar.MenuStrip.Dispose();
			menuBar.MenuItem.Dispose();
		}
	}

	// Raises Opening/Closed exactly as a real display would, without leaving a popup on screen.
	private static void OpenAndClose(ToolStripDropDown menu)
	{
		menu.Show(new Point(0, 0));
		menu.Close();
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void WinSetStyle()
	{
		using var form = new Form { Text = nameof(WinSetStyle) };
		var handle = form.Handle;
		var oldDetectHiddenWindows = A_DetectHiddenWindows;
		var originalStyle = WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_STYLE).ToInt64();
		var originalExStyle = WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_EXSTYLE).ToInt64();
		var newStyle = originalStyle ^ WindowsAPI.WS_DISABLED;

		try
		{
			A_DetectHiddenWindows = true;
			_ = WindowX.WinSetStyle(newStyle, $"ahk_id {handle.ToInt64()}");

			Assert.That(WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_STYLE).ToInt64(), Is.EqualTo(newStyle));
			Assert.That(WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_EXSTYLE).ToInt64(), Is.EqualTo(originalExStyle));
		}
		finally
		{
			_ = WindowsAPI.SetWindowLongPtr(handle, WindowsAPI.GWL_STYLE, new nint(originalStyle));
			_ = WindowsAPI.SetWindowLongPtr(handle, WindowsAPI.GWL_EXSTYLE, new nint(originalExStyle));
			A_DetectHiddenWindows = oldDetectHiddenWindows;
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void WinSetExStyle()
	{
		using var form = new Form { Text = nameof(WinSetExStyle) };
		var handle = form.Handle;
		var oldDetectHiddenWindows = A_DetectHiddenWindows;
		var originalStyle = WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_STYLE).ToInt64();
		var originalExStyle = WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_EXSTYLE).ToInt64();
		var newExStyle = originalExStyle ^ WindowsAPI.WS_EX_TOOLWINDOW;

		try
		{
			A_DetectHiddenWindows = true;
			_ = WindowX.WinSetExStyle(newExStyle, $"ahk_id {handle.ToInt64()}");

			Assert.That(WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_STYLE).ToInt64(), Is.EqualTo(originalStyle));
			Assert.That(WindowsAPI.GetWindowLongPtr(handle, WindowsAPI.GWL_EXSTYLE).ToInt64(), Is.EqualTo(newExStyle));
		}
		finally
		{
			_ = WindowsAPI.SetWindowLongPtr(handle, WindowsAPI.GWL_STYLE, new nint(originalStyle));
			_ = WindowsAPI.SetWindowLongPtr(handle, WindowsAPI.GWL_EXSTYLE, new nint(originalExStyle));
			A_DetectHiddenWindows = oldDetectHiddenWindows;
		}
	}

	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void NativeInputBox()
	{
		if (Script.IsHeadless)
			Assert.Ignore("InputBox requires an interactive desktop session.");

		const int probeMessage = 0xB035;
		var title = $"Keysharp InputBox probe {Guid.NewGuid():N}";
		nint dialogHandle = 0;
		string dialogClass = null;
		var managedPeer = true;
		Exception callbackFailure = null;
		var initHandler = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, hwndArg) =>
		{
			_ = hwndArg.TryCoerceLong(out var hwndValue);
			var hwnd = unchecked((nint)hwndValue);

			try
			{
				if (dialogHandle == 0)
				{
					dialogHandle = hwnd;
					dialogClass = WindowsAPI.GetClassName(hwnd);
					managedPeer = Control.FromHandle(hwnd) != null;

					//Posted so it arrives after InitializeDialog has populated the controls.
					if (!WindowsAPI.PostMessage(hwnd, probeMessage, 0, 0))
						throw new InvalidOperationException("Could not post the InputBox probe message.");
				}
			}
			catch (Exception ex)
			{
				callbackFailure ??= ex;
				_ = WindowsAPI.PostMessage(hwnd, WindowsAPI.WM_CLOSE, 0, 0);
			}

			return "";
		}));
		var probeHandler = new KeysharpFunc((Func<object, object, object, object, object>)((_, _, _, hwndArg) =>
		{
			_ = hwndArg.TryCoerceLong(out var hwndValue);
			var hwnd = unchecked((nint)hwndValue);

			if (hwnd == dialogHandle)
			{
				try
				{
					var edit = WindowsAPI.GetDlgItem(hwnd, InputDialog.InputEditId);

					if (edit == 0 || !WindowsAPI.SetWindowText(edit, "typed value"))
						throw new InvalidOperationException("Could not update the native InputBox edit control.");
				}
				catch (Exception ex)
				{
					callbackFailure ??= ex;
				}
				finally
				{
					_ = WindowsAPI.PostMessage(hwnd, WindowsAPI.WM_COMMAND, InputDialog.OkId, 0);
				}
			}

			return "";
		}));

		_ = Keysharp.Builtins.Flow.OnMessage(WindowsAPI.WM_INITDIALOG, initHandler);
		_ = Keysharp.Builtins.Flow.OnMessage(probeMessage, probeHandler);

		try
		{
			//Safety net so a regression cannot leave a modal dialog waiting for a human.
			using var watchdog = new System.Threading.Timer(_ =>
			{
				var hwnd = WindowsAPI.FindWindow(null, title);

				if (hwnd != 0)
					_ = WindowsAPI.PostMessage(hwnd, WindowsAPI.WM_CLOSE, 0, 0);
			}, null, 2000, 100);
			var okResult = Dialogs.InputBox("Native InputBox probe", title, "", "initial value");
			var timeoutResult = Dialogs.InputBox("Native InputBox probe", title, "t0.05", "kept value");

			if (callbackFailure != null)
				Assert.Fail(callbackFailure.ToString());

			Assert.That(dialogClass, Is.EqualTo("#32770"), "the InputBox must be a native dialog whose messages reach OnMessage");
			Assert.That(managedPeer, Is.False, "the InputBox must not be a decorated WinForms window");
			Assert.That(InputBoxProperty(okResult, "Result"), Is.EqualTo("OK"));
			Assert.That(InputBoxProperty(okResult, "Value"), Is.EqualTo("typed value"));
			Assert.That(InputBoxProperty(timeoutResult, "Result"), Is.EqualTo("Timeout"));
			Assert.That(InputBoxProperty(timeoutResult, "Value"), Is.EqualTo("kept value"));
		}
		finally
		{
			_ = Keysharp.Builtins.Flow.OnMessage(WindowsAPI.WM_INITDIALOG, initHandler, 0L);
			_ = Keysharp.Builtins.Flow.OnMessage(probeMessage, probeHandler, 0L);
		}
	}

	private static string InputBoxProperty(KeysharpObject result, string property)
		=> Script.GetPropertyValue(result, property).TryCoerceString(out var text) ? text : "";
#endif

#if LINUX
	[Test, Category("Gui")]
	public void GtkMenuOptions()
	{
		SkipIfUiInitializationBlocked("Test requires a live GTK application.");
		var callback = new KeysharpFunc((Func<object, object, object, object>)((_, _, _) => 0L));
		var menu = new Keysharp.Builtins.Menu();
		var menuBar = new Keysharp.Builtins.MenuBar();
		var first = (ToolStripMenuItem)menu.Add("First", callback);
		var second = (ToolStripMenuItem)menu.Add("Second", callback, "Radio BarBreak RTL");
		_ = menu.Check("Second");
		menu.MenuItem.Refresh();

		var nativeFirst = (Gtk.MenuItem)first.EtoItem.ControlObject;
		var nativeSecond = (Gtk.CheckMenuItem)second.EtoItem.ControlObject;
		var nativeMenu = (Gtk.Menu)menu.MenuItem.EtoMenu.ControlObject;
		using var firstColumn = nativeMenu.ChildGetProperty(nativeFirst, "left-attach");
		using var secondColumn = nativeMenu.ChildGetProperty(nativeSecond, "left-attach");

		Assert.IsTrue(nativeSecond.DrawAsRadio);
		Assert.AreEqual(Gtk.TextDirection.Rtl, nativeSecond.Direction);
		//The label carries the direction as well, because that is what right-aligns the item's text.
		Assert.AreEqual(Gtk.TextDirection.Rtl, nativeSecond.Child.Direction);
		Assert.AreEqual(Gtk.TextDirection.Ltr, nativeFirst.Child.Direction);
		//Columns must be adjacent: a spacer column would be as wide as a column of text.
		Assert.AreEqual(0U, Convert.ToUInt32(firstColumn.Val));
		Assert.AreEqual(1U, Convert.ToUInt32(secondColumn.Val));
		//The BarBreak divider is a border on the column's own items rather than a widget of its own.
		Assert.IsTrue(nativeSecond.StyleContext.HasClass(UnixMenuPresentation.BarBreakStyleClass));
		Assert.IsFalse(nativeFirst.StyleContext.HasClass(UnixMenuPresentation.BarBreakStyleClass));

		_ = menu.Add("Third", callback);
		Assert.AreSame(nativeFirst, first.EtoItem.ControlObject);
		_ = menu.Add("Second", callback, "-BarBreak");
		using var clearedColumn = nativeMenu.ChildGetProperty(second.EtoItem.ControlObject as Gtk.Widget, "left-attach");
		Assert.AreEqual(0U, Convert.ToUInt32(clearedColumn.Val));
		Assert.AreSame(nativeFirst, first.EtoItem.ControlObject);
		var sub = new Keysharp.Builtins.Menu();
		var subItem = (ToolStripMenuItem)sub.Add("Child", callback);
		_ = menu.Add("Host", sub);
		var nativeChild = subItem.EtoItem;
		_ = sub.Add("Another", callback);
		Assert.AreSame(nativeChild, subItem.EtoItem);

		var right = (ToolStripMenuItem)menuBar.Add("Right", callback, "Right");
		var nativeRight = (Gtk.MenuItem)right.EtoItem.ControlObject;
		Assert.IsTrue((bool)nativeRight.GetType().GetProperty("RightJustified").GetValue(nativeRight));

		menu.MenuItem.Items.RemoveAt(0);
		Assert.AreEqual(3, menu.MenuItem.EtoMenu.Items.Count);
		_ = menu.Delete();
		Assert.AreEqual(0, menu.MenuItem.EtoMenu.Items.Count);
	}
#endif

#if !WINDOWS
	[TestCase(true), TestCase(false), Category("Gui")]
	public void ListViewClickSelection(bool multiSelect)
	{
		SkipIfUiInitializationBlocked("ListView selection requires a live Eto application.");
		s.InvokeOnUIThread(() =>
		{
			var gui = new Gui();

			try
			{
				var list = (Gui.ListView)gui.Add("ListView", multiSelect ? "w200 h100" : "w200 h100 -Multi", new Keysharp.Builtins.Array("Name"));
				_ = list.Add("Select", "First");
				_ = list.Add("Select", "Second");
				_ = list.Add("", "Third");
				Assert.AreEqual(multiSelect ? 2L : 1L, list.GetCount("Selected"));
				var grid = (KeysharpListView)list.Ctrl;
				var column = ((GridView)grid).Columns[0];

				foreach (var row in new[] { 2, 0, 0 })
				{
					list.Lv_CellClick(grid, new GridCellMouseEventArgs(column, row, 0, grid.Items[row], MouseButtons.Primary, Keys.None, PointF.Empty));
					Assert.AreEqual(1L, list.GetCount("Selected"), "a plain click must replace the selection before native mouse tracking resumes");
					Assert.AreEqual(row + 1L, list.GetNext());
					Assert.AreEqual(row + 1L, list.GetNext(0L, "Focused"));
				}
			}
			finally
			{
				_ = gui.Destroy();
			}
		});
	}

	[Test, Category("Gui")]
	public void MainWindowVisibility()
	{
		SkipIfUiInitializationBlocked("Test requires a live Eto Application (macOS testhost cannot drive AppKit).");
		var shown = false;
		using var mainWindow = new Keysharp.Internals.UI.Unix.MainWindow(s);
		mainWindow.Shown += (_, _) => shown = true;

		mainWindow.InitializeHidden();

		Assert.AreNotEqual(0, mainWindow.NativeHandle);
		Assert.IsFalse(mainWindow.Visible);
		Assert.IsFalse(shown);
	}

	[Test, Category("Gui")]
	public void EtoWindowStyleBits()
	{
		SkipIfUiInitializationBlocked("Test requires a live Eto Application (macOS testhost cannot drive AppKit).");

		using var form = new Eto.Forms.Form
		{
			WindowStyle = Eto.Forms.WindowStyle.Default,
			Closeable = true,
			Resizable = true,
			Minimizable = true,
			Maximizable = true
		};
		var style = EtoWindowStyles.ForWindow(form);

		// A decorated, fully-featured window carries the frame bits scripts test for. It is deliberately
		// NOT Eto's own WindowStyle enum value (Default is 0, None is 1), which collides meaninglessly
		// with the WS_* constants.
		Assert.AreEqual(EtoWindowStyles.WS_CAPTION, style & EtoWindowStyles.WS_CAPTION);
		Assert.AreEqual(EtoWindowStyles.WS_SYSMENU, style & EtoWindowStyles.WS_SYSMENU);
		Assert.AreEqual(EtoWindowStyles.WS_THICKFRAME, style & EtoWindowStyles.WS_THICKFRAME);
		Assert.AreEqual(EtoWindowStyles.WS_MINIMIZEBOX, style & EtoWindowStyles.WS_MINIMIZEBOX);
		Assert.AreEqual(EtoWindowStyles.WS_MAXIMIZEBOX, style & EtoWindowStyles.WS_MAXIMIZEBOX);
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_POPUP, "a decorated window is not a popup");
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_CHILD, "a top-level window is not a child");

		// Clearing the toolkit properties clears exactly the matching bits.
		form.Resizable = false;
		form.Minimizable = false;
		form.Maximizable = false;
		form.Closeable = false;
		style = EtoWindowStyles.ForWindow(form);
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_THICKFRAME);
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_MINIMIZEBOX);
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_MAXIMIZEBOX);
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_SYSMENU);

		// Borderless is the closest thing to a bare WS_POPUP, and drops the caption bits.
		form.WindowStyle = Eto.Forms.WindowStyle.None;
		style = EtoWindowStyles.ForWindow(form);
		Assert.AreEqual(EtoWindowStyles.WS_POPUP, style & EtoWindowStyles.WS_POPUP);
		Assert.AreEqual(0L, style & EtoWindowStyles.WS_CAPTION);

		// Child controls report WS_CHILD plus the visible/enabled state, and never frame bits.
		using var button = new Eto.Forms.Button { Enabled = false };
		var controlStyle = EtoWindowStyles.For(button);
		Assert.AreEqual(EtoWindowStyles.WS_CHILD, controlStyle & EtoWindowStyles.WS_CHILD);
		Assert.AreEqual(EtoWindowStyles.WS_DISABLED, controlStyle & EtoWindowStyles.WS_DISABLED);
		Assert.AreEqual(0L, controlStyle & EtoWindowStyles.WS_CAPTION);
	}
#endif

	[Test, Category("Gui")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void ControlOptionSigns()
	{
		SkipIfUiInitializationBlocked("Parsing control options requires a constructed Gui.");
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			// "In the absence of a preceding sign, a plus sign is assumed; for example, Wrap is the same as
			// +Wrap. By contrast, -Wrap would remove the word-wrapping property." An unrecognized token throws,
			// so merely reaching the assertion proves the signed spellings are accepted.
			Assert.That(gui.ParseOpt("text", "", "Center").halign, Is.EqualTo(Gui.GuiOptions.HorizontalAlignment.Center));
			Assert.That(gui.ParseOpt("text", "", "+Center").halign, Is.EqualTo(Gui.GuiOptions.HorizontalAlignment.Center));
			Assert.That(gui.ParseOpt("text", "", "-Center").halign, Is.EqualTo(Gui.GuiOptions.HorizontalAlignment.Left));
			Assert.That(gui.ParseOpt("text", "", "+Middle").valign, Is.EqualTo(Gui.GuiOptions.VerticalAlignment.Middle));

			Assert.That(gui.ParseOpt("edit", "", "Wrap").wordwrap, Is.True);
			Assert.That(gui.ParseOpt("edit", "", "+Wrap").wordwrap, Is.True);
			Assert.That(gui.ParseOpt("edit", "", "-Wrap").wordwrap, Is.False);
			Assert.That(gui.ParseOpt("edit", "", "-Tabstop").tabstop, Is.False);
			Assert.That(gui.ParseOpt("edit", "", "+ReadOnly").rdonly, Is.True);
			// AHK compares "Multi" exactly, so a signed spelling has to survive but "Multiline" is not an option.
			Assert.That(gui.ParseOpt("edit", "", "xc+10 y+20 h400 w500 +Multi").multiline, Is.True);

			// Hidden/Disabled additionally accept a trailing 1/0, which inverts the sign.
			Assert.That(gui.ParseOpt("edit", "", "Hidden").visible, Is.False);
			Assert.That(gui.ParseOpt("edit", "", "Hidden0").visible, Is.True);
			Assert.That(gui.ParseOpt("edit", "", "-Hidden").visible, Is.True);
			Assert.That(gui.ParseOpt("edit", "", "+Disabled").enabled, Is.False);
			Assert.That(gui.ParseOpt("edit", "", "Disabled0").enabled, Is.True);

			Assert.That(gui.ParseOpt("checkbox", "", "Checked").ischecked, Is.EqualTo(1));
			Assert.That(gui.ParseOpt("checkbox", "", "-Checked").ischecked, Is.Zero);
			Assert.That(gui.ParseOpt("checkbox", "", "Checked-1").ischecked, Is.EqualTo(-1));
			Assert.That(gui.ParseOpt("checkbox", "", "CheckedGray").ischecked, Is.EqualTo(-1));

			// A word option must not be swallowed by a single-letter option that shares its first letter.
			var vscroll = gui.ParseOpt("listbox", "", "+VScroll");
			Assert.That(vscroll.vscroll, Is.True);
			Assert.IsNull(vscroll.name, "VScroll must not be read as the name \"Scroll\"");
			Assert.That(gui.ParseOpt("edit", "", "vMyEdit").name, Is.EqualTo("MyEdit"));
			Assert.That(gui.ParseOpt("listview", "", "SortDesc").sortdesc, Is.True);
			Assert.IsNull(gui.ParseOpt("listview", "", "SortDesc").sort, "SortDesc must not be read as Sort");

			// Icon selects the view for a ListView but the icon index for a Picture.
			Assert.That(gui.ParseOpt("listview", "", "IconSmall").lvview, Is.EqualTo(View.SmallIcon));
			Assert.That(gui.ParseOpt("listview", "", "Icon").lvview, Is.EqualTo(View.LargeIcon));
			Assert.That(gui.ParseOpt("picture", "", "Icon2").iconnumber, Is.EqualTo(1L), "the 1-based icon index is stored 0-based");

			// The sign decides whether a raw style number is added or removed.
			Assert.That(gui.ParseOpt("edit", "", "0x40000").addstyle, Is.EqualTo(0x40000));
			Assert.That(gui.ParseOpt("edit", "", "+0x40000").addstyle, Is.EqualTo(0x40000));
			Assert.That(gui.ParseOpt("edit", "", "-0x40000").remstyle, Is.EqualTo(0x40000));
			Assert.That(gui.ParseOpt("edit", "", "E0x200").addexstyle, Is.EqualTo(0x200));
			Assert.That(gui.ParseOpt("edit", "", "-E0x200").remexstyle, Is.EqualTo(0x200));
			// Styles accumulate rather than overwriting each other.
			Assert.That(gui.ParseOpt("edit", "", "0x40000 0x100").addstyle, Is.EqualTo(0x40000 | 0x100));

			// Type-specific numeric options only apply to their own control type, and are matched by content
			// rather than by span identity, so they still work in the middle of an option string.
			Assert.IsTrue(gui.ParseOpt("datetime", "", "x0 1").dtopt1);
			Assert.IsTrue(gui.ParseOpt("monthcal", "", "x0 4").opt4);
			Assert.That(gui.ParseOpt("edit", "", "4").addstyle, Is.EqualTo(4), "a bare number is a style for other types");
			// GuiControl.Opt() passes the type name as the script spelled it.
			Assert.IsTrue(gui.ParseOpt("DateTime", "", "2").dtopt2);

			// Applying an alignment must cope with control types that have no TextAlign at all: a Slider reads
			// halign as its tick placement instead, and a ProgressBar has no notion of alignment.
			var slider = (Gui.Control)gui.Add("Slider", "w100 +Center Page20 Line10 NoTicks AltSubmit");
			_ = gui.Add("Progress", "w100 +Center");
#if WINDOWS
			Assert.That(((TrackBar)slider.Ctrl).TickStyle, Is.EqualTo(TickStyle.Both), "+Center places a slider's ticks on both sides");
			// Edit-like controls spell TextAlign with the horizontal-only enum.
			Assert.That(((TextBox)((Gui.Control)gui.Add("Edit", "w100 +Center")).Ctrl).TextAlign, Is.EqualTo(System.Windows.Forms.HorizontalAlignment.Center));
			Assert.That(((Label)((Gui.Control)gui.Add("Text", "w100 Center Middle")).Ctrl).TextAlign, Is.EqualTo(ContentAlignment.MiddleCenter));
#endif

			// The sign is stripped before the font tokens are handed to ParseFont().
			var font = gui.ParseOpt("text", "", "+s12 +Bold").fontstyles;
			Assert.IsTrue(font.Contains("s12"), $"expected s12 in \"{font}\"");
			Assert.IsTrue(font.Contains("Bold"), $"expected Bold in \"{font}\"");
			Assert.That(font.Contains('+'), Is.False, "font tokens must reach ParseFont() without their sign");
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void HotkeyControlValue()
	{
		SkipIfUiInitializationBlocked("Reading a Hotkey control's value requires a constructed Gui.");
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var hk = (Gui.Control)gui.Add("Hotkey", "w160");

			// AHK reads the control with HKM_GETHOTKEY, which yields 0 while nothing is set; HotkeyToText()
			// then produces "" because VK 0 has no key name. The control displays "None", but that string
			// must never reach the script - callers test the value against "" to detect "no hotkey".
			Assert.That(hk.Value, Is.Empty, "an empty Hotkey control's value must be blank, not \"None\"");
			Assert.That(hk.Text, Is.Empty, "an empty Hotkey control's text must be blank, not \"None\"");

			hk.Value = "^!a";
			Assert.That(hk.Value, Is.EqualTo("^!a"));

			// HotkeyToText() writes the modifiers as +^! and the key by its AutoHotkey name, whatever order and
			// spelling the hotkey was set with.
			foreach (var (set, expected) in new[]
			{
				("!^+F1", "+^!F1"),
				("^Space", "^Space"),
				("+PgUp", "+PgUp"),
				("^Esc", "^Escape"),
				("Numpad0", "Numpad0"),
				("NumpadEnter", "NumpadEnter"),
				("Enter", "Enter"),
				("Up", "Up"),
				("NumpadUp", "NumpadUp"),
				("^vk41", "^a"),
				("^NoSuchKey", ""),
			})
			{
				hk.Value = set;
				Assert.That(hk.Value, Is.EqualTo(expected), $"Hotkey value set to \"{set}\"");
			}

#if WINDOWS
			// A pressed key is told apart by its scan code where the virtual key is shared: the extended Up
			// of the arrow cluster against the keypad's NumpadUp.
			var hwnd = (nint)(long)hk.Hwnd;
			_ = WindowsAPI.SendMessage(hwnd, WindowsAPI.WM_KEYDOWN, (nint)VK_UP, 0x01480001);
			Assert.That(hk.Value, Is.EqualTo("Up"));
			_ = WindowsAPI.SendMessage(hwnd, WindowsAPI.WM_KEYDOWN, (nint)VK_UP, 0x00480001);
			Assert.That(hk.Value, Is.EqualTo("NumpadUp"));
#endif

			// Assigning "" clears the control, and it reads back blank again rather than round-tripping
			// the "None" it now displays.
			hk.Value = "";
			Assert.That(hk.Value, Is.Empty);

			// AHK's TextToHotkey() maps any unparseable key name - including the displayed "None" - to 0,
			// so assigning "None" clears the control too.
			hk.Value = "^!a";
			hk.Value = "None";
			Assert.That(hk.Value, Is.Empty);
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	[Test, Category("Gui")]
#if WINDOWS
	// Same STA apartment as Theme so the two share a per-test STA thread that is torn down afterward. Otherwise this
	// test's message loop strands a SystemEvents (dark-mode/theming) subscription on the persistent runner thread,
	// and Theme's Application.SetColorMode later deadlocks marshaling a synchronous notification back to it.
	[Apartment(ApartmentState.STA)]
#endif
	public void MsgBox()
	{
		if (Script.IsHeadless)
			Assert.Ignore("MsgBox requires an interactive desktop session.");
#if LINUX
		if (!Keysharp.Internals.Platform.Desktop.IsX11Available)
			Assert.Ignore("Linux MsgBox automation currently requires X11-backed Eto windows.");
#endif

		var (cts, task) = StartMsgBoxAutoAccept();
		KeysharpForm form = null;
		try
		{
			form = CreateMsgBoxHostForm();
			form.Shown += Form_Shown;
			RunMsgBoxHost(form);
		}
		finally
		{
			form?.Close();
			cts.Cancel();
			task.Wait();
		}

		var timeoutForm = CreateMsgBoxHostForm();
		timeoutForm.Shown += TimeoutForm_Shown;
		RunMsgBoxHost(timeoutForm);
	}

	[Test, Category("Gui")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void Theme()
	{
#if WINDOWS
		var originalTheme = Ks.A_GuiTheme.ToString();

		try
		{
			Ks.A_GuiTheme = "Dark";
			Assert.That(Ks.A_GuiTheme, Is.EqualTo("Dark"));

			Ks.A_GuiTheme = "System";
			Assert.That(Ks.A_GuiTheme, Is.EqualTo("System"));

			Ks.A_GuiTheme = "Classic";
			Assert.That(Ks.A_GuiTheme, Is.EqualTo("Classic"));
		}
		finally
		{
			Ks.A_GuiTheme = originalTheme;
		}
#else
		SkipIfUiInitializationBlocked("A_GuiTheme requires an Eto application.");
		var originalTheme = Ks.A_GuiTheme.ToString();
		var app = Application.Instance;
		Assert.IsNotNull(app);
		var originalEtoTheme = app.Theme;

		try
		{
			Ks.A_GuiTheme = "Dark";
			Assert.AreEqual("Dark", Ks.A_GuiTheme);
			Assert.AreEqual(Themes.Dark, app.Theme);

			Ks.A_GuiTheme = "System";
			Assert.AreEqual("System", Ks.A_GuiTheme);
			Assert.AreEqual(Themes.System, app.Theme);

			Ks.A_GuiTheme = "Classic";
			Assert.AreEqual("Classic", Ks.A_GuiTheme);
			Assert.AreEqual(Themes.Light, app.Theme);
		}
		finally
		{
			Ks.A_GuiTheme = originalTheme;
			s.InvokeOnUIThread(() => app.Theme = originalEtoTheme);
		}
#endif
	}

#if LINUX
	[Test, Category("Gui")]
	public void ThemeForegroundTransitions()
	{
		SkipIfUiInitializationBlocked("Theme colors require an Eto application.");
		var originalTheme = Ks.A_GuiTheme;
		var app = Application.Instance;
		var originalEtoTheme = app.Theme;
		string[] types = ["Text", "Button", "CheckBox", "Radio", "Edit", "GroupBox", "Link"];
		Gui gui = null;

		try
		{
			s.InvokeOnUIThread(() =>
			{
				Ks.A_GuiTheme = "Classic";
				gui = new Gui(System.Array.Empty<object>());
				_ = gui.__New();
				_ = gui.SetFont("s10", "Arial");
				var controls = types.Select(type => (Gui.Control)gui.Add(type, "w200 h30", type)).ToArray();
				var lightText = EtoExtensions.GetForeColor(controls[0].Ctrl);
				var explicitBlack = (Gui.Control)gui.Add("Text", "cBlack", "Explicit black");
				var pinnedByOpt = (Gui.Control)gui.Add("Text", null, "Fixed current color");
				var pinnedColor = EtoExtensions.GetForeColor(pinnedByOpt.Ctrl);
				_ = pinnedByOpt.Opt("c" + pinnedColor.ToHex(false));
				_ = gui.SetFont("cRed");
				var inheritedRed = (Gui.Control)gui.Add("Button", null, "Inherited red");

				foreach (var theme in new[] { "Dark", "Classic" })
				{
					Ks.A_GuiTheme = theme;
					app.RunIteration();
					var comparison = new Gui(System.Array.Empty<object>());
					_ = comparison.__New();

					try
					{
						for (var i = 0; i < types.Length; i++)
						{
							var fresh = (Gui.Control)comparison.Add(types[i], "w200 h30", types[i]);
							Assert.AreEqual(EtoExtensions.GetForeColor(fresh.Ctrl), EtoExtensions.GetForeColor(controls[i].Ctrl), $"{types[i]} follows {theme} after creation");
						}

						if (theme == "Dark")
							Assert.AreNotEqual(lightText, EtoExtensions.GetForeColor(controls[0].Ctrl), "the theme must change the text color");

						Assert.AreEqual(Colors.Black, EtoExtensions.GetForeColor(explicitBlack.Ctrl));
						Assert.AreEqual(pinnedColor.ToHex(false), EtoExtensions.GetForeColor(pinnedByOpt.Ctrl).ToHex(false), "Opt must pin a color even when it matches the current theme");
						Assert.AreEqual(Colors.Red, EtoExtensions.GetForeColor(inheritedRed.Ctrl));
					}
					finally
					{
						_ = comparison.Destroy();
					}
				}
			});
		}
		finally
		{
			s.InvokeOnUIThread(() =>
			{
				_ = gui?.Destroy();
				Ks.A_GuiTheme = originalTheme;
				app.Theme = originalEtoTheme;
			});
		}
	}
#endif

#if WINDOWS
	[Test, Category("Gui")]
	[Apartment(ApartmentState.STA)]
	public void ErrorDialogThemeColors()
	{
		var originalTheme = Ks.A_GuiTheme.ToString();

		try
		{
			Ks.A_GuiTheme = "Dark";
			using var dialog = new ErrorDialog(
				$"Message: test{Environment.NewLine}What: test{Environment.NewLine}Stack:{Environment.NewLine}▶test",
				allowContinue: true);
			var mainPanel = (TableLayoutPanel)dialog.Controls[0];
			var paddingPanel = (Panel)mainPanel.GetControlFromPosition(0, 0);
			var richBox = (RichTextBox)paddingPanel.Controls[0];

			Assert.That(paddingPanel.BackColor.ToArgb(), Is.EqualTo(SystemColors.Window.ToArgb()));
			Assert.That(richBox.BackColor.ToArgb(), Is.EqualTo(SystemColors.Window.ToArgb()));
			Assert.That(richBox.ForeColor.ToArgb(), Is.EqualTo(SystemColors.WindowText.ToArgb()));
			Assert.That(richBox.ForeColor.ToArgb(), Is.Not.EqualTo(richBox.BackColor.ToArgb()));
			if (Application.IsDarkModeEnabled)
				Assert.That(richBox.BackColor.ToArgb(), Is.Not.EqualTo(Color.White.ToArgb()));

			var marker = richBox.Text.IndexOf('▶');
			Assert.GreaterOrEqual(marker, 0);
			richBox.Select(marker, 1);
			Assert.That(richBox.SelectionBackColor.ToArgb(), Is.EqualTo(Color.Yellow.ToArgb()));
			Assert.That(richBox.SelectionColor.ToArgb(), Is.EqualTo(Color.Black.ToArgb()));
		}
		finally
		{
			Ks.A_GuiTheme = originalTheme;
		}
	}
#endif

	private void Form_Shown(object sender, EventArgs e)
	{
		var ret = Dialogs.MsgBox("ok, hand, def: 1", MsgBoxTitle, "0 16");
		Assert.That(ret.ToUpper(), Is.EqualTo("OK"));
		ret = Dialogs.MsgBox("ok, hand, def: 1", MsgBoxTitle, 16);
		Assert.That(ret.ToUpper(), Is.EqualTo("OK"));
		ret = Dialogs.MsgBox("ok-cancel, question, def: 2", MsgBoxTitle, "1 32 256");
		Assert.That(ret, Is.EqualTo("Cancel"));
		ret = Dialogs.MsgBox("ok-cancel, question, def: 2", MsgBoxTitle, 1 | 32 | 256);
		Assert.That(ret, Is.EqualTo("Cancel"));
		ret = Dialogs.MsgBox("yes-no-cancel, asterisk/info, def: 1", MsgBoxTitle, "3 64");
		Assert.That(ret, Is.EqualTo("Yes"));
		ret = Dialogs.MsgBox("yes-no-cancel, asterisk/info, def: 1", MsgBoxTitle, 3 | 64);
		Assert.That(ret, Is.EqualTo("Yes"));
		ret = Dialogs.MsgBox("yes-no, asterisk/info, def: 2", MsgBoxTitle, "4 64 256");
		Assert.That(ret, Is.EqualTo("No"));
		ret = Dialogs.MsgBox("yes-no, asterisk/info, def: 2", MsgBoxTitle, 4 | 64 | 256);
		Assert.That(ret, Is.EqualTo("No"));
#if WINDOWS
		ret = Dialogs.MsgBox("abort-retry-ignore, exclamation, def: 3, just: right", MsgBoxTitle, "2 48 512 524288");
		Assert.That(ret, Is.EqualTo("Ignore"));
		ret = Dialogs.MsgBox("abort-retry-ignore, exclamation, def: 3, just: right", MsgBoxTitle, 2 | 48 | 512 | 524288);
		Assert.That(ret, Is.EqualTo("Ignore"));
		ret = Dialogs.MsgBox("retry-cancel, asterisk/info, def: 1", MsgBoxTitle, "5 64");
		Assert.That(ret, Is.EqualTo("Retry"));
		ret = Dialogs.MsgBox("retry-cancel, asterisk/info, def: 1", MsgBoxTitle, 5 | 64);
		Assert.That(ret, Is.EqualTo("Retry"));
		ret = Dialogs.MsgBox("cancel-try-continue, exclamation, def: 1", MsgBoxTitle, "0x36");
		Assert.That(ret, Is.EqualTo("Cancel"));
#endif
		(sender as Form)?.Close();
	}

	private static void TimeoutForm_Shown(object sender, EventArgs e)
	{
		var ret = Dialogs.MsgBox("ok, hand, def: 1, timeout: 0.2", MsgBoxTitle, "0 16 t0.2");
		Assert.That(ret, Is.EqualTo("Timeout"));
		(sender as Form)?.Close();
	}

	private static KeysharpForm CreateMsgBoxHostForm()
	{
#if WINDOWS
		return new KeysharpForm
		{
			Size = new System.Drawing.Size(500, 500),
			StartPosition = FormStartPosition.CenterScreen,
			Text = "MessageBox holder",
		};
#else
		return new KeysharpForm
		{
			Title = "MessageBox holder",
			Size = new Size(500, 500),
		};
#endif
	}

	private static void RunMsgBoxHost(KeysharpForm form)
	{
#if WINDOWS
		Application.Run(form);
#else
		var app = Application.Instance ?? new Application();
		app.MainForm = form;
		form.Show();

		while (form.Visible)
			app.RunIteration();

		if (ReferenceEquals(app.MainForm, form))
			app.MainForm = null;
#endif
	}

	private static (CancellationTokenSource cts, Task task) StartMsgBoxAutoAccept()
	{
		var cts = new CancellationTokenSource();

#if WINDOWS
		var task = Task.Run(() =>
		{
			while (!cts.IsCancellationRequested)
			{
				var wnd = WindowsAPI.FindWindow(null, MsgBoxTitle);

				if (wnd != 0)
				{
					_ = WindowsAPI.SetForegroundWindow(wnd);
					SendKeys.SendWait(" ");

					// Wait for this box to close rather than a fixed time, so the same one is not pressed twice.
					// A keystroke that went nowhere is simply sent again once the wait gives up.
					for (var i = 0; i < 60 && WindowsAPI.IsWindow(wnd); i++)
						Thread.Sleep(5);
				}
				else
					Thread.Sleep(10);
			}
		});
#else
		var responses = new ConcurrentQueue<string>(new[] { "OK", "OK", "Cancel", "Cancel", "Yes", "Yes", "No", "No" });
		var task = Task.Run(() =>
		{
			while (!cts.IsCancellationRequested)
			{
				if (responses.TryPeek(out var response) && TryAcceptActiveMessageBox(response))
					_ = responses.TryDequeue(out _);

				Thread.Sleep(50);
			}
		});
#endif

		return (cts, task);
	}

#if !WINDOWS
	private static bool TryAcceptActiveMessageBox(string expectedResult)
	{
#if LINUX
		var accepted = false;
		Application.Instance.Invoke(() =>
		{
			foreach (var window in Gtk.Window.ListToplevels())
			{
				if (window is not Gtk.MessageDialog dialog || !dialog.Visible || dialog.Title != MsgBoxTitle)
					continue;

				dialog.Respond(expectedResult switch
				{
					"OK" => (int)Gtk.ResponseType.Ok,
					"Cancel" => (int)Gtk.ResponseType.Cancel,
					"Yes" => (int)Gtk.ResponseType.Yes,
					"No" => (int)Gtk.ResponseType.No,
					_ => (int)Gtk.ResponseType.None
				});
				accepted = true;
				break;
			}
		});
		return accepted;
#elif OSX
		var accepted = false;
		Application.Instance.Invoke(() =>
		{
			foreach (var window in AppKit.NSApplication.SharedApplication.Windows)
			{
				if (window?.IsVisible != true || window.Title != MsgBoxTitle)
					continue;

				if (TryClickMacButton(window, expectedResult))
				{
					accepted = true;
					break;
				}
			}
		});
		return accepted;
#else
		return false;
#endif
	}

#if OSX
	private static bool TryClickMacButton(AppKit.NSWindow window, string expectedResult)
	{
		return window.ContentView != null && TryClickMacButton(window.ContentView, expectedResult);
	}

	private static bool TryClickMacButton(AppKit.NSView view, string expectedResult)
	{
		if (view is AppKit.NSButton button && string.Equals(button.Title, expectedResult, StringComparison.OrdinalIgnoreCase))
		{
			button.PerformClick(null);
			return true;
		}

		foreach (var subview in view.Subviews)
		{
			if (TryClickMacButton(subview, expectedResult))
				return true;
		}

		return false;
	}
#endif
#endif

	[Test, Category("Gui"), Category("Internal"), Category("Curated"), NonParallelizable]
	public void ControlListLookupHelpersMatchExactAndPrefix()
	{
		var items = new[] { "Alpha", "Beta", "Beta Two", "Gamma" };
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.FindExactListItemIndex(items, "beta"), Is.EqualTo(1));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.FindExactListItemIndex(items, "Be"), Is.EqualTo(-1));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.FindPrefixListItemIndex(items, "be"), Is.EqualTo(1));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.FindPrefixListItemIndex(items, "Beta "), Is.EqualTo(2));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.FindPrefixListItemIndex(items, "Delta"), Is.EqualTo(-1));
	}

#if OSX
	[Test, Category("Gui"), Category("Internal"), Category("Curated"), NonParallelizable]
	public void ControlClickMapsMacButtonsAndWheelInputs()
	{
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_LBUTTON, out var isWheel, out _, out _, out var btn), Is.True);
		Assert.That((isWheel, btn), Is.EqualTo((false, 1u)));
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_RBUTTON, out isWheel, out _, out _, out btn), Is.True);
		Assert.That((isWheel, btn), Is.EqualTo((false, 2u)));
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_XBUTTON2, out isWheel, out _, out _, out btn), Is.True);
		Assert.That((isWheel, btn), Is.EqualTo((false, 5u)));

		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_WHEEL_UP, out isWheel, out var delta, out var horiz, out _), Is.True);
		Assert.That((isWheel, horiz, delta), Is.EqualTo((true, false, (short)120)));
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_WHEEL_DOWN, out isWheel, out delta, out horiz, out _), Is.True);
		Assert.That((isWheel, horiz, delta), Is.EqualTo((true, false, (short)-120)));
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_WHEEL_LEFT, out isWheel, out delta, out horiz, out _), Is.True);
		Assert.That((isWheel, horiz, delta), Is.EqualTo((true, true, (short)-120)));
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_WHEEL_RIGHT, out isWheel, out delta, out horiz, out _), Is.True);
		Assert.That((isWheel, horiz, delta), Is.EqualTo((true, true, (short)120)));
		Assert.That(Keysharp.Internals.Os.Unix.ControlManager.TryMapMacControlClickInput(0x41, out _, out _, out _, out _), Is.False);
	}
#endif

//MacControlSelector lives under Internals/Window/MacOS, which Linux builds leave out.
#if !LINUX
	[Test, Category("Gui"), Category("Internal"), Category("Curated"), NonParallelizable]
	public void MacControlSelectorIdentifiesComboAndPopUpRoles()
	{
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsComboOrPopUpRole("AXComboBox"), Is.True);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsComboOrPopUpRole("AXPopUpButton"), Is.True);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsComboOrPopUpRole("AXList"), Is.False);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsComboOrPopUpRole(null), Is.False);
	}

	[Test, Category("Gui"), Category("Internal"), Category("Curated"), NonParallelizable]
	public void MacControlSelectorCollectsWindowTextsWithCheckboxCaption()
	{
		var candidates = new[]
		{
			new Keysharp.Internals.Window.MacOS.MacControlCandidate("AXStaticText", "", "", "", "Prefs"),
			new Keysharp.Internals.Window.MacOS.MacControlCandidate("AXTextField", "", "", "", "hello world"),
			new Keysharp.Internals.Window.MacOS.MacControlCandidate("AXCheckBox", "Enable Auto", "", "", "1"),
			new Keysharp.Internals.Window.MacOS.MacControlCandidate("AXButton", "Save", "", "", "")
		};

		var lines = Keysharp.Internals.Window.MacOS.MacControlSelector.CollectWindowTexts("Prefs", candidates);
		Assert.That(lines, Is.EqualTo(new[] { "Prefs", "hello world", "Enable Auto", "Save" }));
	}

	[Test, Category("Gui"), Category("Internal"), Category("Curated"), NonParallelizable]
	public void ControlManagerTextEditHelpersComputeLinesColumnsAndPaste()
	{
		const string sample = "alpha\r\nbeta\ngamma";
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.CountTextLines(sample), Is.EqualTo(3));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryGetTextLine(sample, 1, out var l1, out _), Is.True);
		Assert.That(l1, Is.EqualTo("alpha"));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryGetTextLine(sample, 3, out var l3, out _), Is.True);
		Assert.That(l3, Is.EqualTo("gamma"));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryGetTextLine(sample, 4, out _, out var total), Is.False);
		Assert.That(total, Is.EqualTo(3));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.ComputeLineFromOffset(sample, 9), Is.EqualTo(2));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.ComputeColFromOffset(sample, 9), Is.EqualTo(3));
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.ApplyTextPaste("hello world", 6, 5, "macOS"), Is.EqualTo("hello macOS"));
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsTextEditRole("AXTextField"), Is.True);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsTextEditRole("AXTextArea"), Is.True);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsTextEditRole("AXButton"), Is.False);
	}

	[Test, Category("Gui"), Category("Internal"), Category("Curated"), NonParallelizable]
	public void ControlManagerListViewHelpersParseOptionsAndFormatRows()
	{
		var rows = new IReadOnlyList<string>[]
		{
			["Alice", "Admin"],
			["Bob", "User"],
			["Cara", "Guest"]
		};
		var selected = new[] { 0, 2 };

		var allOpts = Keysharp.Internals.Os.ControlManagerBase.ParseListViewQueryOptions("");
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryEvaluateListViewRows(rows, 2, 1, selected, in allOpts, out var allRes, out _), Is.True);
		Assert.That(allRes, Is.EqualTo("Alice\tAdmin\nBob\tUser\nCara\tGuest"));

		var selCol2 = Keysharp.Internals.Os.ControlManagerBase.ParseListViewQueryOptions("Selected Col2");
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryEvaluateListViewRows(rows, 2, 1, selected, in selCol2, out var selColRes, out _), Is.True);
		Assert.That(selColRes, Is.EqualTo("Admin\nGuest"));

		var countFocused = Keysharp.Internals.Os.ControlManagerBase.ParseListViewQueryOptions("Count Focused");
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryEvaluateListViewRows(rows, 2, 1, selected, in countFocused, out var countFocusedRes, out _), Is.True);
		Assert.That(countFocusedRes, Is.EqualTo(2L));

		var countCols = Keysharp.Internals.Os.ControlManagerBase.ParseListViewQueryOptions("Count Col");
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryEvaluateListViewRows(rows, 2, 1, selected, in countCols, out var countColsRes, out _), Is.True);
		Assert.That(countColsRes, Is.EqualTo(2L));

		var badCol = Keysharp.Internals.Os.ControlManagerBase.ParseListViewQueryOptions("Col3");
		Assert.That(Keysharp.Internals.Os.ControlManagerBase.TryEvaluateListViewRows(rows, 2, 1, selected, in badCol, out _, out var colCount), Is.False);
		Assert.That(colCount, Is.EqualTo(2));

		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsListViewRole("AXTable"), Is.True);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsListViewRole("AXOutline"), Is.True);
		Assert.That(Keysharp.Internals.Window.MacOS.MacControlSelector.IsListViewRole("AXButton"), Is.False);
	}
#endif

	[Test, Category("Internal"), Category("Curated")]
	public void ControlManagerMergeControlMoveBoundsMergesOmittedAxes()
	{
		var current = new Rectangle(120, 240, 80, 30);
		var origin = new Point(100, 200);

		var posOnly = Keysharp.Internals.Os.ControlManagerBase.MergeControlMoveBounds(
			current, origin, 45, int.MinValue, int.MinValue, 60, out var setPos, out var setSize);
		Assert.IsTrue(setPos);
		Assert.IsTrue(setSize);
		Assert.That(posOnly, Is.EqualTo(new Rectangle(145, 240, 80, 60)));

		var sizeOnly = Keysharp.Internals.Os.ControlManagerBase.MergeControlMoveBounds(
			current, origin, int.MinValue, int.MinValue, 150, int.MinValue, out var setPos2, out var setSize2);
		Assert.IsFalse(setPos2);
		Assert.IsTrue(setSize2);
		Assert.That(sizeOnly, Is.EqualTo(new Rectangle(120, 240, 150, 30)));
	}

	[Test, Category("Internal"), Category("Curated")]
	public void ControlManagerMacAccessibilityVisibleHelperChecksHiddenAndBounds()
	{
		Assert.IsTrue(Keysharp.Internals.Os.ControlManagerBase.IsMacAccessibilityControlVisible(false, false, new Rectangle(10, 20, 80, 24)));
		Assert.IsTrue(Keysharp.Internals.Os.ControlManagerBase.IsMacAccessibilityControlVisible(true, false, new Rectangle(10, 20, 80, 24)));
		Assert.IsFalse(Keysharp.Internals.Os.ControlManagerBase.IsMacAccessibilityControlVisible(true, true, new Rectangle(10, 20, 80, 24)));
		Assert.IsFalse(Keysharp.Internals.Os.ControlManagerBase.IsMacAccessibilityControlVisible(false, false, new Rectangle(10, 20, 0, 24)));
	}

	[Test, Category("Internal"), Category("Curated")]
	public void ControlManagerResolveToggleValueComputesOnOffAndToggleStates()
	{
		Assert.IsTrue(Keysharp.Internals.Os.ControlManagerBase.ResolveToggleValue(ToggleValueType.On, false));
		Assert.IsFalse(Keysharp.Internals.Os.ControlManagerBase.ResolveToggleValue(ToggleValueType.Off, true));
		Assert.IsTrue(Keysharp.Internals.Os.ControlManagerBase.ResolveToggleValue(ToggleValueType.Toggle, false));
		Assert.IsFalse(Keysharp.Internals.Os.ControlManagerBase.ResolveToggleValue(ToggleValueType.Toggle, true));
	}
}
