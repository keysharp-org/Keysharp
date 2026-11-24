using Keysharp.Internals.Os;

[assembly: InternalsVisibleTo("Keysharp.Tests")]

namespace Keysharp.Main;

/// <summary>
/// The Keysharp launcher. Command-line parsing lives in <see cref="Runner.Parse"/> (in Keysharp.Core, so
/// it is shared with a compiled script's "/script" path). This launcher only adds the
/// two things that must stay out of Keysharp.Core: hosting the compile daemon, and building an executable
/// (which uses the installed .NET SDK). Runner returns those as deferred results for us to
/// carry out here.
/// </summary>
public static class Program
{
	internal static Version Version => Assembly.GetExecutingAssembly().GetName().Version;

	[STAThread]
	public static int Main(string[] args)
	{
		// Run Script's static constructor eagerly so any error messageboxes render correctly even before a
		// Script instance exists (e.g. a daemon compile failure reported below).
		System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Script).TypeHandle);

#if OSX
		args = MacHelper.HandleArgs(args);
#endif
		ScriptExecutionState.LaunchArgs = args;
		var start = DateTime.UtcNow;
		var command = Runner.Parse(args);

#if OSX
		MacHelper.HandleCommand(command);
#endif

		// Daemon fast path: a source run - or --validate, the same compile without the run - can offload
		// compilation to the shared daemon, so this lean launcher never loads the parser/Roslyn.
		// KEYSHARP_DAEMON forces it on/off; if unset, release builds use it and debug builds do not.
		if (command.Kind == CliCommandKind.RunSource
				&& !command.Transpile
				&& !command.SyntaxOnly
				&& CompileDaemonClient.Enabled)
		{
			var reply = CompileClient.CompileViaServer(command);

			switch (reply.Status)
			{
				case CompileDaemonStatus.Compiled:
					// The daemon compiled in a process whose stderr goes nowhere, so its #Warning text rides back
					// with the bytes and is reported here instead.
					if (!string.IsNullOrEmpty(reply.WarningText))
						Console.Error.WriteLine(reply.WarningText);

					// The daemon compiled the source but this process runs it: point A_ScriptFullPath/A_ScriptDir at
					// the source the user launched, not at a path baked in by the daemon, or leave them to the
					// compiled "*" marker for stdin.
					ScriptExecutionState.SourcePath = command.FromStdin ? null : command.ScriptName;
					ScriptExecutionState.LaunchContext = ProgramLaunchContext.From(command.CreateCompileRequest());
					ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
					ScriptExecutionState.DebugAddress = command.Validate ? null : command.DebugAddress;

					if (command.Validate)
					{
						Console.WriteLine($"Compilation succeeded in {(DateTime.UtcNow - start).TotalSeconds:N3}s.");
						return LoadCompiledBytes(reply.AssemblyBytes, command);
					}
					else
						return RunCompiledBytes(reply.AssemblyBytes, command.ScriptArgs);

				// Elevated Windows callers retry locally because source and package lookup can hide access denial.
				// Ordinary runs with unrestored packages also retry, allowing restoration.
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
			CliCommandKind.Attach => Keysharp.Runtime.Debugging.DebugSession.RequestAttach(command.AttachTarget, command.DebugAddress),
#if WINDOWS
			CliCommandKind.Install => WindowsHelper.InstallToPath(command.ExeDir, command.ScriptArgs),
			CliCommandKind.Uninstall => WindowsHelper.RemoveFromPath(command.ExeDir, command.ScriptArgs),
			CliCommandKind.CloseInstances => WindowsHelper.CloseRunningInstances(command.ExeDir, command.ScriptArgs),
#endif
			_ => Runner.Execute(command),
		};
	}

	// Executable packaging uses the installed SDK without adding its build tooling to the runtime.
	private static int CompileToExe(CliCommand r)
	{
		var launcher = typeof(Program).Assembly.GetName().Name;
		var runtimeConfig = Path.Combine(AppContext.BaseDirectory, launcher + ".runtimeconfig.json");
		if (r.DestPath == "*") return Runner.Message("--dest * is only valid with --compile.", true);
		var sdk = SdkHost.Find();
		if (sdk == null) return Runner.Message($"Building an executable needs a .NET {Script.dotNetMajorVersion} SDK for {RuntimeInformation.RuntimeIdentifier}.", true);
		var (outputDir, name) = r.DestPath.Length == 0 ? (r.ScriptDir, r.NameNoExt) : ResolveCompileExeOutput(r.DestPath, r.NameNoExt);
#if WINDOWS
		var hostName = name + ".exe";
#else
		var hostName = name;
#endif
		var finalPath = Path.Combine(outputDir, hostName);
		if (!r.FromStdin && string.Equals(Path.GetFullPath(r.ScriptName), finalPath,
			OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
			return Runner.Message("The executable would replace its source script. Name another output with --dest.", true);
		IScriptCompiler compiler;
		IScriptCompilationResult compilation;
		using (Runner.NewCompileScript(r))
		{
			if (!ScriptingComponentRegistry.TryGetCompiler(out compiler, out var failure)) return Runner.Message(failure, true);
			compilation = compiler.Compile(new ScriptCompileRequest
			{
				SourceText = r.FromStdin ? r.ScriptName : null, ScriptPath = r.FromStdin ? null : r.ScriptName,
				CompilationName = name, RuntimeDirectory = AppContext.BaseDirectory, OutputDirectory = outputDir,
				Defines = r.Defines, AdditionalComponents = r.IncludeComponents, ExcludedComponents = r.ExcludeComponents,
				CodePage = r.CodePage, IncludeFile = r.IncludeFile, Output = ScriptCompilationOutput.Executable,
			});
		}
		if (!compilation.Success) return Runner.ReportCompileFailure(r, compilation.ErrorText, compilation.ErrorStdOut);
#if OSX
		if (compilation.ConsoleApp && Path.TrimEndingDirectorySeparator(r.DestPath).EndsWith(".app", StringComparison.OrdinalIgnoreCase))
			return Runner.Message("--dest names an application bundle, but #App { ConsoleApp: true } builds a bare executable.", true);
#endif
		if (!string.IsNullOrEmpty(compilation.WarningText)) Console.Error.WriteLine(compilation.WarningText);
		string staging = null;
		try
		{
			if (IsSelfContained(File.ReadAllText(runtimeConfig)))
				return Runner.Message("Building a framework-dependent executable needs a framework-dependent Keysharp installation.", true);
			_ = Directory.CreateDirectory(outputDir);
			staging = Directory.CreateDirectory(Path.Combine(outputDir, ".keysharp-exe-" + Guid.NewGuid().ToString("N"))).FullName;
			if (compiler.DeploySupportFiles(compilation, staging) is { } deploymentError) return Runner.Message(deploymentError, true);
			var support = Directory.GetFiles(staging, "*", SearchOption.AllDirectories)
				.Select(path => new ScriptSupportFile(path, Path.GetRelativePath(staging, path))).ToArray();
			var dll = Path.Combine(staging, name + ".dll");
			File.WriteAllBytes(dll, compilation.AssemblyBytes);
			var programName = AssemblyName.GetAssemblyName(dll).Name;
			if (support.Any(file => file.RelativePath.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase)
				|| Path.GetExtension(file.Source).Equals(".dll", StringComparison.OrdinalIgnoreCase)
				&& Path.GetFileNameWithoutExtension(file.Source).Equals(programName, StringComparison.OrdinalIgnoreCase)))
				return Runner.Message($"The script's name {programName} conflicts with an assembly its executable needs.", true);
			var carried = support.Where(file => DeploymentPaths.IsPayloadFile(file.RelativePath, file.Source)).ToHashSet();
			var payload = Path.Combine(staging, DeploymentPaths.PayloadName + ".dll");
			var payloadFiles = compilation.RequiredComponents.Contains(ScriptingComponentIds.Compiler, StringComparer.OrdinalIgnoreCase)
				? carried.Append(new ScriptSupportFile(dll, DeploymentPaths.ProgramCopy)) : carried;
			DeploymentPaths.WritePayload(payload, payloadFiles);
			var dependencies = Path.Combine(staging, name + ".deps.json");
			File.WriteAllText(dependencies, ApplicationDependencies(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, launcher + ".deps.json")), launcher, name));
			var files = support.Where(file => !carried.Contains(file)).Concat(new ScriptSupportFile[]
			{
				new(dll, name + ".dll"), new(runtimeConfig, name + ".runtimeconfig.json"),
				new(dependencies, name + ".deps.json"), new(payload, DeploymentPaths.PayloadName + ".dll"),
			}).ToArray();
			var host = Path.Combine(staging, "apphost");
			sdk.CreateAppHost(host, name + ".dll", OperatingSystem.IsWindows() && !compilation.ConsoleApp, dll);
#if OSX
			if (!compilation.ConsoleApp)
				return MacAppBundle.Build(sdk, host, name, Path.Combine(outputDir, name + ".app"), compilation.AssemblyBytes, files) is { } bundleError
					? Runner.Message(bundleError, true) : 0;
#endif
			var finished = Directory.CreateDirectory(Path.Combine(staging, "output")).FullName;
			sdk.Bundle(host, hostName, name, finished, files);
			File.Move(Path.Combine(finished, hostName), finalPath, overwrite: true);
			return 0;
		}
		catch (Exception error) { return Runner.Message($"Writing executable to {finalPath} failed: {error.Message}", true); }
		finally
		{
			if (staging != null)
				try { Directory.Delete(staging, true); }
				catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
		}
	}

	internal static bool IsSelfContained(string runtimeConfig) =>
		System.Text.Json.Nodes.JsonNode.Parse(runtimeConfig)?["runtimeOptions"]?["includedFrameworks"] != null;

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
		var full = Path.GetFullPath(dest);
		if (!namesBundle && (Directory.Exists(full) || Path.EndsInDirectorySeparator(dest)))
			return (Path.TrimEndingDirectorySeparator(full), scriptNameNoExt);
		full = Path.TrimEndingDirectorySeparator(full);
		var name = Path.GetFileName(full);
		if (extension != null && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
			name = name[..^extension.Length];
		return (Path.GetDirectoryName(full), name.Length == 0 ? scriptNameNoExt : name);
	}

	private static string ApplicationDependencies(string json, string launcher, string name)
	{
		var manifest = System.Text.Json.Nodes.JsonNode.Parse(json);
		foreach (var library in manifest["libraries"].AsObject().Where(entry => entry.Key.StartsWith(launcher + "/", StringComparison.Ordinal)).ToArray())
		{
			manifest["libraries"].AsObject().Remove(library.Key);
			manifest["libraries"][name + library.Key[launcher.Length..]] = library.Value.DeepClone();
		}
		foreach (var target in manifest["targets"].AsObject())
		{
			var libraries = target.Value.AsObject();
			foreach (var library in libraries.Where(entry => entry.Key.StartsWith(launcher + "/", StringComparison.Ordinal)).ToArray())
			{
				libraries.Remove(library.Key);
				libraries[name + library.Key[launcher.Length..]] = library.Value.DeepClone();
			}
			foreach (var library in libraries)
			{
				if (library.Key.StartsWith(name + "/", StringComparison.Ordinal))
					library.Value["runtime"] = new System.Text.Json.Nodes.JsonObject { [name + ".dll"] = new System.Text.Json.Nodes.JsonObject() };
				library.Value.AsObject().Remove("native");
				if (library.Value["runtimeTargets"] is System.Text.Json.Nodes.JsonObject targets)
					foreach (var asset in targets.Where(asset => asset.Value?["assetType"]?.GetValue<string>() == "native").Select(asset => asset.Key).ToArray()) targets.Remove(asset);
			}
		}
		return manifest.ToJsonString();
	}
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
				CompileDaemonStatus.Compiled => $"daemon ping: OK, {reply.AssemblyBytes.Length} bytes"
					+ (string.IsNullOrEmpty(reply.WarningText) ? "" : $"\n{reply.WarningText}"),
				CompileDaemonStatus.CompileFailed or CompileDaemonStatus.PackageRestoreNeeded => $"daemon ping: COMPILE ERROR\n{reply.ErrorText}",
				_ when reply.ErrorText != null => $"daemon ping: FAIL, the daemon could not compile\n{reply.ErrorText}",
				_ => "daemon ping: FAIL, no daemon reachable",
			});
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
	/// <param name="arr"></param>
	/// <param name="command"></param>
	/// <returns></returns>
	private static int LoadCompiledBytes(byte[] arr, CliCommand command)
	{
		try
		{
			ScriptExecutionState.AssemblyImage = arr;
			ScriptExecutionState.Assembly = Assembly.Load(arr);
			return 0;
		}
		catch (Exception ex)
		{
			return Runner.ReportCompileFailure(command, $"Loading the compiled script failed.\n\n{ex.GetType().Name}: {ex.Message}", false);
		}
	}

	/// <summary>
	/// Loads a precompiled script assembly (bytes returned by the compile server) and invokes its entry
	/// point in this process. No compile-context Script is created here: the compiled assembly's own Main
	/// creates its runtime Script.
	/// </summary>
	/// <param name="arr"></param>
	/// <param name="scriptArgs"></param>
	/// <returns></returns>
	private static int RunCompiledBytes(byte[] arr, string[] scriptArgs)
	{
		try
		{
			ScriptExecutionState.AssemblyImage = arr;
			ScriptExecutionState.Assembly = Assembly.Load(arr);
			var program = ScriptExecutionState.Assembly.GetType($"{Keywords.MainNamespaceName}.{Keywords.MainClassName}");
			var main = program.GetMethod("Main");
#if DEBUG
			_ = Keysharp.Internals.Diagnostics.Debug.WriteLine("Running compiled code (daemon).");
#endif
			_ = main.Invoke(null, [scriptArgs]).TryCoerceInt(out var exitCode);
			Environment.ExitCode = exitCode;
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
