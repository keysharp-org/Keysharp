using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;
using Keysharp.Compilation;

namespace Keysharp.Components.Scripting.Compiler;

public sealed class CompilerComponent : IScriptCompiler
{
	public string Id => ScriptingComponentIds.Compiler;
	public ScriptingCapability Capabilities => ScriptingCapability.Compilation;

	public IScriptCompilationResult Compile(ScriptCompileRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);
		var hasText = request.SourceText != null;
		var hasPath = !string.IsNullOrWhiteSpace(request.ScriptPath);
		if (request.Import != null)
		{
			if (hasText || hasPath || string.IsNullOrEmpty(request.Import.ModuleName) || request.Output != ScriptCompilationOutput.InMemory)
				throw new ArgumentException("An import names its module and is compiled in memory.", nameof(request));
			using var importContext = CompilationContext.CreateIfNeeded();
			var importDirectory = string.IsNullOrWhiteSpace(request.RuntimeDirectory) ? AppContext.BaseDirectory : request.RuntimeDirectory;
			var (importBytes, importText, imported) = new CompilerHelper().CompileImport(request, importDirectory);
			return new CompilationResult(request, importDirectory, importBytes, importText, imported);
		}
		if (hasText == hasPath)
			throw new ArgumentException("Specify exactly one of SourceText or ScriptPath.", nameof(request));
		var additionalComponents = NormalizeComponentIds(request.AdditionalComponents, nameof(request.AdditionalComponents));
		var excludedComponents = NormalizeComponentIds(request.ExcludedComponents, nameof(request.ExcludedComponents));
		if (additionalComponents.Intersect(excludedComponents, StringComparer.OrdinalIgnoreCase).Any())
			throw new ArgumentException("A scripting component cannot be both included and excluded.", nameof(request));

		using var context = CompilationContext.CreateIfNeeded();
		var helper = new CompilerHelper();
		var runtimeDirectory = string.IsNullOrWhiteSpace(request.RuntimeDirectory)
			? AppContext.BaseDirectory
			: request.RuntimeDirectory;
		var project = request.Output == ScriptCompilationOutput.CSharpProject;
		// A project's unit is lowered and emitted afresh: its C# is the export, and the emission checks that it compiles.
		var (bytes, text, compilation) = helper.CompileCodeToByteArray(
			hasPath ? request.ScriptPath : request.SourceText, request.CompilationName, runtimeDirectory,
			request.EmitGeneratedCode, request.Output, request.Defines, request.AllowPackageRestore,
			additionalComponents, request.IncludeDirectory, excludedComponents, hasPath, request.OutputDirectory, request.CodePage, request.IncludeFile,
			request.ReuseUnchangedUnits && !project, emitArtifact: false, reportUnitReuse: request.ReportUnitReuse && !project, reuseSource: !project);
		ScriptProjectFile[] projectFiles = null;
		if (project && bytes != null)
		{
			try
			{
				projectFiles = helper.BuildProject(compilation, runtimeDirectory);
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
				or ArgumentException or NotSupportedException)
			{
				(bytes, text) = (null, "Exporting the C# project failed. " + error.Message);
			}
		}
		return new CompilationResult(request, runtimeDirectory, bytes, text, compilation, projectFiles);
	}

	private static IReadOnlyCollection<string> NormalizeComponentIds(IEnumerable<string> values, string parameterName)
	{
		var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var value in values ?? [])
		{
			var id = value?.Trim().ToLowerInvariant();
			if (id is not (ScriptingComponentIds.Parser or ScriptingComponentIds.Compiler))
				throw new ArgumentException($"Unknown first-party scripting component '{value}'.", parameterName);
			_ = normalized.Add(id);
		}
		return normalized.ToArray();
	}

	private sealed class CompilationContext : IDisposable
	{
		private readonly Keysharp.Runtime.Script owned;
		private CompilationContext(Keysharp.Runtime.Script owned) => this.owned = owned;
		internal static CompilationContext CreateIfNeeded() =>
			new(Keysharp.Runtime.Script.TheScript == null ? new Keysharp.Runtime.Script() : null);
		public void Dispose() => owned?.Dispose();
	}

	private sealed class CompilationResult : IScriptCompilationResult
	{
		private readonly ScriptCompileRequest request;
		private readonly string runtimeDirectory;
		private readonly ScriptCompilationResult compilation;
		private string compiledCode;
		private byte[] assemblyBytes;
		private ScriptSupportFile[] supportFiles;
		private readonly bool success;

		internal CompilationResult(ScriptCompileRequest request, string runtimeDirectory, byte[] bytes, string text,
			ScriptCompilationResult compilation, ScriptProjectFile[] projectFiles = null)
		{
			this.request = request;
			this.runtimeDirectory = runtimeDirectory;
			this.compilation = compilation;
			ProjectFiles = projectFiles ?? [];
			success = bytes != null;
			ErrorText = bytes == null ? text : null;
			ErrorStdOut = compilation?.ErrorStdOut == true;
		}

		public bool Success => success;
		public ScriptProjectFile[] ProjectFiles { get; }
		public CompiledUnitGraph CompiledGraph => compilation?.CompiledGraph;
		public UnitReuseReport UnitReuseReport => success ? compilation.UnitReuseReport : null;
		public void WriteRuntimeGraph(Stream stream)
		{
			if (!success) throw new InvalidOperationException("Compilation failed.");
			// An import's graph describes the application to its next import, which binds by the interfaces it keeps.
			if (request.Import != null) CompiledUnitFormat.Write(stream, compilation.CompiledGraph);
			else Keysharp.Runtime.CompiledUnitLoader.WriteRuntimeGraph(stream, compilation.CompiledGraph);
		}
		public byte[] AssemblyBytes => !success ? null : assemblyBytes ??= new CompilerHelper().BuildArtifact(compilation,
			compilation.Manifest?.Name ?? request.CompilationName ?? "*", runtimeDirectory, request.Output != ScriptCompilationOutput.InMemory);
		public string GeneratedCode => compilation?.GeneratedCode;
		public string CompiledCode => Success && compilation.UnitTrees != null ? compiledCode ??= string.Join(Environment.NewLine,
			compilation.UnitTrees.Select((tree, index) => tree == null ? null
				: compilation.UnitCodeHeaders[index] + Environment.NewLine + PrettyPrinter.Print(tree.Value, exact: true))
			.Where(code => code != null)) : null;
		public string ErrorText { get; }
		public string WarningText => compilation?.Warnings;
		public string InlineCode => compilation?.InlineCode;
		public IReadOnlyCollection<string> RequiredComponents => compilation?.RequiredComponents ?? [];
		public bool ErrorStdOut { get; }
		public bool PackageRestoreNeeded => compilation?.PackageRestoreNeeded == true;
		public bool ConsoleApp => compilation?.Manifest?.ConsoleApp ?? false;
		// A project deploys its runtime through its own build.
		public ScriptSupportFile[] SupportFiles => !success || request.Output is ScriptCompilationOutput.InMemory or ScriptCompilationOutput.CSharpProject
			? [] : supportFiles ??= BuildSupportFiles();

		private ScriptSupportFile[] BuildSupportFiles()
		{
			var files = new List<ScriptSupportFile>();
			if (request.Output == ScriptCompilationOutput.Executable)
				files.AddRange(CompilerHelper.RuntimeFiles(CompilerHelper.RuntimeRoot(runtimeDirectory)));

			foreach (var asset in compilation?.Packages?.Assets ?? [])
			{
				if (!File.Exists(asset.Source))
					throw new IOException($"Package asset was not found: {asset.Source}");
				files.Add(new(Path.GetFullPath(asset.Source), asset.Deployed));
			}

			// A .cks uses the launcher's package provider, but needs its own required scripting components.
			files.AddRange(CompilerHelper.RequirementFiles(request.Output == ScriptCompilationOutput.Executable ? compilation.RequiredProviders : [],
				compilation.RequiredComponents));
			return files.ToArray();
		}
	}
}
