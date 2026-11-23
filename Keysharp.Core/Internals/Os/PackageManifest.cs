using System.Text.Json;
using System.Text.Json.Serialization;
using static Keysharp.Internals.Os.DeploymentPaths;

namespace Keysharp.Internals.Os
{
	/// <summary>The exact package graph and assets a compiled script was built against.</summary>
	internal sealed class PackageManifest
	{
		internal const string ResourceName = "Keysharp.Packages.json";
		/// <summary>The folder, relative to a compiled program, that its package assets are deployed below.</summary>
		internal const string DeployedRoot = ".keysharp/packages";

		[JsonPropertyName("packages")] public List<Entry> Packages { get; set; } = [];

		internal sealed class Asset
		{
			/// <summary>The build machine's exact resolved asset, retained as the source-script fallback.</summary>
			[JsonPropertyName("source")] public string Source { get; set; }

			/// <summary>A package/version-scoped path relative to the artifact the asset is deployed with.</summary>
			[JsonPropertyName("deployed")] public string Deployed { get; set; }
			[JsonPropertyName("assembly")] public string AssemblyName { get; set; }
			[JsonPropertyName("culture")] public string Culture { get; set; }
		}

		internal sealed class Entry
		{
			[JsonPropertyName("provider")] public string Provider { get; set; } = "nuget";
			[JsonPropertyName("id")] public string Id { get; set; }
			[JsonPropertyName("requested")] public string Requested { get; set; }
			[JsonPropertyName("resolved")] public string Resolved { get; set; }
			[JsonPropertyName("pinned")] public string Pinned { get; set; }
			[JsonPropertyName("optional")] public bool Optional { get; set; }
			[JsonPropertyName("direct")] public bool Direct { get; set; }
			[JsonIgnore] public List<Asset> Compile { get; set; } = [];
			[JsonPropertyName("managed")] public List<Asset> Managed { get; set; } = [];
			[JsonPropertyName("resources")] public List<Asset> Resources { get; set; } = [];
			[JsonPropertyName("native")] public List<Asset> Native { get; set; } = [];
		}

		internal IEnumerable<Asset> Assets => Packages.SelectMany(p => p.Managed.Concat(p.Resources).Concat(p.Native)).DistinctBy(a => a.Deployed);

		internal List<PackageResolver.PackageRef> Direct =>
			[.. Packages.Where(p => p.Direct).Select(p => new PackageResolver.PackageRef(p.Id,
				p.Pinned ?? (p.Provider.Equals("nuget", StringComparison.OrdinalIgnoreCase) ? $"[{p.Resolved}]" : p.Requested),
				p.Optional, p.Provider))];

		internal void Add(PackageResolver.ResolvedPackage package, string requested, bool optional, bool direct)
		{
			Packages.Add(new Entry
			{
				Provider = package.Provider,
				Id = package.Id,
				Requested = requested,
				Resolved = package.Version,
				Pinned = package.PinnedVersion,
				Optional = optional,
				Direct = direct,
				Compile = MakeAssets(package, package.Compile, "compile"),
				Managed = MakeAssets(package, package.Managed, "managed"),
				Resources = MakeAssets(package, package.Resources, "resources"),
				Native = MakeAssets(package, package.Native, "native")
			});
		}

		private static List<Asset> MakeAssets(PackageResolver.ResolvedPackage package, IEnumerable<string> sources, string kind)
		{
			var result = new List<Asset>();

			foreach (var source in sources)
			{
				var relative = RelativeAssetPath(package, source);
				var identity = kind is "managed" or "resources"
					? package.ManagedKeys.GetValueOrDefault(source) ?? NuGetPackageLoader.ManagedKeyFor(source) : null;
				var separator = identity?.IndexOf('\0') ?? -1;
				result.Add(new Asset
				{
					Source = source,
					AssemblyName = separator < 0 ? null : identity[..separator],
					Culture = separator < 0 ? null : identity[(separator + 1)..],
					Deployed = Path.Combine(DeployedRoot.Replace('/', Path.DirectorySeparatorChar), package.Provider.ToLowerInvariant(),
						IdentitySegment(package.Id), IdentitySegment(package.Version), kind, relative)
				});
			}

			return result;
		}

		private static string RelativeAssetPath(PackageResolver.ResolvedPackage package, string source)
		{
			if (!string.IsNullOrEmpty(package.Root))
			{
				var relative = Path.GetRelativePath(package.Root, source);

				if (!Path.IsPathRooted(relative) && relative != ".."
						&& !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
					return relative;
			}

			// Only synthetic/custom resolvers lack a package root. Keep even those collision-free without reading
			// the asset contents: the source path is already the resolver's unique identity for this build.
			var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(source))));
			return Path.Combine("_external", key, Path.GetFileName(source));
		}

		private static string IdentitySegment(string value)
		{
			value ??= "";
			var readable = new string(value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_')
				.Take(32).ToArray()).Trim('.', '_');
			var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
			return $"{(readable.Length == 0 ? "package" : readable)}-{hash}";
		}

		internal static PackageManifest Read(string json)
		{
			try { return JsonSerializer.Deserialize<PackageManifest>(json); }
			catch (Exception) { return null; }
		}

		internal string Write() => JsonSerializer.Serialize(this);

		/// <summary>The manifest a compiled program carries, which names each asset only by where it is deployed beside the
		/// program: no path of the machine that built it (D12).</summary>
		internal string WriteDeployed()
		{
			var copy = Read(Write());
			foreach (var asset in copy.Packages.SelectMany(package => package.Managed.Concat(package.Resources).Concat(package.Native)))
				asset.Source = null;
			return copy.Write();
		}

		internal static PackageManifest FromAssembly(Assembly asm)
		{
			if (asm == null)
				return null;

			try
			{
				using var stream = asm.GetManifestResourceStream(ResourceName);
				return stream == null ? null : FromStream(stream);
			}
			catch (Exception) { return null; }
		}

		internal static PackageManifest FromStream(Stream stream)
		{
			try
			{
				using var reader = new StreamReader(stream, leaveOpen: true);
				return Read(reader.ReadToEnd());
			}
			catch (Exception) { return null; }
		}

		/// <summary>
		/// Joins the packages of an imported artifact's <paramref name="imported"/> manifest, whose assets were deployed
		/// beside it in <paramref name="directory"/>, to this application's. Each asset deployed there is taken from there,
		/// so building the importer needs neither the cache the artifact was built from nor a restore. A package both use
		/// must have one resolved version; the error names it otherwise.
		/// </summary>
		internal string Join(PackageManifest imported, string directory)
		{
			foreach (var entry in imported.Packages)
			{
				foreach (var asset in entry.Managed.Concat(entry.Resources).Concat(entry.Native))
				{
					try
					{
						if (!string.IsNullOrEmpty(directory) && SafePath(directory, asset.Deployed) is var deployed && File.Exists(deployed))
							asset.Source = deployed;
					}
					catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or InvalidDataException) { }
				}
				var existing = Packages.FirstOrDefault(package => package.Provider.Equals(entry.Provider, StringComparison.OrdinalIgnoreCase)
					&& package.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
				if (existing == null)
					Packages.Add(entry);
				else if (!string.Equals(existing.Resolved, entry.Resolved, StringComparison.OrdinalIgnoreCase))
					return $"package {entry.Id} {entry.Resolved}, which this script uses as {existing.Resolved}";
				else
				{
					existing.Direct |= entry.Direct;
					existing.Optional &= entry.Optional;
				}
			}
			return null;
		}

		/// <summary>Copies package assets without flattening their names or touching host dependencies.</summary>
		internal string CopyTo(string destination)
		{
			if (string.IsNullOrEmpty(destination))
				return null;

			try
			{
				foreach (var asset in Assets)
				{
					if (!File.Exists(asset.Source))
						return $"Package asset was not found: {asset.Source}";

					var target = SafePath(destination, asset.Deployed);
					_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
					File.Copy(asset.Source, target, true);
				}
			}
			catch (Exception e)
			{
				return $"Copying package assemblies to {destination} failed: {e.Message}";
			}

			return null;
		}

		/// <summary>
		/// Locates deployed assets first and build-cache assets only as a development fallback, which an elevated process
		/// does not take (<see cref="PackageResolver.Elevated"/>).
		/// </summary>
		internal bool TryLocate(Assembly scriptAssembly, out List<PackageResolver.ResolvedPackage> resolved, out string missing)
		{
			resolved = [];
			missing = null;
			var cache = !PackageResolver.Elevated;
			// A .cks has its assets beside it, and a single-file executable inside itself, below its own folder. The application
			// base directory is last, because for a .cks run by the launcher it is the Keysharp installation.
			var besides = new[]
			{
				Path.GetDirectoryName(scriptAssembly?.Location ?? ""),
				Keysharp.Builtins.Accessors.A_ScriptDir as string,
				Path.GetDirectoryName(Environment.ProcessPath ?? ""),
				AppContext.BaseDirectory,
			}.Where(p => !string.IsNullOrEmpty(p)).Select(Path.TrimEndingDirectorySeparator).Distinct(PathComparer).ToArray();

			foreach (var entry in Packages)
			{
				var package = new PackageResolver.ResolvedPackage { Provider = entry.Provider, Id = entry.Id, Version = entry.Resolved };
				var ok = LocateAll(besides, cache, entry.Managed, package.Managed, package.ManagedKeys)
						 && LocateAll(besides, cache, entry.Resources, package.Resources, package.ManagedKeys)
						 && LocateAll(besides, cache, entry.Native, package.Native);

				if (ok)
				{
					resolved.Add(package);
					continue;
				}

				if (entry.Optional)
					continue;

				missing = cache ? $"package '{entry.Id} {entry.Resolved}' is incomplete. Rebuild the artifact, or restore it by running the source script."
					: $"package '{entry.Id} {entry.Resolved}' is not deployed beside the script, and an elevated process does not load it from the package cache. {PackageResolver.ElevatedRoute}";
				return false;
			}

			return true;
		}

		private static bool LocateAll(string[] besides, bool cache, IEnumerable<Asset> assets, List<string> into, Dictionary<string, string> managedKeys = null)
		{
			foreach (var asset in assets)
			{
				if (TryFindDeployed(besides, asset, out var path)
						|| cache && File.Exists(asset.Source) && Set(asset.Source, out path))
				{
					asset.Source = path;
					into.Add(path);
					if (managedKeys != null && asset.AssemblyName != null)
						managedKeys[path] = asset.AssemblyName + "\0" + (asset.Culture ?? "");
				}
				else
					return false;
			}

			return true;
		}

		private static bool TryFindDeployed(IEnumerable<string> roots, Asset asset, out string path)
		{
			foreach (var root in roots)
			{
				try
				{
					var candidate = SafePath(root, asset.Deployed);

					if (Exists(candidate))
						return Set(candidate, out path);
					if (ExtractedNative(candidate) is { } extracted)
						return Set(extracted, out path);
				}
				catch { }
			}

			path = null;
			return false;
		}

		private static bool Set(string value, out string result)
		{
			result = value;
			return true;
		}

#if WINDOWS
		private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
		private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
#else
		private const StringComparison PathComparison = StringComparison.Ordinal;
		private static readonly StringComparer PathComparer = StringComparer.Ordinal;
#endif
	}
}
