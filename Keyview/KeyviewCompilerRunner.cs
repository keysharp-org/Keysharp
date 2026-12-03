namespace Keyview;

/// <summary>A compilation and, when it succeeded, the program <c>Keysharp --assembly *</c> runs: the runtime graph and its
/// request, which spares packaging an artifact the run would only unwrap again.</summary>
internal sealed record KeyviewCompileResult(byte[] Program, string TrimmedCode, Lazy<string> FullCode,
	string Error, TimeSpan Elapsed)
{
	internal bool Success => Program != null;
}

internal static class KeyviewCompilerRunner
{
	internal static IScriptCompiler GetCompiler() =>
		ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var error)
			? compiler
			: throw new InvalidOperationException(error);

	internal static string IncludeDirFor(KeyviewDocumentState document) => document.IsScratch
		? Directory.GetCurrentDirectory() : Path.GetDirectoryName(document.CurrentFilePath);

	internal static Task<KeyviewCompileResult> RunCompile(string inputText, string includeDir, IScriptCompiler compiler) =>
		Task.Run(() =>
		{
			var elapsed = Stopwatch.StartNew();
			try
			{
				// The live view does not restore packages, while running the program is an explicit action whose Module.Import
				// may, as a run from the command line does.
				ScriptCompileRequest Request(bool allowPackageRestore) => new()
				{
					SourceText = inputText,
					CompilationName = "Keyview",
					RuntimeDirectory = Path.GetFullPath(Path.GetDirectoryName(Environment.ProcessPath)),
					IncludeDirectory = includeDir,
					Output = ScriptCompilationOutput.InMemory,
					EmitGeneratedCode = true,
					AllowPackageRestore = allowPackageRestore
				};
				var result = compiler.Compile(Request(false));
				var inline = result.InlineCode is { Length: > 0 } inlineCode
					? Environment.NewLine + Environment.NewLine
					  + "// ---- #CSharp (compiled as a separate file) ----" + Environment.NewLine + Environment.NewLine + inlineCode : "";
				var code = string.Join(Environment.NewLine + Environment.NewLine,
					new[] { result.ErrorText, result.GeneratedCode }.Where(text => text != null)) + inline;
				if (!result.Success)
					return new KeyviewCompileResult(null, code, new Lazy<string>(() => code), result.ErrorText ?? code, elapsed.Elapsed);

				return new KeyviewCompileResult(Runner.ChildProgram(result.WriteRuntimeGraph, Request(true)), code,
					new Lazy<string>(() => result.CompiledCode is { } compiled ? compiled + inline : code), null, elapsed.Elapsed);
			}
			catch (Exception ex)
			{
				var error = ex.ToString();
				return new KeyviewCompileResult(null, error, new Lazy<string>(() => error), error, elapsed.Elapsed);
			}
		});
}

internal delegate bool KeyviewDocumentBuild(string sourcePath, IScriptCompiler compiler, out string outputPath, out string error);

internal static class KeyviewDocumentCompiler
{
	internal static bool TryCompile(string sourcePath, IScriptCompiler compiler, out string outputPath, out string error) =>
		TryBuild(sourcePath, compiler, false, out outputPath, out error);

	internal static bool TryExportProject(string sourcePath, IScriptCompiler compiler, out string outputPath, out string error) =>
		TryBuild(sourcePath, compiler, true, out outputPath, out error);

	private static bool TryBuild(string sourcePath, IScriptCompiler compiler, bool exportProject, out string outputPath, out string error)
	{
		var sourceDirectory = Path.GetDirectoryName(sourcePath);
		var nameNoExt = Path.GetFileNameWithoutExtension(sourcePath);
		outputPath = exportProject ? CSharpProjectExport.DefaultDirectory(sourceDirectory, nameNoExt) : Path.ChangeExtension(sourcePath, ".cks");
		error = null;

		try
		{
			// Explicit builds may restore packages; KeyviewCompilerRunner's live validation opts out.
			var request = new ScriptCompileRequest
			{
				ScriptPath = sourcePath,
				CompilationName = nameNoExt,
				RuntimeDirectory = Path.GetFullPath(Path.GetDirectoryName(Environment.ProcessPath)),
				IncludeDirectory = sourceDirectory,
				Output = exportProject ? ScriptCompilationOutput.CSharpProject : ScriptCompilationOutput.Assembly,
			};
			if (exportProject)
			{
				error = CSharpProjectExport.Export(compiler, request, outputPath, out _);
				return error == null;
			}

			var result = compiler.Compile(request);
			if (!result.Success)
			{
				error = result.ErrorText;
				return false;
			}

			if (CompiledScriptDeployment.Verify(() => result.SupportFiles, out var supportFiles) is { } deploymentError)
			{
				error = deploymentError;
				return false;
			}
			var temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllBytes(temporary, result.AssemblyBytes);
				if (CompiledScriptDeployment.Copy(supportFiles, sourceDirectory) is { } copyError)
				{
					error = copyError;
					return false;
				}
				File.Move(temporary, outputPath, overwrite: true);
			}
			finally { File.Delete(temporary); }

			return true;
		}
		catch (Exception ex)
		{
			error = ex.ToString();
			return false;
		}
	}
}
