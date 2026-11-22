using Keysharp.Builtins;
using Keysharp.Components.Scripting;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	/// <summary>
	/// Compiles the module a run-time import names into the running application, as <see cref="ScriptCompileRequest.Import"/>
	/// describes. An application known only by its request is compiled again, reusing what the compiler kept; the runtime
	/// rejects a graph whose instances differ from what it loaded.
	/// </summary>
	internal (byte[] Bytes, string Text, ScriptCompilationResult Compilation) CompileImport(ScriptCompileRequest request, string exeDir)
	{
		var import = request.Import;
		var host = import.Host;
		if (host == null)
		{
			var application = import.Application ?? throw new ArgumentException("An import names its application's graph or request.", nameof(request));
			var fromFile = application.ScriptPath != null;
			var (_, text, rebuilt) = CompileCodeToByteArray(fromFile ? application.ScriptPath : application.SourceText, application.CompilationName, exeDir,
				defines: application.Defines, allowPackageRestore: request.AllowPackageRestore, includeDirOverride: application.IncludeDirectory,
				sourceIsFile: fromFile, codePage: application.CodePage, includeFile: application.IncludeFile, reuseUnchanged: request.ReuseUnchangedUnits,
				emitArtifact: false);
			if ((host = rebuilt?.CompiledGraph) == null)
				return (null, "Module.Import could not compile the running script again.\n" + (rebuilt is { Errors.HasErrors: true } ? ErrorText(rebuilt) : text),
					rebuilt ?? new ScriptCompilationResult());
		}

		var compilation = new ScriptCompilationResult();
		// Parsing reads accessors for #Include paths, which need a thread context but not a pseudo-thread slot.
		Script.TheScript.Threads.EnsureCurrentThreadVariables();
		try
		{
			// What an import reports about itself names no file: none of the application's is at fault.
			Lower(compilation, import.ScriptPath ?? "*", request.IncludeDirectory, request.AllowPackageRestore, reuseSource: false, lowerAll: true,
				lowerer => lowerer.BuildImport(host, import.Ahk, import.ModuleName, import.Importer, import.ScriptPath, request.IncludeDirectory, request.Defines),
				errorFile: "*");
		}
		catch (ParseException error)
		{
			_ = error.Line.TryCoerceInt(out var line);
			_ = compilation.Errors.Add(new CompilerError(error.File, line, error.Column, "0", error.Message));
		}
		if (compilation.Errors.HasErrors || compilation.ModuleClasses == null)
			return (null, ErrorText(compilation), compilation);
		return BuildLowered(compilation, null, exeDir, false, request.Defines, null, null, request.ReuseUnchangedUnits,
			emitArtifact: false, request.ReportUnitReuse, null, writesArtifact: false, lowered: null);
	}

	// An import's errors are raised to the script as one message, without the headings a compile report has.
	private string ErrorText(ScriptCompilationResult compilation) => string.Join(Environment.NewLine,
		compilation.Errors.Cast<CompilerError>().Where(error => !error.IsWarning).Select(error => Describe(error)));
}
