using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Os
{
	/// <summary>
	/// The files of Keysharp's deployment: path checks for files deployed below a folder, the content hashes that detect
	/// changed files, and the one way to read and load them. Below the application folder, a single-file executable built by
	/// --compile:exe also has the files it carries inside itself: its scripting components, package providers and package
	/// assets, which are read and loaded from there and never written to disk.
	/// </summary>
	internal static class DeploymentPaths
	{
		/// <summary>The assembly a single-file executable keeps its carried files in, as manifest resources named by their
		/// path relative to the application folder. Keysharp writes it; the .NET host serves it from the executable.</summary>
		internal const string PayloadName = "Keysharp.Deployment";

		private static readonly Lazy<Payload> payload = new(Payload.Open);

		/// <summary>Whether <paramref name="relative"/> names a file below whatever folder it is combined with.</summary>
		internal static bool IsSafeRelative(string relative) =>
			!string.IsNullOrEmpty(relative) && !Path.IsPathRooted(relative) && !(OperatingSystem.IsWindows() && relative.Contains(':'))
			&& !relative.Split('/', '\\').Contains("..");

		internal static string SafePath(string root, string relative) => IsSafeRelative(relative)
			? Path.GetFullPath(Path.Combine(root, relative))
			: throw new InvalidDataException($"'{relative}' is not a path inside the deployment.");

		/// <summary>The file <paramref name="relative"/> names below <paramref name="root"/>, which must exist.</summary>
		internal static string ExistingPath(string root, string relative) => IsSafeRelative(relative)
			&& Path.GetFullPath(Path.Combine(root, relative)) is var path && Exists(path)
			? path : throw new InvalidDataException($"'{relative}', listed by the descriptor in '{root}', is missing or outside that folder.");

		internal static bool MatchesHash(string path, string expected)
		{
			try { return HashFile(path).Equals(expected, StringComparison.OrdinalIgnoreCase); }
			catch { return false; }
		}

		internal static string HashFile(string path)
		{
			using var stream = File.OpenRead(path);
			return Convert.ToHexString(SHA256.HashData(stream));
		}

		/// <summary>Whether a single-file executable carries the file at <paramref name="path"/> inside itself.</summary>
		internal static bool IsCarried(string path) => payload.Value?.Find(path) != null;

		/// <summary>Whether the deployment has the file at <paramref name="path"/>, carried or on disk.</summary>
		internal static bool Exists(string path) => payload.Value?.Find(path) != null || File.Exists(path);

		/// <summary>The deployment's file at <paramref name="path"/>: the carried one, or else the one on disk.</summary>
		internal static Stream OpenRead(string path) => payload.Value?.Find(path) is { } name
			? payload.Value.Assembly.GetManifestResourceStream(name) : File.OpenRead(path);

		internal static string ReadAllText(string path)
		{
			using var reader = new StreamReader(OpenRead(path));
			return reader.ReadToEnd();
		}

		internal static byte[] ReadAllBytes(string path)
		{
			using var stream = OpenRead(path);
			var bytes = new byte[stream.Length];
			stream.ReadExactly(bytes);
			return bytes;
		}

		/// <summary>
		/// Loads the assembly at <paramref name="path"/> into <paramref name="context"/>: a carried one from the executable, once
		/// per context as a load by path is, or else the file. A carried assembly has no <see cref="Assembly.Location"/>.
		/// </summary>
		internal static Assembly LoadAssembly(AssemblyLoadContext context, string path) => payload.Value is { } carried && carried.Find(path) != null
			? carried.Load(context, path) : context.LoadFromAssemblyPath(path);

		/// <summary>
		/// Where <paramref name="assembly"/> is in the deployment: its file, or in a single-file executable the path below the
		/// application folder that the executable carries it at. Null for an assembly that is neither, as one compiled in memory.
		/// </summary>
		internal static string PathOf(Assembly assembly)
		{
			if (assembly == null || assembly.IsDynamic)
				return null;
			if (assembly.Location is { Length: > 0 } location)
				return location;
			if (payload.Value is not { } carried)
				return null;
			if (carried.PathOf(assembly) is { } loaded)
				return loaded;
			// The .NET host runs an executable's program from the assembly named after the executable.
			var entry = assembly == Assembly.GetEntryAssembly();
			var path = Path.Combine(AppContext.BaseDirectory, (entry ? Path.GetFileNameWithoutExtension(Environment.ProcessPath) : assembly.GetName().Name) + ".dll");
			return entry || BundledAssembly(path) == assembly ? path : null;
		}

		/// <summary>The folder Keysharp.Core is in, or that a single-file executable carries it in: the application folder.</summary>
		internal static string RuntimeDirectory => Path.GetDirectoryName(PathOf(typeof(DeploymentPaths).Assembly));

		/// <summary>
		/// The assembly that a single-file executable's .NET host serves from the executable for <paramref name="path"/>, as it
		/// serves Keysharp.Core and its dependencies, loaded by name. Null for any other path.
		/// </summary>
		internal static Assembly BundledAssembly(string path)
		{
			if (payload.Value is not { } carried || carried.Relative(path) is not { } relative || relative.Contains('/')
					|| !relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || carried.Find(path) != null || File.Exists(path))
				return null;
			try
			{
				var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(relative[..^4]));
				return string.IsNullOrEmpty(assembly.Location) ? assembly : null;
			}
			catch (Exception error) when (error is FileNotFoundException or FileLoadException or BadImageFormatException)
			{
				return null;
			}
		}

		/// <summary>
		/// Loads the native library a single-file executable carries at <paramref name="path"/>, written to the store with the
		/// others of its folder (<see cref="Keysharp.Internals.Scripting.CompiledStore.LoadNative"/>). Throws
		/// <see cref="DllNotFoundException"/> naming why it cannot.
		/// </summary>
		internal static nint LoadNative(string path) => payload.Value?.Find(path) is { } name && payload.Value.IsNative(name)
			? payload.Value.LoadNative(name) : throw new DllNotFoundException($"{path} is no native library this program carries.");

		/// <summary>The native library a single-file executable carries that a P/Invoke of <paramref name="name"/> means, loaded, or
		/// 0 when it carries none of that name.</summary>
		private static nint ResolveCarriedNative(string name) =>
			payload.Value?.NativeNamed(name) is { } resource ? payload.Value.LoadNative(resource) : 0;

		// In a single-file executable, an assembly the host serves that imports a native library the executable carries resolves it
		// from there before any search, which could find a file of that name on the path. Packages, which may set a resolver of
		// their own, resolve theirs through their loader's resolving event instead (NuGetPackageLoader.ResolveNative).
#pragma warning disable CA2255 // Registered before an assembly that imports a carried library can call it.
		[ModuleInitializer]
#pragma warning restore CA2255
		internal static void ResolveCarriedNatives()
		{
			if (!string.IsNullOrEmpty(typeof(DeploymentPaths).Assembly.Location))
				return;
			AppDomain.CurrentDomain.AssemblyLoad += (_, loaded) => ResolveCarriedNatives(loaded.LoadedAssembly);
			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
				ResolveCarriedNatives(assembly);
		}

		private static unsafe void ResolveCarriedNatives(Assembly assembly)
		{
			// The payload itself is loaded while it is first opened.
			if (assembly.IsDynamic || !string.IsNullOrEmpty(assembly.Location) || assembly.GetName().Name == PayloadName || Payload.Loading
					|| AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.Default || payload.Value is not { } carried
					|| carried.PathOf(assembly) != null || !assembly.TryGetRawMetadata(out var blob, out var length))
				return;
			var metadata = new MetadataReader(blob, length);
			for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.ModuleRef); row++)
				if (carried.NativeNamed(metadata.GetString(metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row)).Name)) != null)
				{
					try
					{
						NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => ResolveCarriedNative(name));
					}
					catch (InvalidOperationException)
					{
					}
					return;
				}
		}

		/// <summary>
		/// Whether a single-file executable carries the support file deployed at <paramref name="relative"/> in its payload rather
		/// than as a file of the executable: Keysharp's components and providers, the package assets and every native library.
		/// Keysharp.Core and its managed dependencies are files of the executable, which the host serves.
		/// </summary>
		internal static bool IsPayloadFile(string relative, string source)
		{
			relative = relative.Replace('\\', '/');
			return IsNativeBinary(source)
				|| new[] { Keysharp.Internals.Scripting.ScriptingComponentRegistry.RelativeRoot, PackageProviderRegistry.RelativeRoot, PackageManifest.DeployedRoot }
					.Any(root => relative.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>A native library as the .NET bundler tells one: a PE image without metadata, or an ELF or Mach-O file.</summary>
		internal static bool IsNativeBinary(string path)
		{
			using var stream = File.OpenRead(path);
			Span<byte> magic = stackalloc byte[4];
			if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4)
				return false;
			if (magic[0] == 'M' && magic[1] == 'Z')
			{
				stream.Position = 0;
				try
				{
					using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
					return !pe.HasMetadata;
				}
				catch (BadImageFormatException) { return false; }
			}
			return magic[0] == 0x7F && magic[1] == 'E' && magic[2] == 'L' && magic[3] == 'F'
				|| BitConverter.ToUInt32(magic) is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
		}

		/// <summary>
		/// Writes the payload assembly to <paramref name="output"/>, holding <paramref name="files"/> each by its path relative to
		/// the application folder. It holds no code: only the files, which a running executable maps from itself.
		/// </summary>
		internal static void WritePayload(string output, IEnumerable<ScriptSupportFile> files)
		{
			var metadata = new MetadataBuilder();
			var resources = new BlobBuilder();
			foreach (var file in files.OrderBy(file => file.RelativePath.Replace('\\', '/'), StringComparer.Ordinal))
			{
				var bytes = File.ReadAllBytes(file.Source);
				// A native library is marked private, which is how a running executable tells one.
				_ = metadata.AddManifestResource(IsNativeBinary(file.Source) ? ManifestResourceAttributes.Private : ManifestResourceAttributes.Public,
					metadata.GetOrAddString(file.RelativePath.Replace('\\', '/')), default, (uint)resources.Count);
				resources.WriteInt32(bytes.Length);
				resources.WriteBytes(bytes);
				resources.Align(8);
			}
			// Named by its content, so that the same files give the same executable.
			var content = SHA256.HashData(resources.ToArray());
			var id = new Guid(content.AsSpan(0, 16));
			_ = metadata.AddModule(0, metadata.GetOrAddString(PayloadName + ".dll"), metadata.GetOrAddGuid(id), default, default);
			_ = metadata.AddAssembly(metadata.GetOrAddString(PayloadName), new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.Sha1);
			_ = metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default,
				MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
			var image = new BlobBuilder();
			_ = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage),
				new MetadataRootBuilder(metadata), new BlobBuilder(), managedResources: resources, flags: CorFlags.ILOnly,
				deterministicIdProvider: _ => new BlobContentId(id, BitConverter.ToUInt32(content, 16))).Serialize(image);
			using var stream = File.Create(output);
			image.WriteContentTo(stream);
		}

		/// <summary>The files a single-file executable carries, in its payload assembly.</summary>
		private sealed class Payload
		{
			private readonly string root = AppContext.BaseDirectory;
			private readonly Dictionary<string, string> names = new(PathComparer);
			private readonly ConditionalWeakTable<AssemblyLoadContext, ConcurrentDictionary<string, Assembly>> loaded = [];
			private readonly ConditionalWeakTable<Assembly, string> paths = [];
			// The native libraries, each by every name a P/Invoke may use for it, and those loaded.
			private readonly Dictionary<string, string> nativeNames = new(StringComparer.OrdinalIgnoreCase);
			private readonly HashSet<string> natives = new(PathComparer);
			private readonly ConcurrentDictionary<string, nint> loadedNatives = new(PathComparer);
			[ThreadStatic] private static bool loading;

			private unsafe Payload(Assembly assembly)
			{
				Assembly = assembly;
				foreach (var name in assembly.GetManifestResourceNames())
					names[name] = name;
				if (!assembly.TryGetRawMetadata(out var blob, out var length))
					return;
				var metadata = new MetadataReader(blob, length);
				foreach (var handle in metadata.ManifestResources)
				{
					var resource = metadata.GetManifestResource(handle);
					if ((resource.Attributes & ManifestResourceAttributes.VisibilityMask) != ManifestResourceAttributes.Private)
						continue;
					var name = metadata.GetString(resource.Name);
					_ = natives.Add(name);
					foreach (var alias in NuGetPackageLoader.NativeAliasesFor(name))
						_ = nativeNames.TryAdd(alias, name);
				}
			}

			internal bool IsNative(string resource) => natives.Contains(resource);

			/// <summary>The native library a P/Invoke of <paramref name="name"/> means, or null.</summary>
			internal string NativeNamed(string name) => !string.IsNullOrEmpty(name) && nativeNames.TryGetValue(name, out var resource) ? resource : null;

			internal nint LoadNative(string resource) => loadedNatives.GetOrAdd(resource, _ =>
			{
				var folder = Path.GetDirectoryName(resource) ?? "";
				var group = natives.Where(native => PathComparer.Equals(Path.GetDirectoryName(native) ?? "", folder))
					.Select(native => (Path.GetFileName(native), ReadResource(native))).ToArray();
				return Keysharp.Internals.Scripting.CompiledStore.LoadNative(group, Path.GetFileName(resource));
			});

			private byte[] ReadResource(string name)
			{
				using var stream = Assembly.GetManifestResourceStream(name);
				var bytes = new byte[stream.Length];
				stream.ReadExactly(bytes);
				return bytes;
			}

			/// <summary>Whether this thread is loading an assembly from the payload.</summary>
			internal static bool Loading => loading;

			internal Assembly Assembly { get; }

			// Keysharp.Core has a file everywhere except inside a single-file executable, whose .NET host serves the payload from
			// the executable by name, before any file of that name.
			internal static Payload Open()
			{
				if (!string.IsNullOrEmpty(typeof(DeploymentPaths).Assembly.Location))
					return null;
				try
				{
					var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(PayloadName));
					return string.IsNullOrEmpty(assembly.Location) ? new(assembly) : null;
				}
				catch (Exception error) when (error is FileNotFoundException or FileLoadException or BadImageFormatException)
				{
					return null;
				}
			}

			/// <summary><paramref name="path"/> relative to the application folder with '/' separators, or null outside it.</summary>
			internal string Relative(string path)
			{
				if (string.IsNullOrEmpty(path))
					return null;
				var full = Path.GetFullPath(path);
				return full.Length > root.Length && full.StartsWith(root, PathComparison) ? full[root.Length..].Replace('\\', '/') : null;
			}

			/// <summary>The resource that carries <paramref name="path"/>, or null.</summary>
			internal string Find(string path) => Relative(path) is { } relative && names.TryGetValue(relative, out var name) ? name : null;

			internal Assembly Load(AssemblyLoadContext context, string path) =>
				loaded.GetOrCreateValue(context).GetOrAdd(Path.GetFullPath(path), full =>
				{
					using var stream = Assembly.GetManifestResourceStream(Find(full));
					loading = true;
					try
					{
						var assembly = context.LoadFromStream(stream);
						paths.AddOrUpdate(assembly, full);
						return assembly;
					}
					finally { loading = false; }
				});

			internal string PathOf(Assembly assembly) => paths.TryGetValue(assembly, out var path) ? path : null;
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
