namespace Keysharp.Tests;

/// <summary>
/// The window-icon loader and the Taskbar surface. Everything here is headless: no window is shown, so these
/// stay in the curated set. What a shell actually draws cannot be asserted from a test and is not attempted.
/// </summary>
[Category("Internal")]
public class IconInternals : TestRunner
{
	private static string Asset(string name)
		=> Path.Combine(RepositoryRoot, "assets", name);

	/// <summary>
	/// The point of LoadIconSet over LoadImage: a multi-size .ico keeps all of its frames, so the toolkit can
	/// pick one per slot instead of scaling a single frame into both. LoadImage is asserted alongside it,
	/// because "the loader we already had would have done" is the claim this whole path rests on.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void IconSetKeepsEveryFrameWhereLoadImageDoesNot()
	{
		using var icon = ImageHelper.LoadIconSet(Asset("Keysharp.ico"), 0L);
		Assert.That(icon, Is.Not.Null);
		Assert.Greater(FrameCount(icon), 1, "a multi-size .ico must not be collapsed to one frame");
		var (bmp, single) = ImageHelper.LoadImage(Asset("Keysharp.ico"), 0, 0, 0L);
		using (bmp)
			Assert.That(FrameCount(single as Icon), Is.EqualTo(1), "LoadImage collapses; that is why LoadIconSet exists");
	}

	/// <summary>
	/// The module path extracts through PrivateExtractIcons and then destroys the handle it was given, so the
	/// icon that comes back has to be a copy which still works afterwards.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void ModuleIconSurvivesTheHandleItWasExtractedFrom()
	{
#if WINDOWS
		using var icon = ImageHelper.LoadIconSet(@"C:\Windows\System32\shell32.dll", 173L, 32);
		Assert.That(icon, Is.Not.Null);
		Assert.That(icon.Width, Is.EqualTo(32));
		using var bmp = icon.ToBitmap();//Would fail on a destroyed handle.
		Assert.That(bmp.Width, Is.EqualTo(32));
#else
		Assert.Ignore("Addressing a module's icons by index is a Windows facility.");
#endif
	}

	/// <summary>
	/// The ExtractIcon fallback releases the handle it extracted, and disposing the icon it returns releases the copy.
	/// Each leaked handle is a USER object of this process, so a leak shows in their count.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void ExtractedIconReleasesItsHandle()
	{
#if WINDOWS
		const int calls = 64;
		var shell32 = Path.Combine(Environment.SystemDirectory, "shell32.dll");
		using var self = Process.GetCurrentProcess();
		long before = GetGuiResources(self.Handle, UserObjects);

		for (var i = 0; i < calls; i++)
		{
			using var icon = GuiHelper.GetIcon(shell32, 0);
			Assert.That(icon, Is.Not.Null);
			using var bmp = icon.ToBitmap();//Would fail on a destroyed handle.
			Assert.That(bmp.Width, Is.GreaterThan(0));
		}

		Assert.That(GetGuiResources(self.Handle, UserObjects) - before, Is.LessThan(calls / 2), "each extracted icon handle must be destroyed");
#else
		Assert.Ignore("ExtractIcon is a Windows facility.");
#endif
	}

#if WINDOWS
	private const uint UserObjects = 1;

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern uint GetGuiResources(nint process, uint flags);
#endif

	/// <summary>
	/// The requested size reaches the icon, which is what decides the large icon a window shows. A source
	/// carrying fixed sizes supplies the nearest one it has -- Keysharp.ico has a 48 but no 40 -- while one
	/// that is resampled anyway lands exactly.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void IconSetLoadsAtTheRequestedSize()
	{
		using var unsized = ImageHelper.LoadIconSet(Asset("Keysharp.ico"), 0L);
		using var sized = ImageHelper.LoadIconSet(Asset("Keysharp.ico"), 0L, 48);
		Assert.That(sized, Is.Not.Null);
		Assert.That(sized.Width, Is.EqualTo(48), "a size the file carries is the size given");
		Assert.That(sized.Width, Is.Not.EqualTo(unsized.Width), "and it is the request that changed it, not the default");
		using var png = ImageHelper.LoadIconSet(Asset("Keysharp.png"), 0L, 40);
		Assert.That(png, Is.Not.Null);
		Assert.That(png.Width, Is.EqualTo(40), "a resampled source lands exactly on the request");
	}

	/// <summary>
	/// A bad source answers null rather than throwing, so the callers can raise a ValueError naming the source
	/// instead of letting a decoder's own exception type escape.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void IconSetReturnsNullForABadSource()
	{
		Assert.IsNull(ImageHelper.LoadIconSet(Path.Combine(Path.GetTempPath(), "keysharp-no-such-icon.ico"), 0L));
		Assert.IsNull(ImageHelper.LoadIconSet("", 0L));
	}

	/// <summary>
	/// The state vocabulary belongs to the script, not to whatever the internal enum members happen to be
	/// called, so a number or a comma list must be refused rather than quietly accepted.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void TaskbarRejectsAnUnknownProgressState()
	{
		//A handle that names no window is fine here: nothing is drawn, because the state never validates.
		var bar = new Ks.KeysharpTaskbar([1L]);
		_ = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => bar.SetProgressState("8"));
		_ = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => bar.SetProgressState("Normal,Error"));
		_ = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => bar.SetProgressState(""));
	}

#if LINUX
	[Test, Category("Gui"), Category("Curated")]
	public void LinuxApplicationIdControlsWindowAndTaskbarIdentity()
	{
		const string variable = "DESKTOP_ENTRY";
		var previous = Environment.GetEnvironmentVariable(variable);

		try
		{
			Environment.SetEnvironmentVariable(variable, null);
			Assert.AreEqual("keysharp.desktop", LinuxDesktopIdentity.DesktopEntryId);
			Assert.AreEqual("keysharp", LinuxDesktopIdentity.ApplicationId);
			Environment.SetEnvironmentVariable(variable, " example.product ");
			Assert.AreEqual("example.product.desktop", LinuxDesktopIdentity.DesktopEntryId);
			Assert.AreEqual("example.product", LinuxDesktopIdentity.ApplicationId);
			Environment.SetEnvironmentVariable("DESKTOP_ENTRY", "example.product.desktop");
			Assert.AreEqual("example.product.desktop", LinuxDesktopIdentity.DesktopEntryId);
			Assert.AreEqual("example.product", LinuxDesktopIdentity.ApplicationId);
			Assert.AreEqual("declared.product.desktop",
				LinuxDesktopIdentity.ResolveDesktopEntryId(null, "declared.product"));
			Assert.AreEqual("declared.product.desktop",
				LinuxDesktopIdentity.ResolveDesktopEntryId("environment.product", "declared.product"));
		}
		finally
		{
			Environment.SetEnvironmentVariable(variable, previous);
		}
	}
#endif

	/// <summary>
	/// The flagship example on the Gui.Icon page: an icon copied from one window to another. It only works
	/// because the getter hands back an Image the setter accepts, which is the whole reason for that type.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void GuiIconRoundTripsThroughImage()
	{
		SkipIfUiInitializationBlocked("Reading a window icon requires a constructed Gui.");
		var first = new Gui(System.Array.Empty<object>());
		_ = first.__New();
		var second = new Gui(System.Array.Empty<object>());
		_ = second.__New();

		try
		{
			_ = first.SetIcon(Asset("Keysharp_s.ico"), null, "w48");
			Assert.IsInstanceOf<Ks.KeysharpImage>(first.Icon, "the getter answers with an Image, not a handle");
			second.Icon = first.Icon;
			Assert.IsInstanceOf<Ks.KeysharpImage>(second.Icon, "which the setter then accepts");
			//"*" goes back to the shared script icon, which the window must not then treat as its own.
			_ = first.SetIcon("*");
			Assert.That(first.form.Icon, Is.SameAs(Script.TheScript.scriptIcon));
		}
		finally
		{
			_ = first.Destroy();
			_ = second.Destroy();
		}

		//The window that went back to the script icon has just been destroyed. If it had taken ownership of
		//that shared icon, destroying it would have disposed the one the tray and every other window use.
		using var stillGood = Script.TheScript.scriptIcon.ToBitmap();
		Assert.Greater(stillGood.Width, 0, "Destroy must not have disposed the shared script icon");
	}

	/// <summary>
	/// A source that cannot be read is a ValueError naming it, not whatever the decoder happened to throw.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
#if WINDOWS
	[Apartment(ApartmentState.STA)]
#endif
	public void GuiSetIconRejectsABadSource()
	{
		SkipIfUiInitializationBlocked("Setting a window icon requires a constructed Gui.");
		var gui = new Gui(System.Array.Empty<object>());
		_ = gui.__New();

		try
		{
			var missing = Path.Combine(Path.GetTempPath(), "keysharp-no-such-icon.ico");
			var ex = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => gui.SetIcon(missing));
			Assert.IsTrue(ex.Message.Contains("keysharp-no-such-icon"), "the error has to name the source");
		}
		finally
		{
			_ = gui.Destroy();
		}
	}

	/// <summary>
	/// A Taskbar with no window to decorate is a programming mistake, not a silent no-op.
	/// </summary>
	[Test, Category("Gui"), Category("Curated")]
	public void TaskbarRejectsAnEmptyHandle() => _ = Assert.Throws<Keysharp.Builtins.KeysharpException>(() => new Ks.KeysharpTaskbar([0L]));

	/// <summary>
	/// The same surface as a script sees it. Everything above calls C# directly, which skips the binder --
	/// and Taskbar is the first class here to give one script name both a class member and an instance
	/// member, so that dispatch is worth exercising for real rather than reasoning about.
	/// </summary>
	[Test, Category("Gui"), Category("Curated"), NonParallelizable]
	public void ScriptSurfaceBinds()
	{
		SkipIfUiInitializationBlocked("Creating an AppKit window requires OS thread 1.");
		Assert.IsTrue(TestScript("gui-icon-taskbar", false));
	}

	/// <summary>
	/// #NoTrayIcon suppresses the tray icon, not the icon: as in AutoHotkey the file is still loaded and still
	/// becomes the script's, which is what a GUI window created afterwards wears.
	/// </summary>
	[Test, Category("Gui"), Category("Curated"), NonParallelizable]
	public void TraySetIconAppliesUnderNoTrayIcon()
	{
		var script = Script.TheScript;
		var noTray = script.NoTrayIcon;
		var previousFile = Accessors.A_IconFile;
		var previousNumber = Accessors.A_IconNumber;
		var previousIcon = script.customIcon;

		try
		{
			script.NoTrayIcon = true;
			_ = ToolTips.TraySetIcon(Asset("Keysharp_s.ico"));
			Assert.That(script.customIcon, Is.Not.Null, "the icon is loaded even when the tray is suppressed");
			Assert.That(script.scriptIcon, Is.SameAs(script.customIcon));
			Assert.That(Accessors.A_IconFile, Is.EqualTo(Asset("Keysharp_s.ico")));
			Assert.That(Accessors.A_IconNumber, Is.EqualTo(1L), "an omitted icon number reads back as 1, not unset");
			_ = ToolTips.TraySetIcon("*");
			Assert.IsNull(script.customIcon, "'*' goes back to the default icon");
		}
		finally
		{
			script.customIcon = previousIcon;
			Accessors.A_IconFile = previousFile;
			Accessors.A_IconNumber = previousNumber;
			script.NoTrayIcon = noTray;
		}
	}

	private static int FrameCount(Icon icon)
	{
#if WINDOWS
		using var ms = new MemoryStream();
		icon.Save(ms);
		return BitConverter.ToInt16(ms.ToArray(), 4);
#else
		return icon.Frames.Count();
#endif
	}
}
