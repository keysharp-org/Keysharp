using Keysharp.Builtins;
using Keysharp.Components.Scripting;
#if !WINDOWS
using MessageBoxIcon = Eto.Forms.MessageBoxType;
#endif

namespace Keysharp.Internals.Scripting
{
	internal enum CliCommandKind
	{
		Error,
		Help,
		Version,
		About,
		RunSource,
		RunAssembly,
		CompileAsm,
		CompileExe,
		Daemon,
		Package,
		Install,
		Uninstall,
		CloseInstances,
		Attach,
	}

	internal sealed class CliCommand
	{
		internal CliCommandKind Kind;
		internal string ErrorText;
		internal string ExeDir;
		internal Assembly EntryAssembly;

		// Every script file named, in order; empty for stdin. Only --compile takes more than one, so the
		// fields below describe Scripts[0].
		internal string[] Scripts = [];
		internal string ScriptName = "";
		internal string NameNoExt = "";
		internal string ScriptDir = "";
		internal string DestPath = "";
		internal string[] ScriptArgs = [];
		internal string[] KeysharpArgs = [];
		internal string[] Defines = [];   // --define:NAME symbols, handed to the compilation this command performs
		internal string[] IncludeComponents = [];
		internal string[] ExcludeComponents = [];
		internal int CodePage;   // --cpN, 0 when absent
		internal string IncludeFile;   // --include's full path, null when absent
		internal bool FromStdin;
		internal bool Validate;
		internal bool SyntaxOnly;
		internal bool Transpile;
		// Null without /Debug or --attach, empty for the default debugger address.
		internal string DebugAddress;
		internal string AttachTarget;
		internal bool ReportUnitReuse = Conversions.ParseBoolish(Environment.GetEnvironmentVariable(Runner.UnitReuseReportVariable)?.Trim()) ?? false;

		internal string[] DaemonArgs = [];
		// Everything after --kpm, passed to the package manager verbatim: they are its commands, not ours.
		internal string[] PackageArgs = [];

		internal bool RequiresLauncher => Kind is CliCommandKind.CompileExe
												   or CliCommandKind.Daemon
												   or CliCommandKind.Package
												   or CliCommandKind.Install
												   or CliCommandKind.Uninstall
												   or CliCommandKind.CloseInstances
												   or CliCommandKind.Attach;

		internal static CliCommand Error(string text) => new() { Kind = CliCommandKind.Error, ErrorText = text };
		internal static CliCommand Simple(CliCommandKind kind, Assembly asm, string exeDir) => new() { Kind = kind, EntryAssembly = asm, ExeDir = exeDir };

		internal Keysharp.Components.Scripting.ScriptCompileRequest CreateCompileRequest(
			Keysharp.Components.Scripting.ScriptCompilationOutput output = Keysharp.Components.Scripting.ScriptCompilationOutput.InMemory,
			bool refreshStore = false) => new()
		{
			SourceText = FromStdin ? ScriptName : null,
			ScriptPath = FromStdin ? null : ScriptName,
			CompilationName = FromStdin ? null : (string.IsNullOrEmpty(NameNoExt)
				? Path.GetFileNameWithoutExtension(ScriptName) : NameNoExt),
			RuntimeDirectory = ExeDir,
			Defines = Defines,
			AdditionalComponents = IncludeComponents,
			ExcludedComponents = ExcludeComponents,
			CodePage = CodePage,
			IncludeFile = IncludeFile,
			Output = output,
			EmitGeneratedCode = Transpile,
			DebugInstrumentation = DebugAddress != null,
			AllowPackageRestore = !Validate,
			ReportUnitReuse = ReportUnitReuse,
			RefreshStore = refreshStore,
		};
	}

	/// <summary>
	/// Single source of truth for Keysharp command-line parsing and Core-supported execution. The launcher
	/// calls <see cref="Parse"/> once, handles launcher-only command kinds, and delegates the rest to
	/// <see cref="Execute"/>. Compiled scripts use the same parser through "/script", but reject command
	/// kinds which require the launcher.
	/// </summary>
	internal class Runner
	{
		internal const string UnitReuseReportVariable = "KEYSHARP_UNIT_REUSE_REPORT";
		internal const string UnitReuseReportPrefix = "Keysharp unit reuse: ";
		private const int RetryCompilation = int.MinValue;
		internal static CliCommand Parse(string[] args)
		{
			var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
			var exePath = string.IsNullOrEmpty(asm.Location) ? Environment.ProcessPath : Path.GetFullPath(asm.Location);

			if (exePath.IsNullOrEmpty())
				exePath = Environment.ProcessPath;

			var exeName = Path.GetFileNameWithoutExtension(exePath);
			var exeDir = Path.GetFullPath(Path.GetDirectoryName(exePath));
			var command = CliCommand.Simple(CliCommandKind.RunSource, asm, exeDir);
			var compileExe = false;
			var loadAsm = false;
			var compileAsm = false;
			var defines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var includeComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var excludeComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			for (var i = 0; i < args.Length; i++)
			{
				if (!TryGetSwitch(args[i], out var option) && !TryGetAhkSlashSwitch(args[i], out option))
				{
					SetInput(command, args, i);
					break;
				}

				var opt = option.ToLowerInvariant();

				if (opt.StartsWith("asm:", StringComparison.Ordinal) || opt.StartsWith("assembly:", StringComparison.Ordinal))
					return CliCommand.Error("Compiled scripts use their recorded entry point. Use --asm without an entry point.");

				// --define:NAME[,NAME...] predefines conditional-compilation symbols, like C#'s -define. Repeatable.
				// This is also the only way to configure an IMPORTED module's compilation: a module is compiled once
				// and shared by every importer, so an importer's own #defines cannot reach it.
				if (opt.StartsWith("define:", StringComparison.OrdinalIgnoreCase))
				{
					if (AddDefineSymbols(option, defines) is string defineError)
						return CliCommand.Error("--define: " + defineError);

					continue;
				}

				if (opt.StartsWith("errorstdout=", StringComparison.OrdinalIgnoreCase))
					continue;

				if (opt.StartsWith("debug=", StringComparison.OrdinalIgnoreCase))
				{
					command.DebugAddress = option["debug=".Length..];

					if (!Keysharp.Runtime.Debugging.DebugSession.TryParseAddress(command.DebugAddress, out _, out _))
						return CliCommand.Error($"/Debug={command.DebugAddress} is not a valid host:port.");

					continue;
				}

				if (opt == "attach" || opt.StartsWith("attach=", StringComparison.Ordinal))
				{
					var attachAddress = opt == "attach" ? "" : option["attach=".Length..];

					if (!Keysharp.Runtime.Debugging.DebugSession.TryParseAddress(attachAddress, out _, out _))
						return CliCommand.Error($"--attach={attachAddress} is not a valid host:port.");

					if (i + 2 != args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
						return CliCommand.Error("--attach takes one target: the PID of a script running with --debug, or a WinTitle one of its windows matches.");

					return new CliCommand
					{
						Kind = CliCommandKind.Attach,
						EntryAssembly = asm,
						ExeDir = exeDir,
						DebugAddress = attachAddress,
						AttachTarget = args[i + 1],
					};
				}

				if (IsCodePageSwitch(opt))
				{
					_ = int.TryParse(opt.AsSpan(2), out command.CodePage);
					continue;
				}

				switch (opt)
				{
					case "force":
					case "f":
					case "restart":
					case "r":
					case "errorstdout":
						break;

					case "debug":
						command.DebugAddress = "";
						break;

					case "version":
					case "v":
						return CliCommand.Simple(CliCommandKind.Version, asm, exeDir);

					case "help":
					case "h":
					case "?":
						return CliCommand.Simple(CliCommandKind.Help, asm, exeDir);

					case "daemon":
						return new CliCommand { Kind = CliCommandKind.Daemon, EntryAssembly = asm, ExeDir = exeDir, DaemonArgs = [.. args.Skip(i)] };

					// --kpm <command> [args]: everything after it belongs to the package manager, including
					// anything that looks like a switch of ours - `--kpm validate .` validates a registry, not
					// a script. Taking the rest of the line rather than parsing it here is what keeps the two
					// command surfaces from having to agree on anything.
					// Named for the tool rather than spelled --package, which would read as the #Package
					// directive and therefore as NuGet.
					case "kpm":
						return new CliCommand { Kind = CliCommandKind.Package, EntryAssembly = asm, ExeDir = exeDir, PackageArgs = [.. args.Skip(i + 1)] };

					case "validate":
						command.Validate = true;
						break;

					case "validate-syntax":
					case "syntax-only":
					case "parse-only":
						command.SyntaxOnly = true;
						break;

					case "about":
						return CliCommand.Simple(CliCommandKind.About, asm, exeDir);

					case "asm":
					case "assembly":
						loadAsm = true;
						break;

					case "transpile":
						command.Transpile = true;
						break;

					case "with-parser":
						_ = includeComponents.Add("parser");
						break;

					case "with-compiler":
						_ = includeComponents.Add("compiler");
						break;

					case "with-component":
						if (i + 1 >= args.Length || TryGetSwitch(args[i + 1], out _))
							return CliCommand.Error("--with-component requires parser or compiler.");
						var componentName = args[++i].ToLowerInvariant();
						if (componentName is not ("parser" or "compiler"))
							return CliCommand.Error("--with-component supports parser or compiler.");
						_ = includeComponents.Add(componentName);
						break;

					case "without-parser":
						_ = excludeComponents.Add("parser");
						break;

					case "without-compiler":
						_ = excludeComponents.Add("compiler");
						break;

					case "without-component":
						if (i + 1 >= args.Length || TryGetSwitch(args[i + 1], out _))
							return CliCommand.Error("--without-component requires parser or compiler.");
						var excludedComponentName = args[++i].ToLowerInvariant();
						if (excludedComponentName is not ("parser" or "compiler"))
							return CliCommand.Error("--without-component supports parser or compiler.");
						_ = excludeComponents.Add(excludedComponentName);
						break;

					case "compile:exe":
						compileExe = true;
						break;
					case "compile":
						if (i + 1 < args.Length && args[i + 1].Equals("exe", StringComparison.OrdinalIgnoreCase))
							return CliCommand.Error("--compile exe is now --compile:exe.");
						if (i + 1 < args.Length && args[i + 1].Equals("exe-min", StringComparison.OrdinalIgnoreCase))
							return CliCommand.Error("Use --compile:exe to build a single-file executable.");
						if (i + 1 < args.Length && args[i + 1].ToLowerInvariant() is "asm" or "dll") i++;
						compileAsm = true;
						break;
					case "dest":
						if (i + 1 >= args.Length || TryGetSwitch(args[i + 1], out _))
							return CliCommand.Error("--dest requires an output path.");

						command.DestPath = args[++i];
						break;

					case "include":
						if (TakeIncludeFile(args, ref i, ref command.IncludeFile) is string includeError)
							return CliCommand.Error(includeError);

						break;

					case "ilib":
						if (i + 1 >= args.Length)
							return CliCommand.Error("--iLib requires an output path.");

						command.Validate = true;//The path it takes is ignored, so this is exactly --validate.
						i++;
						break;

					case "script":
						break;

					// Without this, a colon-less --define falls through to `default:` and is taken for the script name,
					// so an obvious typo reports "Could not find the script file ...\--define".
					case "define":
						return CliCommand.Error("--define requires a symbol, as --define:NAME[,NAME...].");
#if WINDOWS

					// Register/unregister the shell integration and the PATH entry. An optional trailing
					// "user" or "machine" picks the scope; without one it follows what this process can
					// actually do - machine-wide when elevated, otherwise the current user only.
					case "install":
					case "uninstall":
						return new CliCommand
						{
							Kind = opt == "install" ? CliCommandKind.Install : CliCommandKind.Uninstall,
							EntryAssembly = asm,
							ExeDir = exeDir,
							ScriptArgs = [.. args.Skip(i + 1)],
						};

					// Closes every running process of this install (scripts launched via Keysharp.exe, the
					// compile daemon, and Keyview) so a locked Keysharp.exe / Keysharp.Core.dll can be replaced
					// or removed. Offered as a manual command; the MSI itself closes instances with an injected
					// version-independent action (see Keysharp.Install/package-windows.ps1). An optional trailing
					// number is treated as a UILevel: >= 5 shows a confirmation before closing.
					case "close-instances":
						return new CliCommand
						{
							Kind = CliCommandKind.CloseInstances,
							EntryAssembly = asm,
							ExeDir = exeDir,
							ScriptArgs = [.. args.Skip(i + 1)],
						};
#endif

					default:
						SetInput(command, args, i);
						break;
				}

				if (!string.IsNullOrEmpty(command.ScriptName))
					break;
			}

			if (!string.IsNullOrEmpty(command.ScriptName) && IsCompiledScriptInput(command.ScriptName))
				loadAsm = true;

			if (string.IsNullOrEmpty(command.ScriptName) && !loadAsm)
			{
				var candidates = new List<string>(9);

				// A single-file executable runs from where it extracted itself, so its own folder is searched as well.
				foreach (var dir in new[] { Environment.CurrentDirectory, Path.GetDirectoryName(Environment.ProcessPath) ?? exeDir, exeDir })
					foreach (var ext in new[] { ".ahk", ".ks", ".cks" })
						candidates.Add(Path.Combine(dir, exeName + ext));

				foreach (var candidate in candidates)
				{
					if (File.Exists(candidate))
					{
						command.ScriptName = candidate;
						break;
					}
				}

				// A discovered .cks must take the assembly path; the explicit-argument equivalent was routed
				// there at the IsCompiledScriptInput check above, which ran before discovery.
				if (IsCompiledScriptInput(command.ScriptName))
					loadAsm = true;

				// The script was discovered rather than named, so SetInput never ran and every argument was a switch:
				// all of them are Keysharp's, and error reporting reads --errorstdout from them.
				if (!string.IsNullOrEmpty(command.ScriptName))
					command.KeysharpArgs = args;
			}

			if (loadAsm && string.IsNullOrEmpty(command.ScriptName))
				return CliCommand.Error("No assembly was specified.");
			if (loadAsm && command.DebugAddress != null)
				return CliCommand.Error("/Debug can only debug a script run from its source, not a compiled script.");

			if (loadAsm && command.Transpile)
				return CliCommand.Error("--transpile transpiles source to a C# project, so it cannot be given a compiled script.");

			if (loadAsm && (command.Validate || command.SyntaxOnly || compileAsm || compileExe || command.DestPath.Length != 0))
				return CliCommand.Error("--validate, --validate-syntax, --compile, --compile:exe and --dest work on a script's source, so they cannot be given a compiled script.");

			if (loadAsm)
				return new CliCommand
				{
					Kind = CliCommandKind.RunAssembly,
					EntryAssembly = asm,
					ExeDir = exeDir,
					ScriptName = command.ScriptName,
					ScriptArgs = command.ScriptArgs,
					KeysharpArgs = command.KeysharpArgs,
					Defines = [.. defines],
				};

			if (command.ScriptName == "*")
			{
				command.FromStdin = true;
				string s;
				var sb = new StringBuilder(2048);

				while ((s = Console.ReadLine()) != null)
					sb.AppendLine(s);

				command.ScriptName = sb.ToString();
			}

			if (string.IsNullOrEmpty(command.ScriptName))
				return CliCommand.Error($"No script was specified, no text was read from stdin, and no default script named {exeName}.ahk, {exeName}.ks or {exeName}.cks was found in the current folder or next to the executable.");

			if (!command.FromStdin && !command.ScriptName.IsNamedPipe() && !File.Exists(command.ScriptName))
				return CliCommand.Error($"Could not find the script file {command.ScriptName}."
					+ (compileAsm && Path.GetFileName(command.ScriptName).ToLowerInvariant() is ("exe" or "exe-min" or "asm" or "dll") and var word
						? $" --compile {word} is now --compile{(word is "exe" or "exe-min" ? ":exe" : "")}." : ""));

			if (!compileAsm && !compileExe && !command.Transpile && command.DestPath.Length != 0)
				return CliCommand.Error("--dest is only valid with --compile, --compile:exe or --transpile.");

			if (command.DestPath.Length != 0 && command.DestPath != "*")
			{
				try { _ = Path.GetFullPath(command.DestPath); }
				catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
				{
					return CliCommand.Error($"--dest '{command.DestPath}' is not a valid path: {ex.Message}");
				}
			}

			if (compileAsm && compileExe)
				return CliCommand.Error("--compile and --compile:exe cannot be combined.");

			if (command.SyntaxOnly && (compileAsm || compileExe || command.Transpile || command.Validate))
				return CliCommand.Error("--validate-syntax cannot be combined with --compile, --transpile, or --validate.");

			if (command.Transpile && (compileAsm || compileExe || command.Validate))
				return CliCommand.Error("--transpile transpiles a script to a C# project, so it cannot be combined with --compile or --validate.");

			if ((command.Transpile || compileExe) && command.DestPath == "*")
				return CliCommand.Error("--dest * is only valid with --compile.");

			// No script runs, so nothing after the script is an argument of one.
			if ((compileAsm || compileExe || command.Transpile) && command.ScriptArgs.FirstOrDefault(argument =>
					(TryGetSwitch(argument, out _) || TryGetAhkSlashSwitch(argument, out _)) && !File.Exists(argument)) is { } misplaced)
				return CliCommand.Error($"{misplaced} follows the script. Switches go before the script.");

			if ((compileExe || command.Transpile) && command.ScriptArgs.Length != 0)
				return CliCommand.Error(compileExe ? "--compile:exe builds one executable, so it takes a single script."
					: "--transpile writes one project, so it takes a single script.");

			if (includeComponents.Overlaps(excludeComponents))
				return CliCommand.Error("A scripting component cannot be both included and excluded.");

			if (command.DebugAddress != null && (compileAsm || compileExe || command.Transpile || command.SyntaxOnly))
				return CliCommand.Error("/Debug runs a script under a debugger, so it cannot be combined with --compile, --transpile or --validate-syntax.");

			// A batch shares one warm compiler.
			var scripts = command.FromStdin ? [] : new[] { command.ScriptName };

			if (compileAsm && !command.FromStdin)
				scripts = [.. scripts, .. command.ScriptArgs];
			if (compileAsm && scripts.Any(IsCompiledScriptInput))
				return CliCommand.Error("--compile works on source scripts, so it cannot be given a compiled script.");

			command.Kind = compileExe ? CliCommandKind.CompileExe : compileAsm ? CliCommandKind.CompileAsm : CliCommandKind.RunSource;
			command.Scripts = scripts;
			(command.NameNoExt, command.ScriptDir) = GetScriptOutputPaths(command.ScriptName, command.FromStdin);
			command.Defines = [.. defines];
			command.IncludeComponents = [.. includeComponents];
			command.ExcludeComponents = [.. excludeComponents];
			return command;
		}

		internal static int Execute(CliCommand command)
		{
			while (true)
			{
				var result = ExecuteOnce(command);

				if (result != RetryCompilation || Environment.GetEnvironmentVariable(ReloadHandshake.HandshakeVar) == null)
					return result;

				if (command.Kind == CliCommandKind.Error)
					command = Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
			}
		}

		// The Script a compile of the command's script runs under. Error reporting reads --errorstdout from its arguments;
		// without them a compile failure on a headless runner opens a modal dialog and the process hangs.
		internal static Script NewCompileScript(CliCommand command)
		{
			var script = new Script();
			SetScriptIdentity(script, command.FromStdin ? null : command.ScriptName);
			script.ValidateThenExit = command.Validate;
			script.KeysharpArgs = command.KeysharpArgs;
			script.ScriptArgs = command.ScriptArgs;
			return script;
		}

		// Error dialogs name, edit and reload the script being compiled. A null path is source text.
		internal static void SetScriptIdentity(Script script, string scriptPath)
		{
			script.scriptPath = scriptPath == null ? "*" : Path.GetFullPath(scriptPath);
			script.ScriptName = Path.GetFileName(script.scriptPath);
		}

		private static int ExecuteOnce(CliCommand command)
		{
			try
			{
				switch (command.Kind)
				{
					case CliCommandKind.Error:
						return Message(command.ErrorText, true);

					case CliCommandKind.Version:
						return Message($"{command.EntryAssembly.GetName().Version}", false);

					case CliCommandKind.Help:
						return Message(HelpText(command.EntryAssembly), false);

					case CliCommandKind.About:
						return Message(new StreamReader(Path.Combine(command.ExeDir, "license.txt")).ReadToEnd(), false);

					case CliCommandKind.RunAssembly:
						// A precompiled assembly run from a file (or "*" from stdin): its own path is the running script,
						// so A_ScriptFullPath/A_ScriptDir reflect where the .cks/.dll actually is, not where it was built.
						ScriptExecutionState.SourcePath = command.ScriptName;
						ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
						ScriptExecutionState.DebugAddress = command.DebugAddress;
						ScriptExecutionState.CompileRequest = command.CreateCompileRequest();

						// A precompiled script is deployed with the components it needs beside it.
						if (command.ScriptName != "*")
							ScriptingComponentRegistry.AddSearchRoot(Path.GetDirectoryName(Path.GetFullPath(command.ScriptName)));

						Assembly entry;
						try
						{
							entry = LoadCompiledScript(command);
						}
						catch (Exception ex) when (ex is BadImageFormatException or InvalidDataException or EndOfStreamException)
						{
							var name = command.ScriptName == "*" ? "The program read from standard input" : command.ScriptName;
							return ReportArtifactFailure(command, command.ScriptName == "*" ? null : command.ScriptName,
								$"{name} is not a valid compiled script: {ex.Message}");
						}
#if DEBUG
						Diagnostics.Debug.WriteLine("Running compiled code.");
#endif
						return CompiledUnitLoader.Execute(entry, command.ScriptArgs);

					case CliCommandKind.RunSource:
					case CliCommandKind.CompileAsm:
						return CompileAndMaybeRun(command);

					default:
						return Message("This option is only available from the Keysharp launcher.", true);
				}
			}
			catch (Exception ex)
			{
				return ExecutionError(ex);
			}
		}

		private static int ExecutionError(Exception ex)
		{
			if (ex is TargetInvocationException)
				ex = ex.InnerException;

			var error = new StringBuilder();
			_ = error.AppendLine("Execution error:\n");
			_ = error.AppendLine($"{ex.GetType().Name}: {ex.Message}");
			_ = error.AppendLine();
			_ = error.AppendLine(ex.StackTrace);
			return Message(error.ToString(), true);
		}

		/// <summary>
		/// Loads the command's script from its launch record when the record describes the script as it is now, with
		/// neither the compile daemon nor the compiler, and returns the entry assembly to run or validate. Returns false, having
		/// done nothing the launch shows, when there is no such record: the script is then compiled as usual.
		/// <paramref name="refused"/> tells that there was one whose code the runtime refused.
		/// </summary>
		internal static bool TryLaunchRecorded(CliCommand command, out Assembly entry, out bool refused)
		{
			entry = null;
			refused = false;
			if (command.Kind != CliCommandKind.RunSource || command.Transpile || command.SyntaxOnly || command.FromStdin || command.DebugAddress != null)
				return false;
			var phase = LaunchDiagnostics.Start();
			var request = command.CreateCompileRequest();
			LaunchRecord.Hit hit = null;
			try
			{
				hit = LaunchRecord.Find(request);
				LaunchDiagnostics.End("launch-record", phase);
				if (hit == null)
					return false;
				// As a run the daemon compiled: this process runs the source the user launched, which the compiled "*" names.
				ScriptExecutionState.SourcePath = command.ScriptName;
				ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
				ScriptExecutionState.DebugAddress = command.DebugAddress;
				entry = CompiledUnitLoader.Snapshot.FromGraph(hit.Graph).Load(isCompiled: false);
			}
			catch (Exception e)
			{
				// Whatever goes wrong with a record before its program runs is a miss, and the script compiles as usual.
				_ = Diagnostics.Debug.WriteLine($"Launch record not used: {e.GetType().Name}: {e.Message}");
				entry = null;
				refused = hit != null;
				return false;
			}
			// Module.Import takes its runtime directory and defines from the request.
			ScriptExecutionState.CompileRequest = request;
			ScriptExecutionState.Assembly = entry;
			if (!string.IsNullOrEmpty(hit.Warnings))
				Console.Error.WriteLine(hit.Warnings);
			if (command.ReportUnitReuse)
				WriteUnitReuse(hit.Report().ToJson());
			return true;
		}

		/// <summary>
		/// Exports the command's script as a C# project into the folder --dest names, or the one beside the script.
		/// </summary>
		private static int ExportProject(CliCommand command)
		{
			// Source text has no name, so its project, like the program built from it, is named Script.
			var directory = command.DestPath.Length != 0 ? Path.GetFullPath(command.DestPath)
				: CSharpProjectExport.DefaultDirectory(command.ScriptDir, command.FromStdin ? "Script" : command.NameNoExt);
			var hasCompiler = ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var componentFailure);
			using var script = NewCompileScript(command);
			if (!hasCompiler)
				return Message(componentFailure, true);

			var error = CSharpProjectExport.Export(compiler, command.CreateCompileRequest(Keysharp.Components.Scripting.ScriptCompilationOutput.CSharpProject),
				directory, out var result);
			// Failed-compilation text already includes its warnings.
			if (error == null && !string.IsNullOrEmpty(result.WarningText))
				Console.Error.WriteLine(result.WarningText);
			if (error != null)
				return Message(error, true, result?.ErrorStdOut == true);
			Console.WriteLine($"Transpiled to a C# project in {directory}.");
			return 0;
		}

		/// <summary>
		/// Compiles every script the command names to a <c>.cks</c>, sharing the daemon or this process's compiler.
		/// </summary>
		private static int CompileToAssemblies(CliCommand command)
		{
			if (command.FromStdin)
				return EmitAssembly(command, null);

			// --dest names a single output, so it cannot describe a set.
			if (command.Scripts.Length > 1 && command.DestPath.Length != 0)
				return Message("--dest names a single output file, so it cannot be given with several scripts.", true);

			// Scripts of one name in one folder, such as a.ahk and a.ks, would write one output, the second over the first.
			if (command.Scripts.Where(File.Exists).Select(script => Path.GetFullPath(OutputOf(script))).GroupBy(output => output, ModulePaths.Comparer)
					.FirstOrDefault(outputs => outputs.Count() > 1) is { } shared)
				return Message($"More than one script would be compiled to {shared.Key}. Compile each with its own --dest.", true);

			string OutputOf(string script)
			{
				var (nameNoExt, scriptDir) = GetScriptOutputPaths(script, false);
				return ResolveCompileAsmOutput(command.DestPath, scriptDir, nameNoExt);
			}

			// Keep going after a failure: stopping would leave scripts uncompiled that separate invocations
			// would have produced.
			var failed = 0;

			foreach (var scriptPath in command.Scripts)
				if (EmitAssembly(command, scriptPath) != 0)
					failed++;

			return failed == 0 ? 0 : 1;
		}

		/// <summary>
		/// Compiles one script and writes its assembly beside it, or where --dest says.
		/// <paramref name="scriptPath"/> is null for stdin.
		/// </summary>
		private static int EmitAssembly(CliCommand command, string scriptPath)
		{
			if (scriptPath != null && !scriptPath.IsNamedPipe() && !File.Exists(scriptPath))
				return ReportArtifactFailure(command, scriptPath, $"Could not find the script file {scriptPath}.");

			var (nameNoExt, scriptDir) = GetScriptOutputPaths(scriptPath ?? command.ScriptName, scriptPath == null);
			var asmPath = ResolveCompileAsmOutput(command.DestPath, scriptDir, nameNoExt);

			if (scriptPath != null && asmPath != "*" && ModulePaths.Comparer.Equals(Path.GetFullPath(scriptPath), Path.GetFullPath(asmPath)))
				return ReportArtifactFailure(command, scriptPath, "The compiled script would replace its source script. Name another output with --dest.");

			var compilation = CompileArtifact(command, new ScriptCompileRequest
			{
				SourceText = scriptPath == null ? command.ScriptName : null,
				ScriptPath = scriptPath,
				CompilationName = nameNoExt,
				RuntimeDirectory = command.ExeDir,
				Defines = command.Defines,
				AdditionalComponents = command.IncludeComponents,
				ExcludedComponents = command.ExcludeComponents,
				CodePage = command.CodePage,
				IncludeFile = command.IncludeFile,
				Output = Keysharp.Components.Scripting.ScriptCompilationOutput.Assembly,
				OutputDirectory = asmPath == "*" ? null : Path.GetDirectoryName(Path.GetFullPath(asmPath)),
				AllowPackageRestore = !command.Validate,
				ReportUnitReuse = command.ReportUnitReuse,
			});

			if (compilation.Bytes is not { } arr)
				return ReportArtifactFailure(command, scriptPath, compilation.ErrorText, compilation.ErrorStdOut);

			// Failed-compilation text already includes its warnings.
			if (!string.IsNullOrEmpty(compilation.WarningText))
				Console.Error.WriteLine(compilation.WarningText);
			WriteUnitReuse(compilation.UnitReuseJson);

			if (asmPath == "*" && compilation.RequiredComponents.Length != 0)
				return ReportArtifactFailure(command, scriptPath, "--dest * cannot emit an assembly which requires sidecar scripting components. Write it to a file or exclude those components.", compilation.ErrorStdOut);

			if (asmPath == "*")
			{
				try
				{
					using var stdout = Console.OpenStandardOutput();
					stdout.Write(arr);
					return 0;
				}
				catch (Exception writeex)
				{
					return ReportArtifactFailure(command, scriptPath, $"Writing assembly to standard output failed: {writeex.Message}", compilation.ErrorStdOut);
				}
			}

			// Checked before the .cks is written, so a deployment error leaves no .cks without its support files.
			if (CompiledScriptDeployment.Verify(() => compilation.SupportFiles, out var supportFiles) is { } deploymentError)
				return ReportArtifactFailure(command, scriptPath, deploymentError, compilation.ErrorStdOut);

			var outputDir = Path.GetDirectoryName(Path.GetFullPath(asmPath));
			var newOutputDir = !Directory.Exists(outputDir);
			// Written beside the destination and renamed over it, so a failed write keeps the previous .cks.
			var temporary = $"{asmPath}.{Guid.NewGuid():N}.tmp";

			try
			{
				_ = Directory.CreateDirectory(outputDir);
				File.WriteAllBytes(temporary, arr);
				if (CompiledScriptDeployment.Copy(supportFiles, outputDir) is { } copyError)
					throw new IOException(copyError);
				File.Move(temporary, asmPath, overwrite: true);
			}
			catch (Exception writeex)
			{
				try
				{
					File.Delete(temporary);

					if (newOutputDir && !Directory.EnumerateFileSystemEntries(outputDir).Any())
						Directory.Delete(outputDir);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

				return ReportArtifactFailure(command, scriptPath, $"Writing assembly to {asmPath} failed: {writeex.Message}", compilation.ErrorStdOut);
			}

			return 0;
		}

		internal static CompileOutcome CompileArtifact(CliCommand command, ScriptCompileRequest request)
		{
			return CompileService.Compile(request, mayStartDaemon: true, () =>
			{
				var script = NewCompileScript(command);
				SetScriptIdentity(script, request.ScriptPath);
				script.ScriptArgs = [];
				return script;
			});
		}

		/// <summary>Writes the one stderr line that carries a requested unit reuse report as JSON.</summary>
		internal static void WriteUnitReuse(string json)
		{
			if (string.IsNullOrEmpty(json)) return;
			try
			{
				Console.Error.WriteLine(UnitReuseReportPrefix + json);
			}
			catch (Exception error) when (error is IOException or ObjectDisposedException) { }
		}

		/// <summary>
		/// Reports a failure to compile, load or write the script at <paramref name="scriptPath"/>, null for source text,
		/// through a Script carrying the command's switches and the script's identity. The error dialog's Reload compiles the
		/// fixed script again through <see cref="Execute"/>.
		/// </summary>
		internal static int ReportArtifactFailure(CliCommand command, string scriptPath, string error, bool errorStdOut = false)
		{
			using var script = NewCompileScript(command);
			SetScriptIdentity(script, scriptPath);
			// A compile that fails without text reads as the daemon reports one.
			return Message(error ?? "Unknown compile error.", true, errorStdOut);
		}

		private static int CompileAndMaybeRun(CliCommand command)
		{
			if (command.SyntaxOnly)
				return ValidateSyntax(command);

			if (command.Transpile)
				return ExportProject(command);

			// Emitting assemblies shares only the compile call with running one, and needs it in a loop.
			if (command.Kind == CliCommandKind.CompileAsm)
				return CompileToAssemblies(command);

			// Tell the (about-to-run) compiled assembly where it is actually running from: the script file's full
			// path, or null for stdin so the compiled "*" marker stands. Drives A_ScriptFullPath/A_ScriptDir.
			ScriptExecutionState.SourcePath = command.FromStdin ? null : command.ScriptName;
			ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
			ScriptExecutionState.DebugAddress = command.Validate ? null : command.DebugAddress;
			var start = DateTime.UtcNow;

			// An unchanged script launches from its launch record, which needs neither the daemon nor the compiler.
			if (!TryLaunchRecorded(command, out var entry, out var refused))
			{
				// Tell the compiled program where it is actually running from, which the daemon cannot know: the script file's
				// full path, or null for stdin so the compiled "*" marker stands. Drives A_ScriptFullPath/A_ScriptDir.
				ScriptExecutionState.SourcePath = command.FromStdin ? null : command.ScriptName;
				ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
				// Kept for Module.Import, which takes its runtime directory and defines from it.
				var request = ScriptExecutionState.CompileRequest = command.CreateCompileRequest();
				// Stored code can pass its hash check and still be refused, which only a compile that takes nothing from the
				// store replaces. That compile is the last try.
				for (var refresh = refused; ; refresh = true)
				{
					var compilation = CompileService.Compile(refresh ? command.CreateCompileRequest(refreshStore: true) : request,
						mayStartDaemon: true, () => NewCompileScript(command));
					Exception refusal = null;
					// The load stays part of --validate: code the runtime refuses is still a failed compile.
					if (compilation.HasProgram)
						try
						{
							entry = ScriptExecutionState.Assembly = compilation.Load();
						}
						catch (Exception ex)
						{
							if (!refresh) continue;
							refusal = ex;
						}
					// Failed-compilation text already includes its warnings.
					if (compilation.HasProgram && !string.IsNullOrEmpty(compilation.WarningText))
						Console.Error.WriteLine(compilation.WarningText);
					WriteUnitReuse(compilation.UnitReuseJson);

					var scriptPath = command.FromStdin ? null : command.ScriptName;
					if (!compilation.HasProgram)
						return ReportArtifactFailure(command, scriptPath, compilation.ErrorText, compilation.ErrorStdOut);
					if (refusal != null)
						return ReportArtifactFailure(command, scriptPath, $"Loading the compiled script failed.\n\n{refusal.GetType().Name}: {refusal.Message}", compilation.ErrorStdOut);
					break;
				}
			}

			if (command.Validate)
			{
				Console.WriteLine($"Compilation succeeded in {(DateTime.UtcNow - start).TotalSeconds:N3}s.");
				return 0;
			}
#if DEBUG
			Diagnostics.Debug.WriteLine("Running compiled code.");
#endif
			return CompiledUnitLoader.Execute(entry, command.ScriptArgs);
		}

		private static int ValidateSyntax(CliCommand command)
		{
			if (!ScriptingComponentRegistry.TryGetSyntaxValidator(out var validator, out var componentFailure))
				return Message(componentFailure, true);

			var source = command.FromStdin ? command.ScriptName : CompileInputs.ReadAllText(command.ScriptName);
			var result = validator.ValidateSyntax(new Keysharp.Components.Scripting.ScriptSyntaxValidationRequest
			{
				SourceText = source,
				ScriptPath = command.FromStdin ? null : command.ScriptName,
				IncludeDirectory = command.ScriptDir,
				Defines = command.Defines,
				IncludeFile = command.IncludeFile,
			});

			if (result.Success)
				return 0;

			var text = string.Join(Environment.NewLine, result.Diagnostics.Select(diagnostic =>
			{
				var location = diagnostic.FilePath;
				if (diagnostic.Line > 0)
					location += $"{(location.Length > 0 ? ":" : "")}{diagnostic.Line}:{diagnostic.Column}";
				return location.Length > 0 ? $"{location}: {diagnostic.Message}" : diagnostic.Message;
			}));
			return Message(text, true, result.ErrorStdOut);
		}

		/// <summary>
		/// Loads the compiled script or program the command names and returns the assembly of its entry module.
		/// </summary>
		private static Assembly LoadCompiledScript(CliCommand command)
		{
			Assembly scriptAsm;

			if (command.ScriptName == "*")
			{
				var image = ProgramTransport.Read(Console.OpenStandardInput());
				if (CompiledUnitFormat.IsGraph(image)) return LoadProgram(new MemoryStream(image, writable: false));
				ScriptExecutionState.AssemblyImage = image;
				scriptAsm = Assembly.Load(image);
			}
			else
			{
				var path = Path.GetFullPath(command.ScriptName);
#if WINDOWS
				// File loading avoids scanning the same unchanged image on every start, and keeps it mapped while it runs. A
				// Module.Import reads the image from the file then, and refuses one that is no longer the loaded program.
				scriptAsm = Assembly.LoadFile(path);
#else
				// Unix files may be overwritten while mapped, so the loaded and retained image is the same snapshot.
				var image = File.ReadAllBytes(path);
				ScriptExecutionState.AssemblyImage = image;
				scriptAsm = Assembly.Load(image);
#endif
			}
			ScriptExecutionState.Assembly = scriptAsm;

			return CompiledUnitLoader.LoadCompiled(scriptAsm);
		}

		/// <summary>
		/// The program a child process started with <c>--assembly *</c> reads from its stdin (<see cref="LoadProgram"/>): the
		/// runtime graph, which <paramref name="writeGraph"/> writes, then the request it was compiled from, which Module.Import
		/// compiles against at run time.
		/// </summary>
		internal static byte[] ChildProgram(Action<Stream> writeGraph, ScriptCompileRequest request) => ProgramTransport.Pack(stream =>
		{
			writeGraph(stream);
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
				CompileDaemonProtocol.WriteRequest(writer, request);
		});

		// The original request supplies the environment inherited by runtime imports.
		private static Assembly LoadProgram(Stream input)
		{
			var unit = CompiledUnitLoader.Snapshot.Read(input);
			using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
			ScriptExecutionState.CompileRequest = CompileDaemonProtocol.ReadRequest(reader, AppContext.BaseDirectory);
			ScriptExecutionState.SourcePath = unit.ScriptPath;
			return ScriptExecutionState.Assembly = unit.Load(isCompiled: false);
		}

		private static string HelpText(Assembly asm)
		{
#if WINDOWS
			const string platformHelp = "  --install [user|machine]    Register Keysharp shell integration and add it to PATH. Defaults to\n                              machine-wide when elevated, otherwise the current user only.\n  --uninstall [user|machine]  Reverse --install.\n  --close-instances           Close every running Keysharp process of this install (used by the installer).\n";
#else
			const string platformHelp = "";
#endif
			return
			$"""
			Keysharp {asm.GetName().Version} - a C# port and enhancement of AutoHotkey.

			Usage:
			  keysharp [options] <script> [script-args...]   Run a .ahk/.ks script.
			  keysharp <script.cks> [script-args...]         Run a precompiled script.
			  keysharp --compile <script>...                 Compile one or more scripts.

			Run:
			  <script>                Run a .ahk/.ks source file, a .cks/.dll compiled script or the .dll built
			                          from a --transpile project.
			  --asm, --assembly       Run a compiled script from a file, or from stdin ("*").
			  --script                In a compiled exe, ignore the embedded script and run the one given next.
			  --force, --restart      Override single-instance behavior.
			  --errorstdout           Write load-time errors to stderr.
			  --cpN                   Read script files using codepage N.
			  --include <file>        Include a file before the main script.
			  --define:NAME[,NAME]    Predefine #if symbols (repeatable). Also reaches imported modules.
			  --debug[=host:port]     Run a source script under a DBGp debugger such as an IDE, connecting to it
			                          first (default localhost:9000). /Debug[=host:port] is AutoHotkey's spelling.
			  --attach[=host:port] <PID|WinTitle>
			                          Connect a script already running with --debug to the debugger, by its PID
			                          or a WinTitle one of its windows matches (hidden windows included).
			  --iLib <ignored>        Deprecated alias for --validate.

			Compile:
			  --compile [asm|dll]     Compile the script to a .cks assembly (the default). Several scripts may
			                          follow, each compiled to a .cks beside its own source; they share one
			                          warm compiler, which is far faster than one run per script.
			  --compile:exe           Compile the script to a single-file executable.
			  --dest <path>           Output file or directory for --compile ("*" writes the asm to stdout) or
			                          --compile:exe, or the project directory for --transpile. Names a single
			                          output, so it takes a single script.
			  --transpile             Transpile the script to a C# project that builds and runs with the .NET SDK,
			                          in <name>-csharp beside it or the folder --dest names. An edited
			                          project is never overwritten.
			  --validate              Parse and compile the script without running it.
			  --validate-syntax       Parse only, without loading the compiler or Roslyn.
			  --with-parser           Include the parser component in a compiled artifact.
			  --with-compiler         Include the compiler component and Roslyn.
			  --with-component <name> Include parser or compiler (generic form of the two options above).
			  --without-compiler      Omit an automatically detected compiler for capability-gated code.
			  --without-component <n> Omit parser or compiler (generic form; also --without-parser).

			Compile daemon:
			  --daemon                Start the background compile server (speeds up startup).
			  --daemon stop           Stop the running compile server.
			  --daemon ping <script>  Compile <script> via a running daemon and report only.

			Packages:
			  --kpm <command> [args]  Run a package-manager command; everything after --kpm belongs to it.
			                          "--kpm help" lists them. Common ones: add <owner/name>, remove, install,
			                          update, search <text>, list.

			Other:
			  --version, -v           Print the version.
			  --about                 Print license information.
			  --help, -h, -?          Show this help.
			{platformHelp}
			Options may be prefixed with "-" or "--". AutoHotkey-compatible run options may also use "/".
			The KEYSHARP_DAEMON environment variable (1/0/true/false/on/off) forces the compile daemon on or off.
			On Windows, processes above medium integrity never use or start it.
			""";
		}

		internal static bool TryGetSwitch(string value, out string option)
		{
			option = null;

			if (string.IsNullOrEmpty(value) || value.Length < 2)
				return false;

			if (value[0] != '-'
#if WINDOWS
			 && value[0] != '/'
#endif
			 )
				return false;

			option = value.TrimStart(Keywords.DashSlash);
			return option.Length > 0;
		}

		private static bool TryGetAhkSlashSwitch(string value, out string option)
		{
			option = null;

			if (string.IsNullOrEmpty(value) || value.Length < 2 || value[0] != '/')
				return false;

			var candidate = value.Substring(1);

			if (candidate.Equals("force", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("f", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("restart", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("r", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("errorstdout", StringComparison.OrdinalIgnoreCase)
					|| candidate.StartsWith("errorstdout=", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("debug", StringComparison.OrdinalIgnoreCase)
					|| candidate.StartsWith("debug=", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("validate", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("ilib", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("include", StringComparison.OrdinalIgnoreCase)
					|| candidate.Equals("script", StringComparison.OrdinalIgnoreCase)
					|| IsCodePageSwitch(candidate))
			{
				option = candidate;
				return true;
			}

			return false;
		}

		private static bool IsCodePageSwitch(string option)
		{
			if (option.Length <= 2 || !option.StartsWith("cp", StringComparison.OrdinalIgnoreCase))
				return false;

			return option.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;
		}

		// A --define symbol must be spellable as an #if operand, i.e. exactly what the lexer would produce as a single
		// identifier token — so it is tested with the same character predicates the lexer uses.
		private static bool IsDefineName(string name) =>
			name.Length > 0 && name[0].IsLeadingIdentifierChar() && name.All(c => c.IsIdentifierChar());

		// Parses one `define:NAME[,NAME...]` switch value into `into`, returning an error message for the first name
		// that is not a valid symbol, else null. Shared by the command-line parser and SplitCompileSwitches below so the two
		// cannot drift on what a symbol may look like.
		private static string AddDefineSymbols(string option, ICollection<string> into)
		{
			foreach (var name in option.Substring(option.IndexOf(':') + 1)
					 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				// Reject anything that is not a bare identifier rather than defining a symbol no #if can ever name —
				// `--define:FOO=1` is the likely mistake, since a preprocessor symbol carries no value.
				if (!IsDefineName(name))
					return $"'{name}' is not a valid symbol name — it must be a plain identifier, spelled the way an #if would name it. Symbols carry no value.";

				into.Add(name);
			}

			return null;
		}

		// Takes the file --include names from the argument after it: one file, resolved against the working folder.
		// Shared like AddDefineSymbols. Returns an error message, else null.
		private static string TakeIncludeFile(IReadOnlyList<string> args, ref int i, ref string includeFile)
		{
			if (i + 1 >= args.Count)
				return "--include requires a file path.";

			if (includeFile != null)
				return "Only one file can be given with --include.";

			includeFile = Path.GetFullPath(args[++i]);
			return null;
		}

		/// <summary>
		/// Splits a Keysharp command line into its `--define:NAME` symbols, its `--include` file and everything else, so a
		/// caller that both compiles and launches (Ks.RunScript) can apply the first two to its own compile and forward the
		/// rest to the process it starts. For a source script they select which code is compiled, which has happened by the
		/// time the launched process exists; a compiled child receives `--define` for the modules it imports at run time.
		/// </summary>
		/// <returns>An error message when a switch is invalid, else null.</returns>
		internal static string SplitCompileSwitches(List<string> args, out List<string> defines, out string includeFile, out List<string> rest)
		{
			defines = [];
			includeFile = null;
			rest = [];

			for (var i = 0; i < args.Count; i++)
			{
				if (TryGetSwitch(args[i], out var option) || TryGetAhkSlashSwitch(args[i], out option))
				{
					if (option.StartsWith("define:", StringComparison.OrdinalIgnoreCase))
					{
						if (AddDefineSymbols(option, defines) is string error)
							return error;

						continue;
					}

					if (option.Equals("include", StringComparison.OrdinalIgnoreCase))
					{
						if (TakeIncludeFile(args, ref i, ref includeFile) is string error)
							return error;

						continue;
					}
				}

				rest.Add(args[i]);
			}

			return null;
		}

		private static void SetInput(CliCommand command, string[] args, int index)
		{
			command.ScriptName = args[index] == "*" ? "*" : Path.GetFullPath(args[index]);
			command.ScriptArgs = [.. args.Skip(index + 1)];
			command.KeysharpArgs = [.. args.Take(index)];
		}

		private static (string NameNoExt, string ScriptDir) GetScriptOutputPaths(string scriptName, bool fromstdin) => fromstdin
			? ("pipestdin", Environment.CurrentDirectory) : (Path.GetFileNameWithoutExtension(scriptName), Path.GetDirectoryName(scriptName));

		internal static bool IsCompiledScriptInput(string path)
		{
			var ext = Path.GetExtension(path);
			return !path.IsNamedPipe()
				   && (ext.Equals(".cks", StringComparison.OrdinalIgnoreCase)
					   || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase));
		}

		private static string ResolveCompileAsmOutput(string outputPath, string scriptDir, string scriptNameNoExt)
		{
			if (outputPath.Length == 0)
				return Path.Combine(scriptDir, $"{scriptNameNoExt}.cks");

			if (outputPath == "*")
				return "*";

			return DestinationFolder(outputPath) is { } folder ? Path.Combine(folder, $"{scriptNameNoExt}.cks") : Path.GetFullPath(outputPath);
		}

		/// <summary>
		/// The folder --dest names for a compile's output, or null when it names the output file: a folder is a path that
		/// exists as one or ends in a separator. Nothing is created until the output is written.
		/// </summary>
		internal static string DestinationFolder(string dest) => Directory.Exists(dest) || Path.EndsInDirectorySeparator(dest)
			? Path.TrimEndingDirectorySeparator(Path.GetFullPath(dest)) : null;

		// Reports a message to the user. Errors go through the compiler-error reporter (an error dialog on
		// Windows, or stdout/stderr when redirected/headless); informational text uses an info box or stdout.
		internal static int Message(string text, bool error, bool errorStdOut = false)
		{
			if (error)
			{
				try
				{
					if (ReportCompilerErrors(text, errorStdOut))
						return RestartCurrentProcess();
				}
				catch (Exception ex)
				{
					var fallback = $"{text}\n\nError reporting failed: {ex.GetType().Name}: {ex.Message}";

					if (TryShowInfoMessageBox(fallback))
						_ = MessageBox.Show(fallback, "Keysharp", MessageBoxButtons.OK, MessageBoxIcon.Error);
					else
						Console.Error.WriteLine(fallback);
				}
			}
			else
			{
				if (TryShowInfoMessageBox(text))
					_ = MessageBox.Show(text, "Keysharp", MessageBoxButtons.OK, MessageBoxIcon.Information);
				else
					Console.WriteLine(text);

				_ = Diagnostics.Debug.WriteLine(text);
			}

			return error ? 1 : 0;
		}

		private static bool ReportCompilerErrors(string text, bool errorStdOut)
		{
			// Without a Script, read raw startup switches. Once it exists, parsed switches exclude script arguments.
			if (errorStdOut || Env.FindCommandLineArg("errorstdout") != null
					|| (Script.TheScript == null && HasErrorStdOutSwitch(Environment.GetCommandLineArgs())))
			{
				Console.Error.WriteLine(text);
				return false;
			}

			if (Script.IsUiInitializationBlocked || Script.IsHeadless || Script.IsTestHost)
			{
				Console.Error.WriteLine(text);
				return false;
			}

			var path = Script.TheScript?.scriptPath;
			var fileToEdit = ScriptEditor.CanEditFile(path) ? path : null;
#if WINDOWS
			return ErrorDialog.ShowFatal(text, fileToEdit) == ErrorDialog.ErrorDialogResult.Reload;
#else
			try
			{
				if (Application.Instance == null)
					_ = new Application();
				return ErrorDialog.ShowFatal(text, fileToEdit) == ErrorDialog.ErrorDialogResult.Reload;
			}
			catch
			{
				Console.Error.WriteLine(text);
				return false;
			}
#endif
		}

		internal static bool HasErrorStdOutSwitch(IEnumerable<string> arguments) => arguments.Any(argument =>
		{
			var option = argument.AsSpan().TrimStart(Keywords.DashSlash);
			return option.Equals("errorstdout", StringComparison.OrdinalIgnoreCase)
				|| option.StartsWith("errorstdout=", StringComparison.OrdinalIgnoreCase);
		});

		internal static ProcessStartInfo CreateRestartStartInfo(string[] args = null)
		{
			var processPath = Environment.ProcessPath;

			if (processPath.IsNullOrEmpty())
				throw new InvalidOperationException("The running executable could not be identified.");

			var currentArgs = Environment.GetCommandLineArgs();
			var start = new ProcessStartInfo(processPath) { UseShellExecute = false, CreateNoWindow = args != null };
			if (currentArgs.Length > 0
				&& Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
				&& currentArgs[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
				start.ArgumentList.Add(currentArgs[0]);

			foreach (var arg in args ?? Script.TheScript?.LaunchArgs ?? ScriptExecutionState.LaunchArgs ?? currentArgs.Skip(1))
				start.ArgumentList.Add(arg);

			return start;
		}

		// The compile-time error dialog can relaunch before a script exists to call Flow.Reload().
		private static int RestartCurrentProcess()
		{
			// Recompile in this process so it remains the predecessor's child, whose exit it then waits for through getppid.
			if (Environment.GetEnvironmentVariable(ReloadHandshake.HandshakeVar) != null)
				return RetryCompilation;

			try
			{
				_ = Process.Start(CreateRestartStartInfo());
				return 0;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Reload failed: {ex.Message}");
				return 1;
			}
		}

		private static bool TryShowInfoMessageBox(string text)
		{
#if WINDOWS
			// Explorer launches can report redirected output without a usable standard handle.
			if (Script.IsHeadlessForced() || Console.IsOutputRedirected && Console.OpenStandardOutput() != Stream.Null)
				return false;
			return true;
#else
			if (Script.IsHeadless || Script.IsTestHost)
				return false;

			try
			{
				if (Application.Instance == null)
					_ = new Application();

				return true;
			}
			catch (Exception ex)
			{
				_ = Diagnostics.Debug.WriteLine($"Unable to initialize UI for message box: {ex.Message}");
				return false;
			}
#endif
		}
	}
}
