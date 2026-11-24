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
		internal bool ReportUnitReuse = Conversions.ParseBoolish(Environment.GetEnvironmentVariable(Runner.UnitReuseReportVariable)?.Trim()) ?? false;
		// Its launch record was looked for, which a launch does once.
		internal bool LaunchRecordTried;
		// The launcher's daemon compile, which can also start a daemon; without it, artifact compiles try only a running one.
		internal Func<ScriptCompileRequest, string, DaemonReply> DaemonCompile;
		// A stdin script has no file of its own, so a daemon compile borrows this directory for its includes.
		internal string DaemonWorkingDirectory => FromStdin ? ScriptDir : null;

		internal string[] DaemonArgs = [];
		// Everything after --kpm, passed to the package manager verbatim: they are its commands, not ours.
		internal string[] PackageArgs = [];

		internal bool RequiresLauncher => Kind is CliCommandKind.CompileExe
												   or CliCommandKind.Daemon
												   or CliCommandKind.Package
												   or CliCommandKind.Install
												   or CliCommandKind.Uninstall
												   or CliCommandKind.CloseInstances;

		internal static CliCommand Error(string text) => new() { Kind = CliCommandKind.Error, ErrorText = text };
		internal static CliCommand Simple(CliCommandKind kind, Assembly asm, string exeDir) => new() { Kind = kind, EntryAssembly = asm, ExeDir = exeDir };

		internal Keysharp.Components.Scripting.ScriptCompileRequest CreateCompileRequest(
			Keysharp.Components.Scripting.ScriptCompilationOutput output = Keysharp.Components.Scripting.ScriptCompilationOutput.InMemory) => new()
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
			AllowPackageRestore = !Validate,
			ReportUnitReuse = ReportUnitReuse,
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
			// An assembly loaded from memory has no location.
			var exePath = asm.Location is { Length: > 0 } location ? Path.GetFullPath(location) : Environment.ProcessPath;

			var exeName = Path.GetFileNameWithoutExtension(exePath);
			var exeDir = Path.GetFullPath(Path.GetDirectoryName(exePath));
			var transpile = false;
			var compileExe = false;
			var loadAsm = false;
			var scriptName = string.Empty;
			var scriptArgs = System.Array.Empty<string>();
			var keysharpArgs = System.Array.Empty<string>();
			var fromstdin = false;
			var validate = false;
			var codePage = 0;
			string includeFile = null;
			var syntaxOnly = false;
			var compileAsm = false;
			var compileDestPath = "";
			var defines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var includeComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var excludeComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			for (var i = 0; i < args.Length; i++)
			{
				if (!TryGetSwitch(args[i], out var option) && !TryGetAhkSlashSwitch(args[i], out option))
				{
					SetInput(args, i, ref scriptName, out scriptArgs, out keysharpArgs);
					break;
				}

				var opt = option.ToLowerInvariant();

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

				if (IsCodePageSwitch(opt))
				{
					_ = int.TryParse(opt.AsSpan(2), out codePage);
					continue;
				}

				switch (opt)
				{
					case "force":
					case "f":
					case "restart":
					case "r":
					case "debug":
					case "errorstdout":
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
						validate = true;
						break;

					case "validate-syntax":
					case "syntax-only":
					case "parse-only":
						syntaxOnly = true;
						break;

					case "about":
						return CliCommand.Simple(CliCommandKind.About, asm, exeDir);

					case "asm":
					case "assembly":
						loadAsm = true;
						break;

					case "transpile":
						transpile = true;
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

					// The kind is part of the switch, so a word after --compile is always a script path.
					case "compile":
						compileAsm = true;
						break;

					case "compile:exe":
						compileExe = true;
						break;

					case "dest":
						if (i + 1 >= args.Length || TryGetSwitch(args[i + 1], out _))
							return CliCommand.Error("--dest requires an output path.");

						compileDestPath = args[++i];
						break;

					case "include":
						if (TakeIncludeFile(args, ref i, ref includeFile) is string includeError)
							return CliCommand.Error(includeError);

						break;

					case "ilib":
						if (i + 1 >= args.Length)
							return CliCommand.Error("--iLib requires an output path.");

						validate = true;//The path it takes is ignored, so this is exactly --validate.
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
						SetInput(args, i, ref scriptName, out scriptArgs, out keysharpArgs);
						break;
				}

				if (!string.IsNullOrEmpty(scriptName))
					break;
			}

			if (!string.IsNullOrEmpty(scriptName) && IsCompiledScriptInput(scriptName))
				loadAsm = true;

			if (string.IsNullOrEmpty(scriptName) && !loadAsm)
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
						scriptName = candidate;
						break;
					}
				}

				// A discovered .cks must take the assembly path; the explicit-argument equivalent was routed
				// there at the IsCompiledScriptInput check above, which ran before discovery.
				if (IsCompiledScriptInput(scriptName))
					loadAsm = true;

				// The script was discovered rather than named, so SetInput never ran and every argument was a switch:
				// all of them are Keysharp's, and error reporting reads --errorstdout from them.
				if (!string.IsNullOrEmpty(scriptName))
					keysharpArgs = args;
			}

			if (loadAsm && string.IsNullOrEmpty(scriptName))
				return CliCommand.Error("No assembly was specified.");

			if (loadAsm && transpile)
				return CliCommand.Error("--transpile transpiles source to a C# project, so it cannot be given a compiled script.");

			if (loadAsm)
				return new CliCommand
				{
					Kind = CliCommandKind.RunAssembly,
					EntryAssembly = asm,
					ExeDir = exeDir,
					ScriptName = scriptName,
					ScriptArgs = scriptArgs,
					KeysharpArgs = keysharpArgs,
				};

			if (scriptName == "*")
			{
				fromstdin = true;
				string s;
				var sb = new StringBuilder(2048);

				while ((s = Console.ReadLine()) != null)
					sb.AppendLine(s);

				scriptName = sb.ToString();
			}

			if (string.IsNullOrEmpty(scriptName))
				return CliCommand.Error($"No script was specified, no text was read from stdin, and no default script named {exeName}.ahk, {exeName}.ks or {exeName}.cks was found in the current folder or next to the executable.");

			if (!fromstdin && !scriptName.IsNamedPipe() && !File.Exists(scriptName))
				return CliCommand.Error($"Could not find the script file {scriptName}."
					+ (compileAsm && Path.GetFileName(scriptName).ToLowerInvariant() is ("exe" or "exe-min" or "asm" or "dll") and var word
						? $" --compile {word} is now --compile{(word is "exe" or "exe-min" ? ":exe" : "")}." : ""));

			if (!compileAsm && !compileExe && !transpile && compileDestPath.Length != 0)
				return CliCommand.Error("--dest is only valid with --compile, --compile:exe or --transpile.");

			if (compileDestPath.Length != 0 && compileDestPath != "*")
			{
				try { _ = Path.GetFullPath(compileDestPath); }
				catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
				{
					return CliCommand.Error($"--dest '{compileDestPath}' is not a valid path: {ex.Message}");
				}
			}

			if (compileAsm && compileExe)
				return CliCommand.Error("--compile and --compile:exe cannot be combined.");

			if (syntaxOnly && (compileAsm || compileExe || transpile || validate))
				return CliCommand.Error("--validate-syntax cannot be combined with --compile, --transpile, or --validate.");

			if (transpile && (compileAsm || compileExe || validate))
				return CliCommand.Error("--transpile transpiles a script to a C# project, so it cannot be combined with --compile or --validate.");

			if ((transpile || compileExe) && compileDestPath == "*")
				return CliCommand.Error("--dest * is only valid with --compile.");

			if (compileExe && scriptArgs.Length != 0)
				return CliCommand.Error(TryGetSwitch(scriptArgs[0], out _) && !File.Exists(scriptArgs[0])
					? $"{scriptArgs[0]} follows the script. Switches go before the script."
					: "--compile:exe builds one executable, so it takes a single script.");

			if (includeComponents.Overlaps(excludeComponents))
				return CliCommand.Error("A scripting component cannot be both included and excluded.");

			// A compile runs nothing, so its trailing arguments were inert; read them as further scripts to
			// share one warm compiler. Stopping at the first switch keeps a trailing one inert as before.
			// Validation waits for CompileToAssemblies: a parse-time error has no Script, so it cannot see
			// --errorstdout and becomes a modal dialog.
			var scripts = fromstdin ? [] : new[] { scriptName };

			if (compileAsm && !fromstdin)
				scripts = [.. scripts, .. scriptArgs.TakeWhile(a => !TryGetSwitch(a, out _) && !TryGetAhkSlashSwitch(a, out _))];

			var (nameNoExt, scriptDir) = GetScriptOutputPaths(scriptName, fromstdin);

			// Only the kinds that COMPILE carry the symbols; RunAssembly above deliberately does not, since a
			// precompiled assembly had its conditionals resolved when it was built.
			return new CliCommand
			{
				Kind = compileExe ? CliCommandKind.CompileExe : compileAsm ? CliCommandKind.CompileAsm : CliCommandKind.RunSource,
				EntryAssembly = asm,
				ExeDir = exeDir,
				Scripts = scripts,
				ScriptName = scriptName,
				NameNoExt = nameNoExt,
				ScriptDir = scriptDir,
				DestPath = compileDestPath,
				ScriptArgs = scriptArgs,
				KeysharpArgs = keysharpArgs,
				Defines = [.. defines],
				IncludeComponents = [.. includeComponents],
				ExcludeComponents = [.. excludeComponents],
				CodePage = codePage,
				IncludeFile = includeFile,
				FromStdin = fromstdin,
				Validate = validate,
				SyntaxOnly = syntaxOnly,
				Transpile = transpile,
			};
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

		/// <summary>
		/// Reports a failure to compile or load <paramref name="command"/>'s script which happened elsewhere, such as in the
		/// compile daemon, as a compile here would: through a Script carrying the command's switches and the script's
		/// identity, and with the error dialog's Reload compiling the fixed script again.
		/// </summary>
		internal static int ReportCompileFailure(CliCommand command, string error, bool errorStdOut)
		{
			int result;

			using (NewCompileScript(command))
				result = Message(error, true, errorStdOut);

			return result == RetryCompilation ? Execute(command) : result;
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

						// A precompiled script is deployed with the components it needs beside it.
						if (command.ScriptName != "*")
							ScriptingComponentRegistry.AddSearchRoot(Path.GetDirectoryName(Path.GetFullPath(command.ScriptName)));

						var entry = LoadCompiledScript(command);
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
		/// Runs or validates the command's script from its launch record when the record describes the script as it is now
		/// (stage K), with neither the compile daemon nor the compiler. Returns false, having done nothing the launch shows,
		/// when there is no such record: the script is then compiled as usual.
		/// </summary>
		internal static bool TryLaunchRecorded(CliCommand command, out int result)
		{
			result = 0;
			if (command.LaunchRecordTried || command.Kind != CliCommandKind.RunSource || command.Transpile || command.SyntaxOnly || command.FromStdin)
				return false;
			command.LaunchRecordTried = true;
			var start = DateTime.UtcNow;
			var phase = LaunchDiagnostics.Start();
			var request = command.CreateCompileRequest();
			LaunchRecord.Hit hit;
			Assembly entry;
			try
			{
				hit = LaunchRecord.Find(request);
				LaunchDiagnostics.End("launch-record", phase);
				if (hit == null)
					return false;
				// As a run the daemon compiled: this process runs the source the user launched, which the compiled "*" names.
				ScriptExecutionState.SourcePath = command.ScriptName;
				ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
				entry = CompiledUnitLoader.Snapshot.FromGraph(hit.Graph).Load(isCompiled: false);
			}
			catch (Exception e)
			{
				// Whatever goes wrong with a record before its program runs is a miss, and the script compiles as usual.
				_ = Diagnostics.Debug.WriteLine($"Launch record not used: {e.GetType().Name}: {e.Message}");
				return false;
			}
			// Module.Import compiles against the request, as for a run the daemon compiled.
			ScriptExecutionState.CompileRequest = request;
			ScriptExecutionState.Assembly = entry;
			if (!string.IsNullOrEmpty(hit.Warnings))
				Console.Error.WriteLine(hit.Warnings);
			if (command.ReportUnitReuse)
				WriteUnitReuse(hit.Report().ToJson());

			if (command.Validate)
			{
				Console.WriteLine($"Compilation succeeded in {(DateTime.UtcNow - start).TotalSeconds:N3}s.");
				return true;
			}
			try
			{
				result = CompiledUnitLoader.Execute(entry, command.ScriptArgs);
			}
			catch (Exception ex)
			{
				result = ExecutionError(ex);
			}
			return true;
		}

		internal static int Run(string[] args) => Execute(Parse(args));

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
				return ReportArtifactFailure(command, scriptPath, "--dest * cannot emit an assembly which requires sidecar scripting components. Write it to a file or exclude those components.");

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
					return ReportArtifactFailure(command, scriptPath, $"Writing assembly to standard output failed: {writeex.Message}");
				}
			}

			// Checked before the .cks is written, so a deployment error leaves no .cks without its support files.
			if (CompiledScriptDeployment.Verify(() => compilation.SupportFiles, out var supportFiles) is { } deploymentError)
				return ReportArtifactFailure(command, scriptPath, deploymentError);

			var outputDir = Path.GetDirectoryName(Path.GetFullPath(asmPath));
			var newOutputDir = !Directory.Exists(outputDir);
			// Written beside the destination and renamed over it, so a failed write keeps the previous .cks.
			var temporary = $"{asmPath}.{Guid.NewGuid():N}.tmp";

			try
			{
				_ = Directory.CreateDirectory(outputDir);
				File.WriteAllBytes(temporary, arr);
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

				return ReportArtifactFailure(command, scriptPath, $"Writing assembly to {asmPath} failed: {writeex.Message}");
			}

			return CompiledScriptDeployment.Copy(supportFiles, outputDir) is { } copyErr ? ReportArtifactFailure(command, scriptPath, copyErr) : 0;
		}

		internal static CompiledScriptArtifact CompileArtifact(CliCommand command, ScriptCompileRequest request)
		{
			if (CompileDaemonClient.Enabled && !request.EmitGeneratedCode)
			{
				var reply = command.DaemonCompile is { } daemonCompile
					? daemonCompile(request, command.DaemonWorkingDirectory) : CompileDaemonClient.TryCompile(request);
				if (reply?.Status == CompileDaemonStatus.Compiled && reply.Artifact is { } artifact)
					return artifact with { WarningText = reply.WarningText, UnitReuseJson = reply.UnitReuseJson };
				if (!CompileDaemonClient.ShouldRetryLocally(reply, request.AllowPackageRestore))
					return new() { ErrorText = reply.ErrorText, ErrorStdOut = reply.ErrorStdOut };
			}

			using var script = NewCompileScript(command);
			SetScriptIdentity(script, request.ScriptPath);
			script.ScriptArgs = [];
			if (!ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var failure))
				return new() { ErrorText = failure };
			return CompiledScriptArtifact.From(compiler.Compile(request));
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

		internal static int ReportArtifactFailure(CliCommand command, string scriptPath, string error, bool errorStdOut = false)
		{
			using var script = NewCompileScript(command);
			SetScriptIdentity(script, scriptPath);
			return Message(error, true, errorStdOut);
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

			if (TryLaunchRecorded(command, out var recorded))
				return recorded;

			// Tell the (about-to-run) compiled assembly where it is actually running from: the script file's full
			// path, or null for stdin so the compiled "*" marker stands. Drives A_ScriptFullPath/A_ScriptDir.
			ScriptExecutionState.SourcePath = command.FromStdin ? null : command.ScriptName;
			ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
			var start = DateTime.UtcNow;

			var hasCompiler = ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var componentFailure);
			using var script = NewCompileScript(command);
			// Validation reports unrestored packages; runs and builds may fetch them.
			if (!hasCompiler)
				return Message(componentFailure, true);

			var request = ScriptExecutionState.CompileRequest = command.CreateCompileRequest();
			var compilation = compiler.Compile(request);
			var unit = compilation.CompiledGraph;
			var elapsed = DateTime.UtcNow - start;
			// Failed-compilation text already includes its warnings.
			if (unit != null && !string.IsNullOrEmpty(compilation.WarningText))
				Console.Error.WriteLine(compilation.WarningText);
			WriteUnitReuse(compilation.UnitReuseReport?.ToJson());

			if (unit == null)
				return Message(compilation.ErrorText, true, compilation.ErrorStdOut);

			ScriptExecutionState.Assembly = CompiledUnitLoader.Load(unit, isCompiled: false);

			if (command.Validate)
			{
				//Visible when not using the daemon, else see Main.Program() for the output when using the daemon.
				Console.WriteLine($"Compilation succeeded in {(DateTime.UtcNow - start).TotalSeconds:N3}s.");
				return 0;
			}

			if (ScriptExecutionState.Assembly == null)
				throw new Exception("Compilation failed.");

			script.Dispose();
#if DEBUG
			Diagnostics.Debug.WriteLine("Running compiled code.");
#endif
			return CompiledUnitLoader.Execute(ScriptExecutionState.Assembly, command.ScriptArgs);
		}

		private static int ValidateSyntax(CliCommand command)
		{
			if (!ScriptingComponentRegistry.TryGetSyntaxValidator(out var validator, out var componentFailure))
				return Message(componentFailure, true);

			var source = command.FromStdin ? command.ScriptName : File.ReadAllText(command.ScriptName);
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
				// RunScript and Keyview send a runtime graph and its compile request. The graph's magic distinguishes it
				// from an assembly, which is also accepted through stdin.
				var head = new byte[4];
				var stdin = Console.OpenStandardInput();
				var read = stdin.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
				var input = new ReplayStream(head[..read], stdin);

				// A program is read to its last byte and no further: the rest of stdin is the script's input.
				if (CompiledUnitFormat.IsGraph(head.AsSpan(0, read)))
					return LoadProgram(input);

				using var ms = new MemoryStream();
				input.CopyTo(ms);
				ms.Position = 0;
				scriptAsm = new ProgramLoadContext().LoadFromStream(ms);
			}
			else
#if WINDOWS
				// The antimalware scan checks an image loaded from bytes on every start, about 12 ms, and a file only when it
				// is written. The file stays mapped, so it cannot be overwritten while the script runs.
				scriptAsm = new ProgramLoadContext().LoadFromAssemblyPath(Path.GetFullPath(command.ScriptName));
#else
				// Elsewhere there is no scan to skip, and nothing locks a mapped file: a copy over the .cks rewrites it in
				// place, which would change the code under the running script.
				scriptAsm = new ProgramLoadContext().LoadFromStream(new MemoryStream(File.ReadAllBytes(command.ScriptName), writable: false));
#endif

			return CompiledUnitLoader.LoadCompiled(scriptAsm);
		}

		// The request is the one the program was compiled from, which Module.Import compiles against at run time.
		private static Assembly LoadProgram(Stream input)
		{
			var unit = CompiledUnitLoader.Snapshot.Read(input);
			using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
			ScriptExecutionState.CompileRequest = CompileDaemonProtocol.ReadRequest(reader, AppContext.BaseDirectory, allowPackageRestore: true);
			ScriptExecutionState.SourcePath = unit.ScriptPath;
			return ScriptExecutionState.Assembly = unit.Load(isCompiled: false);
		}

		/// <summary>Gives back the first bytes of an input, already read to recognise it, before the rest of it.</summary>
		private sealed class ReplayStream(byte[] head, Stream rest) : Stream
		{
			private int position;

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => throw new NotSupportedException();
			public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

			public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

			public override int Read(Span<byte> buffer)
			{
				if (position == head.Length)
					return rest.Read(buffer);
				var count = Math.Min(buffer.Length, head.Length - position);
				head.AsSpan(position, count).CopyTo(buffer);
				position += count;
				return count;
			}

			public override void Flush() { }
			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
			public override void SetLength(long value) => throw new NotSupportedException();
			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
			  --errorstdout[=ENC]     Write load-time errors to stderr.
			  --cpN                   Read script files using codepage N.
			  --include <file>        Include a file before the main script.
			  --define:NAME[,NAME]    Predefine #if symbols (repeatable). Also reaches imported modules.
			  --debug                 Reserve the AutoHotkey debugging-client switch.
			  --iLib <ignored>        Deprecated alias for --validate.

			Compile:
			  --compile               Compile the script to a .cks assembly. Several scripts may follow, each
			                          compiled to a .cks beside its own source; they share one warm compiler,
			                          which is far faster than one run per script.
			  --compile:exe           Compile the script to a single executable for this OS and architecture, which
			                          needs an installed .NET runtime (on Windows, the Desktop Runtime). On macOS
			                          a GUI script becomes an .app bundle.
			  --dest <path>           Output file or directory for --compile or --compile:exe ("*" writes a .cks
			                          to stdout), or the project folder for --transpile.
			                          Names a single output, so it takes a single script.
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
		/// rest to the process it starts. They cannot simply be forwarded: they select which code is compiled, and by the
		/// time the launched process exists that has already happened.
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

		private static void SetInput(string[] args, int index, ref string scriptName, out string[] scriptArgs, out string[] keysharpArgs)
		{
			scriptName = args[index] == "*" ? "*" : Path.GetFullPath(args[index]);
			scriptArgs = [.. args.Skip(index + 1)];
			keysharpArgs = [.. args.Take(index)];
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
			//FindCommandLineArg reads TheScript.KeysharpArgs, which does not exist yet for a failure this early.
			//Fall back to the raw process arguments then: an --errorstdout launch must never block on a modal
			//dialog (headless CI showed such a dialog invisibly and turned an instant failure into a hang).
			//The fallback stays gated on no-Script-yet: once a Script exists its PARSED switches are the only
			//authority, since a raw scan cannot tell a launcher switch from a script argument (everything after
			//the script path belongs to the script) — so every compile path must thread command.KeysharpArgs
			//onto its parse Script.
			if (errorStdOut || Env.FindCommandLineArg("errorstdout") != null
					|| (Script.TheScript == null && Environment.GetCommandLineArgs().Any(
						a => a.AsSpan().TrimStart(Keywords.DashSlash).Equals("errorstdout", StringComparison.OrdinalIgnoreCase))))
			{
				Console.Error.WriteLine(text);
				return false;
			}

			var path = Script.TheScript?.scriptPath;
			var fileToEdit = ScriptEditor.CanEditFile(path) ? path : null;
#if WINDOWS
			return ErrorDialog.ShowFatal(text, fileToEdit) == ErrorDialog.ErrorDialogResult.Reload;
#else
			if (Script.IsUiInitializationBlocked || Script.IsHeadless || Script.IsTestHost)
			{
				Console.Error.WriteLine(text);
				return false;
			}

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

			foreach (var arg in args ?? Script.TheScript.LaunchArgs ?? currentArgs.Skip(1))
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
			// .NET counts a process started without standard handles, as from Explorer, as redirected, though it has nowhere to
			// print: only an output that opens is a reason not to show the box.
			if (Script.IsHeadlessForced() || Console.IsOutputRedirected && Console.OpenStandardOutput() != Stream.Null)
				return false;

			Script.EnsureGdiPlus();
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
