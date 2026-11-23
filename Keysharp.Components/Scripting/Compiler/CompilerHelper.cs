using Keysharp.Builtins;
using Keysharp.Components.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation
{
	[PublicHiddenFromUser]
	public partial class CompilerHelper
	{
		public static readonly string[] requiredManagedDependencies = new[]
		{
			"Keysharp.Core.dll",
			"Keysharp.Components.Packages.dll",
			"Keysharp.Components.Input.dll",
			"PCRE.NET.dll",
			"BitFaster.Caching.dll",
			"Semver.dll",
			"Microsoft.Extensions.Primitives.dll", // Required by Semver.dll
#if !WINDOWS
			"Eto.dll",
#endif
		};
		public static readonly string[] requiredNativeDependencies = new[]
		{
#if WINDOWS
			"PCRE.NET.Native.dll",
#elif OSX
			"PCRE.NET.Native.dylib",
#else
			"PCRE.NET.Native.so",
#endif
		};

		// Framework metadata is immutable and expensive to remap on every compile.
		private static PortableExecutableReference[] frameworkReferences;
		private static readonly Lock frameworkReferencesLock = new();

		// Keysharp dependency references are keyed by their selected directory.
		private static MetadataReference[] curatedFrameworkRefs;
		private sealed record CuratedDeps(string Dir, MetadataReference[] Refs);
		private static CuratedDeps curatedKsDeps;

		/// <summary>All managed shared-framework references, used only for inline C#.</summary>
		private static PortableExecutableReference[] FrameworkReferences()
		{
			if (frameworkReferences != null)
				return frameworkReferences;

			lock (frameworkReferencesLock)
			{
				if (frameworkReferences != null)
					return frameworkReferences;

				var dirs = new List<string> { Path.GetDirectoryName(typeof(object).GetTypeInfo().Assembly.Location) };
#if WINDOWS
				dirs.Add(Path.GetDirectoryName(typeof(Form).GetTypeInfo().Assembly.Location));
#endif
				var frameworkDirs = new HashSet<string>(dirs.Where(d => !string.IsNullOrWhiteSpace(d)), StringComparer.OrdinalIgnoreCase);
				var list = new List<PortableExecutableReference>();
				var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				// Exclude app-local TPA entries; the curated dependency set supplies them.
				if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa && tpa.Length != 0)
				{
					foreach (var file in tpa.Split(Path.PathSeparator))
						if (frameworkDirs.Contains(Path.GetDirectoryName(file) ?? "") && seen.Add(Path.GetFileName(file)))
							try { list.Add(MetadataReference.CreateFromFile(file)); }
							catch { }
				}

				if (list.Count == 0)
				{
					foreach (var dir in frameworkDirs.Where(Directory.Exists))
					{
						foreach (var file in Directory.EnumerateFiles(dir, "*.dll"))
						{
							if (!seen.Add(Path.GetFileName(file)))
								continue;

							try
							{
								using var fs = File.OpenRead(file);
								using var pe = new System.Reflection.PortableExecutable.PEReader(fs);

								if (!pe.HasMetadata)
									continue;
							}
							catch { continue; }

							try { list.Add(MetadataReference.CreateFromFile(file)); }
							catch { }
						}
					}
				}

				// Reference order enters unit identity and must agree across the compiling and executing hosts.
				return frameworkReferences = [.. list.OrderBy(reference => reference.FilePath, StringComparer.Ordinal)];
			}
		}

		public static string GetRidNativeDependencyPath(string fileName) =>
			Path.Combine("runtimes", RuntimeInformation.RuntimeIdentifier, "native", fileName);

		public static string ResolveAppNativeDependencyPath(string appDir, string fileName)
		{
			var ridNativePath = Path.Combine(appDir, GetRidNativeDependencyPath(fileName));

			if (File.Exists(ridNativePath))
				return ridNativePath;

			var rootPath = Path.Combine(appDir, fileName);
			return File.Exists(rootPath) ? rootPath : ridNativePath;
		}

		// A deps.json asset path is relative to the deps.json, never to the process's working directory.
		private static string ResolveDependencyAssetPath(string depsDir, string assetPath)
		{
			if (Path.IsPathRooted(assetPath) && File.Exists(assetPath))
				return assetPath;

			var relativePath = assetPath.Replace('/', Path.DirectorySeparatorChar);
			var path = Path.Combine(depsDir, relativePath);

			if (File.Exists(path))
				return path;

			return Path.Combine(depsDir, Path.GetFileName(assetPath));
		}

		/// <summary>The runtime and native assets the manifest at <paramref name="depsJson"/> records for this platform, of
		/// <paramref name="rootLibrary"/>'s dependency closure.</summary>
		private static HashSet<string> ReadDependencies(string depsJson, string rootLibrary)
		{
			var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			using var doc = JsonDocument.Parse(File.ReadAllText(depsJson));
			var dir = Path.GetDirectoryName(depsJson);
			// The host's RID fallback. A distribution's own .NET build reports its RID in a form such as ubuntu.24.04-x64,
			// which no package uses, so the portable RIDs follow it.
			var rid = RuntimeInformation.RuntimeIdentifier;
			var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
			var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
			var musl = rid.Contains("musl", StringComparison.Ordinal) || rid.StartsWith("alpine", StringComparison.Ordinal);
			string[] ridFallback = [.. new[] { rid, musl ? $"linux-musl-{arch}" : null, musl ? "linux-musl" : null, $"{os}-{arch}", os }
				.Where(candidate => candidate != null).Distinct(), .. OperatingSystem.IsWindows() ? [] : new[] { $"unix-{arch}", "unix" }, "any"];
			var targets = doc.RootElement.GetProperty("targets");

			foreach (var target in targets.EnumerateObject())
			{
				var included = new HashSet<string>(StringComparer.Ordinal);
				var pending = new Stack<string>(target.Value.EnumerateObject()
					.Where(library => library.Name.StartsWith(rootLibrary + "/", StringComparison.Ordinal)).Select(library => library.Name));
				while (pending.TryPop(out var name))
				{
					if (!included.Add(name) || !target.Value.TryGetProperty(name, out var library)
						|| !library.TryGetProperty("dependencies", out var dependencies))
						continue;
					foreach (var dependency in dependencies.EnumerateObject())
						pending.Push(dependency.Name + "/" + dependency.Value.GetString());
				}

				foreach (var library in target.Value.EnumerateObject())
				{
					var name = library.Name;
					if (!included.Contains(name))
						continue;
					var info = library.Value;
					// A library's assets for the most specific RID of this process that it has any for, as the host selects
					// them: a RID-specific managed asset replaces the portable one, which can be a stub that only throws.
					var specific = info.TryGetProperty("runtimeTargets", out var runtimeTargets)
						? runtimeTargets.EnumerateObject().Select(asset => (Path: asset.Name,
							Rank: asset.Value.TryGetProperty("rid", out var assetRid) ? System.Array.IndexOf(ridFallback, assetRid.GetString()) : -1,
							Type: asset.Value.TryGetProperty("assetType", out var type) ? type.GetString() : "")).Where(asset => asset.Rank >= 0).ToArray()
						: [];
					string[] Specific(string type)
					{
						var rank = specific.Where(asset => asset.Type == type).Select(asset => asset.Rank).DefaultIfEmpty(-1).Min();
						return [.. specific.Where(asset => asset.Type == type && asset.Rank == rank).Select(asset => asset.Path)];
					}
					string[] Portable(string group) => info.TryGetProperty(group, out var assets) ? [.. assets.EnumerateObject().Select(asset => asset.Name)] : [];

					var managed = Specific("runtime");
					foreach (var asset in managed.Length != 0 ? managed : Portable("runtime"))
						// Not the entry assemblies of Keysharp's own applications.
						if (Path.GetFileName(asset).ToUpperInvariant() is not ("KEYSHARP.DLL" or "KEYVIEW.DLL" or "KEYSHARP.OUTPUTTEST.DLL"))
							_ = deps.Add(ResolveDependencyAssetPath(dir, asset));
					// The RID-specific native first, so a flat deployment keeps it over a portable one of the same name.
					foreach (var asset in Specific("native").Concat(Portable("native")))
						_ = deps.Add(ResolveDependencyAssetPath(dir, asset));
				}
			}
			return deps;
		}

		/// <summary>The folder an executable takes its runtime from: the one holding Keysharp.Core, which a macOS bundle keeps
		/// apart from its executable, or else <paramref name="runtimeDirectory"/>.</summary>
		internal static string RuntimeRoot(string runtimeDirectory) =>
			Path.GetFullPath(RuntimeDependencyDirectory(runtimeDirectory) is { Length: > 0 } core ? core : runtimeDirectory);

		/// <summary>The dependency manifest of the runtime in <paramref name="root"/>, or null when it has none.</summary>
		internal static string RuntimeManifest(string root) =>
			new[] { "Keysharp.Core.deps.json", "Keysharp.deps.json" }.Select(name => Path.Combine(root, name)).FirstOrDefault(File.Exists);

		/// <summary>
		/// The runtime files an executable deploys from <paramref name="root"/>, by path relative to it: Keysharp.Core's
		/// dependency closure, which includes the GUI backend the compiler's references leave out.
		/// </summary>
		internal static IEnumerable<ScriptSupportFile> RuntimeFiles(string root)
		{
			var sources = requiredManagedDependencies.Select(dependency => Path.Combine(root, dependency))
				.Concat(requiredNativeDependencies.Select(native => ResolveAppNativeDependencyPath(root, native)));
			// The manifest's own asset paths, which a distribution's .NET, reporting its own RID, would not find by file name.
			if (RuntimeManifest(root) is { } manifest)
				sources = sources.Concat(ReadDependencies(manifest, "Keysharp.Core"));

			foreach (var source in sources.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
				if (File.Exists(source))
					yield return new(source, Path.GetRelativePath(root, source));
		}

		/// <summary>The files of the package providers and scripting components a program loads at run time.</summary>
		internal static IEnumerable<ScriptSupportFile> RequirementFiles(IReadOnlyCollection<string> providers, IReadOnlyCollection<string> components)
		{
			foreach (var name in (providers ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				if (!PackageProviderRegistry.TryGetPayload(name, out var provider))
					throw new InvalidOperationException($"Required package provider '{name}' was not found at '{PackageProviderRegistry.DescriptorRelativePath(name)}'.");

				foreach (var file in PayloadFiles(provider.Root, provider.Files, PackageProviderRegistry.RelativeDirectory(name)))
					yield return file;
			}

			foreach (var name in (components ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				if (!ScriptingComponentRegistry.TryGetPayload(name, out var component, out var failure))
					throw new InvalidOperationException(failure != null
						? $"Required scripting component '{name}' could not be loaded: {failure}."
						: $"Required scripting component '{name}' was not found at '{ScriptingComponentRegistry.DescriptorRelativePath(name)}'.");

				foreach (var file in PayloadFiles(component.Root, component.Files, ScriptingComponentRegistry.RelativeDirectory(component.Id)))
					yield return file;
			}
		}

		// A payload's files, which its registry has already checked are inside its folder, below the folder a compiled
		// script deploys it to.
		private static IEnumerable<ScriptSupportFile> PayloadFiles(string root, IEnumerable<string> files, string directory) =>
			files.Select(source => new ScriptSupportFile(Path.GetFullPath(source), $"{directory}/{Path.GetRelativePath(root, source).Replace('\\', '/')}"));

		public CompilerHelper()
		{
		}

		public static string GenerateRuntimeConfig()
		{
			using (var stream = new MemoryStream())
			{
				using (var writer = new Utf8JsonWriter(
					stream,
				new JsonWriterOptions() { Indented = true }
			))
				{
					writer.WriteStartObject();
					writer.WriteStartObject("runtimeOptions");
					writer.WriteStartObject("framework");
					writer.WriteString("name", "Microsoft.WindowsDesktop.App");
					writer.WriteString(
						"version",
						RuntimeInformation.FrameworkDescription.Replace(".NET ", "")
					);
					writer.WriteEndObject();
					writer.WriteEndObject();
					writer.WriteEndObject();
				}
				return Encoding.UTF8.GetString(stream.ToArray());
			}
		}

		public static (string, string) GetCompilerErrors(CompilerErrorCollection results, string filename = "")
		{
			var sbe = new StringBuilder();
			var sbw = new StringBuilder();

			if (results.HasErrors)
			{
				_ = sbe.AppendLine("The following errors occurred:");
			}

			// Headed in every configuration, not just DEBUG: #Warning is a user-authored message that a release build
			// must still label, otherwise its text is printed with nothing saying it is a warning.
			if (results.HasWarnings)
			{
				_ = sbw.AppendLine("The following warnings occurred:");
			}

			foreach (CompilerError error in results)
				_ = (error.IsWarning ? sbw : sbe).AppendLine("\n" + Describe(error, filename));

			return (sbe.ToString(), sbw.ToString());
		}

		/// <summary>An error or warning as one line, after its file name and position when it has them.</summary>
		private static string Describe(CompilerError error, string filename = "")
		{
			var file = Path.GetFileName(string.IsNullOrEmpty(error.FileName) ? filename : error.FileName);
			var lineinfo = file is "" or "*" ? "" : file;
			if (error.Line != 0 || error.Column != 0)
				lineinfo += (lineinfo != "" ? " " : "") + $"{error.Line}:{error.Column}";
			return (lineinfo != "" ? lineinfo + ": " : "") + error.ErrorText;
		}

		/// <summary>Formats a diagnostic with its source file and position.</summary>
		private static string FormatDiagnostic(Diagnostic diag, string fallbackFile)
		{
			var span = diag.Location.GetMappedLineSpan();
			var file = !string.IsNullOrEmpty(span.Path)
					   ? Path.GetFileName(span.Path)
					   : Path.GetFileName(fallbackFile);
			var pos = span.StartLinePosition;
			return $"{file}({pos.Line + 1},{pos.Character + 1}): {diag.GetMessage()}";
		}

		public static string HandleCompilerErrors(ImmutableArray<Diagnostic> diagnostics, string filename, string desc, string message = "")
		{
			var sbe = new StringBuilder();
			var sbw = new StringBuilder();

			foreach (var diag in diagnostics)
			{
				var str = FormatDiagnostic(diag, filename);

				if (diag.Severity == DiagnosticSeverity.Warning)
					_ = sbw.AppendLine($"\t{str}");

				if (diag.Severity == DiagnosticSeverity.Error)
					_ = sbe.AppendLine($"\t{str}");
			}

			// Stays DEBUG-only, unlike the same header in GetCompilerErrors: these are Roslyn's warnings about the C#
			// WE generate, which a script author can neither cause nor fix, so a release build does not label them.
#if DEBUG

			if (sbw.Length != 0)
			{
				_ = sbw.Insert(0, "The following warnings occurred:\n");
			}

#endif

			if (sbe.Length != 0)
			{
				_ = sbe.Insert(0, "The following errors occurred:\n");
				return $"{desc} failed.\n\n{sbe}\n{sbw}" + (message != "" ? "\n" + message : "");//Needed to break this up so the AStyle formatter doesn't misformat it.
			}

			return "";
		}


		/// <summary>Resolves packages into a build-time manifest.</summary>
		private static PackageManifest ResolvePackages(IReadOnlyList<Keysharp.Internals.Os.PackageResolver.PackageRef> packages,
													   CompilerErrorCollection errors, string scriptPath, bool allowRestore)
		{
			if (packages == null || packages.Count == 0)
				return null;

			var set = packages.ToList();
			// Even all-missing optional packages need an empty manifest because the script calls LoadPackages().
			var manifest = new PackageManifest();

			// Optional (`*i`) packages must not fail the build, and resolution is whole-graph, so one unavailable
			// optional package would take the required ones down with it. Same two-attempt shape the loader uses.
			var settingsDirectory = !string.IsNullOrWhiteSpace(scriptPath) ? Path.GetDirectoryName(Path.GetFullPath(scriptPath)) : Environment.CurrentDirectory;

			if (!Keysharp.Internals.Os.PackageResolver.TryResolve(set, allowRestore, "#Package", out var resolved, out var failure, settingsDirectory))
			{
				var required = set.Where(p => !p.Optional).ToList();

				if (required.Count == set.Count
					|| (required.Count != 0 && !Keysharp.Internals.Os.PackageResolver.TryResolve(required, allowRestore, "#Package", out resolved, out _, settingsDirectory)))
				{
					_ = errors.Add(new CompilerError(scriptPath ?? "", 0, 0, "", failure));
					return null;
				}

				// Optional absence is non-fatal, not silent.
				_ = errors.Add(new CompilerError(scriptPath ?? "", 0, 0, "",
												 "#Package: optional package(s) not available, continuing without: "
												 + string.Join(", ", packages.Where(p => p.Optional).Select(p => p.Id))) { IsWarning = true });

				if (required.Count == 0)
					return manifest;   // every package was optional and none resolved: an empty manifest, and the script runs

				set = required;
			}

			var byId = new Dictionary<(string Provider, string Id), Keysharp.Internals.Os.PackageResolver.ResolvedPackage>();

			foreach (var r in resolved)
				byId[(r.Provider.ToLowerInvariant(), r.Id.ToLowerInvariant())] = r;

			try
			{
				foreach (var p in set)
					if (byId.TryGetValue((p.Provider.ToLowerInvariant(), p.Id.ToLowerInvariant()), out var hit))
						manifest.Add(hit, p.Version, p.Optional, true);

				// The whole closure is deployed too, but only script-named packages are loaded eagerly.
				var named = new HashSet<string>(manifest.Packages.Select(e => e.Provider + "\0" + e.Id), StringComparer.OrdinalIgnoreCase);

				foreach (var r in resolved)
					if (named.Add(r.Provider + "\0" + r.Id))
						manifest.Add(r, r.Version, true, false);
			}
			catch (Exception e)
			{
				_ = errors.Add(new CompilerError(scriptPath ?? "", 0, 0, "", $"#Package: could not read a resolved asset: {e.Message}"));
				return null;
			}

			// Report the build-time pins; runtime only reads the manifest.
			Keysharp.Internals.Os.PackageResolver.ReportResolved(set, resolved, "#Package");
			return manifest;
		}

		/// <summary>Builds one inline tree per script module, each with the symbols its C# names. Its path names the generated
		/// C# that a diagnostic's position is in, and <see cref="InlineFileNames"/> maps it to the name of its module's file,
		/// which [CallerFilePath] gives (D12).</summary>
		private static IReadOnlyList<SyntaxTree> BuildInlineTrees(ScriptCompilationResult compilation, CSharpParseOptions parseOptions)
		{
			if (compilation.InlineSources.Count == 0)
				return [];

			return [.. compilation.InlineSources.Select(source => SyntaxFactory.SyntaxTree(source.Unit,
				parseOptions.WithPreprocessorSymbols(source.Symbols), path: source.TreePath))];
		}

		/// <summary>
		/// Gives [CallerFilePath] in a unit's inline trees the name of each one's module file (D12), while a diagnostic keeps
		/// the tree's own path, as its position is a line of the generated C#. A script's compilation resolves no other path.
		/// </summary>
		private sealed class InlineFileNames(IReadOnlyDictionary<string, string> byTreePath) : SourceReferenceResolver
		{
			internal string Of(string treePath) => byTreePath.GetValueOrDefault(treePath, treePath);
			public override string NormalizePath(string path, string baseFilePath) => Of(path);
			public override string ResolveReference(string path, string baseFilePath) => null;
			public override Stream OpenRead(string resolvedPath) => throw new NotSupportedException();
			public override bool Equals(object other) => ReferenceEquals(this, other);
			public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
		}


		private static string RuntimeDependencyDirectory(string currentDir)
		{
			var ksCoreDir = Path.GetDirectoryName(Keysharp.Builtins.Ks.A_KsCorePath);

#if OSX
			// In macOS .app bundles, A_KsCorePath may not resolve to the runtime folder.
			// Probe common bundle/runtime paths for managed dependency files.
			if (string.IsNullOrWhiteSpace(ksCoreDir) || !Directory.Exists(ksCoreDir))
			{
				var entryDir = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location);
				var baseDir = AppContext.BaseDirectory;
				var candidateDirs = new[]
				{
					baseDir,
					entryDir,
					currentDir,
					baseDir != null ? Path.Combine(baseDir, "..", "Resources") : null,
					baseDir != null ? Path.Combine(baseDir, "..", "..", "Resources") : null
				}
				.Where(d => !string.IsNullOrWhiteSpace(d))
				.Select(d => Path.GetFullPath(d))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray();

				ksCoreDir = candidateDirs.FirstOrDefault(dir =>
					requiredManagedDependencies.All(dep => File.Exists(Path.Combine(dir, dep))));
			}
#endif
			return ksCoreDir;
		}

		internal static IReadOnlyList<MetadataReference> CompilationReferences(string currentDir, bool hasInlineTrees, PackageManifest packages = null)
		{
			var coreDir = Path.GetDirectoryName(typeof(object).GetTypeInfo().Assembly.Location);
#if WINDOWS
			var desktopDir = Path.GetDirectoryName(typeof(Form).GetTypeInfo().Assembly.Location);
#endif
			var ksCoreDir = RuntimeDependencyDirectory(currentDir);
			// Keep the common path small; broad framework references are added only for inline C#.
			var curated = curatedFrameworkRefs ??=
			[
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Collections.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Data.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.IO.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Linq.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Reflection.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Runtime.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Private.CoreLib.dll")),
#if WINDOWS
				MetadataReference.CreateFromFile(Path.Combine(desktopDir, "System.Drawing.Common.dll")),
				MetadataReference.CreateFromFile(Path.Combine(desktopDir, "System.Windows.Forms.dll")),
#endif
			];
			var references = new List<MetadataReference>(curated);

			// Do not load metadata from all dependencies, but just a select few. We need the metadata
			// for only those dependencies which types an user script can have contact with. Loading
			// metadata for unnecessary deps like Microsoft.CodeAnalysis leads to slowdowns because of huge file sizes.
			// ksCoreDir is the build output folder under a debugger, and the install folder in an installation.
			if (string.IsNullOrWhiteSpace(ksCoreDir) || !requiredManagedDependencies.All(dep => File.Exists(Path.Combine(ksCoreDir, dep))))
				throw new InvalidOperationException($"The Keysharp runtime assemblies a script is compiled against were not found in '{ksCoreDir}'.");

			var deps = curatedKsDeps;

			if (deps == null || !string.Equals(deps.Dir, ksCoreDir, StringComparison.OrdinalIgnoreCase))
				curatedKsDeps = deps = new(ksCoreDir, [.. requiredManagedDependencies.Select(dep =>
					(MetadataReference)MetadataReference.CreateFromFile(Path.Combine(ksCoreDir, dep)))]);

			references.AddRange(deps.Refs);

			// Lazily share one file-name dedup set across package and framework additions.
			HashSet<string> have = null;
			HashSet<string> ByFileName() => have ??= new HashSet<string>(references.OfType<PortableExecutableReference>()
				.Select(r => Path.GetFileName(r.FilePath ?? "")), StringComparer.OrdinalIgnoreCase);

			// Inline C# can name package types. Add pinned package assets before same-named framework assemblies.
			if (packages != null && hasInlineTrees)
			{
				foreach (var path in packages.Packages.SelectMany(p => p.Compile.Count != 0 ? p.Compile : p.Managed).Select(a => a.Source))
					if (ByFileName().Add(Path.GetFileName(path)))
						try { references.Add(MetadataReference.CreateFromFile(path)); }
						catch { }   // an unreadable asset is the resolver's problem to report, not a reason to fail here
			}

			// Dynamic-only scripts retain the curated reference set and its compile time.
			if (hasInlineTrees)
				foreach (var r in FrameworkReferences())
					if (ByFileName().Add(Path.GetFileName(r.FilePath ?? "")))
						references.Add(r);

			return references;
		}

		/// <summary>
		/// Emits a program's own unit with the managed resources it carries and, on Windows, its Win32 resources: the
		/// manifest, the version information built from its assembly attributes, and the #App icon or Keysharp's. A .cks or
		/// .dll gets no default icon: it would be most of a small file, and its windows and tray show Keysharp.exe's.
		/// </summary>
		private static EmitResult EmitProgram(CSharpCompilation compilation, Stream stream, IReadOnlyDictionary<string, byte[]> resources,
			Keysharp.Internals.Scripting.AppManifest appManifest, bool omitDefaultIcon)
		{
			var descriptions = resources.OrderBy(resource => resource.Key, StringComparer.Ordinal)
				.Select(resource => new ResourceDescription(resource.Key, () => new MemoryStream(resource.Value, writable: false), true)).ToArray();
#if WINDOWS
			using var manifestStream = new MemoryStream(Encoding.UTF8.GetBytes(Win32ManifestText));
			// The #App icon becomes the assembly's Win32 icon; CreateAppHost's resource copy then puts it on the compiled exe.
			using var icon = appManifest?.IconSourcePath != null && resources.TryGetValue(Keysharp.Internals.Scripting.AppManifest.IconResourceName, out var appIcon)
				? new MemoryStream(appIcon, writable: false)
				: omitDefaultIcon ? null : Assembly.GetEntryAssembly().GetManifestResourceStream("Keysharp.Keysharp.ico");
			// The first argument must be true to embed version and assembly information.
			using var win32 = compilation.CreateDefaultWin32Resources(true, false, manifestStream, icon);
			return compilation.Emit(stream, win32Resources: win32, manifestResources: descriptions);
#else
			return compilation.Emit(stream, manifestResources: descriptions);
#endif
		}

#if WINDOWS
		// Apparently there isn't a good way to read app.manifest contents from the running process,
		// so instead we recreate it here.
		// Any change in the manifest should be reflected here and in Keysharp app.manifest file.
		internal const string Win32ManifestText =
				@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
				<assembly xmlns=""urn:schemas-microsoft-com:asm.v1"" manifestVersion=""1.0"">
				    <trustInfo xmlns=""urn:schemas-microsoft-com:asm.v2"">
				        <security>
				            <requestedPrivileges xmlns=""urn:schemas-microsoft-com:asm.v3"">
				                <requestedExecutionLevel level=""asInvoker"" uiAccess=""false"" />
				            </requestedPrivileges>
				        </security>
				    </trustInfo>
				    <asmv3:application xmlns:asmv3=""urn:schemas-microsoft-com:asm.v3"">
				        <asmv3:windowsSettings xmlns=""http://schemas.microsoft.com/SMI/2005/WindowsSettings"">
				            <!-- Extra info: https://learn.microsoft.com/en-us/windows/win32/sbscs/application-manifests -->
				            <dpiAware>true/pm</dpiAware>
				            <dpiAwareness xmlns=""http://schemas.microsoft.com/SMI/2016/WindowsSettings"">PerMonitorV2,PerMonitor</dpiAwareness>
				            <disableWindowFiltering xmlns=""http://schemas.microsoft.com/SMI/2011/WindowsSettings"">true</disableWindowFiltering>
				            <longPathAware xmlns=""http://schemas.microsoft.com/SMI/2016/WindowsSettings"">true</longPathAware>
				        </asmv3:windowsSettings>
				    </asmv3:application>
					<compatibility xmlns=""urn:schemas-microsoft-com:compatibility.v1"">
						<application>
					        <!-- Earliest XAML Islands build (Win10 1903) -->
						    <maxversiontested Id=""10.0.18362.0""/>
						    <!-- Newer target for wider support range (Win11 23H2) -->
						    <maxversiontested Id=""10.0.22631.0""/>
						    <supportedOS Id=""{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}""/>
						</application>
					</compatibility>
				</assembly>";
#endif

		public ScriptCompilationResult CreateCompilationUnitFromFile(string fileName, string name = null, ScriptCompilationOutput output = ScriptCompilationOutput.InMemory, string includeDirOverride = null, IEnumerable<string> defines = null, bool allowPackageRestore = true, bool? sourceIsFile = null, string outputDirectory = null, int codePage = 0, string includeFile = null) =>
			CreateCompilationUnit(fileName, name, output, includeDirOverride, defines, allowPackageRestore, sourceIsFile, outputDirectory, codePage, includeFile);

		private ScriptCompilationResult CreateCompilationUnit(string fileName, string name, ScriptCompilationOutput output, string includeDirOverride, IEnumerable<string> defines, bool allowPackageRestore, bool? sourceIsFile, string outputDirectory, int codePage, string includeFile)
		{
			var compilation = new ScriptCompilationResult { ExportsProject = output == ScriptCompilationOutput.CSharpProject, OmitsDefaultIcon = output == ScriptCompilationOutput.Assembly };
			var errors = compilation.Errors;
			var isFile = sourceIsFile ?? (fileName.IsNamedPipe() || File.Exists(fileName));
			var scriptPath = isFile ? Path.GetFullPath(fileName) : "*";
			var startupName = isFile ? null : name;

			if (isFile)
				compilation.ScriptPath = scriptPath;

			// Parsing reads accessors for #Include paths, which need a thread context but not a pseudo-thread slot.
			// The compiled script's identity reaches the parser and lowerer as arguments: TheScript is the running
			// script (or a daemon's parse context), which Ks.CompileScript must not rename.
			Script.TheScript.Threads.EnsureCurrentThreadVariables();

			try
			{
				// A leading BOM is not program text: File.ReadAllText strips one, but in-memory source (stdin, or a
				// host handing over decoded text) keeps it, where it lexes as an identifier and eats line 1's directive.
				var source = isFile ? File.ReadAllText(fileName, codePage == 0 ? Encoding.Default : Encoding.GetEncoding(codePage))
							 : fileName.Length > 0 && fileName[0] == '\uFEFF' ? fileName[1..] : fileName;
				// Editors can supply an include base for in-memory source; otherwise it is the working directory,
				// which is what A_ScriptDir reports for such a script. Leaving it null instead disabled #Include
				// silently, since the lowerer treats a surviving #Include as a directive handled elsewhere.
				var includeDir = isFile ? Path.GetDirectoryName(scriptPath) : (includeDirOverride ?? Directory.GetCurrentDirectory());
				var buildName = name ?? (isFile ? Path.GetFileNameWithoutExtension(scriptPath) : "*");

				var mainScriptPath = isFile ? scriptPath : null;
				var (prog, parseDiags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source, includeDir, mainScriptPath, defines, mainScriptPath, includeFile);

				if (parseDiags.Count > 0)
				{
					compilation.ErrorStdOut = prog.ErrorStdOut;
					foreach (var d in parseDiags)
						_ = errors.Add(ToCompilerError(d, scriptPath));
				}
				else
				{
					Lower(compilation, scriptPath, includeDir, allowPackageRestore,
						lowerer => lowerer.Build(prog, buildName, scriptPath, startupName, includeDir, source, output, defines, outputDirectory));
				}
			}
			catch (ParseException e)
			{
				_ = e.Line.TryCoerceInt(out var line);
				_ = errors.Add(new CompilerError(e.File, line, e.Column, "0", e.Message));
			}
			catch (Exception e)
			{
				_ = errors.Add(new CompilerError { ErrorText = e.Message + "\n\nStack trace:\n" + e.StackTrace.ToString() });
			}

			return compilation;
		}

		/// <summary>
		/// Lowers a request with a new lowerer and takes what the lowering produced into <paramref name="compilation"/>. A
		/// diagnostic that names no file is reported against <paramref name="errorFile"/>, or else <paramref name="scriptPath"/>.
		/// </summary>
		private static void Lower(ScriptCompilationResult compilation, string scriptPath, string includeDir, bool allowPackageRestore,
			Func<Syntax.Lowerer, IReadOnlyDictionary<string, ClassDeclarationSyntax>> build, string errorFile = null)
		{
			var errors = compilation.Errors;
			errorFile ??= scriptPath;
			var packagesPrepared = false;
			var lowerer = new Syntax.Lowerer
			{
				InlineReferenceProvider = packages =>
				{
					packagesPrepared = true;
					compilation.Packages = ResolvePackages(packages, errors, scriptPath, allowPackageRestore);
					compilation.PackageRestoreNeeded = !allowPackageRestore && compilation.Packages == null && packages.Count > 0;
					return errors.HasErrors ? null : CompilationReferences(includeDir, true, compilation.Packages);
				},
			};
			compilation.ModuleClasses = build(lowerer);
			compilation.SourceMetadata = lowerer.SourceMetadata;
			compilation.ScopeSites = lowerer.ScopeSites;
			compilation.ScopeAliases = lowerer.ScopeAliases;
			compilation.LoweringInputs = lowerer.LoweringInputs;
			compilation.WarningScopes = lowerer.WarningScopes;
			compilation.UnitPlan = lowerer.UnitPlan;
			if (compilation.ModuleClasses != null && lowerer.Diagnostics.Count == 0)
				compilation.DescribeModules = lowerer.DescribeBoundModules;

			compilation.Manifest = lowerer.Manifest;
			if (compilation.ModuleClasses != null)
			{
				compilation.Application = lowerer.Application;
				compilation.ApplicationAttributes = [.. lowerer.ApplicationAttributes()];
			}
			compilation.InlineSources = lowerer.InlineSources;
			compilation.InlineDefines = lowerer.InlineDefines;
			compilation.RequiredProviders = lowerer.RequiredProviders;
			compilation.RequiredComponents = lowerer.RequiredComponents;
			compilation.ErrorStdOut = lowerer.ErrorStdOut;

			if (compilation.ModuleClasses == null || lowerer.Diagnostics.Count > 0)
				foreach (var d in lowerer.Diagnostics)
					_ = errors.Add(ToCompilerError(d, errorFile));

			// Report syntax errors before a potentially slow package restore.
			if (!errors.HasErrors && !packagesPrepared)
			{
				compilation.Packages = ResolvePackages(lowerer.Packages, errors, scriptPath, allowPackageRestore);
				compilation.PackageRestoreNeeded = !allowPackageRestore && compilation.Packages == null && lowerer.Packages is { Count: > 0 };
			}

			// A selected artifact's pinned packages belong to the application importing it, which deploys and loads them.
			if (!errors.HasErrors && compilation.Application != null)
				foreach (var (artifact, packages) in lowerer.SealedPackages)
				{
					compilation.Packages ??= new PackageManifest();
					if (compilation.Packages.Join(packages, Path.GetDirectoryName(artifact)) is { } conflict)
						_ = errors.Add(new CompilerError(scriptPath, 0, 0, "0", $"#Import: compiled module '{Path.GetFileName(artifact)}' was built with {conflict}."));
					compilation.Application = compilation.Application with { LoadPackages = true };
				}

			// #Warning: same collection, flagged non-fatal so HasErrors stays false and the build proceeds.
			foreach (var w in lowerer.CompileWarnings)
			{
				var warn = ToCompilerError(w, errorFile);
				warn.IsWarning = true;
				_ = errors.Add(warn);
			}
		}

		// New-pipeline diagnostics are "line:col: message" strings (lex + parse + lowering). Tokens that originate in a
		// specific file (an #included file, or the named main script) prefix it as "path:line:col: message". Either way,
		// pull out the source location so the existing error-reporting path can surface it. The path capture is greedy
		// because an absolute Windows path contains a colon.
		private static CompilerError ToCompilerError(string diagnostic, string file)
		{
			var m = System.Text.RegularExpressions.Regex.Match(diagnostic ?? "", @"^(?:(.*):)?(\d+):(\d+):\s*(.*)$");
			if (m.Success)
			{
				var srcFile = m.Groups[1].Success ? m.Groups[1].Value : null;
				return new CompilerError(srcFile ?? file, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), "0", m.Groups[4].Value);
			}
			return new CompilerError { ErrorText = diagnostic ?? "", FileName = file };
		}

		// `defines` are the preprocessor symbols for THIS compilation — from `--define:NAME`, or from a caller such as
		// Ks.RunScript. They are per-compilation rather than ambient so a nested compile can choose its own.
		public (byte[] Bytes, string Text, ScriptCompilationResult Compilation) CompileCodeToByteArray(string fileName, string nameNoExt, string exeDir = null, bool emitCode = false, ScriptCompilationOutput output = ScriptCompilationOutput.InMemory, IEnumerable<string> defines = null, bool allowPackageRestore = true, IEnumerable<string> includeComponents = null, string includeDirOverride = null, IEnumerable<string> excludeComponents = null, bool? sourceIsFile = null, string outputDirectory = null, int codePage = 0, string includeFile = null, bool emitArtifact = true, bool reportUnitReuse = false, List<Diagnostic> diagnosticSink = null)
		{
			var asm = Assembly.GetExecutingAssembly();
			exeDir ??= Path.GetFullPath(Path.GetDirectoryName(asm.Location.IsNullOrEmpty() ? Environment.ProcessPath : asm.Location));
			var writesArtifact = output != ScriptCompilationOutput.InMemory;
			var compilation = CreateCompilationUnit(fileName, nameNoExt, output, includeDirOverride, defines, allowPackageRestore, sourceIsFile, outputDirectory,
				codePage, includeFile);
			return BuildLowered(compilation, nameNoExt, exeDir, emitCode, defines, includeComponents, excludeComponents,
				emitArtifact, reportUnitReuse, diagnosticSink, writesArtifact);
		}

		/// <summary>
		/// Emits a lowered request's unit graph and, when <paramref name="emitArtifact"/> is set, the artifact around it.
		/// </summary>
		private (byte[] Bytes, string Text, ScriptCompilationResult Compilation) BuildLowered(ScriptCompilationResult compilation, string nameNoExt,
			string exeDir, bool emitCode, IEnumerable<string> defines, IEnumerable<string> includeComponents,
			IEnumerable<string> excludeComponents, bool emitArtifact, bool reportUnitReuse, List<Diagnostic> diagnosticSink, bool writesArtifact)
		{
			var errs = compilation.Errors;
			var assemblyName = compilation.Manifest?.Name ?? nameNoExt ?? "*";
			// Let each host route warnings to its own output surface.
			if (errs.HasWarnings)
				compilation.AppendWarnings(GetCompilerErrors(errs).Item2);

			if (errs.HasErrors || compilation.ModuleClasses == null)
			{
				compilation.DescribeModules = null;
				var (errors, warnings) = GetCompilerErrors(errs);

				var sb = new StringBuilder(1024);
				_ = sb.AppendLine($"Compiling script to DOM failed.");

				if (!string.IsNullOrEmpty(errors))
					_ = sb.Append(errors);

				if (!string.IsNullOrEmpty(warnings))
					_ = sb.Append(warnings);

				return (null, sb.ToString(), compilation);
			}

			try
			{
				SnapshotInputs(compilation, exeDir);
			}
			catch (Exception exception)
			{
				compilation.DescribeModules = null;
				return (null, "Preparing compilation inputs failed: " + exception.Message, compilation);
			}

			compilation.DiagnosticSink = diagnosticSink;
			try
			{
				var images = reportUnitReuse ? new List<UnitImageReport>() : null;
				if (BuildUnitGraph(compilation, exeDir, assemblyName, images, emitCode) is { } failure)
					return (null, failure, compilation);
				// PrettyPrinter.Print walks a whole syntax tree and is comparatively expensive, so the C# is printed only when a
				// caller wants it (emitCode, e.g. --transpile). Debug test runs also validate PrettyPrinter against Roslyn's own
				// normalizer, which walks each unit's tree twice more: seconds on a large script.
#if DEBUG
				if (Script.IsTestHost)
					foreach (var tree in compilation.UnitTrees)
						if (PrettyPrinter.Print(tree, exact: true) != tree.NormalizeWhitespace("\t", Environment.NewLine).ToString())
							throw new Exception("Code formatting mismatch");
#endif
				// The application deploys what any unit of its graph needs, a selected artifact's included, then the caller's policy.
				var units = compilation.CompiledGraph.Units;
				compilation.RequiredProviders = [.. compilation.RequiredProviders.Concat(units.SelectMany(unit => unit.Descriptor.RequiredProviders))
					.Distinct(StringComparer.OrdinalIgnoreCase)];
				compilation.RequiredComponents = [.. compilation.RequiredComponents.Concat(units.SelectMany(unit => unit.Descriptor.RequiredComponents))
					.Concat(includeComponents ?? []).Except(excludeComponents ?? [], StringComparer.OrdinalIgnoreCase).Distinct(StringComparer.OrdinalIgnoreCase)];
				if (reportUnitReuse)
					compilation.UnitReuseReport = UnitReuseReport.Create(compilation.CompiledGraph, compilation.UnitPlan.Sealed.Length, images);
			}
			catch (UnitEmitException failure)
			{
				return (null, failure.Message, compilation);
			}
			catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or ArgumentException)
			{
				return (null, $"Error compiling C# code to executable: {exception.Message}", compilation);
			}
			finally
			{
				compilation.DescribeModules = null;
			}

			if (compilation.InlineWarnings is { Length: > 0 } inlineWarnings)
			{
				// HandleCompilerErrors intentionally returns no text for warning-only results.
				var sbw = new StringBuilder();
				_ = sbw.AppendLine("The following warnings occurred:");
				foreach (var d in inlineWarnings)
					_ = sbw.AppendLine($"\t{FormatDiagnostic(d, assemblyName)}");
				compilation.AppendWarnings(sbw.ToString());
			}

			// A program output's artifact is its own assembly; any other output answers with its entry unit's image.
			return (emitArtifact && compilation.ProgramImage != null ? compilation.ProgramImage : compilation.CompiledGraph.EntryUnit.CodeImage,
				compilation.GeneratedCode, compilation);
		}

		internal object EvaluateCode(string code)
		{
			var coreDir = Path.GetDirectoryName(typeof(object).GetTypeInfo().Assembly.Location);
			var references = new List<MetadataReference>
			{
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "mscorlib.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.dll")),
				MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Private.CoreLib.dll"))
			};
			string finalCode = @"
using System;

namespace Dyn
{
	public class DynamicCode
	{
		public object Evaluate()
		{
			return " + code + @";
		}
	}
}";
			var tree = SyntaxFactory.ParseSyntaxTree(finalCode,
					   new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular));
			var ms = new MemoryStream();
			var compilation = CSharpCompilation.Create("DynamicCode")
							  .WithOptions(
								  new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
								  .WithOptimizationLevel(OptimizationLevel.Debug)//Quick evaluations don't need to be optimized.
								  .WithPlatform(Microsoft.CodeAnalysis.Platform.AnyCpu)
								  .WithConcurrentBuild(true)
							  )
							  .AddReferences(references)
							  .AddSyntaxTrees(tree)
							  ;
			var results = compilation.Emit(ms);

			if (results.Success)
			{
				_ = ms.Seek(0, SeekOrigin.Begin);
				var arr = ms.ToArray();
				var compiledasm = Assembly.Load(arr);
				object o = compiledasm.CreateInstance("Dyn.DynamicCode");
				Type t = o.GetType();
				return t.GetMethod("Evaluate").Invoke(o, null);
			}
			else
				throw new ParseException($"Failed to compile: {code}.");
		}
	}
}
