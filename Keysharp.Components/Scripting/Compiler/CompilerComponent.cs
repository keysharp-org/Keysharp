using Keysharp.Internals.Scripting;
using Keysharp.Compilation;

namespace Keysharp.Components.Scripting.Compiler;

public sealed class CompilerComponent : IScriptCompiler
{
	private readonly ProjectCompilationCache projectCache = new();
	private readonly Lock compileGate = new();
	public string Id => ScriptingComponentIds.Compiler;
	public ScriptingCapability Capabilities => ScriptingCapability.Compilation;

	public IScriptCompilationResult Compile(ScriptCompileRequest request)
	{
		lock (compileGate) return CompileCore(request);
	}

	void IScriptCompiler.ReleaseCaches()
	{
		lock (compileGate) projectCache.Clear();
	}

	private IScriptCompilationResult CompileCore(ScriptCompileRequest request)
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
			var (importBytes, importText, imported) = new CompilerHelper { DebugInstrumentation = request.DebugInstrumentation, RefreshesStore = request.RefreshStore }.CompileImport(request, importDirectory);
			return new CompilationResult(request.Output, importDirectory, importBytes, importText, imported);
		}
		if (hasText == hasPath)
			throw new ArgumentException("Specify exactly one of SourceText or ScriptPath.", nameof(request));
		var additionalComponents = NormalizeComponentIds(request.AdditionalComponents, nameof(request.AdditionalComponents));
		var excludedComponents = NormalizeComponentIds(request.ExcludedComponents, nameof(request.ExcludedComponents));
		if (additionalComponents.Intersect(excludedComponents, StringComparer.OrdinalIgnoreCase).Any())
			throw new ArgumentException("A scripting component cannot be both included and excluded.", nameof(request));

		using var context = CompilationContext.CreateIfNeeded();
		var helper = new CompilerHelper { DebugInstrumentation = request.DebugInstrumentation, RefreshesStore = request.RefreshStore, ProjectCache = projectCache };
		var runtimeDirectory = string.IsNullOrWhiteSpace(request.RuntimeDirectory)
			? AppContext.BaseDirectory
			: request.RuntimeDirectory;
		var project = request.Output == ScriptCompilationOutput.CSharpProject;
		// A project's C# is the export, and emitting its unit checks that it compiles.
		var (bytes, text, compilation) = helper.CompileCodeToByteArray(
			hasPath ? request.ScriptPath : request.SourceText, request.CompilationName, runtimeDirectory,
			request.EmitGeneratedCode, request.Output, request.Defines, request.AllowPackageRestore,
			additionalComponents, request.IncludeDirectory, excludedComponents, hasPath, request.OutputDirectory, request.CodePage, request.IncludeFile,
			reportUnitReuse: request.ReportUnitReuse && !project);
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
				(bytes, text) = (null, "Transpiling to a C# project failed. " + error.Message);
			}
		}
		return new CompilationResult(request.Output, runtimeDirectory, bytes, text, compilation, projectFiles);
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
		private readonly ScriptCompilationOutput output;
		private readonly string runtimeDirectory;
		private readonly ScriptCompilationResult compilation;
		private string compiledCode;
		private ScriptSupportFile[] supportFiles;
		private readonly bool success;

		internal CompilationResult(ScriptCompilationOutput output, string runtimeDirectory, byte[] bytes, string text,
			ScriptCompilationResult compilation, ScriptProjectFile[] projectFiles = null)
		{
			this.output = output;
			this.runtimeDirectory = runtimeDirectory;
			this.compilation = compilation;
			ProjectFiles = projectFiles ?? [];
			success = bytes != null;
			ErrorText = bytes == null ? text : null;
			ErrorStdOut = compilation?.ErrorStdOut == true;
			// The public result no longer needs binding state or whole-program source maps.
			if (compilation != null)
			{
				compilation.Links = null;
				compilation.LoweringInputs = null;
				compilation.UnitPlan = null;
				compilation.ModuleClasses = null;
				compilation.ReferenceSnapshot = null;
				compilation.ResourceSnapshot = null;
				compilation.ProjectSnapshot = null;
				compilation.DescribeModules = null;
				compilation.SourceMetadata = null;
				compilation.SourceFileModules = null;
				compilation.ScopeSites = null;
				compilation.ScopeAliases = null;
				compilation.WarningScopes = null;
				compilation.InlineWarnings = null;
				compilation.ApplicationAttributes = [];
				compilation.InlineDefines = [];
				compilation.ScriptPath = null;
				compilation.ProjectSettings = null;
				if (!compilation.PrintsCode) compilation.UnitCode = null;
			}
		}

		public bool Success => success;
		public ScriptProjectFile[] ProjectFiles { get; }
		public CompiledUnitGraph CompiledGraph => success ? compilation?.CompiledGraph : null;
		CompiledUnitGraph IScriptCompilationResult.RuntimeGraph => success ? compilation?.RuntimeGraph : null;
		public UnitReuseReport UnitReuseReport => success ? compilation.UnitReuseReport : null;
		public void WriteRuntimeGraph(Stream stream)
		{
			if (!success) throw new InvalidOperationException("Compilation failed.");
			Keysharp.Runtime.CompiledUnitLoader.WriteRuntimeGraph(stream, compilation.RuntimeGraph);
		}
		public byte[] AssemblyBytes => success ? compilation?.ProgramImage : null;
		public string GeneratedCode => compilation?.GeneratedCode;
		public string CompiledCode => Success && compilation.PrintsCode && compilation.UnitCode != null ? compiledCode ??= string.Join(Environment.NewLine,
			compilation.UnitCode.Select(code => code.Header + Environment.NewLine + PrettyPrinter.Print(code.Tree, exact: true))) : null;
		public string ErrorText { get; }
		public string WarningText => compilation?.Warnings;
		public string InlineCode => compilation?.InlineCode;
		public IReadOnlyCollection<string> RequiredComponents => compilation?.RequiredComponents ?? [];
		public bool ErrorStdOut { get; }
		public bool PackageRestoreNeeded => compilation?.PackageRestoreNeeded == true;
		public bool ConsoleApp => compilation?.Manifest?.ConsoleApp ?? false;
		// A project deploys its runtime through its own build.
		public ScriptSupportFile[] SupportFiles => !success || output is ScriptCompilationOutput.InMemory or ScriptCompilationOutput.CSharpProject
			? [] : supportFiles ??= BuildSupportFiles();

		private ScriptSupportFile[] BuildSupportFiles()
		{
			var files = new List<ScriptSupportFile>();
			if (output == ScriptCompilationOutput.Executable)
				files.AddRange(CompilerHelper.RuntimeFiles(CompilerHelper.RuntimeRoot(runtimeDirectory)));

			foreach (var asset in compilation?.Packages?.Assets ?? [])
			{
				if (!File.Exists(asset.Source))
					throw new IOException($"Package asset was not found: {asset.Source}");
				files.Add(new(Path.GetFullPath(asset.Source), asset.Deployed));
			}

			// A .cks uses the launcher's package provider, but needs its own required scripting components.
			var providers = output == ScriptCompilationOutput.Executable
				? CompilerHelper.DeploymentProviders(compilation.RequiredProviders, compilation.RequiredComponents)
				: [];
			files.AddRange(CompilerHelper.RequirementFiles(providers,
				compilation.RequiredComponents));
			return files.ToArray();
		}
	}
}
