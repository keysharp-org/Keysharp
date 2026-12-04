namespace Keysharp.Tests;

public abstract class TestRunner
{
	/// <summary>
	/// Calls that take a member, field or constructor past its compilation threshold, so a test exercises both its cold
	/// and compiled forms. Scripts read it through the assert library's CallsPastCompilation.
	/// </summary>
	protected static readonly int CallsPastCompilation = Keysharp.Internals.Invoke.DelegateFactory.CompilationThreshold + 8;

	static TestRunner()
	{
		Environment.SetEnvironmentVariable("KEYSHARP_TEST_CALLS_PAST_COMPILATION", CallsPastCompilation.ToString(CultureInfo.InvariantCulture));

#if LINUX
		var isWayland = string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
			|| !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

		if (isWayland && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
			Environment.SetEnvironmentVariable("GDK_BACKEND", "wayland");
		else if (!isWayland && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
			Environment.SetEnvironmentVariable("GDK_BACKEND", "x11");
#elif OSX
		// AppKit's event loop cannot run inside testhost, but Eto's drawing handlers still work without one.
		_ = Eto.Platform.Detect;
#endif
	}

	protected sealed class QueuedSynchronizationContext : SynchronizationContext
	{
		private readonly ConcurrentQueue<(SendOrPostCallback callback, object state)> posted = new();

		internal int PendingCount => posted.Count;

		public override void Post(SendOrPostCallback d, object state) => posted.Enqueue((d, state));

		public override void Send(SendOrPostCallback d, object state) => d(state);

		// The cleanup pump posts from a pool thread once the collection's finalizers have run.
		internal void WaitForPosts(int count)
		{
			Assert.That(SpinWait.SpinUntil(() => posted.Count >= count, 5000), Is.True);
		}

		internal void DrainAll()
		{
			while (posted.TryDequeue(out var item))
				item.callback(item.state);
		}
	}

	private static readonly Lazy<string> repositoryRoot = new(() => FindRepositoryRoot(AppContext.BaseDirectory));
	protected static string RepositoryRoot => repositoryRoot.Value;
	protected string path => Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code") + Path.DirectorySeparatorChar;
	private const string ext = ".ahk";
	protected Script s;
	private int wrapOffset;
	internal HotstringManager hsm;
	private string previousStore;
	private bool previousRetention;

	internal static string FindRepositoryRoot(string baseDirectory)
	{
		// Runtime identifiers add another output directory; locate the checkout by its fixtures instead of depth.
		for (var directory = new DirectoryInfo(baseDirectory); directory != null; directory = directory.Parent)
			if (File.Exists(Path.Combine(directory.FullName, "Keysharp.sln"))
				&& File.Exists(Path.Combine(directory.FullName, "Keysharp.Tests", "Code", "Lib", "assert.ahk")))
				return directory.FullName;

		throw new DirectoryNotFoundException($"Keysharp test checkout not found above {baseDirectory}.");
	}

	[SetUp]
	public void SetupBeforeEachTest()
	{
		previousStore = CompiledStore.Folder;
		previousRetention = CompiledStore.RemembersEntries;
		ResetScriptState();
	}

	[TearDown]
	public void CleanupAfterEachTest()
	{
		try
		{
#if !WINDOWS
			if (!Script.IsUiInitializationBlocked && Application.Instance is { } app)
			{
				void CloseWindows()
				{
					foreach (var window in app.Windows.ToArray())
						window.Close();

					app.MainForm = null;
				}

				if (app.IsUIThread)
					CloseWindows();
				else
					app.Invoke(CloseWindows);
			}
#endif
		}
		finally
		{
			try
			{
				s?.Dispose();
			}
			finally
			{
				s = null;
				hsm = null;
				ResetExecutionState();
				DeleteStore();
				CompiledStore.Folder = previousStore;
				CompiledStore.RemembersEntries = previousRetention;
				ForgetInterpretedCalls();
			}
		}
	}

	// A script unloads its program when it is disposed. The expression interpreter, which runs a member's cold calls, keeps
	// the last methods it called in a table of its own: nothing public empties it, and each entry holds an unloaded
	// program in memory until another replaces it.
	private static readonly System.Array interpretedCalls = InterpretedCalls();

	private static System.Array InterpretedCalls()
	{
		const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
		var cache = typeof(System.Linq.Expressions.Expression).Assembly.GetType("System.Linq.Expressions.Interpreter.CallInstruction")
			?.GetField("s_cache", hidden)?.GetValue(null);
		return cache?.GetType().GetField("_entries", hidden)?.GetValue(cache) as System.Array;
	}

	protected static void ForgetInterpretedCalls()
	{
		if (interpretedCalls != null)
			System.Array.Clear(interpretedCalls);
	}

	// A reference holds its file's whole image in native memory until it is finalized, which the collector does not hurry
	// for memory it cannot see, so the tests share one reference per file.
	private static readonly ConcurrentDictionary<string, MetadataReference> platformReferences = new();

	/// <summary>References to the named assemblies of the running framework.</summary>
	internal static IEnumerable<MetadataReference> PlatformReferences(params string[] names) =>
		((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
			.Where(path => names.Contains(Path.GetFileNameWithoutExtension(path)))
			.Select(path => platformReferences.GetOrAdd(path, static file => MetadataReference.CreateFromFile(file)));

	// Each test owns its in-process store. The processes TestProcess starts share the run's cache folder, which ChildProcessEnvironment chooses.
	private static string testStore;

	// The in-process store also stands for the daemon's, which keeps entries in memory.
	protected static void UseNewStore()
	{
		DeleteStore();
		Keysharp.Internals.Scripting.CompiledStore.Folder = testStore = Path.Combine(ChildProcessEnvironment.TemporaryRoot, "compiled", Guid.NewGuid().ToString("N"));
		Keysharp.Internals.Scripting.CompiledStore.RemembersEntries = true;
	}

	internal static void DeleteStore()
	{
		Keysharp.Internals.Scripting.CompiledStore.ClearMemory();
		if (testStore != null)
			try { Directory.Delete(testStore, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		testStore = null;
	}

	private void ResetScriptState()
	{
		s?.Dispose();
		s = null;
		hsm = null;
		ResetExecutionState();
		UseNewStore();

#if !WINDOWS
		if (!Script.IsUiInitializationBlocked)
			_ = Application.Instance ?? new Application();
#endif
		s = new Script();
		hsm = s.HotstringManager;
	}

	private static void ResetExecutionState()
	{
		ScriptExecutionState.Assembly = null;
		ScriptExecutionState.AssemblyImage = null;
		ScriptExecutionState.SourcePath = null;
		ScriptExecutionState.LaunchArgs = null;
		ScriptExecutionState.KeysharpArgs = [];
		ScriptExecutionState.DebugAddress = null;
		ScriptExecutionState.CompileRequest = null;
	}

	protected static void SkipIfUiInitializationBlocked(string reason)
	{
		if (Script.IsUiInitializationBlocked)
			Assert.Ignore(reason);
	}

	protected QueuedSynchronizationContext UseQueuedMainContext()
	{
		var context = new QueuedSynchronizationContext();
		s.UIThreadContext = context;
		// Drain wakes posted through the previous transport before they can coalesce new work.
		s.UIEventScheduler.PumpThreadQueuedEventsCore();
		return context;
	}

	protected void QueueCollected(Any owner)
	{
		if (owner.sentinel is { } sentinel)
		{
			GC.SuppressFinalize(sentinel);
			owner.Collected(sentinel);
		}
		else
			s.DestructorPump.Enqueue(owner);
	}

	protected void InvokeCompiledScript(Action action)
	{
		// Generated code owns a new Script; release the compilation context before it is replaced.
		s.Dispose();
		hsm = null;

		try
		{
			action();
		}
		finally
		{
			s = Script.TheScript;
			hsm = s.HotstringManager;
		}
	}

	// A script is silent while it succeeds and writes a single "pass" once it reaches its end, so anything else
	// in the output — a "fail <tag>" from Assert, an error trace, or nothing at all because the run died
	// partway — is a failure. Matching only "pass"es would score a script that stopped halfway as passing.
	protected static bool HasPassed(string output) => output?.Trim() == "pass";

	protected static Diagnostic[] UnitDiagnostics(string source, string name, bool sourceIsFile = false)
	{
		var (bytes, text, compilation) = new CompilerHelper().CompileCodeToByteArray(source, name,
			output: Keysharp.Components.Scripting.ScriptCompilationOutput.Assembly, sourceIsFile: sourceIsFile);
		Assert.That(bytes, Is.Not.Null, source + "\n" + text);
		return [.. compilation.Links.Units.SelectMany(unit => unit.Result.Diagnostics)];
	}

	protected static string CopyModuleFixture(string name, string destination)
	{
		string[] dependencies = name switch
		{
			"module-compatibility-mode" => ["Lib/assert.ahk", "Lib/compat_mode_include.ahk", "Lib/compat_mode_nested.ahk"],
			"module-import-file" => ["Lib/assert.ahk", "module_import_file_target.ahk", "Lib/module_import_path_target.ahk", "Lib/implicit_default_import_target.ahk"],
			"module-scoped-import" => ["Lib/assert.ahk", "module_scoped_import_helper.ahk"],
			"module-startup-state" => ["Lib/module_settings_first.ahk", "Lib/module_settings_first_include.ahk", "Lib/module_settings_second.ahk",
				"Lib/module_settings_include.ahk", "Lib/module_hotif_reopen_target.ahk"],
			_ => ["Lib/assert.ahk"],
		};
		var source = Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code");
		foreach (var file in dependencies.Prepend(name + ".ahk"))
		{
			var copy = Path.Combine(destination, file);
			_ = Directory.CreateDirectory(Path.GetDirectoryName(copy));
			File.Copy(Path.Combine(source, file), copy);
		}
		return Path.Combine(destination, name + ".ahk");
	}

	protected string RunGraph(CompiledUnitGraph graph) => RunAssembly(CompiledUnitLoader.Load(graph, isCompiled: false));

	protected string RunAssembly(System.Reflection.Assembly assembly, params string[] args)
	{
		using var output = new StringWriter();
		var previous = Console.Out;
		try
		{
			Console.SetOut(output);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				var status = StaTask.RunSync(() => CompiledUnitLoader.Execute(assembly, args));
#else
				var status = CompiledUnitLoader.Execute(assembly, args);
#endif
				Assert.That(status, Is.EqualTo(0), output.ToString());
			});
			return output.ToString();
		}
		finally { Console.SetOut(previous); }
	}

	protected string RunFuncWrappedScript(string source, string name, bool execute, bool debugInstrumentation, int? exitCode = null) => RunScript(WrapInFunc(File.ReadAllText(source)), name, execute, debugInstrumentation, exitCode);

	protected string RunScript(string source, string name, bool execute, bool debugInstrumentation, int? exitCode = null, string debugAddress = null)
	{
		ResetScriptState();
		ScriptExecutionState.DebugAddress = debugAddress;
		s.SetName(name);
		var isFile = source.IsNamedPipe() || File.Exists(source);
		//Source handed over as text has no directory of its own, so `#Include <assert>` and friends resolve
		//against Code/ the same way they do when the file itself is compiled.
		var request = new ScriptCompileRequest
		{
			SourceText = isFile ? null : source,
			ScriptPath = isFile ? source : null,
			CompilationName = name,
			IncludeDirectory = isFile ? null : path,
			Output = ScriptCompilationOutput.InMemory,
			DebugInstrumentation = debugInstrumentation,
		};
		var compilation = new CompilerComponent().Compile(request);
		var graph = compilation.CompiledGraph;

		if (graph == null)
		{
			_ = Keysharp.Internals.Diagnostics.Debug.WriteLine(compilation.ErrorText);
			return compilation.ErrorText;
		}

		// As a launcher does: the application takes A_ScriptFullPath and A_ScriptDir from where the file runs.
		ScriptExecutionState.SourcePath = graph.Application.ScriptPath ?? "*";
		ScriptExecutionState.CompileRequest = request;
		ScriptExecutionState.Assembly = CompiledUnitLoader.Load(graph, isCompiled: false);
		var buffer = new StringBuilder();
		var output = string.Empty;

		if (execute)
		{
			using var writer = new StringWriter(buffer);
			var previousOutput = Console.Out;

			try
			{
				object result = null;
				InvokeCompiledScript(() =>
				{
					Console.SetOut(writer);
					// Don't let finalizers queued by the previous run's teardown overlap this one.
					GC.WaitForPendingFinalizers();

					if (ScriptExecutionState.Assembly == null)
						throw new Exception("Compilation failed.");

					//Environment.SetEnvironmentVariable("SCRIPT", script);
					var entry = ScriptExecutionState.Assembly;
					var temp = new string[] { };
					Environment.ExitCode = 0;
#if WINDOWS
					result = StaTask.RunSync(() => CompiledUnitLoader.Execute(entry, temp));
#else
						try
						{
							result = CompiledUnitLoader.Execute(entry, temp);
						}
						catch (Keysharp.Builtins.Flow.UserRequestedExitException)
						{
						}
#endif
				});

				//Silent on success, like the script's own assertions: the run's only "pass" is the one the script writes.
				if (exitCode.HasValue)
				{
					if (!(result is int i && i == exitCode.Value))
						Console.Write($"fail exit {result} (expected {exitCode.Value})");
				}
				else if (result is int i2 && i2 != 0)//This is for when an exception is thrown in the compiled program, the catch blocks make it return 1.
					Console.Write($"fail exit {i2}");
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
				var msg = error.ToString();
				_ = Keysharp.Internals.Diagnostics.Debug.WriteLine(msg);
				Console.Write("fail");
				Assert.Fail(msg);
			}
			finally
			{
				writer.Flush();
				output = buffer.ToString();
				Console.SetOut(previousOutput);
			}
		}

		return output;
	}

	protected void TestException(Action func)
	{
		var excthrown = false;

		try
		{
			func();
		}
		catch (Exception)
		{
			excthrown = true;
		}

		Assert.IsTrue(excthrown);
	}

	protected bool TestScript(string source, bool testfunc)
	{
		var scriptPath = string.Concat(path, source, ext);

		if (!File.Exists(scriptPath))
			throw new FileNotFoundException("Test script fixture not found.", scriptPath);

		Verify(scriptPath, RunScript(scriptPath, source, true, false), 0);

		if (testfunc)
			Verify(scriptPath, RunFuncWrappedScript(scriptPath, source + "_func", true, false), wrapOffset);

		return true;
	}

	// Fails with what the script actually wrote, so the tag Assert emitted names the line instead of the test
	// reporting "expected True". The wrapped run compiles two extra lines ahead of the body, shifting its tags.
	private static void Verify(string scriptPath, string output, int lineOffset)
	{
		if (HasPassed(output))
			return;

		var shift = lineOffset != 0 ? $" (wrapped in TestFunc: subtract {lineOffset} from each line)" : "";
		Assert.Fail($"{scriptPath}{shift}\n{(string.IsNullOrWhiteSpace(output) ? "<no output: the run ended before the final pass>" : output.Trim())}");
	}

	// Keep module-member blocks outside the function wrapper.
	private static (string Blocks, string Script) LiftCSharpBlocks(string source)
	{
		var blocks = new StringBuilder();
		var rest = new StringBuilder();

		using var sr = new StringReader(source);
		string line;

		while ((line = sr.ReadLine()) != null)
		{
			var trimmed = line.TrimStart(Keywords.Spaces);

			// Reuse the lexer rule so file forms and comments classify identically.
			if (!Keysharp.Parsing.Lexing.Lexer.IsCSharpBlockOpener(trimmed))
			{
				_ = rest.AppendLine(line);
				continue;
			}

			_ = blocks.AppendLine(line);

			while ((line = sr.ReadLine()) != null)
			{
				_ = blocks.AppendLine(line);

				if (Keysharp.Parsing.Lexing.Lexer.IsCSharpBlockTerminator(line))
					break;
			}
		}

		return (blocks.ToString(), rest.ToString());
	}

	protected string WrapInFunc(string source)
	{
		var sb = new StringBuilder();
		var (csharpBlocks, body) = LiftCSharpBlocks(source);
		source = body;

		using (var sr = new StringReader(source))
		{
			string line;

			while ((line = sr.ReadLine()) != null)
			{
				var trimmed = line.TrimStart(Keywords.Spaces);

				if (trimmed.Length == 0
					|| trimmed.StartsWith(';')
					|| (trimmed.StartsWith('#') && !trimmed.StartsWith("#if ")))
				{
					_ = sb.AppendLine(line);
					line = null;
				}
				else
					break;
			}

			// Inline members belong at module scope. Lifting them out of the body moves the lines around it, so
			// the body's A_LineNumber shift is only knowable when there are none.
			wrapOffset = csharpBlocks.Length == 0 ? 2 : 0;

			if (csharpBlocks.Length != 0)
				_ = sb.Append(csharpBlocks);

			_ = sb.AppendLine("TestFunc()");//This must be named TestFunc because it's referenced in some of the tests.
			_ = sb.AppendLine("{");

			if (line != null)
				_ = sb.AppendLine("\t" + line);

			while ((line = sr.ReadLine()) != null)
				_ = sb.AppendLine("\t" + line);
		}

		_ = sb.AppendLine("}");
		_ = sb.AppendLine("testfunc()");//Deliberately change case to always make sure case insensitivity works.
		return sb.ToString();
	}
}

/// <summary>The module classes a lowering returned, in one tree to search or print, or null when it failed.</summary>
internal static class LoweredTree
{
	internal static Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax Tree(
		this IReadOnlyDictionary<string, Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax> classes) =>
		classes == null ? null : Microsoft.CodeAnalysis.CSharp.SyntaxFactory.CompilationUnit().AddMembers([.. classes.Values]);
}
