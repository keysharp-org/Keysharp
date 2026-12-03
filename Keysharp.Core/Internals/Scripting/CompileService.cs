using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// Compiles a request through the compile daemon when this process may use one, and with the compiler component when it
/// may not, when no daemon answers, or when the daemon leaves the compile to the caller. Every compile of a run, a file
/// output, a run-time import and a script's own compile requests goes through here.
/// </summary>
internal static class CompileService
{
	/// <summary>
	/// The launcher's compile through the daemon, which starts one when none runs. Only the launcher can start a daemon, so
	/// without it a compile uses only one that runs already.
	/// </summary>
	internal static Func<ScriptCompileRequest, CompileOutcome> StartingDaemon { get; set; }

	/// <param name="mayStartDaemon">Whether the compile may start a daemon when none runs.</param>
	/// <param name="localScope">What a compile in this process runs under, such as the Script that reports its errors, when
	/// the caller has no running script of its own.</param>
	internal static CompileOutcome Compile(ScriptCompileRequest request, bool mayStartDaemon, Func<IDisposable> localScope = null)
	{
		// Enabled is false above medium integrity, and the client refuses a daemon whose pipe is labelled below this
		// process. Generated code is the compiler component's own report, which a daemon does not send.
		if (CompileDaemonClient.Enabled && !request.EmitGeneratedCode)
		{
			var phase = LaunchDiagnostics.Start();
			var reply = mayStartDaemon && StartingDaemon is { } start ? start(request) : CompileDaemonClient.TryCompile(request);
			LaunchDiagnostics.End("request", phase);
			if (!ShouldRetryLocally(reply, request.AllowPackageRestore))
				return reply;
		}

		if (!ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var failure))
			return new() { ErrorText = failure, CompilerMissing = true };

		using var scope = localScope?.Invoke();
		try { return CompileOutcome.From(request, compiler.Compile(request)); }
		finally { compiler.ReleaseCaches(); }
	}

	/// <summary>
	/// Whether a daemon's reply leaves the compile to this process: there was no daemon to answer, or packages need a
	/// restore, which a daemon leaves to its caller, and the request allows one.
	/// </summary>
	internal static bool ShouldRetryLocally(CompileOutcome reply, bool allowPackageRestore) =>
		reply == null || reply.Status == CompileDaemonStatus.Unavailable
		|| (reply.Status == CompileDaemonStatus.PackageRestoreNeeded && allowPackageRestore);
}

/// <summary>What a compile produced, wherever it ran: a run's or an import's program, or a file output, or why it failed.</summary>
internal sealed record CompileOutcome
{
	internal static readonly CompileOutcome Unavailable = new() { Status = CompileDaemonStatus.Unavailable };
	internal CompileDaemonStatus Status { get; init; } = CompileDaemonStatus.CompileFailed;
	/// <summary>The canonical graph of an in-memory compile in this process, or an import's from either.</summary>
	internal CompiledUnitGraph Graph { get; init; }
	/// <summary>A run's program as the daemon sent it.</summary>
	internal CompiledUnitLoader.Snapshot Received { get; init; }
	internal byte[] Bytes { get; init; }
	internal bool ConsoleApp { get; init; }
	internal string[] RequiredComponents { get; init; } = [];
	internal ScriptSupportFile[] SupportFiles { get; init; } = [];
	/// <summary>Why the compile failed. A failed compile's text includes its warnings.</summary>
	internal string ErrorText { get; init; }
	internal bool ErrorStdOut { get; init; }
	internal string WarningText { get; init; }
	internal string UnitReuseJson { get; init; }
	/// <summary>The compiler component is not installed, which <see cref="ErrorText"/> says.</summary>
	internal bool CompilerMissing { get; init; }

	/// <summary>Whether an in-memory compile succeeded.</summary>
	internal bool HasProgram => Status == CompileDaemonStatus.Compiled && (Graph != null || Received != null);

	/// <summary>The program of an in-memory compile, as a child process receives it, or null when it failed.</summary>
	internal CompiledUnitLoader.Snapshot Program => HasProgram ? Received ?? CompiledUnitLoader.Snapshot.FromGraph(Graph) : null;

	/// <summary>Loads a run's program, whose graph stays with it for Module.Import to compile against.</summary>
	internal Assembly Load() => Graph != null ? CompiledUnitLoader.Load(Graph, isCompiled: false) : Received.Load(isCompiled: false);

	/// <summary>Takes the graph or packages the file output while the local compilation's scope is still open.</summary>
	internal static CompileOutcome From(ScriptCompileRequest request, IScriptCompilationResult result)
	{
		var inMemory = request.Output == ScriptCompilationOutput.InMemory;
		try
		{
			return new()
			{
				Status = result.Success ? CompileDaemonStatus.Compiled : result.PackageRestoreNeeded
					? CompileDaemonStatus.PackageRestoreNeeded : CompileDaemonStatus.CompileFailed,
				Graph = inMemory && result.Success ? result.RuntimeGraph : null,
				Bytes = inMemory ? null : result.AssemblyBytes,
				ConsoleApp = !inMemory && result.ConsoleApp,
				RequiredComponents = inMemory ? [] : result.RequiredComponents.ToArray(),
				SupportFiles = !inMemory && result.Success ? result.SupportFiles : [],
				ErrorText = result.ErrorText,
				ErrorStdOut = result.ErrorStdOut,
				WarningText = result.WarningText,
				UnitReuseJson = result.UnitReuseReport?.ToJson(),
			};
		}
		catch (Exception error) when (!inMemory)
		{
			var warnings = result.WarningText;
			return new()
			{
				ErrorText = $"Preparing compiled artifact failed: {error.Message}" + (string.IsNullOrEmpty(warnings) ? "" : Environment.NewLine + warnings),
				ErrorStdOut = result.ErrorStdOut,
				WarningText = warnings,
			};
		}
	}
}
