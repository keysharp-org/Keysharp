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
		if (hasText == hasPath)
			throw new ArgumentException("Specify exactly one of SourceText or ScriptPath.", nameof(request));
		var additionalComponents = NormalizeComponentIds(request.AdditionalComponents, nameof(request.AdditionalComponents));
		var excludedComponents = NormalizeComponentIds(request.ExcludedComponents, nameof(request.ExcludedComponents));
		if (additionalComponents.Intersect(excludedComponents, StringComparer.OrdinalIgnoreCase).Any())
			throw new ArgumentException("A scripting component cannot be both included and excluded.", nameof(request));

		using var context = CompilationContext.CreateIfNeeded();
		var helper = new CompilerHelper { DebugInstrumentation = request.DebugInstrumentation };
		var runtimeDirectory = string.IsNullOrWhiteSpace(request.RuntimeDirectory)
			? AppContext.BaseDirectory
			: request.RuntimeDirectory;
		var (bytes, text, compilation) = helper.CompileCodeToByteArray(
			hasPath ? request.ScriptPath : request.SourceText, request.CompilationName, runtimeDirectory,
			request.EmitGeneratedCode, request.Output, request.Defines, request.AllowPackageRestore,
			additionalComponents, request.IncludeDirectory, excludedComponents, hasPath, request.OutputDirectory, request.CodePage, request.IncludeFile, request.Import);
		return new CompilationResult(request, runtimeDirectory, bytes, text, compilation);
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

	public string DeploySupportFiles(IScriptCompilationResult result, string destinationDirectory)
	{
		if (result is not CompilationResult compilationResult)
			throw new ArgumentException("The compilation result was not created by this compiler.", nameof(result));
		return compilationResult.DeploySupportFiles(destinationDirectory);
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

		internal CompilationResult(ScriptCompileRequest request, string runtimeDirectory, byte[] bytes, string text,
			ScriptCompilationResult compilation)
		{
			this.request = request;
			this.runtimeDirectory = runtimeDirectory;
			this.compilation = compilation;
			AssemblyBytes = bytes;
			ErrorText = bytes == null ? text : null;
			ErrorStdOut = compilation?.ErrorStdOut == true;
		}

		public bool Success => AssemblyBytes != null;
		public byte[] AssemblyBytes { get; }
		public string GeneratedCode => compilation?.GeneratedCode;
		public string CompiledCode => Success ? compiledCode ??= PrettyPrinter.Print(compilation.Unit, exact: true) : null;
		public string ErrorText { get; }
		public string WarningText => compilation?.Warnings;
		public string InlineCode => compilation?.InlineCode;
		public IReadOnlyCollection<string> RequiredComponents => compilation?.RequiredComponents ?? [];
		public bool ErrorStdOut { get; }
		public bool PackageRestoreNeeded => compilation?.PackageRestoreNeeded == true;
		public bool ConsoleApp => compilation?.Manifest?.ConsoleApp ?? false;

		internal string DeploySupportFiles(string destination)
		{
			if (!Success || string.IsNullOrWhiteSpace(destination))
				return null;

			if (request.Output == ScriptCompilationOutput.Executable)
			{
				var runtimeError = CopyRuntime(destination);
				if (runtimeError != null)
					return runtimeError;
			}

			if (compilation?.Packages?.CopyTo(destination) is { } packageError)
				return packageError;


			foreach (var provider in request.Output == ScriptCompilationOutput.Executable
				? compilation.RequiredProviders.Union(compilation.RequiredComponents.Contains(ScriptingComponentIds.Compiler, StringComparer.OrdinalIgnoreCase)
					? ["nuget"] : [], StringComparer.OrdinalIgnoreCase)
				: [])
			{
				if (!PackageProviderRegistry.TryGetPayload(provider, out var payload)) return $"Package provider '{provider}' is missing.";
				if (CopyPayload(destination, payload.Root, payload.Files, PackageProviderRegistry.RelativeDirectory(provider)) is { } failure) return failure;
			}
			foreach (var component in compilation.RequiredComponents)
			{
				if (!ScriptingComponentRegistry.TryGetPayload(component, out var payload)) return $"Scripting component '{component}' is missing.";
				if (CopyPayload(destination, payload.Root, payload.Files, ScriptingComponentRegistry.RelativeDirectory(component)) is { } failure) return failure;
			}
			return null;
		}

		private static string CopyPayload(string destination, string root, IEnumerable<string> files, string relativeRoot)
		{
			try
			{
				foreach (var source in files)
				{
					var target = DeploymentPaths.SafePath(destination, Path.Combine(relativeRoot, Path.GetRelativePath(root, source)));
					Directory.CreateDirectory(Path.GetDirectoryName(target));
					if (!Path.GetFullPath(source).Equals(target, PathComparison)) File.Copy(source, target, true);
				}
				return null;
			}
			catch (Exception error) { return $"Copying deployment payload failed: {error.Message}"; }
		}
		private string CopyRuntime(string destination)
		{
			var sourceRoot = runtimeDirectory;

			var dependencies = CompilerHelper.requiredManagedDependencies.Concat(
				CompilerHelper.requiredNativeDependencies.Select(CompilerHelper.GetRidNativeDependencyPath));

			try
			{
				if (request.Output == ScriptCompilationOutput.Executable)
				{
					// Runtime dependencies include the GUI backend; the compiler's metadata references are a smaller set.
					var manifest = Path.Combine(sourceRoot, "Keysharp.Core.deps.json");
					if (!File.Exists(manifest))
						manifest = Path.Combine(sourceRoot, "Keysharp.deps.json");
					if (File.Exists(manifest))
						dependencies = dependencies.Concat(new CompilerHelper().GetCompiledScriptDependencies(manifest, "Keysharp.Core")
							.Select(path => Path.GetRelativePath(sourceRoot, path))).Distinct(StringComparer.OrdinalIgnoreCase);
				}

				foreach (var dependency in dependencies)
				{
					var source = CompilerHelper.requiredNativeDependencies.Contains(Path.GetFileName(dependency), StringComparer.OrdinalIgnoreCase)
						? CompilerHelper.ResolveAppNativeDependencyPath(sourceRoot, Path.GetFileName(dependency))
						: Path.Combine(sourceRoot, dependency);
					if (!File.Exists(source))
						continue;

					var target = Path.GetFullPath(Path.Combine(destination, dependency));
					if (Path.GetFullPath(source).Equals(target, PathComparison))
						continue;
					_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
					File.Copy(source, target, true);
				}
			}
			catch (Exception exception)
			{
				return $"Copying runtime dependencies to {destination} failed: {exception.Message}";
			}

			return null;
		}

#if WINDOWS
		private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
		private const StringComparison PathComparison = StringComparison.Ordinal;
#endif
	}
}
