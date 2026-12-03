using System.Text.Json;
using System.Text.Json.Serialization;
using static Keysharp.Internals.Os.DeploymentPaths;

namespace Keysharp.Internals.Os
{
	/// <summary>The exact package graph and assets a compiled script was built against.</summary>
	internal sealed class PackageManifest
	{
		internal const string ResourceName = "Keysharp.Packages.json";
		internal const string DeployedRoot = ".keysharp/packages";

		[JsonPropertyName("packages")] public List<Entry> Packages { get; set; } = [];

		internal sealed class Asset
		{
			/// <summary>The build machine's exact resolved asset, retained as the source-script fallback.</summary>
			[JsonPropertyName("source")] public string Source { get; set; }

			/// <summary>A package/version-scoped path used beside compiled artifacts or inside executables.</summary>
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
					Deployed = Path.Combine(".keysharp", "packages", package.Provider.ToLowerInvariant(),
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

		internal string WriteDeployed()
		{
			var copy = Read(Write());
			foreach (var asset in copy.Assets) asset.Source = null;
			return copy.Write();
		}

		internal string Join(PackageManifest imported, string directory)
		{
			var copy = Read(imported.Write());
			foreach (var entry in copy.Packages)
			{
				foreach (var asset in entry.Managed.Concat(entry.Resources).Concat(entry.Native))
					if (!string.IsNullOrEmpty(directory))
					{
						var deployed = SafePath(directory, asset.Deployed);
						if (Exists(deployed)) asset.Source = deployed;
					}
				var existing = Packages.FirstOrDefault(package => package.Provider.Equals(entry.Provider, StringComparison.OrdinalIgnoreCase)
					&& package.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
				if (existing == null) Packages.Add(entry);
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

		internal static PackageManifest FromStream(Stream stream)
		{
			if (stream == null) return null;
			using var reader = new StreamReader(stream, leaveOpen: true);
			return Read(reader.ReadToEnd());
		}

		internal static PackageManifest FromAssembly(Assembly asm)
		{
			if (asm == null)
				return null;

			try
			{
				using var stream = asm.GetManifestResourceStream(ResourceName);

				return FromStream(stream);
			}
			catch (Exception) { return null; }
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

		/// <summary>Locates deployed or carried assets first and build-cache assets only as a development fallback.</summary>
		internal bool TryLocate(Assembly scriptAssembly, out List<PackageResolver.ResolvedPackage> resolved, out string missing)
		{
			resolved = [];
			missing = null;
			var besides = new[]
			{
				Path.GetDirectoryName(scriptAssembly?.Location ?? ""),
				Keysharp.Builtins.Accessors.A_ScriptDir as string,
				Path.GetDirectoryName(Environment.ProcessPath ?? Assembly.GetEntryAssembly()?.Location ?? "")
			}.Where(p => !string.IsNullOrEmpty(p)).Distinct(PathComparer).ToArray();

			try
			{
				foreach (var entry in Packages)
				{
					var package = new PackageResolver.ResolvedPackage { Provider = entry.Provider, Id = entry.Id, Version = entry.Resolved };
					var ok = LocateAll(besides, entry.Managed, package.Managed, package.ManagedKeys)
							 && LocateAll(besides, entry.Resources, package.Resources, package.ManagedKeys)
							 && LocateAll(besides, entry.Native, package.Native);

					if (ok)
					{
						resolved.Add(package);
						continue;
					}

					if (entry.Optional)
						continue;

					missing = PackageResolver.Elevated
						? $"package '{entry.Id} {entry.Resolved}' is not deployed beside the script. {PackageResolver.ElevatedRoute}"
						: $"package '{entry.Id} {entry.Resolved}' is incomplete. Rebuild the artifact, or restore it by running the source script.";
					return false;
				}

				return true;
			}
			catch (Exception error)
			{
				missing = error.Message;
				return false;
			}
		}

		private static bool LocateAll(string[] besides, IEnumerable<Asset> assets, List<string> into,
			Dictionary<string, string> managedKeys = null)
		{
			foreach (var asset in assets)
			{
				if (TryFindDeployed(besides, asset, out var path)
						|| !PackageResolver.Elevated && File.Exists(asset.Source) && Set(asset.Source, out path))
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

					if (DeploymentPaths.Exists(candidate))
						return Set(candidate, out path);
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
		private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
#else
		private static readonly StringComparer PathComparer = StringComparer.Ordinal;
#endif
	}
}
