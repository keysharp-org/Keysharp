using Keysharp.Internals.Os;
using System.Runtime.Loader;
using System.Xml;
using System.Xml.Linq;
using Semver;

namespace Keysharp.Main;

/// <summary>
/// Takes matching apphost and bundler tools from one installed SDK. The published HostModel package only supports
/// .NET Core 3.1 bundles, so the current SDK's library is loaded dynamically.
/// </summary>
internal sealed class SdkHost
{
	internal const string HostModelFileName = "Microsoft.NET.HostModel.dll";
#if WINDOWS
	internal const string AppHostFileName = "apphost.exe";
#else
	internal const string AppHostFileName = "apphost";
#endif

	private Assembly hostModel;

	internal SdkHost(string root) => Root = root;

	/// <summary>The SDK version directory, <c>&lt;dotnet&gt;/sdk/&lt;version&gt;</c>.</summary>
	internal string Root { get; }

	internal string AppHost => Path.Combine(Root, "AppHostTemplate", AppHostFileName);

	internal string HostModel => Path.Combine(Root, HostModelFileName);

	internal static SdkHost Find()
	{
		var roots = new List<string>();
		var architecture = RuntimeInformation.ProcessArchitecture;

		roots.Add(Environment.GetEnvironmentVariable($"DOTNET_ROOT_{architecture.ToString().ToUpperInvariant()}"));
#if WINDOWS
		if (architecture == Architecture.X86)
			roots.Add(Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"));
#endif
		roots.Add(Environment.GetEnvironmentVariable("DOTNET_ROOT"));

		// shared/Microsoft.NETCore.App/<version>/ belongs to the runtime that loaded this process.
		roots.Add(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
#if WINDOWS
		var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");

		if (architecture == Architecture.X64 && RuntimeInformation.OSArchitecture == Architecture.Arm64)
			roots.Add(Path.Combine(installed, "x64"));

		roots.Add(installed);
#elif OSX
		if (architecture == Architecture.X64 && RuntimeInformation.OSArchitecture == Architecture.Arm64)
			roots.Add("/usr/local/share/dotnet/x64");

		roots.Add("/usr/local/share/dotnet");
		roots.Add("/usr/share/dotnet");
#elif LINUX
		roots.Add("/usr/share/dotnet");
		roots.Add("/usr/lib/dotnet");
		roots.Add("/lib/dotnet");
#endif
		roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"));

		return Find(roots);
	}

	/// <summary>The newest SDK of this runtime's major version and RID, below the first root that has one.</summary>
	internal static SdkHost Find(IEnumerable<string> roots)
	{
#if WINDOWS
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
#else
		var seen = new HashSet<string>(StringComparer.Ordinal);
#endif

		foreach (var root in roots)
		{
			if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
				continue;

			var fullRoot = Path.GetFullPath(root);

			if (seen.Add(fullRoot) && NewestSdk(Path.Combine(fullRoot, "sdk")) is { } sdk)
				return sdk;
		}

		return null;
	}

	private static SdkHost NewestSdk(string directory)
	{
		if (!Directory.Exists(directory))
			return null;

		try
		{
			var major = int.Parse(Script.dotNetMajorVersion);
			SemVersion newest = null;
			SdkHost result = null;

			foreach (var path in Directory.GetDirectories(directory))
			{
				if (!SemVersion.TryParse(Path.GetFileName(path), SemVersionStyles.Strict, out var version)
					|| version.Major != major || (newest != null && version.ComparePrecedenceTo(newest) <= 0))
					continue;

				var sdk = new SdkHost(path);

				if (!File.Exists(sdk.AppHost) || !File.Exists(sdk.HostModel) || !MatchesRuntime(path))
					continue;

				newest = version;
				result = sdk;
			}

			return result;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	private static bool MatchesRuntime(string directory)
	{
		try
		{
			// The template has no RID in its path. The SDK's portable RID also distinguishes glibc from musl.
			var properties = XDocument.Load(Path.Combine(directory, "Microsoft.NETCoreSdk.BundledVersions.props"));
			var rid = properties.Descendants("NETCoreSdkPortableRuntimeIdentifier").FirstOrDefault()?.Value.Trim();

			if (string.IsNullOrEmpty(rid))
				rid = properties.Descendants("NETCoreSdkRuntimeIdentifier").FirstOrDefault()?.Value.Trim();

			var runtimeRid = RuntimeInformation.RuntimeIdentifier;
			return rid == runtimeRid || rid == PortableRuntimeIdentifier(runtimeRid, RuntimeInformation.ProcessArchitecture);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
		{
			return false;
		}
	}

	internal static string PortableRuntimeIdentifier(string rid, Architecture architecture)
	{
		var os = rid.StartsWith("win", StringComparison.Ordinal) ? "win"
			: rid.StartsWith("osx", StringComparison.Ordinal) ? "osx"
			: rid.Contains("musl", StringComparison.Ordinal) || rid.StartsWith("alpine", StringComparison.Ordinal) ? "linux-musl" : "linux";
		return $"{os}-{architecture.ToString().ToLowerInvariant()}";
	}

	/// <summary>
	/// Writes this SDK's apphost to <paramref name="destination"/>, stamped to run <paramref name="appBinary"/> and,
	/// on Windows, carrying the Win32 resources (version and icon) of <paramref name="resourceAssembly"/>.
	/// </summary>
	internal void CreateAppHost(string destination, string appBinary, bool windowsGraphicalUserInterface, string resourceAssembly) =>
		Invoke(HostModelType("AppHost.HostWriter").GetMethods().Where(method => method.IsStatic && method.Name == "CreateAppHost"), new()
		{
			["appHostSourceFilePath"] = AppHost,
			["appHostDestinationFilePath"] = destination,
			["appBinaryFilePath"] = appBinary,
			["windowsGraphicalUserInterface"] = windowsGraphicalUserInterface,
			["assemblyToCopyResourcesFrom"] = resourceAssembly,
			// The bundler signs the finished file; a signature here would only be stripped again.
			["enableMacOSCodeSign"] = false,
		});

	/// <summary>
	/// Bundles <paramref name="host"/> and <paramref name="files"/> into one framework-dependent executable named
	/// <paramref name="hostName"/> in <paramref name="outputDirectory"/>.
	/// </summary>
	internal void Bundle(string host, string hostName, string appAssemblyName, string outputDirectory, IEnumerable<ScriptSupportFile> files)
	{
		var specType = HostModelType("Bundle.FileSpec");
		var entries = files.Prepend(new(host, hostName)).ToArray();
		var specArray = System.Array.CreateInstance(specType, entries.Length);

		for (var i = 0; i < entries.Length; i++)
			specArray.SetValue(Activator.CreateInstance(specType, entries[i].Source, entries[i].RelativePath.Replace('\\', '/')), i);

		var bundler = Invoke(HostModelType("Bundle.Bundler").GetConstructors(), new()
		{
			["hostName"] = hostName,
			["outputDir"] = outputDirectory,
			// .NET's own single-file mode, in which the host serves managed code from the executable. It would extract any other
			// file, and leaves one out instead, so Keysharp carries its own files, native libraries included, in an assembly
			// (DeploymentPaths).
			["options"] = Enum.Parse(HostModelType("Bundle.BundleOptions"), "None"),
			["targetOS"] = (OSPlatform?)(OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux),
			["targetArch"] = (Architecture?)RuntimeInformation.ProcessArchitecture,
			["targetFrameworkVersion"] = new Version(Environment.Version.Major, Environment.Version.Minor),
			["appAssemblyName"] = appAssemblyName,
			["macosCodesign"] = OperatingSystem.IsMacOS(),
		});
		_ = bundler.GetType().GetMethod("GenerateBundle", [typeof(IReadOnlyList<>).MakeGenericType(specType)]).Invoke(bundler, BindingFlags.DoNotWrapExceptions, null, [specArray], null);
	}

	// Binds by parameter name to the longest overload that takes every named argument and needs no other, so an SDK that
	// adds an optional parameter or an overload still works. A parameter renamed or removed, or a new required one, is an
	// error rather than an argument silently left at its default.
	private static object Invoke(IEnumerable<MethodBase> overloads, Dictionary<string, object> named)
	{
		var candidates = overloads.ToArray();
		var method = candidates.Where(candidate => candidate.GetParameters() is var parameters
				&& named.Keys.All(name => parameters.Any(parameter => parameter.Name == name))
				&& parameters.All(parameter => named.ContainsKey(parameter.Name) || parameter.HasDefaultValue))
			.MaxBy(candidate => candidate.GetParameters().Length)
			?? throw new MissingMethodException($"{HostModelFileName} has no {candidates.FirstOrDefault()?.DeclaringType?.Name}"
				+ $" {candidates.FirstOrDefault()?.Name} taking exactly ({string.Join(", ", named.Keys)}) and optional parameters.");
		var arguments = method.GetParameters().Select(parameter => named.TryGetValue(parameter.Name, out var value) ? value : parameter.DefaultValue).ToArray();
		return method is ConstructorInfo constructor ? constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, arguments, null)
			: method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, arguments, null);
	}

	internal Type HostModelType(string name)
	{
		if (hostModel == null)
		{
			// Anything the library needs beyond the shared framework ships beside it in the SDK.
			var context = new AssemblyLoadContext("HostModel " + Root);
			context.Resolving += (loader, dependency) => Path.Combine(Root, dependency.Name + ".dll") is var path && File.Exists(path)
				? loader.LoadFromAssemblyPath(path) : null;
			hostModel = context.LoadFromAssemblyPath(HostModel);
		}

		return hostModel.GetType("Microsoft.NET.HostModel." + name, throwOnError: true);
	}
}
