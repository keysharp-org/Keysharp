using Keysharp.Builtins;
using KsDebug = Keysharp.Builtins.Debug;
namespace Keysharp.Internals.Os
{
	/// <summary>
	/// The RUNTIME half of packages: for <c>#Package</c> it reads the manifest the compiler embedded and applies the
	/// pinned closure (resolution and any restore happened at BUILD time, in <c>PackageResolver</c>); only
	/// <c>Clr.LoadPackage</c> may still resolve — and restore — in this process, because an imperative call at run
	/// time is the one place where fetching a missing package is what the user asked for.
	/// See docs/design-nuget-packages.md for why.
	/// </summary>
	internal static class NuGetPackageLoader
	{
		private static readonly Lock sync = new();

		// The two maps below are read by the AssemblyLoadContext hooks, which fire on any thread and at any time —
		// including while this class holds `sync` for the duration of a restore (up to RestoreTimeoutMs). They are
		// therefore concurrent rather than guarded by `sync`, so a resolution on another thread is never blocked
		// behind a network operation.
		/// <summary>Assembly name/culture -> path, for the whole resolved closure. Dependencies are resolvable, not surfaced.</summary>
		private static readonly ConcurrentDictionary<string, string> managedByName = new(StringComparer.OrdinalIgnoreCase);
		internal static string[] ManagedPaths => managedByName.Values
			.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();

		/// <summary>Native library name (several spellings per file — see <see cref="AddNativeAliases"/>) -> path.</summary>
		private static readonly ConcurrentDictionary<string, string> nativeByName = new(StringComparer.OrdinalIgnoreCase);

		private static bool hooksInstalled;

		/// <summary>
		/// What to call this feature in messages, so a script that only used <c>Clr.LoadPackage</c> is never told a
		/// directive it does not contain failed. Set by both entry points, under <see cref="sync"/>.
		/// </summary>
		private static string label = "#Package";

		/// <summary>
		/// Every package requested so far in this process, from <c>#Package</c> and <c>Clr.LoadPackage</c> alike. A
		/// later request resolves the UNION of this and itself rather than its own island: resolution is whole-graph,
		/// so two independent resolutions can pick different versions of a shared dependency and try to load both.
		/// The directive avoids this by construction (one batched call); the runtime API cannot, so it accumulates.
		/// </summary>
		private static readonly List<PackageResolver.PackageRef> requested = [];

		/// <summary>Package id -> the managed assembly paths that package itself contributed, for LoadPackage's return.</summary>
		private static readonly Dictionary<string, List<string>> assembliesByPackage = new(StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Package id -> its version and whether it was applied as a directly requested package (loaded) rather than a dependency
		/// (registered only). Re-resolving after a later call replays the same closure; this is what stops it
		/// re-loading and re-reading metadata for work already done.
		/// </summary>
		private static readonly Dictionary<string, (string Version, bool Direct)> applied = new(StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<string, Assembly[]> loadedByPackage = new(StringComparer.OrdinalIgnoreCase);
		/// <summary>
		/// Resets bookkeeping so a test starts from a known state. Package content and already-loaded assemblies are
		/// untouched — .NET cannot unload them.
		/// </summary>
		internal static void ResetForTests()
		{
			lock (sync)
			{
				requested.Clear();
				applied.Clear();
				loadedByPackage.Clear();
				assembliesByPackage.Clear();
				managedByName.Clear();
				nativeByName.Clear();
				label = "#Package";
				PackageResolver.ResetCounters();
			}
		}

		internal static bool Load(Stream manifest, Assembly scriptAssembly, ErrorMode failureMode = ErrorMode.ExitApp)
			=> Load(PackageManifest.FromStream(manifest), scriptAssembly, failureMode);

		internal static bool TryLoad(Stream manifest, Assembly scriptAssembly, out string failure, string errorLabel = "#Package")
			=> TryLoad(PackageManifest.FromStream(manifest), scriptAssembly, out failure, errorLabel);

		private static bool Load(PackageManifest manifest, Assembly scriptAssembly, ErrorMode failureMode)
		{
			if (TryLoad(manifest, scriptAssembly, out var failure)) return true;
			_ = Errors.ErrorOccurred(failure, null, failureMode);
			return false;
		}

		private static bool TryLoad(PackageManifest manifest, Assembly scriptAssembly, out string failure, string errorLabel = "#Package")
		{
			lock (sync)
			{
				label = errorLabel;
				if (manifest == null)
				{
					failure = $"{label}: this script declares packages but carries no package manifest "
						+ "(this is a Keysharp bug, not a script error)";
					return false;
				}
				foreach (var entry in manifest.Packages)
					if (VersionConflict(entry.Provider, entry.Id, entry.Resolved) is { } conflict)
					{
						failure = conflict;
						return false;
					}

				if (!manifest.TryLocate(scriptAssembly, out var resolved, out var missing))
				{
					failure = $"{label}: {missing}";
					return false;
				}

				// Pinned transitive versions are not new request constraints. Eagerly load only direct
				// packages, so an unused platform dependency cannot become a fatal startup error.
				var direct = manifest.Direct;
				requested.AddRange(direct);
				return Apply(resolved, direct, out failure);
			}
		}

		/// <summary>
		/// Backs <c>Clr.LoadPackage</c>. Returns the named package's own managed assemblies, null when an optional
		/// package could not be made available, and sets <paramref name="error"/> when a required one could not.
		/// </summary>
		internal static Assembly[] LoadOne(string id, string version, bool optional, out string error)
		{
			lock (sync)
			{
				label = "Clr.LoadPackage";
				var providerName = "nuget";
				var colon = id?.IndexOf(':') ?? -1;

				if (colon > 0)
				{
					providerName = id[..colon];
					id = id[(colon + 1)..];
				}

				if (!PackageProviderRegistry.IsValidProviderName(providerName))
				{
					error = $"{label}: '{providerName}' is not a valid package provider name";
					return null;
				}
				var key = PackageKey(providerName, id);
				if (applied.GetValueOrDefault(key).Direct && string.IsNullOrWhiteSpace(version))
					return GetAppliedAssemblies(key, id, optional, out error);

				if (!PackageProviderRegistry.TryGet(providerName, out var provider, out var providerFailure))
				{
					if (optional)
					{
						error = null;
						_ = KsDebug.OutputDebug($"{label}: optional package provider '{providerName}' is not available, continuing without '{id}'");
						return null;
					}

					error = $"{label}: {providerFailure}";
					return null;
				}

				if (!provider.IsValidPackageId(id))
				{
					error = $"{label}: '{id}' is not a valid package name for provider '{providerName}'";
					return null;
				}

				if (!provider.TryNormalizeVersion(version, out var range, out var verr))
				{
					error = $"{label}: {verr} for package '{id}'";
					return null;
				}
				if (applied.GetValueOrDefault(key).Direct && requested.Any(request =>
					PackageKey(request.Provider, request.Id).Equals(key, StringComparison.OrdinalIgnoreCase)
					&& request.Version.Equals(range, StringComparison.OrdinalIgnoreCase)))
					return GetAppliedAssemblies(key, id, optional, out error);

				if (!Add([new PackageResolver.PackageRef(id, range, optional, providerName)], out error))
					return null;

				return GetAppliedAssemblies(key, id, optional, out error);
			}
		}

		private static Assembly[] GetAppliedAssemblies(string key, string id, bool optional, out string error)
		{
			error = null;
			if (!optional)
				for (var i = 0; i < requested.Count; i++)
					if (PackageKey(requested[i].Provider, requested[i].Id).Equals(key, StringComparison.OrdinalIgnoreCase))
						requested[i] = requested[i] with { Optional = false };
			if (!assembliesByPackage.TryGetValue(key, out var paths) || paths.Count == 0)
			{
				if (!optional) error = $"{label}: '{id}' resolved but contributed no assemblies for this framework.";
				return null;
			}
			return loadedByPackage.TryGetValue(key, out var loaded) && loaded.Length > 0 ? loaded : null;
		}

		/// <summary>
		/// Folds <paramref name="incoming"/> into <see cref="requested"/> and resolves the union. Returns false with a
		/// reason when a required package could not be made available; the additions are rolled back in that case, so a
		/// caught error does not poison every later call with a set that is known to fail. Caller holds <see cref="sync"/>.
		/// </summary>
		private static bool Add(List<PackageResolver.PackageRef> incoming, out string error)
		{
			error = null;

			if (incoming.Count == 0)
				return true;

			var restore = new List<PackageResolver.PackageRef>(requested);

			foreach (var p in incoming)
			{
				var i = requested.FindIndex(r => r.Provider.Equals(p.Provider, StringComparison.OrdinalIgnoreCase)
					&& r.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase));

				if (i < 0)
					requested.Add(p);
				else if (!requested[i].Version.Equals(p.Version, StringComparison.OrdinalIgnoreCase))
				{
					error = $"{label}: '{p.Id}' was already requested as version '{requested[i].Version}' and is now requested as '{p.Version}'";
					return Rollback(restore);
				}
				else if (!p.Optional)
					requested[i] = p;   // asking again without `*i` promotes it: the stricter requirement wins
			}

			if (TryLoadSet(requested, out error))
				return true;

			// A `*i` package that cannot be resolved must not stop the script — but resolution is whole-graph (see
			// `requested`), so one unavailable optional package fails the restore for the required ones too. Drop the
			// optional packages and resolve the remainder as its own set (its own cache entry, since the set differs).
			var required = requested.Where(p => !p.Optional).ToList();

			if (required.Count != requested.Count && (required.Count == 0 || TryLoadSet(required, out error)))
			{
				// `error` still holds the failure from the full-set attempt above, and an all-optional set reaches here
				// without overwriting it. Clearing it is what keeps an unavailable optional package non-fatal.
				error = null;
				_ = KsDebug.OutputDebug($"{label}: optional package(s) not available, continuing without: "
													   + string.Join(", ", requested.Where(p => p.Optional).Select(p => p.Id)));
				return true;
			}

			return Rollback(restore);

			static bool Rollback(List<PackageResolver.PackageRef> to)
			{
				requested.Clear();
				requested.AddRange(to);
				return false;
			}
		}

		/// <summary>
		/// Resolves and loads exactly this package set, or reports why it could not. Never fatal — the caller decides,
		/// because an unavailable <c>*i</c> package is recoverable and a required one is not.
		/// </summary>
		private static bool TryLoadSet(List<PackageResolver.PackageRef> packages, out string failure)
		{
			// Restore is allowed here: this is the running script's own process, which is the one place where
			// fetching a missing package is what the user asked for. The compiler resolves offline (see
			// PackageResolver.TryResolve) precisely because a syntax check is not.
			if (!PackageResolver.TryResolve(packages, allowRestore: true, label, out var resolved, out failure))
				return false;
			foreach (var package in resolved)
				if ((failure = VersionConflict(package.Provider, package.Id, package.Version)) != null) return false;

			// `#Package` itself reports at compile time (the compiler component calls the same method), but
			// its Direct refs do sit in `requested`, so a later Clr.LoadPackage re-resolves the union INCLUDING them,
			// and a floating directive version can be reported here at whatever the union resolves to. Apply still
			// skips reloading anything already applied.
			PackageResolver.ReportResolved(packages, resolved, label);
			return Apply(resolved, packages, out failure);
		}

		// ---- loading ----

		/// <summary>
		/// Makes a resolved closure usable. Direct packages are loaded; dependencies are registered by path.
		/// The first lookup miss reads deferred metadata and only a matching type lookup loads the dependency.
		///
		/// Re-resolving after a later <c>Clr.LoadPackage</c> replays the same closure, so packages already applied are
		/// skipped: reloading is idempotent but re-reading every dependency's metadata is not free.
		/// </summary>
		private static bool Apply(List<PackageResolver.ResolvedPackage> resolved, List<PackageResolver.PackageRef> wanted,
			out string failure)
		{
			failure = null;
			InstallHooks();

			foreach (var path in resolved.SelectMany(package => package.Native)) AddNativeAliases(path);
			foreach (var pkg in resolved)
			{
				var packageKey = PackageKey(pkg.Provider, pkg.Id);
				var direct = wanted.Any(r => r.Provider.Equals(pkg.Provider, StringComparison.OrdinalIgnoreCase)
					&& r.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase));

				// Skip what is already done, but a package first seen as a dependency and later named directly still
				// has to be loaded rather than left deferred, so only a same-or-weaker repeat is skipped.
				if (applied.TryGetValue(packageKey, out var done) && (done.Direct || !direct))
					continue;

				foreach (var path in pkg.Managed.Concat(pkg.Resources))
					managedByName[pkg.ManagedKeys.GetValueOrDefault(path) ?? ManagedKeyFor(path)] = path;

				// What this package itself contributed, so Clr.LoadPackage can hand back exactly those assemblies
				// rather than the whole closure.
				assembliesByPackage[packageKey] = pkg.Managed;
				var loaded = new List<Assembly>();

				foreach (var path in pkg.Managed)
				{
					if (!direct)
					{
						TypeResolver.RegisterDeferredAssembly(path);
						continue;
					}

					try
					{
						loaded.Add(LoadPackageAssembly(AssemblyLoadContext.Default, path));
					}
					catch (Exception e)
					{
						// Reuse an assembly identity already loaded from another path or the shared framework.
						if (e is FileLoadException)
							continue;

						failure = $"{label}: failed to load \"{path}\" from package {pkg.Id} {pkg.Version}: {e.Message}";
						return false;
					}
				}

				// Marking an incomplete package as applied would let a later LoadPackage return a partial set as successful.
				applied[packageKey] = (pkg.Version, direct);
				if (direct) loadedByPackage[packageKey] = loaded.ToArray();
			}
			return true;
		}

		private static string PackageKey(string provider, string id) => provider + "\0" + id;
		private static string VersionConflict(string provider, string id, string version) =>
			applied.TryGetValue(PackageKey(provider, id), out var done) && !string.Equals(done.Version, version, StringComparison.OrdinalIgnoreCase)
				? $"{label}: package {id} {version}, which this script uses as {done.Version}." : null;

		/// <summary>
		/// Registers the spellings a P/Invoke might use for one native file: DllImport("e_sqlite3") and
		/// DllImport("libfoo.so.1") both have to find their file, and on Unix the "lib" prefix is conventionally
		/// dropped in source.
		/// </summary>
		internal static void AddNativeAliases(string path)
		{
			foreach (var alias in NativeAliasesFor(path))
				nativeByName[alias] = path;
		}

		/// <summary>The spellings a DllImport might use for one native file. Pure, so it is unit-testable.</summary>
		internal static List<string> NativeAliasesFor(string path)
		{
			var file = Path.GetFileName(path);
			var stem = Path.GetFileNameWithoutExtension(file);
			var aliases = new List<string> { file, stem };
			var soIdx = file.IndexOf(".so.", StringComparison.Ordinal);

			if (soIdx > 0)
			{
				stem = file.Substring(0, soIdx);
				aliases.Add(stem + ".so");
				aliases.Add(stem);
			}

			if (stem.StartsWith("lib", StringComparison.Ordinal) && stem.Length > 3)
				aliases.Add(stem.Substring(3));

			return aliases.Distinct().ToList();
		}

		internal static string ManagedKeyFor(string path)
		{
			try { return ManagedKey(AssemblyName.GetAssemblyName(path)); }
			catch
			{
				var culture = new DirectoryInfo(Path.GetDirectoryName(path) ?? "").Name;
				return Path.GetFileNameWithoutExtension(path) + "\0" + culture;
			}
		}

		private static string ManagedKey(AssemblyName name) =>
			(name.Name ?? "") + "\0" + (name.CultureName ?? "");

		internal static nint ResolveNative(string name) =>
			!nativeByName.TryGetValue(name ?? "", out var path) ? 0
			: DeploymentPaths.IsCarried(path) ? DeploymentPaths.LoadNative(path)
			: File.Exists(path) ? DeploymentPaths.LoadNativeFile(path)
			: throw new DllNotFoundException($"{path}, the native library {name} of a package, was not found.");

		internal static Assembly LoadPackageAssembly(AssemblyLoadContext context, string path)
		{
			var assembly = DeploymentPaths.LoadAssembly(context, path);
			if (PackageResolver.Elevated || DeploymentPaths.CarriesFiles)
				DeploymentPaths.UseNativeResolver(assembly, name => nativeByName.ContainsKey(name), (name, _, _) => ResolveNative(name));
			return assembly;
		}
		private static void InstallHooks()
		{
			if (hooksInstalled)
				return;

			hooksInstalled = true;

			AssemblyLoadContext.Default.Resolving += (ctx, name) =>
				managedByName.TryGetValue(ManagedKey(name), out var path) && DeploymentPaths.Exists(path)
				? LoadPackageAssembly(ctx, path)
				: null;
			AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) => ResolveNative(name);
		}

	}
}
