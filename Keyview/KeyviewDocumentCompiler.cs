namespace Keyview;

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

			File.WriteAllBytes(outputPath, result.AssemblyBytes);
			if (CompiledScriptDeployment.Copy(() => result.SupportFiles, sourceDirectory) is { } deploymentError)
			{
				error = deploymentError;
				return false;
			}

			return true;
		}
		catch (Exception ex)
		{
			error = ex.ToString();
			return false;
		}
	}
}
