[assembly: InternalsVisibleTo("Keysharp.Tests")]

namespace Keysharp.Main;

/// <summary>
/// The Keysharp launcher. Command-line parsing lives in <see cref="Runner.Parse"/> (in Keysharp.Core, so
/// it is shared with a compiled script's "/script" path). This launcher only adds the
/// two things that must stay out of Keysharp.Core: hosting the compile daemon, and building an executable
/// (which needs the .NET SDK's host tools). Runner returns those as deferred results for us to carry out here.
/// </summary>
public static class Program
{
	internal static Version Version => Assembly.GetExecutingAssembly().GetName().Version;

	[STAThread]
	public static int Main(string[] args)
	{
		var initialization = LaunchDiagnostics.Start();
		// Run Script's static constructor eagerly so any error messageboxes render correctly even before a
		// Script instance exists (e.g. a daemon compile failure reported below).
		System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Script).TypeHandle);
		LaunchDiagnostics.End("runtime-initialization", initialization);

#if OSX
		args = MacHelper.HandleArgs(args);
#endif
		ScriptExecutionState.LaunchArgs = args;
		var start = DateTime.UtcNow;
		var command = Runner.Parse(args);
		command.DaemonCompile = CompileClient.CompileViaServer;

#if OSX
		MacHelper.HandleCommand(command);
#endif

		// An unchanged script launches from its launch record, which needs neither the daemon nor the compiler.
		if (Runner.TryLaunchRecorded(command, out var recorded))
			return recorded;

		// Daemon fast path: a source run - or --validate, the same compile without the run - can offload
		// compilation to the shared daemon, so this lean launcher never loads the parser/Roslyn.
		// KEYSHARP_DAEMON forces it on/off; if unset, release builds use it and debug builds do not.
		if (command.Kind == CliCommandKind.RunSource
				&& !command.Transpile
				&& !command.SyntaxOnly
				&& CompileDaemonClient.Enabled)
		{
			var requestStarted = LaunchDiagnostics.Start();
			// Kept for Module.Import, which compiles the running script again to know what it loaded.
			var request = ScriptExecutionState.CompileRequest = command.CreateCompileRequest();
			var reply = CompileClient.CompileViaServer(request, command.DaemonWorkingDirectory);
			LaunchDiagnostics.End("request", requestStarted);

			switch (reply.Status)
			{
				case CompileDaemonStatus.Compiled:
					// The daemon compiled in a process whose stderr goes nowhere, so its #Warning text rides back
					// with the bytes and is reported here instead.
					if (!string.IsNullOrEmpty(reply.WarningText))
						Console.Error.WriteLine(reply.WarningText);
					Runner.WriteUnitReuse(reply.UnitReuseJson);

					// The daemon compiled the source but this process runs it: point A_ScriptFullPath/A_ScriptDir at
					// the source the user launched, not at a path baked in by the daemon, or leave them to the
					// compiled "*" marker for stdin.
					ScriptExecutionState.SourcePath = command.FromStdin ? null : command.ScriptName;
					ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;

					if (command.Validate)
					{
						var result = LoadCompiledResult(reply, command);
						if (result != 0) return result;
						Console.WriteLine($"Compilation succeeded in {(DateTime.UtcNow - start).TotalSeconds:N3}s.");
						return result;
					}
					else
						return RunCompiledResult(reply, command.ScriptArgs);

				// Ordinary runs with unrestored packages retry locally, allowing restoration.
				case CompileDaemonStatus.CompileFailed or CompileDaemonStatus.PackageRestoreNeeded
					when !CompileDaemonClient.ShouldRetryLocally(reply, !command.Validate):
					return Runner.ReportCompileFailure(command, reply.ErrorText, reply.ErrorStdOut);

					// Anything else, a run with unrestored packages or no daemon to answer, compiles in-process below.
			}
		}

		return command.Kind switch
		{
			CliCommandKind.CompileExe => CompileToExe(command),
			CliCommandKind.Daemon => HandleDaemon(command.DaemonArgs),
			CliCommandKind.Package => HandlePackage(command),
#if WINDOWS
			CliCommandKind.Install => WindowsHelper.InstallToPath(command.ExeDir, command.ScriptArgs),
			CliCommandKind.Uninstall => WindowsHelper.RemoveFromPath(command.ExeDir, command.ScriptArgs),
			CliCommandKind.CloseInstances => WindowsHelper.CloseRunningInstances(command.ExeDir, command.ScriptArgs),
#endif
			_ => Runner.Execute(command),
		};
	}

	/// <summary>
	/// Builds one framework-dependent executable from a script, or on macOS an application bundle around one for a GUI
	/// script. Deferred to us by Runner because building it needs the .NET SDK, which Keysharp.Core does not look for.
	/// </summary>
	private static int CompileToExe(CliCommand r)
	{
		var scriptPath = r.FromStdin ? null : r.ScriptName;
		var launcher = typeof(Program).Assembly.GetName().Name;
		var runtimeConfig = Path.Combine(AppContext.BaseDirectory, launcher + ".runtimeconfig.json");

		// The executable takes the launcher's runtime configuration. A self-contained Keysharp, such as the MSIX package,
		// carries its own runtime, which a framework-dependent executable built from that configuration would not find.
		try
		{
			if (IsSelfContained(File.ReadAllText(runtimeConfig)))
				return Runner.ReportArtifactFailure(r, scriptPath, "This Keysharp installation is self-contained, so it cannot build an executable that runs on an installed .NET runtime. Use a framework-dependent installation, such as the MSI or an archive, to build one.");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
		{
			return Runner.ReportArtifactFailure(r, scriptPath, $"Reading {runtimeConfig} failed: {ex.Message}");
		}

		var sdk = SdkHost.Find();

		if (sdk == null)
			return Runner.ReportArtifactFailure(r, scriptPath, $"Could not find a .NET {Script.dotNetMajorVersion} SDK for {RuntimeInformation.RuntimeIdentifier}, which building an executable needs. Install it, or set DOTNET_ROOT to its installation directory.");

		var (outputDir, name) = r.DestPath.Length != 0 ? ResolveCompileExeOutput(r.DestPath, r.NameNoExt) : (r.ScriptDir, r.NameNoExt);
#if WINDOWS
		var hostName = name + ".exe";
#else
		var hostName = name;
#endif
		var finalPath = Path.Combine(outputDir, hostName);
#if !OSX
		if (ReplacesScript(scriptPath, finalPath) is { } replacesScript)
			return Runner.ReportArtifactFailure(r, scriptPath, replacesScript);
#endif

		var compilation = Runner.CompileArtifact(r, new ScriptCompileRequest
		{
			SourceText = r.FromStdin ? r.ScriptName : null,
			ScriptPath = scriptPath,
			CompilationName = name,
			RuntimeDirectory = AppContext.BaseDirectory,
			Defines = r.Defines,
			AdditionalComponents = r.IncludeComponents,
			ExcludedComponents = r.ExcludeComponents,
			CodePage = r.CodePage,
			IncludeFile = r.IncludeFile,
			Output = ScriptCompilationOutput.Executable,
			ReportUnitReuse = r.ReportUnitReuse,
		});

		if (compilation.Bytes is not { } bytes)
			return Runner.ReportArtifactFailure(r, scriptPath, compilation.ErrorText, compilation.ErrorStdOut);

#if OSX
		if (compilation.ConsoleApp && Path.TrimEndingDirectorySeparator(r.DestPath).EndsWith(".app", StringComparison.OrdinalIgnoreCase))
			return Runner.ReportArtifactFailure(r, scriptPath, "--dest names an application bundle, but #App { ConsoleApp: true } builds a bare executable.");

#endif
		// #Warning from the compiled script; on the failure path above it is already inside the error text.
		if (!string.IsNullOrEmpty(compilation.WarningText))
			Console.Error.WriteLine(compilation.WarningText);
		Runner.WriteUnitReuse(compilation.UnitReuseJson);
#if OSX

		// The apphost does not search a per-user installation, and Finder passes no DOTNET_ROOT.
		if (!sdk.Root.StartsWith("/usr/local/share/dotnet/", StringComparison.Ordinal))
			Console.Error.WriteLine($"Warning: built with the .NET SDK in {sdk.Root}. The output does not search there: it needs .NET installed in /usr/local/share/dotnet or at a registered location, or DOTNET_ROOT set when it starts.");
#endif

#if WINDOWS
		// `#App { ConsoleApp: true }` selects the console subsystem: it is the PE subsystem field, and it is what makes a
		// shell wait for the process and hand it the terminal's stdin/stdout. Windows reads it before the process starts, so
		// it can only be chosen here, at build time. GUI stays the default so a double-clicked script never flashes a console.
		var graphical = !compilation.ConsoleApp;
#else
		const bool graphical = false;
#endif
#if OSX
		// A GUI script becomes an application bundle, which is what gives it a Dock icon, a menu bar and an identity
		// of its own for permissions. A console script stays a bare executable, which a terminal can run.
		if (!compilation.ConsoleApp)
			finalPath = Path.Combine(outputDir, name + ".app");
		else if (ReplacesScript(scriptPath, finalPath) is { } replacesScript)
			return Runner.ReportArtifactFailure(r, scriptPath, replacesScript);
#endif

		var newOutputDir = !Directory.Exists(outputDir);
		string staging = null;

		try
		{
			// Staged on the destination's volume, so the finished output replaces the previous one by a rename, and a failed
			// build leaves that one as it was.
			staging = Directory.CreateDirectory(Path.Combine(outputDir, ".keysharp-exe-" + Guid.NewGuid().ToString("N"))).FullName;
			var dll = Path.Combine(staging, name + ".dll");
			File.WriteAllBytes(dll, bytes);
			var dependencies = Path.Combine(staging, name + ".deps.json");
			File.WriteAllText(dependencies, ApplicationDependencies(
				File.ReadAllText(Path.Combine(AppContext.BaseDirectory, launcher + ".deps.json")), launcher, name));

			// Checked with the support files, so a script named after a file Keysharp needs, such as Semver, is reported as
			// that clash.
			ScriptSupportFile[] application = [new(dll, name + ".dll"), new(runtimeConfig, name + ".runtimeconfig.json"),
				new(dependencies, name + ".deps.json")];

			if (CompiledScriptDeployment.Verify(() => application.Concat(compilation.SupportFiles), out var files) is { } deploymentError)
				return Runner.ReportArtifactFailure(r, scriptPath, deploymentError);

			var host = Path.Combine(staging, "apphost");
			sdk.CreateAppHost(host, name + ".dll", graphical, dll);
#if OSX

			if (!compilation.ConsoleApp)
				return MacAppBundle.Build(sdk, host, name, finalPath, bytes, files) is { } bundleError
					? Runner.ReportArtifactFailure(r, scriptPath, bundleError) : 0;
#endif

			var finished = Directory.CreateDirectory(Path.Combine(staging, "output")).FullName;
			sdk.Bundle(host, hostName, name, finished, files);
			File.Move(Path.Combine(finished, hostName), finalPath, overwrite: true);
		}
		catch (Exception ex)
		{
			return Runner.ReportArtifactFailure(r, scriptPath, $"Writing executable to {finalPath} failed: {ex.Message}");
		}
		finally
		{
			try { if (staging != null) Directory.Delete(staging, true); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Console.Error.WriteLine($"The build folder {staging} could not be removed: {ex.Message}");
			}

			// A --dest folder this build created is kept only if it received the output. Only its last level is removed:
			// any parents created with it are not tracked.
			try
			{
				if (newOutputDir && Directory.Exists(outputDir) && !Directory.EnumerateFileSystemEntries(outputDir).Any())
					Directory.Delete(outputDir);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Console.Error.WriteLine($"The empty output folder {outputDir} could not be removed: {ex.Message}");
			}
		}

		return 0;
	}

	// The launcher's dependencies with the script's assembly in the launcher's place. The host refuses to start when a
	// listed file is missing and it checks for them, as it does with a shared store.
	private static string ApplicationDependencies(string dependencies, string launcher, string name)
	{
		var manifest = System.Text.Json.Nodes.JsonNode.Parse(dependencies);

		foreach (var target in manifest["targets"].AsObject())
			foreach (var library in target.Value.AsObject())
				if (library.Key.StartsWith(launcher + "/", StringComparison.Ordinal))
					library.Value["runtime"] = new System.Text.Json.Nodes.JsonObject { [name + ".dll"] = new System.Text.Json.Nodes.JsonObject() };

		return manifest.ToJsonString();
	}

	// An extensionless script, as on Linux and macOS, would otherwise be replaced by its own executable.
	private static string ReplacesScript(string scriptPath, string output) => scriptPath != null
		&& string.Equals(Path.GetFullPath(scriptPath), Path.GetFullPath(output), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
		? $"The executable would replace the script {scriptPath}. Name another output with --dest." : null;

	private static int DaemonUsageError(string problem)
	{
		Console.Error.WriteLine($"{problem} Valid forms: --daemon, --daemon stop, --daemon ping <script>.");
		return 1;
	}

	/// <summary>
	/// Compile-server control, deferred to us by Runner because CompileServer lives in this launcher.
	/// daemonArgs[0] is the "--daemon" switch itself: bare "--daemon" starts it; "--daemon stop" stops the
	/// running one; "--daemon ping <script>" compiles via a running daemon and reports only (no spawn/run).
	/// Only the bare form starts a server: a malformed subcommand is a usage error, not a daemon the user
	/// never asked for and now has for hours.
	/// </summary>
	/// <param name="daemonArgs"></param>
	/// <returns></returns>
	private static int HandleDaemon(string[] daemonArgs)
	{
		var sub = daemonArgs.Length > 1 ? (Runner.TryGetSwitch(daemonArgs[1], out var daemonSub) ? daemonSub : daemonArgs[1]) : null;

		if (sub == null)
			return CompileServer.Run();

		if (string.Equals(sub, "stop", StringComparison.OrdinalIgnoreCase))
		{
			DaemonCoordinator.StopOwner();
			return 0;
		}

		if (string.Equals(sub, "ping", StringComparison.OrdinalIgnoreCase))
		{
			if (daemonArgs.Length < 3 || string.IsNullOrWhiteSpace(daemonArgs[2]))
				return DaemonUsageError("--daemon ping requires a script path.");

			var reply = CompileClient.TryCompile(new CliCommand { ScriptName = daemonArgs[2] }) ?? DaemonReply.Unavailable;
			Console.WriteLine(reply.Status switch
			{
				CompileDaemonStatus.Compiled => $"daemon ping: OK, {reply.CompiledGraph.CodeBytes} code bytes"
					+ (string.IsNullOrEmpty(reply.WarningText) ? "" : $"\n{reply.WarningText}"),
				CompileDaemonStatus.CompileFailed or CompileDaemonStatus.PackageRestoreNeeded => $"daemon ping: COMPILE ERROR\n{reply.ErrorText}",
				_ when reply.ErrorText != null => $"daemon ping: FAIL, the daemon could not compile\n{reply.ErrorText}",
				_ => "daemon ping: FAIL, no daemon reachable",
			});
			Runner.WriteUnitReuse(reply.UnitReuseJson);
			return reply.Status == CompileDaemonStatus.Compiled ? 0 : 1;
		}

		return DaemonUsageError($"Unknown --daemon subcommand \"{daemonArgs[1]}\".");
	}

	/// <summary>
	/// kpm hands the rest of the command line to the package manager. Its commands, arguments and
	/// output are kpm's own, so there is one surface to learn and one implementation of it rather than a
	/// second copy here that would drift from the standalone tool.
	///
	/// Reached by reflection, and deliberately not referenced at build time: KPM.Core travels with an
	/// install rather than being part of Keysharp, so a build that could not fetch it still compiles, still
	/// packages and still runs everything else. Its absence is a message, not a crash.
	/// </summary>
	/// <param name="command"></param>
	/// <returns></returns>
	private static int HandlePackage(CliCommand command)
	{
		// Acquired before the first message and outside the try, because every path below reports through
		// it - including the catch. A `using` inside the try would detach the console while unwinding, and
		// send the failure message nowhere; and a plain Console.Error here reaches no terminal at all, since
		// this is a GUI-subsystem process until the parent's console is attached.
		using var console = ConsoleOutput.Acquire();
		var library = Path.Combine(command.ExeDir, "KPM.Core.dll");

		if (!File.Exists(library))
		{
			console.Error.WriteLine($"Package management is not available in this installation: {library} is missing."
									+ "\nkpm can be installed on its own from https://github.com/keysharp-org/KPM/releases.");
			return 1;
		}

		try
		{
			// A library too old to carry the command surface is the one failure worth naming: it says
			// "upgrade this install", where the generic reflection error would say nothing useful.
			var runner = Assembly.LoadFrom(library).GetType("Kpm.Cli.CommandRunner", throwOnError: false);
			var run = runner?.GetMethod("Run", [typeof(string[]), typeof(TextWriter), typeof(TextWriter), typeof(TextReader)]);

			if (run is null)
			{
				console.Error.WriteLine($"{library} is too old for this Keysharp: it does not provide the package"
										+ " commands. Reinstall Keysharp, or replace that file from"
										+ " https://github.com/keysharp-org/KPM/releases.");
				return 1;
			}

			// Which engine the registry resolves for: this one, whatever the caller's environment says.
			// The package manager reads it here rather than being told in every command.
			Environment.SetEnvironmentVariable("KPM_ENGINE_VERSION", Version.ToString());
			return (int)run.Invoke(null, [command.PackageArgs, console.Out, console.Error, console.In]);
		}
		catch (Exception ex)
		{
			// TargetInvocationException hides the real one, and a package command failing is ordinary news.
			var reported = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
			console.Error.WriteLine($"package command failed: {reported.GetType().Name}: {reported.Message}");
			return 1;
		}
	}

	/// <summary>
	/// Validate stops here. The load stays part of the check - bytes the runtime refuses are still a failed
	/// compile - as it is in Runner.CompileAndMaybeRun.
	/// </summary>
	/// <param name="reply"></param>
	/// <param name="command"></param>
	/// <returns></returns>
	private static int LoadCompiledResult(DaemonReply reply, CliCommand command)
	{
		try
		{
			ScriptExecutionState.Assembly = reply.CompiledGraph.Load(isCompiled: false);
			return 0;
		}
		catch (Exception ex)
		{
			return Runner.ReportCompileFailure(command, $"Loading the compiled script failed.\n\n{ex.GetType().Name}: {ex.Message}", false);
		}
	}

	/// <summary>Whether a runtime configuration describes a self-contained application, which carries its own runtime.</summary>
	internal static bool IsSelfContained(string runtimeConfig) =>
		System.Text.Json.Nodes.JsonNode.Parse(runtimeConfig)?["runtimeOptions"]?["includedFrameworks"] != null;

	/// <summary>
	/// The folder and name --dest gives an executable: a folder to write it in, under the script's name, or the file
	/// itself, named without the extension the platform adds: .exe on Windows, and on macOS .app, which names the bundle
	/// itself even when it exists. Other names are kept whole, so tool-1.2 has no extension.
	/// </summary>
	internal static (string OutputDir, string Name) ResolveCompileExeOutput(string dest, string scriptNameNoExt)
	{
#if WINDOWS
		const string extension = ".exe";
		const bool namesBundle = false;
#elif OSX
		const string extension = ".app";
		var namesBundle = Path.TrimEndingDirectorySeparator(dest).EndsWith(extension, StringComparison.OrdinalIgnoreCase);
#else
		const string extension = null;
		const bool namesBundle = false;
#endif

		if (!namesBundle && Runner.DestinationFolder(dest) is { } folder)
			return (folder, scriptNameNoExt);

		var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dest));
		var name = Path.GetFileName(fullPath);

		if (extension != null && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
			name = name[..^extension.Length];

		return (Path.GetDirectoryName(fullPath), name.Length == 0 ? scriptNameNoExt : name);
	}

	/// <summary>
	/// Loads the compiled graph the compile server returned and runs its application in this process. No
	/// compile-context Script is created here: running the graph creates its one runtime Script.
	/// </summary>
	/// <param name="reply"></param>
	/// <param name="scriptArgs"></param>
	/// <returns></returns>
	private static int RunCompiledResult(DaemonReply reply, string[] scriptArgs)
	{
		try
		{
			ScriptExecutionState.Assembly = reply.CompiledGraph.Load(isCompiled: false);
#if DEBUG
			_ = Keysharp.Internals.Diagnostics.Debug.WriteLine("Running compiled code (daemon).");
#endif
			Environment.ExitCode = CompiledUnitLoader.Execute(ScriptExecutionState.Assembly, scriptArgs);
		}
		catch (Exception ex)
		{
			if (ex is TargetInvocationException)
				ex = ex.InnerException;

			var error = new StringBuilder();
			_ = error.AppendLine("Execution error:\n");
			_ = error.AppendLine($"{ex.GetType().Name}: {ex.Message}");
			_ = error.AppendLine();
			_ = error.AppendLine(ex.StackTrace);
			Environment.ExitCode = Runner.Message(error.ToString(), true);
		}

		return Environment.ExitCode;
	}
}
