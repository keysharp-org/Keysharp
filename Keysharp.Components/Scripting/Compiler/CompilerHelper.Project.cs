using Microsoft.CodeAnalysis;
using System.Runtime.Versioning;
using System.Xml.Linq;
using Keysharp.Components.Scripting;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	private const string ProjectBootstrapType = Keywords.MainNamespaceName + ".Bootstrap";
	private const string ProjectMetadataPath = "Keysharp/Program.metadata";

	/// <summary>Exports the lowered code, runtime metadata and assets as a standalone SDK project.</summary>
	internal ScriptProjectFile[] BuildProject(ScriptCompilationResult compilation, string runtimeDirectory)
	{
		var graph = compilation.RuntimeGraph;
		if (graph.Instances.Length != 1 || compilation.UnitCode is not [{ } code])
			throw new InvalidOperationException("A C# project is lowered as a single unit.");
		var root = RuntimeRoot(runtimeDirectory);
		if (RuntimeManifest(root) == null)
			throw new InvalidOperationException($"The runtime in {root} has no dependency manifest to deploy it from.");

		var files = new ProjectFileSet();
		AddCode(files, code, graph.EntryUnit.Descriptor.Modules.Where(module => module.Name == null)
			.Select(module => module.Address.TypeName[(module.Address.TypeName.LastIndexOf('+') + 1)..]).ToHashSet(StringComparer.Ordinal));
		AddBootstrap(files, compilation, graph);
		// A neutral extension prevents MSBuild from transforming raw .resx or .licx data. The package manifest names the
		// assets the project deploys, as a compiled program's does.
		var resources = CarriedResources(compilation).OrderBy(entry => entry.Key, StringComparer.Ordinal)
			.Select(entry => (Path: files.Add(files.Unique("Keysharp/Resources", entry.Key, ".bin"), entry.Value), Name: entry.Key)).ToArray();
		var (icon, win32Manifest) = AddWin32Resources(files, compilation, root);
		var (packageFiles, packageReferences) = AddPackages(files, compilation.Packages, code.Inline.Length != 0);
		// MSBuild imports the nearest of these above a project, so a folder the export is placed in cannot change its build.
		foreach (var isolation in new[] { "Directory.Build.props", "Directory.Build.targets" })
			files.AddText(isolation, $"<Project>{Environment.NewLine}  <!-- Keeps the settings of the folders above this transpiled project out of its build. -->{Environment.NewLine}</Project>{Environment.NewLine}");

		var name = graph.Application.Name is { Length: > 0 } and not "*" ? graph.Application.Name : "Script";
		files.AddText(SafeFileName(name) + ".csproj", ProjectFile(name, root, compilation, icon, win32Manifest, resources, packageFiles, packageReferences));
		return [.. files.Files];
	}

	private sealed class ProjectFileSet
	{
		private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
		internal readonly List<ScriptProjectFile> Files = [];

		internal string Add(string path, byte[] content, string source = null)
		{
			if (!paths.Add(path)) throw new InvalidOperationException($"The project would hold {path} twice.");
			Files.Add(new(path, content, source));
			return path;
		}

		internal string AddText(string path, string text) => Add(path, Encoding.UTF8.GetBytes(text));

		internal string Unique(string folder, string stem, string extension)
		{
			stem = SafeFileName(stem);
			var path = $"{folder}/{stem}{extension}";
			for (var suffix = 2; paths.Contains(path); suffix++)
				path = $"{folder}/{stem}{suffix}{extension}";
			return path;
		}
	}

	private static string CodeHeader => $"// Lowered by Keysharp {typeof(Keysharp.Runtime.Script).Assembly.GetName().Version}. "
		+ $"Edits to this file change the program.{Environment.NewLine}";

	private static void AddCode(ProjectFileSet files, GeneratedUnit code, IReadOnlySet<string> fileRoots)
	{
		var tree = code.Tree;
		if (tree.Members.Count != code.Scopes.Length + 1)
			throw new InvalidOperationException("The unit's tree does not match its scopes.");
		// Roslyn accepts constructed identifiers which C# text rejects or reads with a different name.
		foreach (var identifier in tree.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken)))
		{
			var parsed = SyntaxFactory.ParseToken(identifier.Text);
			if (!parsed.ContainsDiagnostics && parsed.IsKind(SyntaxKind.IdentifierToken)
				&& parsed.FullSpan.Length == identifier.Text.Length && parsed.ValueText == identifier.ValueText)
				continue;
			throw new InvalidOperationException($"The script identifier '{ProjectIdentifierName(identifier)}' cannot be represented in exported C#. Rename it before transpiling.");
		}
		for (var i = 0; i < tree.Members.Count; i++)
		{
			var (className, source) = i < code.Scopes.Length ? code.Scopes[i] : default;
			var path = className == null ? "Program.cs"
				: files.Unique("Modules", fileRoots.Contains(className) ? SourceStem(source) : className, ".cs");
			files.AddText(path, CodeHeader + (source != null ? $"// Source: {Path.GetFileName(source)}{Environment.NewLine}" : "")
				+ PrettyPrinter.Print(SyntaxFactory.CompilationUnit().AddMembers(tree.Members[i]), exact: true) + Environment.NewLine);
		}
		for (var i = 0; i < code.Inline.Length; i++)
			files.AddText(files.Unique("Inline", SourceStem(code.InlineFiles[i]) + ".inline", ".cs"), code.Inline[i].GetRoot().ToFullString());
	}

	private static string ProjectIdentifierName(SyntaxToken identifier)
	{
		var attributes = identifier.Parent switch
		{
			VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } => field.AttributeLists,
			MemberDeclarationSyntax member => member.AttributeLists,
			ParameterSyntax parameter => parameter.AttributeLists,
			_ => default,
		};
		var name = attributes.SelectMany(list => list.Attributes).FirstOrDefault(attribute =>
			attribute.Name.ToString() == "global::Keysharp.Runtime.UserDeclaredName")?.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
		return name is LiteralExpressionSyntax literal ? literal.Token.ValueText
			: identifier.ValueText.StartsWith(Keywords.StaticLocalFieldPrefix, StringComparison.Ordinal)
				? Variables.ExtractStaticLocalUserName(identifier.ValueText) ?? identifier.ValueText : identifier.ValueText;
	}

	private static void AddBootstrap(ProjectFileSet files, ScriptCompilationResult compilation, CompiledUnitGraph graph)
	{
		var bootstrap = SyntaxFactory.CompilationUnit().AddMembers(
			SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(Keywords.MainNamespaceName)).AddMembers(Bootstrap()))
			.WithAttributeLists(ApplicationAttributeLists(compilation));
		files.AddText("Keysharp/Bootstrap.cs", CodeHeader + bootstrap.NormalizeWhitespace("\t", Environment.NewLine).ToFullString() + Environment.NewLine);
		using var metadata = new MemoryStream();
		// The project's assembly is the program's one unit, which carries no other.
		CompiledUnitFormat.Write(metadata, graph with
		{
			Units = [.. graph.Units.Select(unit => new CompiledUnit { Descriptor = unit.Descriptor })],
			Application = graph.Application with { Resources = new Dictionary<string, byte[]>(StringComparer.Ordinal) },
		});
		files.Add(ProjectMetadataPath, metadata.ToArray());
	}

	private static (string Icon, string Manifest) AddWin32Resources(ProjectFileSet files, ScriptCompilationResult compilation, string root)
	{
#if WINDOWS
		var icon = compilation.ResourceSnapshot.GetValueOrDefault(Keysharp.Internals.Scripting.AppManifest.IconResourceName) is { } appIcon
			? files.Add("app.ico", appIcon)
			: File.Exists(Path.Combine(root, "Keysharp.ico")) ? files.Add("app.ico", null, Path.Combine(root, "Keysharp.ico")) : null;
		return (icon, files.AddText("app.manifest", Win32ManifestText.ReplaceLineEndings()));
#else
		return (null, null);
#endif
	}

	private static ((string Path, string Deployed)[] Deployed, string[] References) AddPackages(ProjectFileSet files,
		Keysharp.Internals.Os.PackageManifest packages, bool hasInline)
	{
		if (packages == null) return ([], []);
		var copied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		string Copy(Keysharp.Internals.Os.PackageManifest.Asset asset)
		{
			if (!File.Exists(asset.Source)) throw new IOException($"Package asset was not found: {asset.Source}");
			return copied.TryGetValue(asset.Deployed, out var path) ? path : copied[asset.Deployed] = files.Add("packages/" + asset.Deployed, null, asset.Source);
		}
		return ([.. packages.Assets.Select(asset => (Copy(asset), asset.Deployed))],
			hasInline ? [.. packages.Packages.SelectMany(package => package.Compile.Count != 0 ? package.Compile : package.Managed).Select(Copy).Distinct()] : []);
	}

	private static string SourceStem(string sourceFile) => Path.GetFileNameWithoutExtension(sourceFile) is { Length: > 0 } stem ? stem : "Script";

	private static string SafeFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var safe = new string([.. (name ?? "").Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c)]).Trim(' ', '.');
		return safe.Length == 0 ? "Script" : safe;
	}

	// With no deps.json, the host loads runtime assemblies beside the program. Components retain their discovery paths.
	private static string ProjectFile(string name, string root, ScriptCompilationResult compilation, string icon, string win32Manifest,
		IReadOnlyList<(string Path, string Name)> resources, IReadOnlyList<(string Path, string Deployed)> packageFiles, IReadOnlyList<string> packageReferences)
	{
		var runtimeRoot = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
		// A file of the runtime is named relative to KeysharpDir, so the property moves all of them.
		string RuntimePath(string path)
		{
			var full = Path.GetFullPath(path);
			return full.StartsWith(runtimeRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
				? "$(KeysharpDir)" + Escape(full[runtimeRoot.Length..]) : Escape(full);
		}
		XElement Reference(string include, string hintPath) => new("Reference", new XAttribute("Include", include),
			new XElement("HintPath", hintPath), new XElement("Private", "false"));

		var keysharp = typeof(Keysharp.Runtime.Script).Assembly;
		var version = keysharp.GetName().Version;
		// The framework the runtime was built for, which a host rolled forward to a later one is not.
		var framework = new FrameworkName(keysharp.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName
			?? throw new InvalidOperationException("The runtime does not name the framework it was built for.")).Version;
		var hasInline = compilation.InlineSources.Count != 0;
		var properties = new XElement("PropertyGroup",
#if WINDOWS
			new XElement("TargetFramework", $"net{framework.Major}.{framework.Minor}-windows"),
			new XElement("UseWindowsForms", "true"),
#else
			new XElement("TargetFramework", $"net{framework.Major}.{framework.Minor}"),
#endif
			new XElement("OutputType", compilation.Manifest?.ConsoleApp == true ? "Exe" : "WinExe"),
			new XElement("AssemblyName", Escape(name)),
			new XElement("RootNamespace", Keywords.MainNamespaceName),
			new XElement("StartupObject", ProjectBootstrapType),
			new XElement("PlatformTarget", "AnyCPU"),
			new XElement("LangVersion", "latest"),
			new XElement("Nullable", "disable"),
			new XElement("ImplicitUsings", "disable"),
			// Embedded files and package assets can have source or .resx extensions without being project inputs.
			new XElement("DefaultItemExcludes", "$(DefaultItemExcludes);Keysharp/Resources/**;packages/**"),
			new XElement("AllowUnsafeBlocks", hasInline ? "true" : "false"),
			// The bootstrap carries the #App attributes.
			new XElement("GenerateAssemblyInfo", "false"),
			new XElement("GenerateDependencyFile", "false"),
			new XElement("DebugType", "portable"),
			new XElement("DebugSymbols", "true"),
			new XElement("EnableNETAnalyzers", "false"),
			new XElement("SatelliteResourceLanguages", "en"),
			// The inline C# was compiled with these symbols.
			new XElement("DefineConstants", string.Join(';', compilation.InlineDefines)),
			new XElement("DisableImplicitConfigurationDefines", "true"),
			new XElement("DisableImplicitFrameworkDefines", "true"),
			// Generated module classes hide inherited members on purpose, as the compiler does when it emits them, and the
			// Win32 manifest is the one Keysharp gives every compiled script, DPI settings included.
			new XElement("NoWarn", "$(NoWarn);CS0108;CS0162;CS0164;CS0168;CS0219;CS1701;CS1702;CS8974;CS8981;WFO0003"),
			icon != null ? new XElement("ApplicationIcon", icon) : null,
			win32Manifest != null ? new XElement("ApplicationManifest", win32Manifest) : null,
			new XElement("KeysharpDir", new XAttribute("Condition", "'$(KeysharpDir)' == ''"), Escape(runtimeRoot)),
			new XElement("KeysharpDir", new XAttribute("Condition", "!HasTrailingSlash('$(KeysharpDir)')"), "$(KeysharpDir)" + Path.DirectorySeparatorChar));

		var references = new XElement("ItemGroup",
			requiredManagedDependencies.Select(dependency => Reference(Path.GetFileNameWithoutExtension(dependency), RuntimePath(Path.Combine(root, dependency)))),
			packageReferences.Select(reference => Reference(Path.GetFileNameWithoutExtension(reference), Escape(reference))));

		var deployed = new XElement("ItemGroup");
		var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		void Deploy(string include, string target)
		{
			if (targets.Add(target))
				deployed.Add(new XElement("None", new XAttribute("Include", include), new XAttribute("Link", Escape(target)),
					new XAttribute("CopyToOutputDirectory", "PreserveNewest"), new XAttribute("Visible", "false")));
		}
		foreach (var file in RuntimeFiles(root))
			Deploy(RuntimePath(file.Source), Path.GetFileName(file.RelativePath));
		foreach (var file in RequirementFiles(DeploymentProviders(compilation.RequiredProviders, compilation.RequiredComponents), compilation.RequiredComponents))
			Deploy(RuntimePath(file.Source), file.RelativePath);
		foreach (var (path, target) in packageFiles)
			Deploy(Escape(path), target);

		var embedded = new XElement("ItemGroup",
			new XElement("EmbeddedResource", new XAttribute("Include", ProjectMetadataPath), new XAttribute("LogicalName", CompiledUnitFormat.ResourceName)),
			resources.Select(resource => new XElement("EmbeddedResource", new XAttribute("Include", Escape(resource.Path)),
				new XAttribute("LogicalName", Escape(resource.Name)), new XAttribute("WithCulture", "false"))));

		var check = new XElement("Target", new XAttribute("Name", "KeysharpCheckRuntime"), new XAttribute("BeforeTargets", "ResolveAssemblyReferences"),
			new XElement("Error", new XAttribute("Condition", "!Exists('$(KeysharpDir)Keysharp.Core.dll')"),
				new XAttribute("Text", $"Keysharp {version} was not found in '$(KeysharpDir)'. Set the KeysharpDir property to the folder holding its Keysharp.Core.dll.")));

		// Command-line properties are otherwise immutable, which would prevent KeysharpDir's separator normalization.
		return new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), new XAttribute("TreatAsLocalProperty", "KeysharpDir"),
			new XComment($" Transpiled to a C# project by Keysharp {version}. Build and run it with `dotnet run`; KeysharpDir names the Keysharp {version} runtime it uses. "),
			properties, references, deployed, embedded, check) + Environment.NewLine;
	}

	// MSBuild reads these characters as wildcards, separators or property and item references.
	private static string Escape(string text)
	{
		var escaped = new StringBuilder(text.Length);
		foreach (var c in text)
			_ = c is '%' or '$' or '@' or '\'' or ';' or '?' or '*' ? escaped.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture)) : escaped.Append(c);
		return escaped.ToString();
	}
}
