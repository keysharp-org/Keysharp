using Keysharp.Builtins;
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
		internal string OutPath = "";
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

		internal string AssemblyType = $"{Keywords.MainNamespaceName}.{Keywords.MainClassName}";
		internal string AssemblyMethod = "Main";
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

		internal Keysharp.Components.Scripting.ScriptCompileRequest CreateCompileRequest() => new()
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
			Output = Keysharp.Components.Scripting.ScriptCompilationOutput.InMemory,
			EmitGeneratedCode = Transpile,
			DebugInstrumentation = DebugAddress != null,
			AllowPackageRestore = !Validate,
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
		private const int RetryCompilation = int.MinValue;
		internal static CliCommand Parse(string[] args)
		{
			var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
			var exePath = string.IsNullOrEmpty(asm.Location) ? Environment.ProcessPath : Path.GetFullPath(asm.Location);

			if (exePath.IsNullOrEmpty())
				exePath = Environment.ProcessPath;

			var exeName = Path.GetFileNameWithoutExtension(exePath);
			var exeDir = Path.GetFullPath(Path.GetDirectoryName(exePath));
			var transpile = false;
			var compileExe = false;
			var loadAsm = false;
			var asmType = $"{Keywords.MainNamespaceName}.{Keywords.MainClassName}";
			var asmMethod = "Main";
			var scriptName = string.Empty;
			var scriptArgs = System.Array.Empty<string>();
			var keysharpArgs = System.Array.Empty<string>();
			var fromstdin = false;
			var validate = false;
			var codePage = 0;
			string includeFile = null;
			var syntaxOnly = false;
			string debugAddress = null;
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

				if (opt.StartsWith("asm:", StringComparison.OrdinalIgnoreCase)
						|| opt.StartsWith("assembly:", StringComparison.OrdinalIgnoreCase))
				{
					loadAsm = true;
					var entryPoint = option.Substring(option.IndexOf(':') + 1);

					if (!TryParseAsmEntryPoint(entryPoint, out asmType, out asmMethod, out var entryError))
						return CliCommand.Error(entryError);

					continue;
				}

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
					debugAddress = option["debug=".Length..];

					if (!Keysharp.Runtime.Debugging.DebugSession.TryParseAddress(debugAddress, out _, out _))
						return CliCommand.Error($"/Debug={debugAddress} is not a valid host:port.");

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
					_ = int.TryParse(opt.AsSpan(2), out codePage);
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
						debugAddress = "";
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
				var candidates = new List<string>(6);

				foreach (var dir in new[] { Environment.CurrentDirectory, exeDir })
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
			if (loadAsm && debugAddress != null)
				return CliCommand.Error("/Debug can only debug a script run from its source, not a compiled script.");

			if (loadAsm)
				return new CliCommand
				{
					Kind = CliCommandKind.RunAssembly,
					EntryAssembly = asm,
					ExeDir = exeDir,
					ScriptName = scriptName,
					ScriptArgs = scriptArgs,
					KeysharpArgs = keysharpArgs,
					AssemblyType = asmType,
					AssemblyMethod = asmMethod,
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
				return CliCommand.Error($"Could not find the script file {scriptName}.");

			if (!compileAsm && !compileExe && compileDestPath.Length != 0)
				return CliCommand.Error("--dest is only valid with --compile.");

			if (syntaxOnly && (compileAsm || compileExe || transpile || validate))
				return CliCommand.Error("--validate-syntax cannot be combined with --compile, --transpile, or --validate.");

			if (includeComponents.Overlaps(excludeComponents))
				return CliCommand.Error("A scripting component cannot be both included and excluded.");

			if (debugAddress != null && (compileAsm || compileExe || transpile || syntaxOnly))
				return CliCommand.Error("/Debug runs a script under a debugger, so it cannot be combined with --compile, --transpile or --validate-syntax.");

			// A compile runs nothing, so its trailing arguments were inert; read them as further scripts to
			// share one warm compiler. Stopping at the first switch keeps a trailing one inert as before.
			// Validation waits for CompileToAssemblies: a parse-time error has no Script, so it cannot see
			// --errorstdout and becomes a modal dialog.
			var scripts = fromstdin ? [] : new[] { scriptName };

			if (compileAsm && !fromstdin)
				scripts = [.. scripts, .. scriptArgs.TakeWhile(a => !TryGetSwitch(a, out _) && !TryGetAhkSlashSwitch(a, out _))];

			var (nameNoExt, scriptDir, outPath) = GetScriptOutputPaths(scriptName, fromstdin);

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
				OutPath = outPath,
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
				DebugAddress = debugAddress,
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
			MethodInfo runtimeEntryPoint = null;
			object[] runtimeEntryArgs = null;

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

						runtimeEntryPoint = LoadAssemblyEntryPoint(command);
						runtimeEntryArgs = [command.ScriptArgs];
						goto InvokeRuntimeEntryPoint;

					case CliCommandKind.RunSource:
					case CliCommandKind.CompileAsm:
						return CompileAndMaybeRun(command);

					default:
						return Message("This option is only available from the Keysharp launcher.", true);
				}

			InvokeRuntimeEntryPoint:
#if DEBUG
				Diagnostics.Debug.WriteLine("Running compiled code.");
#endif
				_ = runtimeEntryPoint.Invoke(null, runtimeEntryArgs).TryCoerceInt(out var exitCode);
			return exitCode;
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
				return Message(error.ToString(), true);
			}
		}

		internal static int Run(string[] args) => Execute(Parse(args));

		/// <summary>
		/// Writes a transpiled script's generated C# beside its output path, returning an error message or null.
		/// </summary>
		private static string WriteTranspiledCode(Keysharp.Components.Scripting.IScriptCompilationResult compilation, string code, string outPath)
		{
			var codePath = $"{outPath}.cs";

			try
			{
				using var sourceWriter = new StreamWriter(codePath);
				sourceWriter.WriteLine(code);
			}
			catch (Exception writeex)
			{
				return $"Writing code to {codePath} failed: {writeex.Message}";
			}

			// Hoisted usings make the inline tree invalid if appended to the lowered source.
			if (compilation.InlineCode is { Length: > 0 } inline)
			{
				var inlinePath = $"{outPath}.inline.cs";

				try
				{
					using var inlineWriter = new StreamWriter(inlinePath);
					inlineWriter.WriteLine(inline);
				}
				catch (Exception writeex)
				{
					return $"Writing inline C# to {inlinePath} failed: {writeex.Message}";
				}
			}

			return null;
		}

		/// <summary>
		/// Compiles every script the command names to a <c>.cks</c>, sharing one warm compiler and one parse
		/// <see cref="Script"/>. Serialized on this thread: <see cref="Script.TheScript"/> is process-global.
		/// </summary>
		private static int CompileToAssemblies(CliCommand command)
		{
			using var script = NewCompileScript(command);
			script.ScriptArgs = [];   // In a batch those are the sibling script paths.

			if (!ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var componentFailure))
				return Message(componentFailure, true);

			if (command.FromStdin)
				return EmitAssembly(compiler, command, null);

			// Each names a single output, so neither can describe a set.
			if (command.Scripts.Length > 1)
			{
				if (command.DestPath.Length != 0)
					return Message("--dest names a single output file, so it cannot be given with several scripts.", true);

				if (command.Transpile)
					return Message("--transpile writes one script's generated code, so it cannot be given with several scripts.", true);
			}

			// Keep going after a failure: stopping would leave scripts uncompiled that separate invocations
			// would have produced.
			var failed = 0;

			foreach (var scriptPath in command.Scripts)
				if (EmitAssembly(compiler, command, scriptPath) != 0)
					failed++;

			return failed == 0 ? 0 : 1;
		}

		/// <summary>
		/// Compiles one script and writes its assembly beside it, or where --dest says.
		/// <paramref name="scriptPath"/> is null for stdin.
		/// </summary>
		private static int EmitAssembly(Keysharp.Components.Scripting.IScriptCompiler compiler, CliCommand command, string scriptPath)
		{
			if (scriptPath != null && !scriptPath.IsNamedPipe() && !File.Exists(scriptPath))
				return Message($"Could not find the script file {scriptPath}.", true);

			SetScriptIdentity(Script.TheScript, scriptPath);
			var (nameNoExt, scriptDir, outPath) = GetScriptOutputPaths(scriptPath ?? command.ScriptName, scriptPath == null);
			var asmPath = ResolveCompileAsmOutput(command.DestPath, scriptDir, nameNoExt);
			var compilation = compiler.Compile(new Keysharp.Components.Scripting.ScriptCompileRequest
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
				EmitGeneratedCode = command.Transpile,
				AllowPackageRestore = !command.Validate,
			});

			if (compilation.AssemblyBytes is not { } arr)
				return Message(compilation.ErrorText, true, compilation.ErrorStdOut);

			// Failed-compilation text already includes its warnings.
			if (!string.IsNullOrEmpty(compilation.WarningText))
				Console.Error.WriteLine(compilation.WarningText);

			if (command.Transpile && WriteTranspiledCode(compilation, compilation.GeneratedCode, outPath) is { } transpileErr)
				return Message(transpileErr, true);

			if (asmPath == "*" && compilation.RequiredComponents.Count != 0)
				return Message("--dest * cannot emit an assembly which requires sidecar scripting components. Write it to a file or exclude those components.", true);

			try
			{
				using var outStream = asmPath == "*" ? Console.OpenStandardOutput() : File.Create(asmPath);
				outStream.Write(arr, 0, arr.Length);
			}
			catch (Exception writeex)
			{
				return Message($"Writing assembly to {asmPath} failed: {writeex.Message}", true);
			}

			return asmPath != "*" && compiler.DeploySupportFiles(compilation, Path.GetDirectoryName(Path.GetFullPath(asmPath))) is { } copyErr
				   ? Message(copyErr, true)
				   : 0;
		}

		private static int CompileAndMaybeRun(CliCommand command)
		{
			if (command.SyntaxOnly)
				return ValidateSyntax(command);

			// Emitting assemblies shares only the compile call with running one, and needs it in a loop.
			if (command.Kind == CliCommandKind.CompileAsm)
				return CompileToAssemblies(command);

			// Tell the (about-to-run) compiled assembly where it is actually running from: the script file's full
			// path, or null for stdin so the compiled "*" marker stands. Drives A_ScriptFullPath/A_ScriptDir.
			ScriptExecutionState.SourcePath = command.FromStdin ? null : command.ScriptName;
			ScriptExecutionState.LaunchContext = ProgramLaunchContext.From(command.CreateCompileRequest());
			ScriptExecutionState.KeysharpArgs = command.KeysharpArgs;
			ScriptExecutionState.DebugAddress = command.Validate ? null : command.DebugAddress;
			var start = DateTime.UtcNow;

			// Resolve embedded components before the temporary Script replaces the compiled host's identity.
			var hasCompiler = ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var componentFailure);
			using var script = NewCompileScript(command);
			// Validation reports unrestored packages; runs and builds may fetch them.
			if (!hasCompiler)
				return Message(componentFailure, true);

			var compilation = compiler.Compile(command.CreateCompileRequest());
			var arr = compilation.AssemblyBytes;
			var elapsed = DateTime.UtcNow - start;
			// Failed-compilation text already includes its warnings.
			if (arr != null && !string.IsNullOrEmpty(compilation.WarningText))
				Console.Error.WriteLine(compilation.WarningText);

			// A script whose C# failed to compile still has its generated code written, for finding the fault in it.
			if (command.Transpile && WriteTranspiledCode(compilation, compilation.GeneratedCode ?? compilation.ErrorText, command.OutPath) is { } transpileErr)
				return Message(transpileErr, true);

			if (arr == null)
				return Message(compilation.ErrorText, true, compilation.ErrorStdOut);

			if (command.Transpile)
				return 0;

			ScriptExecutionState.AssemblyImage = arr;
			ScriptExecutionState.Assembly = Assembly.Load(arr);

			if (command.Validate)
			{
				//Visible when not using the daemon, else see Main.Program() for the output when using the daemon.
				Console.WriteLine($"Compilation succeeded in {elapsed.TotalSeconds:N3}s.");
				return 0;
			}

			if (ScriptExecutionState.Assembly == null)
				throw new Exception("Compilation failed.");

			var program = ScriptExecutionState.Assembly.GetType($"{Keywords.MainNamespaceName}.{Keywords.MainClassName}");
			var main = program.GetMethod("Main");
			script.Dispose();
#if DEBUG
			Diagnostics.Debug.WriteLine("Running compiled code.");
#endif
			_ = main.Invoke(null, [command.ScriptArgs]).TryCoerceInt(out var exitCode);
			return exitCode;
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

		internal static byte[] ChildProgram(byte[] assembly, Keysharp.Components.Scripting.ScriptCompileRequest request) =>
			ProgramTransport.Pack(assembly, ProgramLaunchContext.From(request));

		private static MethodInfo LoadAssemblyEntryPoint(CliCommand command)
		{
			Assembly scriptAsm;

			if (command.ScriptName == "*")
			{
				var image = ProgramTransport.Read(Console.OpenStandardInput(), out var context);
				ScriptExecutionState.AssemblyImage = image;
				ScriptExecutionState.LaunchContext = context;
				if (context?.SourcePath is { Length: > 0 } source) ScriptExecutionState.SourcePath = source;
				scriptAsm = Assembly.Load(image);
			}
			else
			{
				var path = Path.GetFullPath(command.ScriptName);
#if WINDOWS
				// File loading avoids scanning the same unchanged image on every start, and keeps it mapped while it runs.
				scriptAsm = Assembly.LoadFile(path);
				ScriptExecutionState.AssemblyImage = File.ReadAllBytes(path);
#else
				// Unix files may be overwritten while mapped, so the loaded and retained image is the same snapshot.
				var image = File.ReadAllBytes(path);
				ScriptExecutionState.AssemblyImage = image;
				scriptAsm = Assembly.Load(image);
#endif
				ScriptExecutionState.LaunchContext = new(path, Path.GetDirectoryName(path), []);
			}
			ScriptExecutionState.Assembly = scriptAsm;

			var type = scriptAsm.GetType(command.AssemblyType);

			if (type == null)
				throw new Exception($"Could not find assembly {command.AssemblyType}");

			var method = type.GetMethod(command.AssemblyMethod);

			if (method == null)
				throw new Exception($"Could not find method {command.AssemblyMethod}");

			return method;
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
			  keysharp --compile asm <script>...             Compile one or more scripts.

			Run:
			  <script>                Run a .ahk/.ks source file, or a .cks/.dll compiled assembly.
			  --asm, --assembly       Run a precompiled assembly from a file, or from stdin ("*").
			  --asm:NS.Type.Method    Run a precompiled assembly using a custom entry point.
			  --script                In a compiled exe, ignore the embedded script and run the one given next.
			  --force, --restart      Override single-instance behavior.
			  --errorstdout[=ENC]     Write load-time errors to stderr.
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
			  --dest <path>           Output file or directory for --compile ("*" writes the asm to stdout).
			                          Names a single output, so it takes a single script.
			  --transpile             Write the generated C# source next to the script (.cs).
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

		private static (string NameNoExt, string ScriptDir, string OutPath) GetScriptOutputPaths(string scriptName, bool fromstdin)
		{
			if (!fromstdin)
			{
				var nameNoExt = Path.GetFileNameWithoutExtension(scriptName);
				var scriptDir = Path.GetDirectoryName(scriptName);
				return (nameNoExt, scriptDir, $"{scriptDir}{Path.DirectorySeparatorChar}{nameNoExt}");
			}
			else
			{
				var nameNoExt = "pipestdin";
				var scriptDir = Environment.CurrentDirectory;
				return (nameNoExt, scriptDir, $".{Path.DirectorySeparatorChar}{nameNoExt}");
			}
		}

		private static bool TryParseAsmEntryPoint(string value, out string typeName, out string methodName, out string error)
		{
			typeName = $"{Keywords.MainNamespaceName}.{Keywords.MainClassName}";
			methodName = "Main";
			error = null;

			if (string.IsNullOrWhiteSpace(value))
			{
				error = "Assembly entry point cannot be empty. Use --asm or --asm:Namespace.Type.Method.";
				return false;
			}

			var lastDot = value.LastIndexOf('.');

			if (lastDot <= 0 || lastDot == value.Length - 1)
			{
				error = $"Invalid assembly entry point '{value}'. Use --asm:Namespace.Type.Method.";
				return false;
			}

			typeName = value.Substring(0, lastDot);
			methodName = value.Substring(lastDot + 1);
			return true;
		}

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

			var fullPath = Path.GetFullPath(outputPath);
			var isDirectory = Directory.Exists(fullPath) || outputPath.EndsWith(Path.DirectorySeparatorChar) || outputPath.EndsWith(Path.AltDirectorySeparatorChar);

			if (isDirectory)
			{
				var outputDir = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				_ = Directory.CreateDirectory(outputDir);
				return Path.Combine(outputDir, $"{scriptNameNoExt}.cks");
			}

			var outputDirForFile = Path.GetDirectoryName(fullPath);

			if (!outputDirForFile.IsNullOrEmpty())
				_ = Directory.CreateDirectory(outputDirForFile);

			return fullPath;
		}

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
