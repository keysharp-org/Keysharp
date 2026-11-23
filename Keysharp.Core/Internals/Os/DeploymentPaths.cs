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
		/// Where the .NET host extracted a native library that a single-file executable carries for <paramref name="path"/>, or
		/// null. The host adds the folder of each native library in the executable's dependency manifest to the native search
		/// directories, and that folder ends with the library's own folder below the application folder.
		/// </summary>
		internal static string ExtractedNative(string path)
		{
			if (payload.Value is not { } carried || carried.Relative(path) is not { } relative
					|| AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is not string directories)
				return null;
			var folder = Path.DirectorySeparatorChar + Path.GetDirectoryName(relative.Replace('/', Path.DirectorySeparatorChar));
			foreach (var directory in directories.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
				if (Path.TrimEndingDirectorySeparator(directory).EndsWith(folder, PathComparison)
						&& Path.Combine(directory, Path.GetFileName(path)) is var extracted && File.Exists(extracted))
					return extracted;
			return null;
		}

		/// <summary>
		/// Whether a single-file executable carries the support file deployed at <paramref name="relative"/> in its payload rather
		/// than as a file of the executable: Keysharp's components and providers and the package assets, except native libraries,
		/// which the .NET host extracts. Keysharp.Core and its dependencies are files of the executable, which the host serves.
		/// </summary>
		internal static bool IsPayloadFile(string relative, string source)
		{
			relative = relative.Replace('\\', '/');
			return new[] { Keysharp.Internals.Scripting.ScriptingComponentRegistry.RelativeRoot, PackageProviderRegistry.RelativeRoot, PackageManifest.DeployedRoot }
				.Any(root => relative.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) && !IsNativeBinary(source);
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
				_ = metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString(file.RelativePath.Replace('\\', '/')),
					default, (uint)resources.Count);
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

			private Payload(Assembly assembly)
			{
				Assembly = assembly;
				foreach (var name in assembly.GetManifestResourceNames())
					names[name] = name;
			}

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
					var assembly = context.LoadFromStream(stream);
					paths.AddOrUpdate(assembly, full);
					return assembly;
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
