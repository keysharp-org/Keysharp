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
		/// Package id -> its version and whether it was applied as a directly requested package (loaded) rather than a
		/// dependency (registered only). Re-resolving after a later call replays the same closure; this is what stops it
		/// re-loading and re-reading metadata for work already done.
		/// </summary>
		private static readonly Dictionary<string, (bool Direct, string Version)> applied = new(StringComparer.OrdinalIgnoreCase);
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

		/// <summary>
		/// Backs the <c>#Package</c> directive, from a package manifest among the application's resources or those of a
		/// run-time import, whose packages must have the versions the script already uses.
		/// <para>Nothing is resolved and nothing is restored here: the compiler already did that, and the manifest
		/// records the EXACT versions it type-checked against. That is what makes a built script reproducible — a
		/// floating <c>#Package Foo</c> resolved once, at build time, instead of resolving again on every machine
		/// that runs it and drifting into a <c>MissingMethodException</c> at JIT time.</para>
		/// </summary>
		/// <param name="manifestStream">The package manifest, or null when there is none.</param>
		/// <param name="scriptAssembly">The artifact's bootstrap assembly, whose folder holds its package assets, or null
		/// for a run from source.</param>
		/// <returns>Null, or why a package not marked <c>*i</c> is unavailable, which the caller raises: launch exits, and an
		/// import raises it once it holds no lock.</returns>
		internal static string Load(Stream manifestStream, Assembly scriptAssembly)
		{
			lock (sync)
			{
				label = "#Package";
				// The runtime must use the manifest it was handed rather than querying the optional compiler component:
				// compiled scripts which only consume packages do not need the parser, compiler, or Roslyn installed.
				PackageManifest manifest;
				using (manifestStream)
					manifest = manifestStream == null ? null : PackageManifest.FromStream(manifestStream);

				if (manifest == null)
					return $"{label}: the package manifest is missing or invalid (this is a Keysharp bug, not a script error)";
				foreach (var entry in manifest.Packages)
					if (applied.TryGetValue(PackageKey(entry.Provider, entry.Id), out var done) && !string.Equals(done.Version, entry.Resolved, StringComparison.OrdinalIgnoreCase))
						return $"{label}: package {entry.Id} {entry.Resolved}, which this script uses as {done.Version}.";
				if (!manifest.TryLocate(scriptAssembly, out var resolved, out var missing))
					return $"{label}: {missing}";

				// Only the packages the SCRIPT named. The transitive closure is deliberately excluded from both:
				// from `requested`, because a dependency's exact resolved version is not a constraint the script
				// wrote and would collide with a later Clr.LoadPackage asking for the same id; and from Apply's
				// `wanted`, because that is what marks a package "direct" — marking the whole closure direct would
				// load every dependency eagerly and turn a platform-irrelevant dependency into a fatal startup error.
				var direct = manifest.Direct;
				if (Apply(resolved, direct) is { } failure)
					return failure;
				foreach (var request in direct)
					if (!requested.Any(existing => PackageKey(existing.Provider, existing.Id).Equals(PackageKey(request.Provider, request.Id), StringComparison.OrdinalIgnoreCase)))
						requested.Add(request);
				return null;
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

			// `#Package` itself reports at compile time (the compiler component calls the same method), but
			// its Direct refs do sit in `requested`, so a later Clr.LoadPackage re-resolves the union INCLUDING them,
			// and a floating directive version can be reported here at whatever the union resolves to. Apply still
			// skips reloading anything already applied.
			PackageResolver.ReportResolved(packages, resolved, label);
			if (Apply(resolved, packages) is { } loadFailure)
				_ = Errors.ErrorOccurred(loadFailure, null, ErrorMode.ExitApp);
			return true;
		}

		// ---- loading ----

		/// <summary>
		/// Makes a resolved closure usable. Direct packages are loaded; dependencies are registered by path.
		/// The first lookup miss reads deferred metadata and only a matching type lookup loads the dependency.
		///
		/// Re-resolving after a later <c>Clr.LoadPackage</c> replays the same closure, so packages already applied are
		/// skipped: reloading is idempotent but re-reading every dependency's metadata is not free.
		/// </summary>
		/// <returns>Null, or why a package the script named failed to load.</returns>
		private static string Apply(List<PackageResolver.ResolvedPackage> resolved, List<PackageResolver.PackageRef> wanted)
		{
			InstallHooks();
			// Every package's native libraries are known before any assembly loads, as one package's code may import another's.
			foreach (var path in resolved.SelectMany(pkg => pkg.Native))
				AddNativeAliases(path);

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
						// An assembly whose identity is already loaded from elsewhere (commonly one the shared
						// framework also ships) is not an error — the existing one is used. Anything else is only
						// fatal for a package the script named itself; an unloadable dependency may simply be one
						// this platform never needs, and it stays reachable through the resolving hook if it is.
						if (e is FileLoadException || !direct)
							continue;

						return $"{label}: failed to load \"{path}\" from package {pkg.Id} {pkg.Version}: {e.Message}";
					}
				}

				// Recorded only once the package's assemblies are in hand, so a later LoadPackage never hands back a
				// partial set as if it had succeeded.
				applied[packageKey] = (direct, pkg.Version);
				if (direct) loadedByPackage[packageKey] = loaded.ToArray();
			}
			return null;
		}

		private static string PackageKey(string provider, string id) => provider + "\0" + id;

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

		/// <summary>
		/// A package's native library of <paramref name="name"/>, loaded: in a single-file executable from the store, and otherwise
		/// the file deployed or restored for it, whose own imports are found only beside it and in System32 on Windows. 0 for a name
		/// no package has; throws <see cref="DllNotFoundException"/> when a package's library cannot be loaded, rather than letting
		/// a search find another file of its name.
		/// </summary>
		internal static nint ResolveNative(string name) =>
			!nativeByName.TryGetValue(name ?? "", out var path) ? 0
			: DeploymentPaths.IsCarried(path) ? DeploymentPaths.LoadNative(path)
			: File.Exists(path) ? DeploymentPaths.LoadNativeFile(path)
			: throw new DllNotFoundException($"{path}, the native library {name} of a package, was not found.");

		/// <summary>
		/// Whether a package's assembly resolves the packages' native libraries before .NET's own search, which looks in the
		/// working folder and on the path: above medium integrity, and in a single-file executable, where they are only in the
		/// store. Elsewhere a package loads as it would anywhere, and may resolve its native libraries itself.
		/// </summary>
		internal static bool GuardsNatives => PackageResolver.Elevated || DeploymentPaths.CarriesFiles;

		/// <summary>
		/// Loads a package's assembly and, where <see cref="GuardsNatives"/>, before any of its code runs, has it resolve the
		/// packages' native libraries through <see cref="ResolveNative"/>.
		/// </summary>
		internal static Assembly LoadPackageAssembly(AssemblyLoadContext context, string path)
		{
			var assembly = DeploymentPaths.LoadAssembly(context, path);
			if (GuardsNatives)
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
