using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Keysharp.Components.Scripting;


namespace Keysharp.Internals.Os
{
	/// <summary>
	/// The files of Keysharp's deployment and the one way to read and load them. Below the application folder, an executable built by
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

		internal static string ExistingPath(string root, string relative)
		{
			var path = SafePath(root, relative);
			return Exists(path) ? path : throw new InvalidDataException($"'{relative}', listed by the descriptor in '{root}', is missing.");
		}

		internal static string HashFile(string path)
		{
			using var stream = File.OpenRead(path);
			return Convert.ToHexString(SHA256.HashData(stream));
		}

		internal static bool MatchesHash(string path, string expected)
		{
			try { return HashFile(path).Equals(expected, StringComparison.OrdinalIgnoreCase); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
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

		/// <summary>
		/// Loads the assembly at <paramref name="path"/> into <paramref name="context"/>: a carried one from the executable, once
		/// per context as a load by path is, or else the file. A carried assembly has no <see cref="Assembly.Location"/>.
		/// </summary>
		internal static Assembly LoadAssembly(AssemblyLoadContext context, string path) => payload.Value is { } carried && carried.Find(path) != null
			? carried.Load(context, path) : context.LoadFromAssemblyPath(path);

		/// <summary>The path of Keysharp.Core.dll, virtual when the single-file host serves it from the executable.</summary>
		internal static string CorePath => PathOf(typeof(DeploymentPaths).Assembly);

		internal static string PathOf(Assembly assembly)
		{
			if (assembly == null || assembly.IsDynamic) return null;
			if (!string.IsNullOrEmpty(assembly.Location)) return assembly.Location;
			if (payload.Value is not { } carried) return null;
			if (carried.PathOf(assembly) is { } path) return path;
			path = Path.Combine(AppContext.BaseDirectory, assembly.GetName().Name + ".dll");
			return BundledAssembly(path) == assembly ? path : null;
		}

		/// <summary>The folder Keysharp.Core is in, or that a single-file executable carries it in: the application folder.</summary>
		internal static string RuntimeDirectory => Path.GetDirectoryName(CorePath);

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
		/// others of its folder (<see cref="NativeLibraryStore.LoadNative"/>). Throws
		/// <see cref="DllNotFoundException"/> naming why it cannot.
		/// </summary>
		internal static nint LoadNative(string path) => payload.Value?.Find(path) is { } name && payload.Value.IsNative(name)
			? payload.Value.LoadNative(name) : throw new DllNotFoundException($"{path} is no native library this program carries.");

		/// <summary>The native library a single-file executable carries that a P/Invoke of <paramref name="name"/> means, loaded, or
		/// 0 when it carries none of that name. Throws <see cref="DllNotFoundException"/> when it carries one that cannot be loaded.</summary>
		internal static nint ResolveCarriedNative(string name) =>
			payload.Value?.NativeNamed(name) is { } resource ? payload.Value.LoadNative(resource) : 0;

		private static readonly ConditionalWeakTable<Assembly, object> nativeResolvers = [];

		/// <summary>
		/// Gives <paramref name="assembly"/> <paramref name="resolver"/> for its P/Invokes when it imports a native library that
		/// <paramref name="ours"/> names, so that the library is found before .NET's own search, which looks in the working folder
		/// and on the path. Throws when the assembly resolves its native libraries itself, or would, as such a library would then be
		/// searched for elsewhere.
		/// </summary>
		internal static void UseNativeResolver(Assembly assembly, Func<string, bool> ours, DllImportResolver resolver)
		{
			lock (nativeResolvers) if (nativeResolvers.TryGetValue(assembly, out _)) return;
			if (assembly.IsDynamic || DeclaredMembers.MetadataOf(assembly) is not { } metadata || ImportedNative(metadata, ours) is not { } imported)
				return;
			var refusal = new InvalidOperationException($"{assembly.GetName().Name} imports the native library {imported}, which Keysharp loads for it, "
				+ "but resolves its native libraries itself, which could load another file of that name. Above medium integrity and in an "
				+ "executable built by --compile:exe such an assembly is not used.");
			if (SetsOwnResolver(metadata))
				throw refusal;
			lock (nativeResolvers)
			{
				if (nativeResolvers.TryGetValue(assembly, out _))
					return;
				try
				{
					NativeLibrary.SetDllImportResolver(assembly, resolver);
				}
				catch (InvalidOperationException)
				{
					throw refusal;
				}
				nativeResolvers.Add(assembly, null);
			}
		}

		// The first native library the metadata imports that ours names, or null.
		private static string ImportedNative(MetadataReader metadata, Func<string, bool> ours)
		{
			for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.ModuleRef); row++)
				if (metadata.GetString(metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row)).Name) is var name && ours(name))
					return name;
			return null;
		}

		// Whether the code calls NativeLibrary.SetDllImportResolver, which fails for an assembly given ours first.
		private static bool SetsOwnResolver(MetadataReader metadata)
		{
			foreach (var handle in metadata.MemberReferences)
			{
				var member = metadata.GetMemberReference(handle);
				if (member.Parent.Kind == HandleKind.TypeReference && metadata.GetString(member.Name) == nameof(NativeLibrary.SetDllImportResolver)
						&& metadata.GetTypeReference((TypeReferenceHandle)member.Parent) is var type
						&& metadata.GetString(type.Name) == nameof(NativeLibrary) && metadata.GetString(type.Namespace) == "System.Runtime.InteropServices")
					return true;
			}
			return false;
		}

		/// <summary>
		/// Loads the native library file at <paramref name="path"/>. On Windows its own imports are found only in its folder and
		/// System32, never in the working folder or on the path. Throws <see cref="DllNotFoundException"/> when it cannot.
		/// </summary>
		internal static nint LoadNativeFile(string path)
		{
			path = Path.GetFullPath(path);
#if WINDOWS
			const uint searchDllLoadDir = 0x100, searchSystem32 = 0x800;
			nint handle;
			// NativeLibrary.Load does the same: without it a damaged file opens a modal "Bad Image" box.
			using (new Mapper.Windows.Drive.CriticalErrorsFail())
				handle = LoadLibraryExW(path, 0, searchDllLoadDir | searchSystem32);
			return handle != 0 ? handle
				: throw new DllNotFoundException($"{path} or a library it imports cannot be loaded (error {Marshal.GetLastPInvokeError()}).");
#else
			return NativeLibrary.Load(path);
#endif
		}

#if WINDOWS
		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		private static extern nint LoadLibraryExW(string fileName, nint file, uint flags);
#endif

		// In a single-file executable, an assembly the host serves that imports a native library the executable carries resolves it
		// from there before any search, which could find a file of that name on the path. Packages get theirs from their loader,
		// which knows the native libraries of every package of the program (NuGetPackageLoader).
#pragma warning disable CA2255 // Registered before an assembly that imports a carried library can call it.
		[ModuleInitializer]
#pragma warning restore CA2255
		internal static void ResolveCarriedNatives()
		{
			var core = typeof(DeploymentPaths).Assembly;
			NativeLibrary.SetDllImportResolver(core, (name, owner, search) =>
			{
				var native = Payload.Opening ? 0 : ResolveCarriedNative(name);
				return native != 0 ? native : ResolveSystemNative(name, owner, search);
			});
			nativeResolvers.Add(core, null);
			if (!string.IsNullOrEmpty(core.Location)) return;
			AppDomain.CurrentDomain.AssemblyLoad += (_, loaded) => ResolveCarriedNatives(loaded.LoadedAssembly);
			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) ResolveCarriedNatives(assembly);
		}
		private static void ResolveCarriedNatives(Assembly assembly)
		{
			// The payload is not asked about what loads while it is first opened, the payload itself included, nor about the
			// packages it carries while they are loaded from it.
			if (assembly.IsDynamic || !string.IsNullOrEmpty(assembly.Location) || Payload.Opening || Payload.Loading
					|| AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.Default || payload.Value is not { } carried
					|| carried.PathOf(assembly) != null)
				return;
			UseNativeResolver(assembly, name => carried.NativeNamed(name) != null,
				(name, owner, search) => ResolveCarriedNative(name) is var native && native != 0 ? native : ResolveSystemNative(name, owner, search));
		}

		private static nint ResolveSystemNative(string name, Assembly assembly, DllImportSearchPath? search)
		{
#if LINUX
			if (name is "libkeysharp-input.so.1" or "libkeysharp-desktop.so.1")
			{
				if (NativeLibrary.TryLoad(name, assembly, search, out var loaded)) return loaded;
				return ResolveNativeFallback(name);
			}
#endif
			return 0;
		}

#if LINUX
		internal static nint ResolveNativeFallback(string name) =>
			name is "libkeysharp-input.so.1" or "libkeysharp-desktop.so.1"
				&& NativeLibrary.TryLoad(Path.Combine("/run/current-system/sw/lib", name), out var loaded) ? loaded : 0;
#endif
		/// <summary>Where a single-file executable carries a copy of its program, which a run-time import compiles against.</summary>
		internal const string ProgramCopy = ".keysharp/program.dll";

		/// <summary>
		/// The image of <paramref name="program"/>, the program a single-file executable runs, from the copy it carries, when that
		/// copy is the loaded program by its module version id; otherwise null. Null too outside such an executable.
		/// </summary>
		internal static byte[] CarriedProgram(Assembly program)
		{
			if (payload.Value is not { } carried || carried.Find(Path.Combine(AppContext.BaseDirectory, ProgramCopy)) is not { } name)
				return null;
			var image = carried.ReadResource(name);
			try
			{
				using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
				var metadata = pe.GetMetadataReader();
				return metadata.GetGuid(metadata.GetModuleDefinition().Mvid) == program.ManifestModule.ModuleVersionId ? image : null;
			}
			catch (BadImageFormatException)
			{
				return null;
			}
		}

		/// <summary>Whether this process is a single-file executable that carries files of its own.</summary>
		internal static bool CarriesFiles => payload.Value != null;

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
		private static bool IsNativeBinary(string path)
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
			if (magic[0] == 0x7F && magic[1] == 'E' && magic[2] == 'L' && magic[3] == 'F'
					|| BitConverter.ToUInt32(magic) is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE)
				return true;
			if (!(magic[0] == 0xCA && magic[1] == 0xFE && magic[2] == 0xBA && magic[3] == 0xBE))
				return false;
			// A universal Mach-O file counts its architectures where a Java class file has its version, 45 or more.
			Span<byte> count = stackalloc byte[4];
			return stream.ReadAtLeast(count, 4, throwOnEndOfStream: false) == 4 && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(count) < 20;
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
				return NativeLibraryStore.LoadNative(group, Path.GetFileName(resource));
			});

			internal byte[] ReadResource(string name)
			{
				using var stream = Assembly.GetManifestResourceStream(name);
				var bytes = new byte[stream.Length];
				stream.ReadExactly(bytes);
				return bytes;
			}

			/// <summary>Whether this thread is loading an assembly from the payload.</summary>
			internal static bool Loading => loading;

			/// <summary>Whether this thread is opening the payload, which no load it causes may ask for again.</summary>
			internal static bool Opening => opening;

			[ThreadStatic] private static bool opening;

			internal Assembly Assembly { get; }

			// Keysharp.Core has a file everywhere except inside a single-file executable, whose .NET host serves the payload from
			// the executable by name, before any file of that name.
			internal static Payload Open()
			{
				if (!string.IsNullOrEmpty(typeof(DeploymentPaths).Assembly.Location))
					return null;
				opening = true;
				try
				{
					var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(PayloadName));
					return string.IsNullOrEmpty(assembly.Location) ? new(assembly) : null;
				}
				catch (Exception error) when (error is FileNotFoundException or FileLoadException or BadImageFormatException)
				{
					return null;
				}
				finally { opening = false; }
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
