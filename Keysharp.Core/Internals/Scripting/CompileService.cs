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
	internal static Func<ScriptCompileRequest, DaemonReply> StartingDaemon { get; set; }

	/// <param name="mayStartDaemon">Whether the compile may start a daemon when none runs.</param>
	/// <param name="localScope">What a compile in this process runs under, such as the Script that reports its errors, when
	/// the caller has no running script of its own.</param>
	internal static CompileOutcome Compile(ScriptCompileRequest request, bool mayStartDaemon, Func<IDisposable> localScope = null)
	{
		// Enabled is false above medium integrity (D13), and the client refuses a daemon whose pipe is labelled below this
		// process. Generated code is the compiler component's own report, which a daemon does not send.
		if (CompileDaemonClient.Enabled && !request.EmitGeneratedCode)
		{
			var phase = LaunchDiagnostics.Start();
			var reply = mayStartDaemon && StartingDaemon is { } start ? start(request) : CompileDaemonClient.TryCompile(request);
			LaunchDiagnostics.End("request", phase);
			if (!ShouldRetryLocally(reply, request.AllowPackageRestore))
				return CompileOutcome.From(reply);
		}

		if (!ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var failure))
			return new() { ErrorText = failure, CompilerMissing = true };

		using var scope = localScope?.Invoke();
		return CompileOutcome.From(request, compiler.Compile(request));
	}

	/// <summary>
	/// Whether a daemon's reply leaves the compile to this process: there was no daemon to answer, or packages need a
	/// restore, which a daemon leaves to its caller, and the request allows one.
	/// </summary>
	internal static bool ShouldRetryLocally(DaemonReply reply, bool allowPackageRestore) =>
		reply == null || reply.Status == CompileDaemonStatus.Unavailable
		|| (reply.Status == CompileDaemonStatus.PackageRestoreNeeded && allowPackageRestore);
}

/// <summary>What a compile produced, wherever it ran: a run's or an import's program, or a file output, or why it failed.</summary>
internal sealed record CompileOutcome
{
	/// <summary>The canonical graph of an in-memory compile in this process, or an import's from either.</summary>
	internal CompiledUnitGraph Graph { get; init; }
	/// <summary>A run's program as the daemon sent it, without the export interfaces.</summary>
	internal CompiledUnitLoader.Snapshot Received { get; init; }
	/// <summary>The packaged output of a request for a file, also when packaging it failed.</summary>
	internal CompiledScriptArtifact Artifact { get; init; }
	/// <summary>Why the compile failed. A failed compile's text includes its warnings.</summary>
	internal string ErrorText { get; init; }
	internal bool ErrorStdOut { get; init; }
	internal string WarningText { get; init; }
	internal string UnitReuseJson { get; init; }
	/// <summary>The compiler component is not installed, which <see cref="ErrorText"/> says.</summary>
	internal bool CompilerMissing { get; init; }

	/// <summary>Whether an in-memory compile succeeded.</summary>
	internal bool HasProgram => Graph != null || Received != null;

	/// <summary>The program of an in-memory compile, as a child process receives it, or null when it failed.</summary>
	internal CompiledUnitLoader.Snapshot Program => Received ?? CompiledUnitLoader.Snapshot.FromGraph(Graph);

	/// <summary>
	/// Loads a run's program. A graph compiled here stays with the program for Module.Import, which binds to it; for one the
	/// daemon sent, an import compiles against the request.
	/// </summary>
	internal Assembly Load() => Graph != null ? CompiledUnitLoader.Load(Graph, isCompiled: false) : Received.Load(isCompiled: false);

	internal static CompileOutcome From(DaemonReply reply) => reply.Status == CompileDaemonStatus.Compiled
		? new()
		{
			Graph = reply.ImportGraph,
			Received = reply.CompiledGraph,
			Artifact = reply.Artifact is { } artifact ? artifact with { WarningText = reply.WarningText, UnitReuseJson = reply.UnitReuseJson } : null,
			WarningText = reply.WarningText,
			UnitReuseJson = reply.UnitReuseJson,
		}
		: new() { ErrorText = reply.ErrorText, ErrorStdOut = reply.ErrorStdOut, WarningText = reply.WarningText };

	/// <summary>Takes what the caller needs from a compile in this process while its scope is still open: a file output is
	/// packaged on first use.</summary>
	internal static CompileOutcome From(ScriptCompileRequest request, IScriptCompilationResult result) => new()
	{
		Graph = request.Output == ScriptCompilationOutput.InMemory ? result.CompiledGraph : null,
		Artifact = request.Output == ScriptCompilationOutput.InMemory ? null : CompiledScriptArtifact.From(result),
		ErrorText = result.ErrorText,
		ErrorStdOut = result.ErrorStdOut,
		WarningText = result.WarningText,
		UnitReuseJson = result.UnitReuseReport?.ToJson(),
	};
}
