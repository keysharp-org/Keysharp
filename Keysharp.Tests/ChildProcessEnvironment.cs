namespace Keysharp.Tests;

/// <summary>Compilation and child-process isolation for one test run.</summary>
[SetUpFixture]
public class ChildProcessEnvironment
{
	internal static string TemporaryRoot { get; private set; }
	private string previousStore;
	private string previousDaemon;
	private string previousDirectory;
	private bool previousRetention;
	private static string cacheRoot;
#if LINUX
	private string previousCache;
#endif
#if WINDOWS
	private const string CacheVariable = "USERPROFILE";
#else
	private const string CacheVariable = "XDG_CACHE_HOME";
#endif

	/// <summary>The cache folder of the processes started through <see cref="TestProcess.StartInfo"/>, and so of the compiled
	/// store they share.</summary>
	internal static string CacheRoot { get; private set; }

	internal static void RequireCache()
	{
		if (CacheRoot == null)
			Assert.Ignore("This process cannot trust its per-user cache at its integrity level.");
	}

	[OneTimeSetUp]
	public void SetEnvironment()
	{
		previousDirectory = Environment.CurrentDirectory;
		if (Environment.GetEnvironmentVariable("KEYSHARP_TEST_WORKING_DIRECTORY") is { Length: > 0 } directory)
			Environment.CurrentDirectory = directory;
#if LINUX
		previousCache = Environment.GetEnvironmentVariable(CacheVariable);
#endif
#if WINDOWS
		if (CompileDaemonSecurity.IsAboveMedium && CacheFolder.ProfileFolder is { } profile)
			TemporaryRoot = Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local", "Temp", "keysharp-tests-" + Guid.NewGuid().ToString("N"))).FullName;
		else
#endif
			TemporaryRoot = Directory.CreateTempSubdirectory("keysharp-test-bundles-").FullName;
		CompiledUnitLoader.UnloadablePrograms = true;
		previousStore = CompiledStore.Folder;
		previousRetention = CompiledStore.RemembersEntries;
		previousDaemon = Environment.GetEnvironmentVariable("KEYSHARP_DAEMON");
		CompiledStore.Folder = Path.Combine(TemporaryRoot, "compiled");
		CompiledStore.RemembersEntries = false;
		Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", "0");
		Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", TemporaryRoot);
		// An executable the host cannot start reports on stderr instead of opening a window.
		Environment.SetEnvironmentVariable("DOTNET_DISABLE_GUI_ERRORS", "1");

		// Compilation and package resolution stay out of the user's cache. The test host keeps its own profile, which
		// A_MyDocuments and the library search read. Above medium integrity a cache outside the user's own profile is
		// refused, and macOS derives its cache from HOME, which is too much to move.
		CacheRoot = CacheFolder.Root;
#if WINDOWS
		if (CompileDaemonSecurity.IsAboveMedium) return;
#endif
#if !OSX
		cacheRoot = Directory.CreateTempSubdirectory("keysharp-test-cache-").FullName;
#if WINDOWS
		// A known folder follows the profile only when its folder exists.
		var local = Directory.CreateDirectory(Path.Combine(cacheRoot, "AppData", "Local")).FullName;
		CacheRoot = Path.Combine(local, "Keysharp", "Cache");
#else
		CacheRoot = Path.Combine(cacheRoot, "Keysharp");
		const UnixFileMode privateFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
		if (OperatingSystem.IsLinux())
			Directory.CreateDirectory(CacheRoot, privateFolder);
		Environment.SetEnvironmentVariable(CacheVariable, cacheRoot);
#endif
#endif
	}

	internal static void Apply(ProcessStartInfo start)
	{
		// SDK shutdown must not wait for telemetry storage or transmission.
		start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
		if (cacheRoot != null)
			start.Environment[CacheVariable] = cacheRoot;
	}

	[OneTimeTearDown]
	public void RestoreEnvironment()
	{
		Environment.CurrentDirectory = previousDirectory;
		Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", null);
		Environment.SetEnvironmentVariable("DOTNET_DISABLE_GUI_ERRORS", null);
		TestRunner.DeleteStore();
		CompiledStore.Folder = previousStore;
		CompiledStore.RemembersEntries = previousRetention;
		Environment.SetEnvironmentVariable("KEYSHARP_DAEMON", previousDaemon);
#if LINUX
		Environment.SetEnvironmentVariable(CacheVariable, previousCache);
#endif

		foreach (var folder in new[] { TemporaryRoot, cacheRoot })
			try { if (folder != null) Directory.Delete(folder, true); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
		cacheRoot = null;
	}
}
