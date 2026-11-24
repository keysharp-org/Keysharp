

using Keysharp.Builtins;
using Keysharp.Components.Input;
#if WINDOWS
using Keysharp.Builtins.COM;
#endif

[assembly: InternalsVisibleTo("Keysharp")]
[assembly: InternalsVisibleTo("Keysharp.Tests")]
[assembly: InternalsVisibleTo("Keysharp.Benchmark")]
[assembly: InternalsVisibleTo("Keyview")]
[assembly: InternalsVisibleTo("Keysharp.Components.Scripting.Parser")]
[assembly: InternalsVisibleTo("Keysharp.Components.Scripting.Compiler")]

namespace Keysharp.Runtime
{
	/// <summary>
	/// Owns all runtime state and services for one running script. One engine per process: the script-facing
	/// static entry points reach their state through <see cref="TheScript"/>, and a replacement engine simply
	/// publishes itself over the retired one. Anything that receives a callback from OUTSIDE script execution
	/// (a window proc, an input hook, a COM sink, a native tap, a deferred registration) stores its owner
	/// instead, because there is nothing ambient to consult on those threads; everything else reads TheScript.
	/// <para>
	/// Naming for a stored reference: <c>script</c> when the type is a COMPONENT of the Script (HookThread,
	/// Threads, Variables, HotstringManager, KeyboardMouseSender…), <c>owner</c> when it is a callback boundary
	/// or platform service owned BY one (event backends, overlays, dialogs, taps, clipboards, the destructor
	/// pump). The distinction is which direction the "belongs to" points.</para>
	/// </summary>
	public partial class Script : IDisposable
	{
		internal static bool dpimodeset;//This should be done once per process, so it can be static.
#if WINDOWS
		private static int screenSystemEventsInitialized;
#endif
#if !WINDOWS
			private static Encoding enc1252 = Encoding.Default;
			private static bool etoAppConfigured;
#endif

		/// <summary>
		/// The scheduler serving the script's logical main thread. Its
		/// <see cref="ScriptEventScheduler.DispatchContext"/> is what marshals a callback onto that thread.
		/// </summary>
		internal ScriptEventScheduler MainEventScheduler => mainEventScheduler;
		internal bool IsDisposed => Volatile.Read(ref disposeStarted) != 0;

		/// <summary>
		/// SynchronizationContext for dispatching genuine UI-framework operations (Show/Hide, native dialogs,
		/// control creation) onto the thread the UI framework demands. Backed by
		/// <see cref="WindowsFormsSynchronizationContext"/>/<see cref="EtoSynchronizationContext"/>, set up by
		/// <see cref="InitializeUIThreadContext"/>.
		/// <para>
		/// Null when there is no UI framework (headless), which is what <c>Gui</c> already tests for. It must
		/// never be set to a scheduler's own DispatchContext: this field means "somewhere else to marshal
		/// to", so pointing it at our own scheduler makes a cross-thread call arrive back where it started --
		/// <see cref="ScriptEventScheduler.InvokeSynchronous"/> would delegate here and be delegated straight
		/// back, recursing until the stack is gone.</para>
		/// </summary>
		public SynchronizationContext UIThreadContext;

		private ScriptEventScheduler mainEventScheduler;

		internal readonly uint NativeMainThreadID;
		internal readonly int ManagedMainThreadID;
		internal uint NativeMainThreadId => NativeMainThreadID;

		internal bool IsOnMainThread
		{
            get {
#if !WINDOWS
				if (EtoApplication is { } app)
					return app.IsUIThread;
#endif
			    return Environment.CurrentManagedThreadId == ManagedMainThreadID;
            }
		}

#if !WINDOWS
		/// <summary>The Eto application, excluding hosts that cannot run its UI loop.</summary>
		internal static Application EtoApplication => IsUiInitializationBlocked ? null : Application.Instance;
#endif

		public const string dotNetMajorVersion = "10";

		/// <summary>
		/// True when running under the NUnit/VSTest host process (<c>testhost</c>).
		/// This indicates a test-host runtime, not necessarily a user-requested headless mode.
		/// </summary>
		public static readonly bool IsTestHost = AppDomain.CurrentDomain.FriendlyName == "testhost";

		/// <summary>
		/// True when scripts should run without normal UI affordances.
		/// This is true when headless mode is forced or when no displays are available.
		/// </summary>
		public static bool IsHeadless => IsHeadlessForced()
			|| IsUiInitializationBlocked
			|| !HasAvailableDisplay();

		/// <summary>
		/// True when this host must not attempt Eto UI initialization.
		/// </summary>
		// On macOS, the AppKit event loop must run on the OS main thread (thread 1).
		// The NUnit test adapter does not run on thread 1, so we cannot drive the
		// Cocoa event loop from within testhost. Keep macOS tests headless.
		internal static bool IsUiInitializationBlocked =>
#if OSX
			IsTestHost;
#else
			false;
#endif

		private static bool HasAvailableDisplay()
		{

			try
			{
#if WINDOWS
				return System.Windows.Forms.Screen.AllScreens?.Length > 0;
#else
				// Before Eto is initialized, Screen queries may throw on some hosts.
				// Avoid incorrectly classifying normal desktop runs as headless.
					if (Eto.Forms.Application.Instance == null)
					return DefaultWithoutUILoop();

				return Eto.Forms.Screen.Screens?.Any() == true;
#endif
			}
			catch
			{
				return DefaultWithoutUILoop();
			}

			static bool DefaultWithoutUILoop()
			{
				#if WINDOWS
				return false;
#elif LINUX
				return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
					|| !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
#else
				return !IsTestHost;
#endif
			}
		}

		internal static bool IsHeadlessForced()
		{
			var value = Environment.GetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS");
			return Options.OnOff(value) ?? false;
		}
		internal MessageFilter msgFilter;
		internal volatile bool hasExited = false;
		public string[] ScriptArgs = [];
		public string[] KeysharpArgs = ScriptExecutionState.KeysharpArgs;
		internal string[] LaunchArgs = ScriptExecutionState.LaunchArgs;
		public uint MaxThreadsTotal = 12u;
		public bool NoMainWindow = false;
		public bool NoTrayIcon = false;
		/// <summary>The application startup handoff embedded in the script assembly, or null when it declares none. Loaded in the
		/// constructor — before the hook thread or any chrome — and the source of NoTrayIcon/theme/icon
		/// defaults as well as the FileInstall lookup.</summary>
		internal Keysharp.Internals.Scripting.AppManifest Manifest;
		public bool ErrorStdOut = false;   // #ErrorStdOut: write uncaught errors to stderr instead of showing a dialog

		public bool ValidateThenExit;
		public bool WinActivateForce = false;
		//Some unit tests use try..catch in non-script code, which causes ErrorOccurred to display the error dialog.
		//This allows to suppress it, but only inside ErrorOccurred (not in TryCatch etc).
		public bool SuppressErrorOccurredDialog = IsTestHost;
		//This allows to suppress all error processing
		public uint SuppressErrorOccurred = 0;
		internal const double DefaultErrorDouble = double.NaN;
		internal const int DefaultErrorInt = int.MinValue;
		internal const long DefaultErrorLong = long.MinValue;
		internal const string DefaultNewLine = "\n";
		internal static string DefaultObject => RequiresVersion(2, 1) ? null : "";
		// Whether the compatibility mode is that of #Requires AutoHotkey v<major>.<minor> or later. Built-ins carry no
		// [CompatibilityMode] of their own, so inside one this is the mode of the script code which called it.
		internal static bool RequiresVersion(int major, int minor) => currentCompatibilityLevel >= CompatibilityVersions.Level(major, minor);
		internal const string DefaultErrorString = "";
		internal const int INTERVAL_UNSPECIFIED = int.MinValue + 303;
		internal const int maxEmergencyThreads = 10;
		internal const int maxThreadsLimit = 0xFF;
		internal const int SLEEP_INTERVAL = 10;
		internal const int SLEEP_INTERVAL_HALF = SLEEP_INTERVAL / 2;
		internal static readonly Semver.SemVersion DefaultCompatibilityVersion = new(2, 0, 0);
		[ThreadStatic]
		internal static int currentCompatibilityLevel;
		internal CallbackRegistry ClipFunctions = new(threadName: "OnClipboardChange", captureQueuedCallbacks: true);
		internal List<object> hotCriterions = [];
		internal List<object> hotExprs = [];
		internal InputType input;
		internal int inputBeforeHotkeysCount;
		internal DateTime inputTimeoutAt = DateTime.UtcNow;
		internal bool inputTimerExists;
		internal MainWindow mainWindow;
		internal Gui mainWindowGui;
		/// <summary>
		/// Displayed menu IDs for keyboard hooks and input translation. A set keeps overlapping menus and duplicate
		/// close notifications from clearing visibility too soon. Writers include the UI and finalizer threads,
		/// so mutations use <see cref="menuVisibleGate"/>; the volatile <see cref="menuVisibleCount"/> lets the
		/// keyboard-hook thread read visibility without taking that lock.
		/// </summary>
		private readonly HashSet<int> openMenuIds = [];
		private readonly object menuVisibleGate = new();
		private volatile int menuVisibleCount;

		/// <summary>
		/// Popup while any menu is open, None otherwise. Kept typed as <see cref="MenuType"/>
		/// because the keyboard hook (<c>WindowsHookThread</c>) and input readers (<c>InputType</c>) compare it against
		/// <see cref="MenuType.None"/>. Reads the volatile mirror so those cross-thread reads see the UI-thread writes.
		/// </summary>
		internal MenuType menuIsVisible => menuVisibleCount != 0 ? MenuType.Popup : MenuType.None;

		/// <summary>
		/// True while at least one menu (tray, popup, or menu bar) is displayed. Menus are modeless, so their
		/// visibility affects input handling without preventing timers from running.
		/// </summary>
		internal bool IsMenuVisible => menuVisibleCount != 0;

		/// <summary>
		/// Marks <paramref name="menuId"/> as shown (<paramref name="visible"/> true) or closed. Reference-counted and
		/// idempotent per menu, so overlapping menus and the double clear from Tsmi_Click + the Closed event can't
		/// clobber each other. Writing the volatile <see cref="menuVisibleCount"/> publishes the change to the hook thread.
		/// </summary>
		internal void SetMenuVisible(int menuId, bool visible)
		{
			lock (menuVisibleGate)
			{
				if (visible)
					_ = openMenuIds.Add(menuId);
				else
					_ = openMenuIds.Remove(menuId);

				menuVisibleCount = openMenuIds.Count;
			}
		}

		internal int nMessageBoxes;
#if WINDOWS
		/// <summary>MsgBox calls of this script's that have not yet reported their dialog window.
		/// Read by every scheduler pump, so it is a counter rather than a scan of the pending-request map.</summary>
		internal int pendingMsgBoxShows;
#endif
		internal CallbackRegistry onErrorHandlers = new();
		internal CallbackRegistry onExitHandlers = new(threadName: "OnExit");
		private Icon _normalIcon = null;
		public Icon normalIcon
		{
			get
			{
#if WINDOWS

				if (_normalIcon == null)
					_normalIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

#endif
				return _normalIcon ??= ImageHelper.WithStockTrayImage(
					ImageHelper.IconFromByteArray(Keysharp.Internals.Properties.Resources.Keysharp_ico), "Keysharp.png");
			}
		}
		//The icon loaded by TraySetIcon, null while the script still uses its default icon. As in AHK, it is also worn
		//by the main window and by every Gui created after it was set; already open Guis keep the icon they were made with.
		internal Icon customIcon;
		//The #App Icon and #TrayIcon defaults, embedded in the script assembly at compile time.
		//Materialized lazily so a headless run never touches icon/GDI machinery; TraySetIcon still overrides
		//them, and TraySetIcon("*") restores them (the manifest icons ARE the script's default icons, like a
		//compiled AHK exe's).
		private Icon _manifestIcon, _manifestTrayIcon;
		private bool _manifestIconLoaded, _manifestTrayIconLoaded;
		private Icon LoadManifestIcon(string resourceName)
		{
			try
			{
				using var stream = ProgramType?.Assembly.GetManifestResourceStream(resourceName);

				if (stream != null)
				{
					using var buffer = new MemoryStream();
					stream.CopyTo(buffer);
					return ImageHelper.IconFromByteArray(buffer.ToArray());
				}
			}
			catch (Exception ex)
			{
				Keysharp.Internals.Diagnostics.Debug.WriteLine($"Unable to load an embedded application icon ({resourceName}): {ex.Message}");
			}

			return null;
		}
		internal Icon manifestIcon
		{
			get
			{
				if (!_manifestIconLoaded)
				{
					_manifestIconLoaded = true;

					if (Manifest?.Icon != null)
						_manifestIcon = LoadManifestIcon(Keysharp.Internals.Scripting.AppManifest.IconResourceName);
				}

				return _manifestIcon;
			}
		}
		internal Icon manifestTrayIcon
		{
			get
			{
				if (!_manifestTrayIconLoaded)
				{
					_manifestTrayIconLoaded = true;

					if (Manifest?.HasCustomTrayIcon == true)
						_manifestTrayIcon = LoadManifestIcon(Keysharp.Internals.Scripting.AppManifest.TrayIconResourceName);
				}

				return _manifestTrayIcon;
			}
		}
		internal Icon scriptIcon => customIcon ?? manifestIcon ?? normalIcon;
		//What the tray shows when nothing script-driven (TraySetIcon, pause/suspend) overrides it: the
		//manifest's tray-specific icon when one was declared, else the script icon like AHK.
		internal Icon trayDefaultIcon => customIcon ?? manifestTrayIcon ?? scriptIcon;
		private Icon _pausedIcon;
		internal Icon pausedIcon => _pausedIcon ??= ImageHelper.IconFromByteArray(Keysharp.Internals.Properties.Resources.Keysharp_p_ico);
		private Icon _suspendedIcon;
		internal Icon suspendedIcon => _suspendedIcon ??= ImageHelper.IconFromByteArray(Keysharp.Internals.Properties.Resources.Keysharp_s_ico);
		internal bool persistent;
		internal nint playbackHook = 0;
		internal DateTime priorHotkeyStartTime = DateTime.UtcNow;
		public string scriptPath = "";
		internal string thisHotkeyName, priorHotkeyName;
		internal DateTime thisHotkeyStartTime;
		internal ThreadLocal<Threads> threads;
		internal DateTime timeLastInputKeyboard;
		internal DateTime timeLastInputMouse;
		internal DateTime timeLastInputPhysical = DateTime.UtcNow;
		internal int totalExistingThreads;//Even though the thread stacks are on a per-real-thread basis, we keep a global count of threads. This may need to change in the future.
		// The reason of the exit check waiting on the UI thread, or None. A second request joins it rather than asking
		// OnExit twice, and Close, which AHK reports when the last window goes, replaces Exit.
		private int pendingExitReason;
		// AHK's mPendingExitCode: the code an Exit in the only running thread leaves for the exit that follows it.
		private int pendingExitCode;
		private int pendingSchedulerWorkCount;
		internal long pseudoThreadSequence;
		internal int uninterruptibleTime = 17;
		private static int instanceCount;
		private AccessorData accessorData;
		private Keysharp.Internals.IClipboard clipboard;
#if WINDOWS
#endif
		private DllData dllData;
		private DriveTypeMapper driveTypeMapper;
#if !WINDOWS
		private EnvData envData;
#else
		private ExecutableMemoryPoolManager exeMemoryPoolManager;
#endif
		// Cleanup reads these backing fields without initializing unused subsystems.
		internal FlowData flowData;
		private FunctionData functionData;
		internal GuiData guiData;
		internal HotkeyData hotkeyData;
		internal HotstringManager hotstringManager;
		private ImageListData imageListData;
		private InputData inputData;
		private bool isReadyToExecute;
		private JoystickData joystickData;
		private KeyboardData keyboardData;
		private KeyboardUtilsData keyboardUtilsData;
		private nint mainWindowHandle;
		private ProcessesData processesData;
		private RegExData regExData;
		private StringsData stringsData;
		private readonly ConditionalWeakTable<System.Threading.Tasks.Task, Keysharp.Builtins.Ks.KeysharpTask> taskWrappers = new();
		internal ToolTipData toolTipData;
		private Dictionary<string, WindowGroup> windowGroups;
		private int disposeStarted;
#if !WINDOWS
		private PosixSignalRegistration sigtermRegistration;
		private int acceptedTerminationSignal;
		private readonly System.Collections.Concurrent.ConcurrentQueue<Keysharp.Builtins.Flow.ExitReasons> pendingTerminationSignals = new();
#endif

		/// <summary>
		/// The one Script this process is currently running (one engine per process; a replacement overwrites
		/// it on construction, and dispose deliberately leaves it pointing at the retired script so late
		/// callers resolve something whose hasExited/IsDisposed guards answer honestly).
		/// </summary>
		public static Keysharp.Runtime.Script TheScript { get; internal set; }

		public Type ProgramType;
		public string ProgramNamespace = Keywords.MainNamespaceName;
		internal HotstringManager HotstringManager => hotstringManager ?? (hotstringManager = new (this));
		public Threads Threads => threads.Value;
		public Variables Vars { get; private set; }
		public string ScriptName
		{
			get => AccessorData.scriptName;
			internal set => AccessorData.scriptName = value;
		}
		internal AccessorData AccessorData => accessorData ?? (accessorData = new ());
		internal Keysharp.Internals.IClipboard Clipboard
		{
			get
			{
				var current = clipboard;

				if (current == null)
				{
					current = Platform.Instance.CreateClipboard(this);
					current = Interlocked.CompareExchange(ref clipboard, current, null) ?? current;
				}

				return current;
			}
		}
#if WINDOWS
		/// <summary>COM event sinks and member type info for this Script; see ComTypeScope.</summary>
		internal ComMethodData ComMethodData { get; }
#endif
		/// <summary>OutputDebug text for the main window's Debug tab.</summary>
		internal Keysharp.Internals.UI.DebugOutputBuffer DebugOutput { get; }
		internal DllData DllData => dllData ?? (dllData = new ());
		internal DestructorPump DestructorPump { get; }
		internal DriveTypeMapper DriveTypeMapper => driveTypeMapper ?? (driveTypeMapper = new ());
#if !WINDOWS
		internal EnvData EnvData => envData ?? (envData = new ());
#else
		internal ExecutableMemoryPoolManager ExecutableMemoryPoolManager => exeMemoryPoolManager ?? (exeMemoryPoolManager = new ());
#endif
		internal FlowData FlowData => flowData ?? (flowData = new ());
		internal FunctionData FunctionData => functionData ?? (functionData = new ());
		internal GuiData GuiData => guiData ?? (guiData = new ());
		internal HookThread HookThread { get; private set; }
		internal HotkeyData HotkeyData => hotkeyData ?? (hotkeyData = new ());

		internal long HwndLastUsed
		{
			get => Threads.CurrentThread.hwndLastUsed;
			set => Threads.CurrentThread.hwndLastUsed = value;
		}

		internal ImageListData ImageListData => imageListData ?? (imageListData = new ());
		// Created once even when two threads ask first, since its chain gate must be the one lock every input takes.
		internal InputData InputData => LazyInitializer.EnsureInitialized(ref inputData);
		/// <summary>
		/// True while the script is shutting down, which is when work that would otherwise be started, reported or
		/// closed is left alone: a window search matches nothing because the windows are going away, and an exit
		/// is already under way. A main window that was never created is not shutdown -- a headless run and a
		/// bare hosted Script never build one -- so both still raise, exit and close normally.
		/// </summary>
		internal bool IsTearingDown => hasExited || mainWindow is { IsClosing: true };

		internal bool IsReadyToExecute => isReadyToExecute;
		internal JoystickData JoystickData => joystickData ?? (joystickData = new ());
		internal KeyboardData KeyboardData => keyboardData ?? (keyboardData = new ());
		internal KeyState KeyState { get; }
		internal ProviderSlot<ISenderProvider> SenderProvider { get; }
		internal KeyboardUtilsData KeyboardUtilsData => keyboardUtilsData ?? (keyboardUtilsData = new ());
		internal nint MainWindowHandle
		{
			get
			{
#if WINDOWS
				if (mainWindow == null)
					EnsureMainWindowHandle();
#else
				if (mainWindow == null)
					return 0;
#endif

				if (mainWindowHandle == 0)
				{
					if (mainWindow.InvokeRequired)
						_ = mainWindow.Invoke(() => mainWindowHandle = mainWindow.Handle);
					else
						mainWindowHandle = mainWindow.Handle;
				}

				return mainWindowHandle;
			}
		}

#if LINUX
		internal Keysharp.Internals.Linux.LinuxServices LinuxServices { get; }
#endif
		internal IPermissionManager Permissions => Platform.Permissions;
		internal ProcessesData ProcessesData => processesData ?? (processesData = new ());
		internal Reflections Reflections { get; private set; }
		internal ReflectionsData ReflectionsData { get; } = new ();//Don't lazy initialize, it's always needed in every Script.TheScript.
		internal RegExData RegExData => regExData ?? (regExData = new ());
		internal StringsData StringsData => stringsData ?? (stringsData = new ());
		internal ConditionalWeakTable<System.Threading.Tasks.Task, Keysharp.Builtins.Ks.KeysharpTask> TaskWrappers => taskWrappers;
		internal ToolTipData ToolTipData => toolTipData ?? (toolTipData = new ());
		/// <summary>Named window groups (GroupAdd/GroupActivate), keyed case-insensitively. Per-Script state
		/// (was <c>WindowManagerBase.Groups</c>, reached through the deleted WindowProvider).</summary>
		internal Dictionary<string, WindowGroup> WindowGroups => windowGroups ??= new (StringComparer.OrdinalIgnoreCase);

		/// <summary>Per-script engine for <c>Ks.WinEvent</c> subscriptions; owns the platform window-event backend,
		/// which stays uninstalled until the first subscription. Built with the Script -- the manager itself is one
		/// field, so deferring it bought only a null to guard on every cleanup path.</summary>
		internal WinEventManager WinEventManager { get; }

		/// <summary>Per-script engine for <c>Ks.Monitor.OnChange</c> subscriptions; its backend is likewise deferred
		/// until the first subscription.</summary>
		internal MonitorEventManager MonitorEventManager { get; }


		/// <summary>Per-script engine for <c>Script.OnMessage</c> subscriptions, fed by <see cref="endpoint"/>.</summary>
		internal ScriptMessageManager ScriptMessageManager { get; }

		/// <summary>The IDE session <c>/Debug</c> or <c>--attach</c> opened, which may have ended since, or null.</summary>
		internal Keysharp.Runtime.Debugging.DebugSession debugger;

		/// <summary>The socket other scripts contact while the script runs.</summary>
		private ScriptEndpoint endpoint;

		/// <summary>Registry of live CLR event subscriptions made through <c>Clr</c>.s <c>OnEvent</c>.</summary>
		internal ClrEventManager ClrEventManager { get; }

		/// <summary>Per-script owner of the audio engine: the platform backend, the open outputs and their native
		/// streams. Created with the Script, but its backend stays unbuilt until a script first touches audio, so a
		/// script that never does pays nothing.</summary>
		internal Keysharp.Internals.Audio.AudioService AudioService { get; }

		/// <summary>Per-script engine for <c>Audio.OnDeviceChange</c> subscriptions; its backend notification stays
		/// uninstalled until the first subscription.</summary>
		internal Keysharp.Internals.Audio.AudioEventManager AudioEventManager { get; }
		internal Keysharp.Internals.Input.InputEventManager InputEventManager { get; }

#if OSX
		internal readonly Dictionary<(int Pid, uint WindowNumber), MacAccessibility.WindowElement> MacFullScreenRestoreWindows = new();
		internal readonly MacAccessibility.WindowRegistry MacWindows = new();
		internal string ldLibraryPath = Environment.GetEnvironmentVariable("DYLD_LIBRARY_PATH") ?? "";
#elif LINUX
		internal string ldLibraryPath = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
#endif

		static Script()
		{
			// The Script constructor reads every type Keysharp.Core exports, about 10 ms, so find them meanwhile.
			_ = ThreadPool.UnsafeQueueUserWorkItem(static _ => Reflections.PrewarmBuiltinTypes(), null);

			// Needed for string and file encodings such as Windows-1252
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#if WINDOWS
			Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

			Application.ThreadException += (s, e) =>
			{
				if (e.Exception is Keysharp.Builtins.Flow.UserRequestedExitException) return; // silence during shutdown
				System.Diagnostics.Debug.Write("ThreadException caught: " + e.Exception);
			};
#endif

			AppDomain.CurrentDomain.UnhandledException += (s, e) =>
			{
				var ex = e.ExceptionObject as Exception;
				if (Script.TheScript?.hasExited == true || ex is Keysharp.Builtins.Flow.UserRequestedExitException) return; // silence during shutdown
				System.Diagnostics.Debug.WriteLine("Exception caught in current domain: " + ex);
			};

			WindowX.SetProcessDPIAware();
			CaseCompare.CaptureUserCulture();
			CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
			CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
#if !WINDOWS
			Eto.Platform.AllowReinitialize = true;

			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);//For some reason, linux needs this for rich text to work.
			enc1252 = Encoding.GetEncoding(1252);
#endif
			SetInitialFloatFormat();//This must be done intially and not just when A_FormatFloat is referenced for the first time.

#if WINDOWS
			// Temporary patch to override the GdiPlus initialization settings used by WinForms
			// (or more specifically System.Drawing). If StartupParameters is not 4 then external
			// codecs such as webp cannot be used.
			EnsureGdiPlus();
#endif

#if LINUX
			// Initialize Xlib threading before GTK creates its own GUI connections.
			_ = Keysharp.Internals.Window.Linux.X11.Xlib.XInitThreads();

			// Resolve the platform host before any hook or IPC thread starts.
			_ = Platform.Instance;

			// Use GTK's native backend per session: Wayland on a Wayland session, X11 on an X11 session. We
			// no longer force GDK_BACKEND=x11 (XWayland) — window management, input synthesis and screen
			// capture all go through the compositor backends (KWin/GNOME/Cinnamon) on Wayland rather than
			// X11. A user can still pin a backend explicitly via the GDK_BACKEND environment variable.

#endif
		}

#if WINDOWS
		static nint _gdiToken;
		public static void EnsureGdiPlus()
		{
			if (_gdiToken != 0) return;
			var si = new WindowsAPI.GdiplusStartupInputEx
			{
				GdiplusVersion = 2,
				SuppressBackgroundThread = false,
				SuppressExternalCodecs = false,
				StartupParameters = 4
			};
			int s = WindowsAPI.GdiplusStartup(out _gdiToken, ref si, IntPtr.Zero);
			if (s != 0) throw new ExternalException($"GdiplusStartup failed: {s}");
		}
#endif

		public Script(Type program = null, string hookMutexName = null)
		{
			// A present manifest is part of the program assembly's load contract. Read and validate it before
			// constructing or publishing this Script so a bad artifact leaves the current process-wide engine intact.
			var programType = program ?? GetCallingType();
			var manifest = Keysharp.Internals.Scripting.AppManifest.FromAssembly(programType?.Assembly);
			KeyState = new(this);
			SenderProvider = new(this, "sender provider");

#if LINUX
			LinuxServices = new(this);
#endif
			DestructorPump = new(this);
			WinEventManager = new(this);
			MonitorEventManager = new(this);
			ScriptMessageManager = new(this);
			ClrEventManager = new();
			AudioService = new(this);
			AudioEventManager = new(this);
			InputEventManager = new(this);
#if WINDOWS
			ComMethodData = new(this);
#endif
			DebugOutput = new(this);
			//Create the message filter before publishing TheScript. Windows belonging to a previous script (or forms
			//owned by another pumping thread) can dispatch a message the instant TheScript points at this instance,
			//and KeysharpForm.WndProc reads the filter, so it must never observe a half-constructed script.
			msgFilter = new MessageFilter(this);
			//Threads.Current resolves through TheScript.Threads, so the lazy holder must exist once TheScript is published.
			threads = new(() => new Threads(this));

			// Each thread's Threads references its script, which references the ThreadLocal, so the thread-static slot
			// keeps a retired script's whole graph alive until the ThreadLocal is disposed. A late caller still holding
			// the retired script gets fresh, empty stacks instead of an ObjectDisposedException.
			if (TheScript is { IsDisposed: true } retired)
				Interlocked.Exchange(ref retired.threads, new(() => new Threads(retired))).Dispose();

			Script.TheScript = this;//Everything resolving the current script from here on sees this instance.
			NativeMainThreadID = CurrentThreadId();
			ManagedMainThreadID = Environment.CurrentManagedThreadId;

			ProgramType = programType;
			ProgramNamespace = ProgramType.Namespace;
			// The application startup handoff rides inside the script assembly itself, so it is available here — before the
			// hook thread, tray chrome, main window or any dialog exists — in every execution mode (interpreted,
			// .cks, exe). Null for a non-script Script (compile context, tests, embedding hosts).
			Manifest = manifest;
			// A manifest tray icon is the compiled script's default, not a TraySetIcon override.
			AccessorData.iconFile = "";
			AccessorData.iconNumber = 1L;

			if (Manifest?.TrayIconSuppressed == true)
				NoTrayIcon = true;

			timeLastInputPhysical = DateTime.UtcNow;
			timeLastInputKeyboard = timeLastInputPhysical;
			timeLastInputMouse = timeLastInputPhysical;

			//Init the API classes, passing in this which will be used to access their respective data objects.
			Reflections = new Reflections(this);
			Vars = new Variables(this);
			//Immediately after Vars: TheScript is already published above, and Any.InitializeBase SILENTLY leaves a
			//null base when Prototypes is still empty, so any object built on another thread before this runs is
			//quietly malformed rather than failing.
			Vars.InitClasses();
			Threads.EnsureCurrentThreadVariables();
			mainEventScheduler = ThreadScheduler;
			HookThread = CreateHookThread(hookMutexName ?? Manifest?.HookMutexName);
			SetInitialFloatFormat();

#if WINDOWS
			InitializeScreenSystemEventsOnNeutralContext();
#endif

			// Initial GUI theme, applied before runtime chrome and the auto-exec section so script-startup errors
			// render themed. Skipped headless / under a test host: nothing will paint there,
			// and WinForms SetColorMode has deadlocked test hosts before (see GuiTests).
			if (!string.IsNullOrEmpty(Manifest?.GuiTheme) && !IsUiInitializationBlocked && !IsHeadless && !IsTestHost)
			{
				try { _ = TrySetGuiTheme(Manifest.GuiTheme); }
				catch (Exception ex) { Keysharp.Internals.Diagnostics.Debug.WriteLine($"Unable to apply the #App GuiTheme: {ex.Message}"); }
			}

#if WINDOWS
			Application.AddMessageFilter(msgFilter);
#endif
		}

#if WINDOWS
		private static void InitializeScreenSystemEventsOnNeutralContext()
		{
			if (Interlocked.Exchange(ref screenSystemEventsInitialized, 1) != 0)
				return;

			var oldContext = System.ComponentModel.AsyncOperationManager.SynchronizationContext;

			try
			{
				// Screen.WorkingArea lazily subscribes to SystemEvents.UserPreferenceChanged and SystemEvents
				// captures the current SynchronizationContext for future callbacks. Use a neutral context once
				// per process so that callback is not bound to a per-script WinForms UI thread which may be
				// torn down between tests/scripts, causing Application.SetColorMode() to block forever.
				System.ComponentModel.AsyncOperationManager.SynchronizationContext = new SynchronizationContext();
				_ = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea;
			}
			catch
			{
			}
			finally
			{
				System.ComponentModel.AsyncOperationManager.SynchronizationContext = oldContext;
			}
		}
#endif

		~Script()
		{
			Dispose(false);
		}

		[MethodImpl(MethodImplOptions.NoInlining)]  // prevent inlining from collapsing frames
		public static Type GetCallingType(int skipFrames = 2)
		{
			var st = new StackTrace();
			// skip the requested frames (defaults: 0=this, 1=GetCallingType, 2=your caller)
			var frame = st.GetFrame(skipFrames);
			if (frame == null) return null;

			var method = frame.GetMethod();
			return method.DeclaringType;
		}

		internal long GetPeekFrequency()
		{
			var tv = threads != null && threads.IsValueCreated ? threads.Value.CurrentThread : null;
			return tv != null ? tv.configData.peekFrequency : ThreadVariables.DefaultPeekFrequency;
		}

		internal bool IsCurrentThreadPreemptiveCheckDue() => IsPreemptiveCheckDue(Threads.CurrentThread);

		// Loops ask this on every iteration, so they pass the [ThreadStatic] Threads.Current rather than resolving the
		// pseudo-thread through the ThreadLocal behind Script.Threads.
		internal static bool IsPreemptiveCheckDue(ThreadVariables tv)
		{
			var freq = tv.configData.peekFrequency;

			if (freq < 0L)
				return false;

			var nowTick = Environment.TickCount;
			var threshold = freq > int.MaxValue ? int.MaxValue : (int)freq;
			return unchecked((uint)(nowTick - tv.lastPeekTick)) > unchecked((uint)threshold);
		}

		internal void RecordMessageCheck() => Threads.CurrentThread.lastPeekTick = Environment.TickCount;

		/// <summary>
		/// Backs the <c>#Package</c> directive: a generated, argument-less call at the position of the script's first
		/// <c>#Package</c> line. The packages were resolved when the script was COMPILED and the exact resolution is
		/// embedded in the script's own assembly, so this only has to find that manifest and load what it names —
		/// hence <see cref="ProgramType"/>, which is the generated <c>Program</c> type and therefore identifies the
		/// assembly the manifest lives in, whether the script was run from source or precompiled.
		/// </summary>
		public void LoadPackages() => LoadPackages(false);

		/// <summary>Loads declared packages with load-time error routing, restoring the runtime setting afterwards.</summary>
		public void LoadPackages(bool errorStdOut)
		{
			var previous = ErrorStdOut;
			ErrorStdOut = previous || errorStdOut || Env.FindCommandLineArg("errorstdout") != null;
			try
			{
				NuGetPackageLoader.Load(ProgramType?.Assembly);
			}
			finally
			{
				ErrorStdOut = previous;
			}
		}

		/// <summary>Registers one key-state provider; disposing the returned handle restores native queries.</summary>
		public IDisposable RegisterKeyStateProvider(IKeyStateProvider Provider) => KeyState.Register(Provider);

		/// <summary>Registers a Play sender; disposing the registration restores native Play sending.</summary>
		public IDisposable RegisterSenderProvider(ISenderProvider Provider) => SenderProvider.Register(Provider);

		/// <summary>Registers input capture before hotkeys are initialized; disposing restores native capture.</summary>
		public IDisposable RegisterHookProvider(IHookProvider Provider)
		{
			ArgumentNullException.ThrowIfNull(Provider);
			ObjectDisposedException.ThrowIf(IsDisposed, this);
			if (Environment.CurrentManagedThreadId != ManagedMainThreadID)
				throw new InvalidOperationException("Hook providers must be registered on the script's startup thread.");
			var previous = HookThread;
			if (previous is ProviderHookThread || previous.IsHookThreadRunning() || previous.HasEitherHook() || HotkeyData.shk.Length != 0)
				throw new InvalidOperationException("A hook provider must be registered once, before hotkeys or hooks are initialized.");
			var hook = new ProviderHookThread(this, previous.MutexName, Provider);
			previous.Stop();
			HookThread = hook;
			if (IsDisposed) hook.Stop();
			return hook;
		}

		/// <summary>
		/// Will be a generated call within Main which calls into this class to add DLLs.
		/// </summary>
		/// <param name="library">The file or directory #DllLoad named, or empty to restore the default search order.</param>
		/// <param name="throwOnFailure">False when the directive had the *i prefix.</param>
		/// <param name="directiveDir">The directory of the file containing the directive. A relative library found there
		/// is loaded from there; otherwise the usual search finds it, as for a compiled script moved elsewhere.</param>
		public void LoadDll(string library, bool throwOnFailure = true, string directiveDir = null)
		{
			if (library.Length != 0 && !string.IsNullOrEmpty(directiveDir) && !Path.IsPathRooted(library))
			{
				var beside = Path.Combine(directiveDir, library);

				if (Directory.Exists(beside) || File.Exists(beside)
						|| !Path.HasExtension(beside) && File.Exists(beside + Keywords.LibraryExtension))
					library = beside;
			}

			if (library.Length == 0)
			{
				if (!SetDllDirectory(null))//An empty #DllLoad restores the default search order.
					if (throwOnFailure)
					{
						_ = Errors.ErrorOccurred("Platform.Library.SetDllDirectory(null) failed.", null, ErrorMode.ExitApp);
						return;
					}
			}
			else if (Directory.Exists(library))
			{
				if (!SetDllDirectory(library))
					if (throwOnFailure)
					{
						_ = Errors.ErrorOccurred($"Platform.Library.SetDllDirectory({library}) failed.", null, ErrorMode.ExitApp);
						return;
					}
			}
			else
			{
				var libraryName = library;
				if (libraryName.Length != 0 && !Path.HasExtension(libraryName)
#if !WINDOWS
					&& !File.Exists(libraryName)
#endif
				)
					libraryName += Keywords.LibraryExtension;


				var hmodule = LoadLibrary(libraryName);

#if !WINDOWS
				if (hmodule == 0 && libraryName.EndsWith(Keywords.LibraryExtension, StringComparison.OrdinalIgnoreCase))
					hmodule = LoadLibrary(libraryName + ".0");
#endif

				if (hmodule != 0)
				{
#if WINDOWS
					// "Pin" the dll so that the script cannot unload it with FreeLibrary, which lets DllCall remember the
					// addresses it finds there (see NativeLibraryResolver.pinnedDlls).
					if (WindowsAPI.GetModuleHandleEx(WindowsAPI.GET_MODULE_HANDLE_EX_FLAG_PIN, libraryName, out var pinned) != 0)
						NativeLibraryResolver.pinnedDlls[pinned] = 0;
#else
					NativeLibraryResolver.loadedDlls[library] = hmodule;
#endif
				}
				else if (throwOnFailure)
				{
					_ = Errors.ErrorOccurred($"Failed to load DLL {libraryName}.", null, ErrorMode.ExitApp);
					return;
				}
			}
		}

		/// <summary>
		/// Backing method for the <c>#Requires capability</c> directive: requests the listed capabilities up
		/// front and exits the app if any is denied, because the script declared it cannot run without them.
		/// <para>
		/// This lives here rather than in <c>Keysharp.Builtins</c> so that it is not part of the script API:
		/// a directive may terminate the script, but a function a script can call should return status and let
		/// the script decide. <see cref="Builtins.Ks.RequestCapabilities"/> is the script-facing equivalent and
		/// deliberately does not exit. It must stay public because the generated script assembly calls it.
		/// </para>
		/// </summary>
		/// <param name="capabilities">The capability names the directive listed.</param>
		/// <returns>An empty value once every capability is granted.</returns>
		public static object RequireCapabilities(params object[] capabilities)
		{
			_ = CheckRequiredCapabilities(capabilities, ErrorMode.ExitApp);
			return DefaultObject;
		}

		[PublicHiddenFromUser]
		public static bool CheckCapabilities(params object[] capabilities) => CheckRequiredCapabilities(capabilities, ErrorMode.Return);

		private static bool CheckRequiredCapabilities(object[] capabilities, ErrorMode mode)
		{
			if (CapabilityRequests.ParseRequested(capabilities) is not { } requested)
				return false;

			var result = CapabilityRequests.RequestBatched(requested);

			var denied = new List<string>();

			foreach (var cap in requested)
				if (!CapabilityRequests.QueryStatus(cap).IsGranted)
					denied.Add(CapabilityRequests.NameOf(cap));

			if (denied.Count == 0)
				return true;

			var reason = result.Message.IsNullOrEmpty() ? string.Empty : $" {result.Message}";
			_ = Errors.ErrorOccurred($"Required capabilities not granted: {string.Join(", ", denied)}.{reason}",
				null, mode);
			return false;
		}

		/// <summary>
		/// Exits the script if nothing keeps it running, as AHK's ExitIfNotPersistent does. While a pseudo-thread exists
		/// it does nothing, because the last thread's end calls it again (<see cref="Threads.EndThread"/>), so a release
		/// made inside a thread takes effect there. Only a script whose auto-execute section has run exits by itself,
		/// which leaves a host or a test that never runs one alone.
		/// </summary>
		/// <returns>Whether an exit is now pending, so a caller can forget an Exit's code when none is, as AHK's
		/// ResumeUnderlyingThread does.</returns>
		public bool ExitIfNotPersistent(Keysharp.Builtins.Flow.ExitReasons exitReason = Keysharp.Builtins.Flow.ExitReasons.Exit)
		{
			if (!isReadyToExecute || IsTearingDown || FlowData.exitReason != null || FlowData.exitHandlersRunning)
				return false;

			// Tested here so a persistent script posts nothing; the window term needs the main thread.
			if (AnyPersistent(includeWindows: IsOnMainThread))
				return false;

			var pending = Interlocked.CompareExchange(ref pendingExitReason, (int)exitReason, 0);

			if (pending == 0)
				PostToUIThread(RunPendingExitCheck);
			else if (exitReason == Keysharp.Builtins.Flow.ExitReasons.Close)
				_ = Interlocked.CompareExchange(ref pendingExitReason, (int)exitReason, pending);

			return true;
		}

		// Posted rather than run in place: the window test needs the UI thread, and the caller may be unwinding the
		// thread that just ended.
		private void RunPendingExitCheck()
		{
			var exitReason = (Keysharp.Builtins.Flow.ExitReasons)Interlocked.Exchange(ref pendingExitReason, 0);

			// None: the check was spent by an exit decided elsewhere (a failed auto-execute section).
			if (exitReason == Keysharp.Builtins.Flow.ExitReasons.None || IsTearingDown || FlowData.exitReason != null
					|| FlowData.exitHandlersRunning)
				return;

			// Something kept the script running after all: as after any last-thread end that does not exit, forget the
			// code. A thread running now is left to decide at its own end, as AHK's check waits for that end.
			if (AnyPersistent())
			{
				if (Volatile.Read(ref totalExistingThreads) == 0)
					ForgetPendingExitCode();
			}
			else
				_ = Keysharp.Internals.Flow.ExitAppInternal(this, exitReason, Volatile.Read(ref pendingExitCode), false);
		}

		public string GetPublicStaticPropertyNames()
		{
			var l1 = ReflectionsData.flatPublicStaticMethods.Keys.ToList();
			l1.AddRange(ReflectionsData.flatPublicStaticProperties.Keys);
			var hs = new HashSet<string>(l1);
			return string.Join(' ', hs);
		}

		public ModuleData ModuleData => CallStack.Current.ModuleOrDefault(this);
		private ModuleImports imports;
		internal ModuleImports Imports => LazyInitializer.EnsureInitialized(ref imports, () => new(this));
		internal Type CanonicalModule(Type type) => imports?.Canonical(type) ?? type;
		internal bool IsProgramType(Type type) => type == ProgramType || imports?.ProgramTypes.Contains(type) == true;
		internal bool IsScriptAssembly(Type type) => type?.Assembly == ProgramType?.Assembly || imports?.Owns(type) == true;

		private string[] sourceFiles;
		private string[] sourcePaths;
		private string[][] sourceLines;

		/// <summary>The files a call stack location's file index names, the main script first.</summary>
		internal string[] SourceFiles => sourceFiles ??= ProgramType?.GetCustomAttribute<SourceFilesAttribute>()?.Files ?? [];
		internal string[] SourcePaths => sourcePaths ??= ProgramType?.GetCustomAttribute<SourceFilesAttribute>()?.Paths ?? SourceFiles;

		/// <summary>The lines of each of those files, when the script was compiled to run from its source.</summary>
		internal string[][] SourceLines => sourceLines ??= SourceText.Lines(ProgramType?.Assembly);

		internal void AppendSources(Type program)
		{
			var currentFiles = SourceFiles;
			var currentPaths = SourcePaths;
			var currentLines = SourceLines;
			var sources = program.GetCustomAttribute<SourceFilesAttribute>();
			var addedFiles = sources?.Files ?? [];
			var addedLines = SourceText.Lines(program.Assembly);
			var lines = new string[currentFiles.Length + addedFiles.Length][];
			for (var i = 0; i < currentFiles.Length; i++) lines[i] = i < currentLines.Length ? currentLines[i] : [];
			for (var i = 0; i < addedFiles.Length; i++) lines[currentFiles.Length + i] = i < addedLines.Length ? addedLines[i] : [];
			sourceLines = lines;
			sourcePaths = [.. currentPaths, .. (sources?.Paths ?? addedFiles)];
			sourceFiles = [.. currentFiles, .. addedFiles];
		}

		public Type CurrentModuleType => ModuleData?.ModuleType;

		private readonly ConcurrentDictionary<Type, DeclarationDefaults> declarationDefaults = new();
		private readonly DeclarationDefaults unownedDeclarationDefaults = new();
		// What #Startup changed in each module, apart from what directives and later run-time changes set.
		private readonly ConcurrentDictionary<Type, DeclarationDefaults> startupDefaults = new();

		/// <summary>
		/// The declaration defaults of the file whose declarations this thread registers in another file's module, or
		/// else of the module running on it, or of no module for hosts without a module context.
		/// </summary>
		internal DeclarationDefaults DeclarationDefaults => Threads.CurrentThread.fileDefaults ?? (CurrentModuleType is { } module
			? declarationDefaults.GetOrAdd(module, static _ => new()) : unownedDeclarationDefaults);

		/// <summary>Where a change to the current module's defaults is also made while #Startup runs, or else null.</summary>
		internal DeclarationDefaults StartupDefaults => Threads.CurrentThread.runsStartup && CurrentModuleType is { } module
			? startupDefaults.GetOrAdd(module, static _ => new()) : null;

		/// <summary>What another file's declarations in the current module start from.</summary>
		internal DeclarationDefaults CreateFileDefaults() => CurrentModuleType is { } module && startupDefaults.TryGetValue(module, out var changed)
			? changed.Clone() : new();

		internal static bool ReturnsUnsetByDefault(Semver.SemVersion version) =>
			version?.Major > 2 || (version?.Major == 2 && version.Minor >= 1);

		private void InitializeUIThreadContext()
		{
			if (UIThreadContext != null)
				return;
#if WINDOWS
			InitializeScreenSystemEventsOnNeutralContext();
			var current = SynchronizationContext.Current;

			if (current == null || current.GetType() == typeof(SynchronizationContext))
			{
				current = new WindowsFormsSynchronizationContext();
				SynchronizationContext.SetSynchronizationContext(current);
			}
			UIThreadContext = current;
#else
			var app = EnsureEtoApplication();

			app.AsyncInvoke(() => {
				var current = SynchronizationContext.Current;
				UIThreadContext = new EtoSynchronizationContext(app);

				if (current == null || current.GetType() == typeof(SynchronizationContext))
					SynchronizationContext.SetSynchronizationContext(UIThreadContext);
			});
#endif
		}

		internal void InvokeOnUIThread(Action action)
		{
			if (action == null)
				return;

			if (IsOnMainThread)
			{
				action();
				return;
			}

			if (UIThreadContext != null)
			{
				UIThreadContext.Send(_ => action(), null);
				return;
			}
#if !WINDOWS

			if (EtoApplication is { } app)
			{
				app.Invoke(action);
				return;
			}

#endif

			// No UI framework to marshal through. Queue onto the main thread rather than running here: this is
			// main-thread work, and executing it on the caller is the silent-wrong-thread bug, not a fallback.
			// Terminating, because InvokeSynchronous only delegates back here when UIThreadContext is non-null.
			if (uiEventScheduler is { IsDisposed: false } ui)
				_ = ui.InvokeSynchronous(() => { action(); return true; });
			else
				action();
		}

		internal T InvokeOnUIThread<T>(Func<T> action)
		{
			if (action == null)
				return default;

			if (IsOnMainThread)
				return action();

			if (UIThreadContext != null)
			{
				T uiResult = default;
				UIThreadContext.Send(_ => uiResult = action(), null);
				return uiResult;
			}
#if !WINDOWS

			if (EtoApplication is { } app)
			{
				T appResult = default;
				app.Invoke(() => appResult = action());
				return appResult;
			}

#endif

			return uiEventScheduler is { IsDisposed: false } ui ? ui.InvokeSynchronous(action) : action();
		}

		internal void PostToUIThread(Action action)
		{
			if (action == null || IsDisposed)
				return;

			void RunIfAlive()
			{
				if (!IsDisposed)
					action();
			}

			if (UIThreadContext is { } context)
				context.Post(_ => RunIfAlive(), null);
#if !WINDOWS
			else if (EtoApplication is { } app)
				app.AsyncInvoke(RunIfAlive);
#endif
			// Without a UI transport, the main scheduler serves the work. Running it on the posting thread
			// could run teardown on the finalizer thread and deadlock.
			else if (uiEventScheduler is { IsDisposed: false } ui)
				_ = ui.EnqueueCallback(RunIfAlive);
		}

		internal string GetGuiTheme()
		{
#if WINDOWS
			var theme = InvokeOnUIThread(() => Application.ColorMode);
			return theme switch
			{
				System.Windows.Forms.SystemColorMode.Classic => "Classic",
				System.Windows.Forms.SystemColorMode.System => "System",
				System.Windows.Forms.SystemColorMode.Dark => "Dark",
				_ => (string)Errors.ErrorOccurred($"Unknown GUI theme \"{theme}\". Expected Classic, System or Dark.", DefaultErrorString)
			};
#else
			if (EtoApplication is not { } app)
				return AccessorData.guiTheme;

			return InvokeOnUIThread(() =>
			{
				var theme = app.Theme;
				return theme == Themes.System ? "System"
					: theme == Themes.Dark ? "Dark"
					: theme == Themes.Light ? "Classic"
					: AccessorData.guiTheme;
			});
#endif
		}

		internal bool TrySetGuiTheme(string value)
		{
			if (!TryNormalizeGuiTheme(value, out var normalizedTheme))
				return false;

			AccessorData.guiTheme = normalizedTheme;
#if WINDOWS
			var colorMode = normalizedTheme switch
			{
				"System" => System.Windows.Forms.SystemColorMode.System,
				"Dark" => System.Windows.Forms.SystemColorMode.Dark,
				_ => System.Windows.Forms.SystemColorMode.Classic
			};
			InvokeOnUIThread(() => Application.SetColorMode(colorMode));
#else
			if (EtoApplication is { } app)
				InvokeOnUIThread(() => ApplyEtoGuiTheme(app, normalizedTheme));
#endif
			return true;
		}

		internal static bool TryNormalizeGuiTheme(string value, out string normalizedTheme)
		{
			normalizedTheme = value?.Trim().ToLowerInvariant() switch
			{
				"classic" => "Classic",
				"system" => "System",
				"dark" => "Dark",
				_ => null
			};
			return normalizedTheme != null;
		}

#if !WINDOWS
		internal static void ApplyEtoGuiTheme(Application app, string theme)
		{
			app.Theme = theme switch
			{
				"Dark" => Themes.Dark,
				"Classic" => Themes.Light,
				_ => Themes.System
			};
		}

		internal static Application EnsureEtoApplication()
		{
			var app = Application.Instance ?? new Application();

			if (app == null)
				throw new Exception("Unable to start Eto Application");

			if (etoAppConfigured)
				return app;

			// Assigning the system theme again makes GTK reload its theme CSS twice.
			var guiTheme = TheScript?.AccessorData.guiTheme ?? "System";
			if (guiTheme != "System" || !ReferenceEquals(app.Theme, Themes.System))
				ApplyEtoGuiTheme(app, guiTheme);

			app.UnhandledException += (s, e) =>
			{
				if (e.ExceptionObject is Keysharp.Builtins.Flow.UserRequestedExitException) return;
				System.Diagnostics.Debug.Write("ThreadException caught: " + e.ExceptionObject);
			};

			// Eto/GTK terminates the whole application when the last non-withdrawn top-level window closes.
			// Our main window is hidden (withdrawn on X11, unrealized on Wayland), so it isn't counted — which means a transient
			// overlay/tooltip closing can be "the last window" and quit the app even though the script is still
			// meant to run (Persistent, registered hotkeys, timers, GUIs, …). Veto that spontaneous termination
			// whenever the script is persistent, mirroring ExitIfNotPersistent's AnyPersistent() gate. A genuine
			// ExitApp sets hasExited before calling Quit(), so real exits are still allowed through.
			app.Terminating += (s, e) =>
			{
				var script = TheScript;

				if (script != null && !script.hasExited && script.AnyPersistent())
					e.Cancel = true;
			};

#if OSX
			if (app.Handler is Eto.Mac.Forms.ApplicationHandler macHandler)
				macHandler.AllowClosingMainForm = true;

			// Info.plist normally marks the app as LSUIElement (no Dock icon by default), but when
			// launched as a child process from Keyview's bundle, NSBundle.mainBundle resolves to
			// Keyview's own Info.plist (which has no LSUIElement), so AppKit defaults to showing a
			// Dock icon until the debounced policy update below runs. Set Accessory immediately and
			// synchronously to avoid that flash; RequestActivationPolicyUpdate will switch back to
			// Regular shortly after if a real window is already visible.
			MacNativeWindows.SetActivationPolicy(accessory: true);
			MacNativeWindows.RegisterWindowPolicyObservers();
			MacNativeWindows.RegisterFrontmostAppObserver();
			MacNativeWindows.RequestActivationPolicyUpdate();
#endif

#if LINUX
			try
			{
				var settings = Gtk.Settings.Default;
				if (settings != null)
				{
					settings.SetProperty("gtk-menu-images", new GLib.Value(true));
					settings.SetProperty("gtk-button-images", new GLib.Value(true));
				}
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine("Failed to enable GTK menu images: " + ex);
			}
#endif

			etoAppConfigured = true;
			return app;
		}

#endif

		private void RunAutoExecSection(Func<object> userInit)
		{
			// Work posted before the loop existed is waiting for a pump, and until one runs, every later request for
			// one, timers included, is taken as already posted.
			Keysharp.Internals.Flow.TryDoEvents(EventScheduler, propagateExit: false, pumpUi: false);

			endpoint ??= ScriptEndpoint.Start(this);

			// As AutoHotkey, a debugger is connected and given control before the first line of the auto-execute section.
			if (ScriptExecutionState.TakeDebugAddress() is { } debugAddress
				&& Keysharp.Runtime.Debugging.DebugSession.Launch(this, debugAddress) is { } session && !session.Start())
				return;

			var autoExecResult = false;
			var executionResult = EventScheduler.TryExecuteThreadLaunch(0, false, false, tv =>
			{
				var prevConfigData = tv.configData;
				tv.configData = AccessorData.threadConfigDataPrototype;

				try
				{
					autoExecResult = Keysharp.Internals.Flow.TryCatch(() => _ = userInit());
				}
				finally
				{
					// Set even when the section failed: a failed script that something keeps running still exits by
					// itself once that is released, as in AHK.
					isReadyToExecute = true;
					tv.configData = prevConfigData;
				}
			}, ThreadKind.Auto);

			if (executionResult != ScriptEventExecutionResult.Executed)
				return;

			// As AHK decides after its section with IsPersistent: an error ends only the auto-execute thread of a script
			// that a visible window, a hotkey, a timer, an InputHook or Persistent() keeps running.
			if (!autoExecResult && !AnyPersistent(includeWindows: IsOnMainThread, includePendingWork: false))
			{
				// ExitApp rethrows UserRequestedExitException to unwind script threads.
				// On non-Windows platforms this method runs inside a Gtk# AsyncInvoke
				// callback, where an unhandled exception is escalated by
				// GLib.ExceptionManager and terminates the host process. Swallow the
				// expected exit signal here so a failing script reports a normal failure
				// instead of crashing the test host.
				// This decides the exit, so the check the auto-execute thread's end posted is spent and OnExit is asked once.
				_ = Interlocked.Exchange(ref pendingExitReason, 0);

				try
				{
					_ = Keysharp.Internals.Flow.ExitAppInternal(this, Keysharp.Builtins.Flow.ExitReasons.Error, 1L);
				}
				catch (Exception ex) when (Keysharp.Internals.Flow.TryGetException<Keysharp.Builtins.Flow.UserRequestedExitException>(ex, out _))
				{
				}
			}
		}

		/// <summary>
		/// Constructs the main window and wires up the bare minimum needed for it to act as a stable
		/// native handle (for hotkey registration, async message targets, etc.) -- without attaching
		/// any visible chrome (icon, tray menu, taskbar entry) and without ever calling Show().
		/// Safe to call repeatedly; only constructs once.
		/// </summary>
		private void EnsureMainWindowHandle()
		{
			if (mainWindow != null)
				return;

			mainWindow = new MainWindow(this);
			DebugOutput.ResetShown();
			mainWindowGui = new Gui(this, null, null, null, mainWindow);
			mainWindow.AllowShowDisplay = false;
			// Clipboard monitoring is installed on the main window, so a subscription made before there was one
			// asked for nothing. Re-apply now that there is a host to install it on.
			UpdateClipboardMonitoring();
		}

		/// <summary>
		/// Attaches the main window's visible chrome -- icon and taskbar visibility; its title comes with it, from
		/// <see cref="EnsureMainWindowHandle"/>, which this assumes has already run. The tray comes shortly
		/// after, from <see cref="StartDeferredTray"/>; actually displaying the
		/// window is still left to the caller (e.g. ShowIfNeeded(), or the platform-specific
		/// startup sequence in <see cref="InitializeUnixMainWindow"/>/<see cref="RunMainWindow"/>).
		/// </summary>
		private void AttachMainWindowChrome(bool showInTaskbar, bool initializeUiChrome)
		{
			if (initializeUiChrome && scriptIcon != null)
				mainWindow.Icon = scriptIcon;

			mainWindow.ShowInTaskbar = showInTaskbar;
		}

#if !WINDOWS
		private void InstallTerminationSignal()
		{
			try
			{
				sigtermRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
				{
					if (IsDisposed || hasExited)
						return;

					context.Cancel = true;
					pendingTerminationSignals.Enqueue(Keysharp.Builtins.Flow.ExitReasons.Close);

					if (Interlocked.CompareExchange(ref acceptedTerminationSignal, 1, 0) == 0)
						_ = mainEventScheduler.EnqueueCallback(ProcessTerminationSignals, ScriptEventQueue.Interactive);
				});
			}
			catch (Exception ex)
			{
				_ = Diagnostics.Debug.WriteLine($"Keysharp: could not register SIGTERM: {ex.Message}");
			}
		}

		private void ProcessTerminationSignals()
		{
			try
			{
				while (pendingTerminationSignals.TryDequeue(out var reason))
				{
					if (IsDisposed || hasExited || FlowData.exitReason != null)
						return;

					_ = Keysharp.Internals.Flow.ExitAppInternal(this, reason, null, false);
				}
			}
			finally
			{
				Volatile.Write(ref acceptedTerminationSignal, 0);

				// A signal queued during the last drain needs a new callback after this one releases the gate.
				if (!IsDisposed && !hasExited && !pendingTerminationSignals.IsEmpty
					&& Interlocked.CompareExchange(ref acceptedTerminationSignal, 1, 0) == 0)
					_ = mainEventScheduler.EnqueueCallback(ProcessTerminationSignals, ScriptEventQueue.Interactive);
			}
		}
#endif

		// title: the script's name, which compiled scripts pass; the main window's title is MainWindowTitle, as AHK's.
		// errorStdOut: the script declares #ErrorStdOut, which the reload handshake honors before auto-execution applies it.
		public void RunMainWindow(string title, Func<object> userInit, bool _persistent, bool errorStdOut)
		{
			// Compiled and about to run is where AHK has a replacement retire the instance it replaces, late enough
			// that a script which no longer compiles never costs the running one. Returning ends this process
			// without running the script if the handoff fails or the old instance does not exit.
			if (!ReloadHandshake.AskPredecessorToExit(errorStdOut))
			{
				Environment.ExitCode = 2;//AutoHotkey's CRITICAL_ERROR for a replacement which did not run.
				return;
			}

			if (IsHeadless)
			{
#if !WINDOWS
				InstallTerminationSignal();
#endif
				// #NoTrayIcon only suppresses tray chrome, not the loop -- those scripts still need
				// Application.Run for event handling.
				SuppressErrorOccurredDialog = true;
				// Give the main thread the same ambient context a RealThread worker gets, so main-thread CLR code
				// which captures one (a Progress<T>, a TaskScheduler.FromCurrentSynchronizationContext) resumes on
				// the scheduler at a pump point rather than on the thread pool, where it would touch script state
				// from the wrong thread. Only fill an empty slot: a UI framework which already owns it -- Eto does,
				// even here, since it initializes before this branch -- keeps it. Restore on the way out, because
				// the Linux and macOS test hosts run scripts inline on one reused thread.
				// UIThreadContext stays null: there is no separate thread to marshal to.
				var previousContext = SynchronizationContext.Current;
				var installedContext = previousContext == null || previousContext.GetType() == typeof(SynchronizationContext);

				if (installedContext)
					SynchronizationContext.SetSynchronizationContext(mainEventScheduler.DispatchContext);

				try
				{
					RunAutoExecSection(userInit);
					// The posted exit check owns shutdown, including OnExit and its cancellation. A worker may
					// release the last persistence root before posting that check, so the loop must wait for it.
					while (!hasExited && !IsDisposed)
						Keysharp.Internals.Flow.TryDoEvents(waitMs: Timeout.Infinite);
				}
				finally
				{
					if (installedContext)
						SynchronizationContext.SetSynchronizationContext(previousContext);
				}

				return;
			}

			InitializeUIThreadContext();
			persistent = _persistent;

#if WINDOWS
			EnsureMainWindowHandle();
			AttachMainWindowChrome(true, true);
			_ = mainWindow.BeginInvoke(() => RunAutoExecSection(userInit));
			StartDeferredTray();
			Application.Run(mainWindow);
#else
			var app = EnsureEtoApplication();
#if LINUX
			Keysharp.Internals.Window.Linux.X11Server.InstallTestLoopXErrorHandler();
#endif

			app.AsyncInvoke(() => InitializeUnixMainWindow(app, userInit, _persistent));

			InstallTerminationSignal();
			app.Run();
#endif
		}

#if !WINDOWS
		private void InitializeUnixMainWindow(Eto.Forms.Application app, Func<object> userInit, bool persistentState)
		{
			EnsureMainWindowHandle();
			AttachMainWindowChrome(true, !NoTrayIcon);
			persistent = persistentState;
			mainWindow.Closed += (_, __) =>
			{
				if (hasExited)
					app.Quit();
			};
			// AllowShowDisplay is false at this point either way (set in EnsureMainWindowHandle), so
			// a Show()/Hide() round trip here would just self-hide again right away -- but even a
			// brief Show() registers a real on-screen window with the window server, which makes its
			// taskbar/Dock icon flash and can steal focus. Settle the native handle without mapping
			// the window, and leave the first visible Show() to an explicit user request.
			mainWindow.InitializeHidden();

			app.AsyncInvoke(() => RunAutoExecSection(userInit));
			StartDeferredTray();
		}
#endif

		public void SetName(string path, string name = null)
        {
			// path is "*" for a from-stdin compile and null for a compiled file (the compiler no longer bakes the
			// absolute path in); in the latter case prefer the launcher-supplied runtime path so A_ScriptFullPath /
			// A_ScriptDir reflect where this script is actually running, falling back to the host exe path.
			scriptPath = path ?? ScriptExecutionState.SourcePath ?? Accessors.A_AhkPath;

			if (name != null)
				ScriptName = name;
			else
			{
				ScriptName = Path.GetFileName(scriptPath);

				if (string.IsNullOrEmpty(ScriptName))
					ScriptName = scriptPath;
			}

			//If we're running via passing in a script and are not in a unit test, then set the working directory to that of the script file.
			var processName = Path.GetFileName(
#if WINDOWS
				Application.ExecutablePath
#else
				Environment.ProcessPath ?? string.Empty
#endif
				).ToLowerInvariant();

			if (!IsTestHost && processName != "testhost.exe" && processName != "testhost.dll" && processName != "testhost" && !A_IsCompiled)
				_ = Dir.SetWorkingDir(A_ScriptDir);
        }

		public void SetReady() => isReadyToExecute = true;

		/// <summary>
		/// Reports an exception which ended the auto-execute thread, as any thread's is reported, for the generated Main.
		/// </summary>
		/// <returns>True if the script is already exiting.</returns>
		public static bool ReportUncaught(Exception ex)
		{
			try
			{
				return Errors.ReportUncaught(ex);
			}
			// The script may be half torn down, and Main exits either way.
			catch (Exception)
			{
				return false;
			}
		}

		public static void SafeExit(int code)
		{
			Environment.ExitCode = code;

			try
			{
				_ = Keysharp.Builtins.Flow.ExitApp(code);
			}
			catch (Exception)
			{
			}
		}

		/// <summary>
		/// Writes uncaught script errors to stderr in debug builds to improve test diagnostics.
		/// </summary>
		/// <param name="text">The text to write.</param>
		[Conditional("DEBUG")]
		[PublicHiddenFromUser]
		internal static void WriteUncaughtErrorToStdErr(string text)
		{
			if (!string.IsNullOrEmpty(text))
				Console.Error.WriteLine(text);
		}

		public void Dispose()
		{
			try
			{
				Dispose(true);
			}
			finally
			{
				GC.SuppressFinalize(this);
			}
		}

		protected virtual void Dispose(bool disposing)
		{
			if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
				return;

			//Everything below is managed teardown that can block on, or marshal to, another thread:
			//HookThread.Stop() joins the hook's STA thread, and WinEventManager/flowData post to the UI
			//thread. None of it may run on the GC finalizer thread -- joining there stalls the whole
			//finalizer queue, which is precisely what ExitAppInternal's GC.WaitForPendingFinalizers()
			//then waits on. A Script that reaches its finalizer was never disposed (i.e. it leaked); its
			//hook thread is a background thread that dies with the process, so skipping this on that path
			//leaks nothing that matters.
			if (!disposing)
				return;

			// Every step runs even if an earlier one throws, and none of them propagates: callers unwind through
			// Dispose on the exit path (ExitAppInternal quits the Eto loop AFTER this returns), so throwing here
			// would strand the app loop and swallow the UserRequestedExitException the caller is filtering for.
			static void Teardown(Action action)
			{
				try
				{
					action();
				}
				catch (Exception ex)
				{
					//Trace, not Diagnostics.Debug: the latter is [Conditional("DEBUG")] on one half and posts to a
					//UI thread this script no longer has on the other, so a Release failure would vanish entirely.
					System.Diagnostics.Trace.WriteLine($"Script teardown step failed: {ex}");
				}
			}

			// The publication is deliberately left pointing at this script for everything below. Static built-ins
			// resolve through it and plenty of them run after teardown (an ExitApp unwind, a __Delete, a late UI
			// callback); handing those null makes every one a NullReferenceException. They already guard on
			// hasExited/IsDisposed, so a retired script is the right answer, and a replacement overwrites it anyway.

			// First, so the IDE hears that the script stopped before anything below can hang.
			Teardown(() => debugger?.Close());

			// Also done by ExitAppInternal, but a Script can be disposed directly (tests, embedding) and the
			// dialog registries are process-static -- an abandoned entry there would outlive this engine.
			Teardown(() => Dialogs.CloseDialogs(this));
			Teardown(() => ToolTips.DestroyAll(this));
#if !WINDOWS
			Teardown(() => sigtermRegistration?.Dispose());
#endif
			Teardown(DestructorPump.Stop);
			Teardown(ShutdownEventSchedulers);
			Teardown(() => HookThread?.Stop());
			Teardown(KeyState.Dispose);
			Teardown(SenderProvider.Dispose);
			Teardown(() => InvokeOnUIThread(() => inputData?.Dispose()));
			inputTimerExists = false;
			Teardown(WinEventManager.Dispose);
#if OSX
			Teardown(() => MacAccessibility.ClearFullScreenRestores(this));
			Teardown(MacWindows.Close);
#endif
			// Same reasoning as ClrEventManager below: the monitor backend hangs off the *static*
			// SystemEvents.DisplaySettingsChanged, so it has to be detached explicitly or it roots this Script.
			Teardown(MonitorEventManager.Dispose);
			Teardown(() => endpoint?.Dispose());
			Teardown(ScriptMessageManager.Dispose);
			// Stops every open output and releases the backend. An output that a script dropped without closing
			// still owns a native stream by design, so nothing else in teardown would reach it.
			Teardown(AudioEventManager.Dispose);
			Teardown(InputEventManager.Dispose);
			Teardown(AudioService.Dispose);
			// Before anything else managed goes away: a subscription to a *static* CLR event is a root the runtime
			// holds indefinitely, so leaving one attached keeps the callback -- and the engine behind it -- alive past
			// dispose. This is the orphaned-callback case teardown has to cover.
			Teardown(ClrEventManager.Dispose);
#if WINDOWS
			Teardown(ComMethodData.Dispose);
#endif
#if LINUX
			Teardown(LinuxServices.Dispose);
#endif
			Teardown(() => flowData?.Dispose());

			// Frees every overlay this script still owns (Highlight/ToolTip/Overlay builtins all register as
			// image overlays) without disturbing surfaces belonging to another script in the same process.
			if (Platform.IsResolved)
				Teardown(() => _ = Platform.Overlay.DisposeAllImageOverlays(this));

			// Stops anything SoundPlay left playing. On Windows an MCI item left open can hang the process on
			// exit (AHK closes it from its destructor for the same reason); elsewhere this reaps the player.
			Teardown(() => Keysharp.Internals.Os.SoundPlayback.StopCurrent(this));

#if WINDOWS
			Teardown(() => Application.RemoveMessageFilter(msgFilter));
#endif

			if (Tray != null)
				Teardown(() => InvokeOnUIThread(DisposeTrayIcon));

			Teardown(() =>
			{
				var window = mainWindow;

				if (window == null || window.IsClosing)
					return;

				window.CheckedInvoke(() =>
				{
					try
					{
						window.Close();
					}
					finally
					{
						if (ReferenceEquals(mainWindow, window))
							mainWindow = null;
					}
				}, false);
			});
			// Chrome no longer holds these defaults, so their native icon handles can be released deterministically.
			Teardown(() => _manifestTrayIcon?.Dispose());
			Teardown(() => _manifestIcon?.Dispose());
			_manifestTrayIcon = null;
			_manifestIcon = null;
		}

		private void DisposeTrayIcon()
		{
			var tray = Tray;

			if (tray == null)
				return;

			try
			{
#if WINDOWS
				tray.MouseDown -= TrayIcon_MouseDown;
				trayMessageWindow?.ReleaseHandle();
				trayMessageWindow = null;
#else
				tray.MouseClick -= TrayIcon_MouseClick;
				tray.MouseDoubleClick -= TrayIcon_MouseDoubleClick;
#endif
				tray.Tag = null;
				tray.Dispose();
			}
			catch
			{
			}
			finally
			{
				Tray = null;
				trayMenu = null;
			}
		}

		public override string ToString()
		{
			return $"Script {scriptPath} {instanceCount++}";
		}

		public void WaitThreads()
		{
			//Check against 1 instead of 0, because this may be launched in a thread as a result of a hotkey.
			//If this gets stuck in a loop it means we have a thread imbalance/mismatch somewhere.
			//We added them, but never removed. While seemingly dangerous to have, it's a handy
			//way to know we've found a bug.
			while (totalExistingThreads > 1)
				Keysharp.Internals.Flow.Sleep(200);
		}

		internal static string MakeTitleWithVersion(string title) => title + " - Keysharp " + A_AhkVersion;

		internal static int[] ParseVersionToInts(string ver)
		{
			var i = 0;
			var vers = new int[] { 0, 0, 0, 0 };

			foreach (Range r in ver.AsSpan().Split('.'))
			{
				var split = ver.AsSpan(r).Trim();

				if (split.Length > 0)
				{
					if (int.TryParse(split, out var v))
						vers[i] = v;

					i++;
				}
			}

			return vers;
		}

		internal static void SetInitialFloatFormat()
		{
			var t = Thread.CurrentThread;
			var ci = new CultureInfo(t.CurrentCulture.Name);
			ci.NumberFormat.NumberDecimalDigits = 6;
			t.CurrentCulture = ci;
		}

		/// <summary>Leaves an Exit's code for the exit that may follow the current thread's end.</summary>
		internal void SetPendingExitCode(int code) => Volatile.Write(ref pendingExitCode, code);

		/// <summary>Forgets it, as AHK does after a launched thread's end that does not exit.</summary>
		internal void ForgetPendingExitCode() => Volatile.Write(ref pendingExitCode, 0);

		/// <param name="includeWindows">False to skip the visible-window test, the one term only the UI thread may read.</param>
		/// <param name="includePendingWork">False to skip unsettled async work, which AHK's IsPersistent has no term for.</param>
		internal bool AnyPersistent(bool includeWindows = true, bool includePendingWork = true)
		{
			// Plain reads first, then the terms that take a lock or walk the windows, since this runs at every last-thread end.
			if (Volatile.Read(ref totalExistingThreads) > 0 || (includePendingWork && HasPendingSchedulerWork) || FlowData.persistentValueSetByUser
					|| input != null || HotkeyData.shk.Length > 0)
				return true;

			return WinEventManager.IsKeepingScriptRunning
				   || HotstringManager.Hotstrings.Length > 0 || FlowData.timers.AnyEnabled || ClipFunctions.Count > 0
				   || includeWindows && Gui.AnyExistingVisibleWindows(this);
		}

		internal void AdjustPendingSchedulerWork(int delta)
			=> _ = Interlocked.Add(ref pendingSchedulerWorkCount, delta);

		/// <summary>
		/// True while async work registered against the scheduler -- a Task continuation, a live RealThread
		/// worker -- has yet to settle.
		/// </summary>
		internal bool HasPendingSchedulerWork => Volatile.Read(ref pendingSchedulerWorkCount) > 0;

		internal ResultType IsCycleComplete(int aSleepDuration, DateTime aStartTime, bool aAllowEarlyReturn)
		// This function is used just to make MsgSleep() more readable/understandable.
		{
			var kbdMouseSender = HookThread.kbdMsSender;//This should always be non-null if any hotkeys/strings are present.
			// Note: Even if TickCount has wrapped due to system being up more than about 49 days,
			// DWORD subtraction still gives the right answer as long as aStartTime itself isn't more
			// than about 49 days ago. Note: must cast to int or any negative result will be lost
			// due to DWORD type:
			var tick_now = DateTime.UtcNow;

			if (!aAllowEarlyReturn && (int)(aSleepDuration - (tick_now - aStartTime).TotalMilliseconds) > SLEEP_INTERVAL_HALF)
				// Early return isn't allowed and the time remaining is large enough that we need to
				// wait some more (small amounts of remaining time can't be effectively waited for
				// due to the 10ms granularity limit of SetTimer):
				return ResultType.Fail; // Tell the caller to wait some more.

			// v1.0.38.04: Reset mLastPeekTime because caller has just done a GetMessage() or PeekMessage(),
			// both of which should have routed events to the keyboard/mouse hooks like LONG_OPERATION_UPDATE's
			// PeekMessage() and thus satisfied the reason that mLastPeekTime is tracked in the first place.
			// UPDATE: Although the hooks now have a dedicated thread, there's a good chance mLastPeekTime is
			// beneficial in terms of increasing GUI & script responsiveness, so it is kept.
			// The following might also improve performance slightly by avoiding extra Peek() calls, while also
			// reducing premature thread interruptions.
				RecordMessageCheck();
				return ResultType.Ok;
			}

		internal void SetHotNamesAndTimes(string name)
		{
			// Just prior to launching the hotkey, update these values to support built-in
			// variables such as A_TimeSincePriorHotkey:
			priorHotkeyName = thisHotkeyName;
			priorHotkeyStartTime = thisHotkeyStartTime;
			// Unlike hotkeys -- which can have a name independent of their label by being created or updated
			// with the HOTKEY command -- a hot string's unique name is always its label since that includes
			// the options that distinguish between (for example) :c:ahk:: and ::ahk::
			thisHotkeyName = name;
			thisHotkeyStartTime = DateTime.UtcNow; // Fixed for v1.0.35.10 to not happen for GUI
			CallStack.Current.NameThread(name);
		}

		private HookThread CreateHookThread(string mutexName)
		{
#if WINDOWS
			return new WindowsHookThread(this, mutexName);
#elif LINUX
			return new LinuxHookThread(this, mutexName);
#elif OSX
			return new MacHookThread(this, mutexName);
#else
#error Unsupported platform. Only WINDOWS, LINUX, and OSX are supported.
#endif
		}

		private void PrivateClipboardUpdate(params object[] o)
		{
			// The resolved clipboard backend reports the event type (0 = empty, 1 = text, 2 = other).
			var changeType = Clipboard.ChangeType();
			// Dispatch to the OnClipboardChange handlers and discard the aggregate result. It must NOT be wrapped
			// in IfTest/ForceBool: InvokeEventHandlers returns null when a handler is deferred (e.g. a re-entrant
			// A_Clipboard:= from a hotkey thread) or returns nothing, and ForceBool(null) throws "input was unset".
			ClipFunctions.InvokeEventHandlers(changeType);
		}

		// The native type a built-in type shares with others for rebasing: Class is an Object, and AutoHotkey's BoundFunc,
		// Closure and Enumerator add no native members to Func, so one rebases to another.
		internal static Type NativeKind(Type t) =>
			t == typeof(Class) ? typeof(KeysharpObject) : t.IsSubclassOf(typeof(KeysharpFunc)) ? typeof(KeysharpFunc) : t;

		// The built-in type of the nearest prototype in the chain which is not one of the script's own classes.
		internal Type GetNativeType(Any obj)
		{
			for (; obj != null; obj = obj._base)
				if (!string.Equals(obj.type.Namespace, ProgramNamespace, StringComparison.OrdinalIgnoreCase))
					return NativeKind(obj.type);

			return typeof(Any);
		}

		/// <summary>Whether a clipboard-change handler wants the native source.</summary>
		internal bool ClipboardMonitoringWanted => ClipFunctions.Count > 0;

		internal void UpdateClipboardMonitoring() => ApplyClipboardMonitoring(ClipboardMonitoringWanted);

		/// <summary>Installs or removes the native clipboard-change source. A caller that already knows what it
		/// wants passes it, so a manager mid-registration does not have to ask a registry it is already inside.</summary>
		internal void ApplyClipboardMonitoring(bool enabled)
		{
			var window = mainWindow;

			// No host yet: EnsureMainWindowHandle re-applies once there is one, so an early subscription is not lost.
			if (window == null)
				return;

			// On the UI thread this installs inline: a native source only reports changes made after it exists, so
			// deferring it would drop a copy made right after OnClipboardChange, which AHK reports. A post from another
			// thread re-reads what is wanted when it runs, so it cannot undo a newer inline change.
			if (IsOnMainThread)
				InstallClipboardMonitoring(window, enabled);
			else
				PostToUIThread(() => InstallClipboardMonitoring(window, ClipboardMonitoringWanted));
		}

		private void InstallClipboardMonitoring(MainWindow window, bool enabled)
		{
			if (window.IsClosing)
				return;

			window.ClipboardUpdate -= PrivateClipboardUpdate;

			if (enabled)
				window.ClipboardUpdate += PrivateClipboardUpdate;

#if !WINDOWS
			window.SetClipboardMonitoringEnabled(enabled);
#endif
		}
	}
}
