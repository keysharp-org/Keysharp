using System.Runtime.Loader;
using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Scripting
{
	/// <summary>Discovers fixed optional first-party scripting units without statically referencing their implementations.</summary>
	internal static class ScriptingComponentRegistry
	{
		internal const int SupportedDescriptorSchema = 1;
		private const string DescriptorName = "component.json";
		internal const string RelativeRoot = "components/scripting";
		private static readonly ConcurrentDictionary<string, ComponentHandle> components = new(PathComparer);
		private static readonly List<string> additionalRoots = [];
		private static readonly List<string> emptyStrings = [];
		private static readonly Lock sync = new();
		private static readonly IReadOnlyDictionary<string, Assembly> sharedAssemblies = new[]
		{
			typeof(ScriptingComponentRegistry).Assembly,
			typeof(Keysharp.Components.Packages.IPackageProvider).Assembly,
			typeof(Semver.SemVersion).Assembly,
		}.ToDictionary(assembly => assembly.GetName().Name, StringComparer.OrdinalIgnoreCase);
		private static string[] testSearchRoots;

		/// <summary>This build of Keysharp, as a component's descriptor names the one it was built with: Core's version and
		/// MVID, which ReadyToRun compilation keeps.</summary>
		internal static string CoreBuild => $"{CompiledUnitFormat.CreatorVersion}+{typeof(Script).Module.ModuleVersionId}";

		internal sealed class Descriptor
		{
			public int SchemaVersion { get; set; }
			public string Build { get; set; }
			public string Id { get; set; }
			public string Version { get; set; }
			public string Assembly { get; set; }
			public string Type { get; set; }
			public List<string> Capabilities { get; set; } = [];
			public List<string> Files { get; set; } = [];

			// Avoid serializer contract initialization for these fixed descriptor keys.
			internal static Descriptor Read(string path)
			{
				using var document = JsonDocument.Parse(DeploymentPaths.ReadAllText(path));
				var root = document.RootElement;

				if (root.ValueKind != JsonValueKind.Object)
					throw new InvalidDataException($"'{path}' is empty or invalid");

				var descriptor = new Descriptor();

				foreach (var property in root.EnumerateObject())
				{
					var value = property.Value;

					switch (property.Name)
					{
						case "schemaVersion": descriptor.SchemaVersion = value.GetInt32(); break;
						case "build": descriptor.Build = value.GetString(); break;
						case "id": descriptor.Id = value.GetString(); break;
						case "version": descriptor.Version = value.GetString(); break;
						case "assembly": descriptor.Assembly = value.GetString(); break;
						case "type": descriptor.Type = value.GetString(); break;
						case "capabilities": descriptor.Capabilities = value.GetStringList(); break;
						case "files": descriptor.Files = value.GetStringList(); break;
					}
				}

				return descriptor;
			}
		}

		internal sealed record Payload(string Id, string Root, string DescriptorPath,
			ScriptingCapability Capabilities, IReadOnlyList<string> Files);

		internal static bool TryGetSyntaxValidator(out IScriptSyntaxValidator validator, out string failure)
		{
			validator = null;
			if (!TryGet(ScriptingCapability.SyntaxValidation, out var component, out failure))
				return false;

			validator = component as IScriptSyntaxValidator;
			if (validator != null)
				return true;

			failure = $"Scripting component '{component.Id}' declares syntax-validation support but does not implement {nameof(IScriptSyntaxValidator)}.";
			return false;
		}

		internal static bool TryGetTokenizer(out IScriptTokenizer tokenizer, out string failure)
		{
			tokenizer = null;
			if (!TryGet(ScriptingCapability.Tokenization, out var component, out failure))
				return false;

			tokenizer = component as IScriptTokenizer;
			if (tokenizer != null)
				return true;

			failure = $"Scripting component '{component.Id}' declares tokenization support but does not implement {nameof(IScriptTokenizer)}.";
			return false;
		}

		internal static bool TryGetCompiler(out IScriptCompiler compiler, out string failure)
		{
			compiler = null;
			if (!TryGet(ScriptingCapability.Compilation, out var component, out failure))
				return false;

			compiler = component as IScriptCompiler;
			if (compiler != null)
				return true;

			failure = $"Scripting component '{component.Id}' declares compilation support but does not implement {nameof(IScriptCompiler)}.";
			return false;
		}

		internal static bool IsAvailable(ScriptingCapability capability)
		{
			return TryGet(capability, out _, out _);
		}

		internal static void AddSearchRoot(string root)
		{
			if (string.IsNullOrWhiteSpace(root))
				return;

			root = Path.GetFullPath(root);
			lock (sync)
				if (!additionalRoots.Contains(root, PathComparer))
					additionalRoots.Add(root);
		}

		internal static bool TryGetPayload(string name, out Payload payload, out string failure)
		{
			payload = null;
			failure = null;
			if (!IsKnownId(name))
				return false;

			var failures = new List<string>();
			foreach (var path in FindDescriptors(name))
			{
				try
				{
					_ = components.GetOrAdd(path, Load);
					var descriptor = ReadDescriptor(path);
					var root = Path.GetDirectoryName(path);
					var files = descriptor.Files.Select(file => DeploymentPaths.ExistingPath(root, file)).Prepend(path)
						.Distinct(PathComparer).OrderBy(p => p, PathComparer).ToArray();
					payload = new(descriptor.Id, root, path, ParseCapabilities(descriptor.Capabilities), files);
					return true;
				}
				catch (Exception e)
				{
					failures.Add(DescribeFailure(path, e));
				}
			}

			if (failures.Count != 0)
				failure = string.Join("; ", failures);

			return false;
		}

		internal static string RelativeDirectory(string name) => $"{RelativeRoot}/{name.ToLowerInvariant()}";

		internal static string DescriptorRelativePath(string name) => $"{RelativeDirectory(name)}/{DescriptorName}";

		internal static void ResetForTests()
		{
			components.Clear();
			lock (sync)
			{
				additionalRoots.Clear();
				testSearchRoots = null;
			}
		}

		internal static void SetSearchRootsForTests(params string[] roots)
		{
			components.Clear();
			lock (sync)
				testSearchRoots = roots?.Where(root => !string.IsNullOrWhiteSpace(root))
					.Select(Path.GetFullPath).Distinct(PathComparer).ToArray();
		}

		private static bool TryGet(ScriptingCapability capability, out IScriptingComponent component, out string failure)
		{
			component = null;
			failure = null;

			try
			{
				var descriptorPaths = FindDescriptors(capability).ToArray();
				if (descriptorPaths.Length == 0)
				{
					var id = ComponentId(capability);
					failure = $"No installed '{id}' scripting component provides '{capability}'. Expected it below '{RelativeRoot}/{id}'.";
					return false;
				}

				var failures = new List<string>();
				foreach (var descriptorPath in descriptorPaths)
				{
					try
					{
						var handle = components.GetOrAdd(descriptorPath, Load);
						component = handle.Component;
						return true;
					}
					catch (Exception e)
					{
						failures.Add(DescribeFailure(descriptorPath, e));
					}
				}

				failure = $"Scripting component could not be loaded: {string.Join("; ", failures)}.";
				return false;
			}
			catch (Exception e)
			{
				failure = $"Scripting component could not be loaded: {Unwrap(e).Message}.";
				return false;
			}
		}

		private static ComponentHandle Load(string descriptorPath)
		{
			var descriptor = ReadDescriptor(descriptorPath);
			// Components use Core's internals. Checking the build when loading, rather than during discovery, lets the
			// failure name both builds.
			if (descriptor.Build != CoreBuild)
				throw new InvalidDataException($"the component was built with Keysharp {descriptor.Build ?? "(unknown build)"}, and this is Keysharp {CoreBuild}");

			var root = Path.GetDirectoryName(descriptorPath);

			foreach (var file in descriptor.Files)
				_ = DeploymentPaths.ExistingPath(root, file);

			var assemblyPath = DeploymentPaths.ExistingPath(root, descriptor.Assembly);
			var loadContext = new ComponentLoadContext(assemblyPath);
			var assembly = DeploymentPaths.LoadAssembly(loadContext, assemblyPath);
			var type = assembly.GetType(descriptor.Type, throwOnError: true);
			var component = Activator.CreateInstance(type) as IScriptingComponent
				?? throw new InvalidCastException($"{descriptor.Type} does not implement {nameof(IScriptingComponent)}");
			var declared = ParseCapabilities(descriptor.Capabilities);

			if (!descriptor.Id.Equals(component.Id, StringComparison.OrdinalIgnoreCase)
					|| declared != component.Capabilities)
				throw new InvalidDataException($"Scripting component '{descriptor.Type}' does not match its descriptor.");

			return new(component, loadContext);
		}

		private static IEnumerable<string> FindDescriptors(ScriptingCapability capability)
		{
			var requiredName = ComponentId(capability);

			foreach (var path in DescriptorPaths(requiredName))
				if (TryReadDescriptor(path) is { } descriptor
						&& descriptor.Id.Equals(requiredName, StringComparison.OrdinalIgnoreCase)
						&& (ParseCapabilities(descriptor.Capabilities) & capability) == capability)
					yield return path;
		}

		private static string ComponentId(ScriptingCapability capability) =>
			capability == ScriptingCapability.Compilation ? ScriptingComponentIds.Compiler : ScriptingComponentIds.Parser;

		private static IEnumerable<string> FindDescriptors(string id) => DescriptorPaths(id).Where(path =>
		{
			var descriptor = TryReadDescriptor(path);
			return descriptor != null && descriptor.Id.Equals(id, StringComparison.OrdinalIgnoreCase);
		});

		// Fixed first-party units use canonical directories, so discovery needs no directory scan.
		private static IEnumerable<string> DescriptorPaths(string id)
		{
			var relative = DescriptorRelativePath(id).Replace('/', Path.DirectorySeparatorChar);

			foreach (var root in SearchRoots())
			{
				var descriptor = Path.Combine(root, relative);
				if (DeploymentPaths.Exists(descriptor))
					yield return Path.GetFullPath(descriptor);
			}
		}

		private static IEnumerable<string> SearchRoots()
		{
			string[] added;
			lock (sync)
			{
				if (testSearchRoots is { Length: > 0 })
					return testSearchRoots;

				added = [.. additionalRoots];
			}

			// The folder beside a source script is not searched: components there are left over from compiling it to an
			// assembly, and would shadow the installed compiler after an upgrade. A precompiled run adds its own folder.
			return added.Concat(new[]
			{
				AppContext.BaseDirectory,
				Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location ?? ""),
				Path.GetDirectoryName(typeof(ScriptingComponentRegistry).Assembly.Location)
			}).Where(path => !string.IsNullOrWhiteSpace(path))
				// The base directory ends in a separator and the others do not; each is tried, and named in a failure, once.
				.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).Distinct(PathComparer);
		}

		private static Descriptor TryReadDescriptor(string path)
		{
			try { return ReadDescriptor(path); }
			catch { return null; }
		}

		private static Descriptor ReadDescriptor(string path)
		{
			var descriptor = Descriptor.Read(path);

			if (descriptor.SchemaVersion != SupportedDescriptorSchema)
				throw new InvalidDataException($"'{path}' uses unsupported scripting-component schema version {descriptor.SchemaVersion}.");

			var capabilities = ParseCapabilities(descriptor.Capabilities);
			// The exact set each component must declare.
			var expectedCapabilities = descriptor.Id?.Equals(ScriptingComponentIds.Parser, StringComparison.OrdinalIgnoreCase) == true
				? ScriptingCapability.SyntaxValidation | ScriptingCapability.Tokenization
				: ScriptingCapability.Compilation;

			if (!IsKnownId(descriptor.Id) || !Version.TryParse(descriptor.Version, out _)
					|| string.IsNullOrWhiteSpace(descriptor.Assembly) || string.IsNullOrWhiteSpace(descriptor.Type)
					|| descriptor.Files.Count == 0 || capabilities != expectedCapabilities
					|| descriptor.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != descriptor.Files.Count
					|| !descriptor.Files.Contains(descriptor.Assembly, StringComparer.OrdinalIgnoreCase))
				throw new InvalidDataException($"'{path}' does not completely describe a scripting component.");

			return descriptor;
		}

		private static ScriptingCapability ParseCapabilities(List<string> values)
		{
			var result = ScriptingCapability.None;
			foreach (var value in values ?? emptyStrings)
			{
				if (!Enum.TryParse<ScriptingCapability>(value, true, out var parsed) || parsed == ScriptingCapability.None)
					throw new InvalidDataException($"Unknown scripting capability '{value}'.");
				result |= parsed;
			}
			return result;
		}

		private static bool IsKnownId(string id) => id != null
			&& (id.Equals(ScriptingComponentIds.Parser, StringComparison.OrdinalIgnoreCase)
				|| id.Equals(ScriptingComponentIds.Compiler, StringComparison.OrdinalIgnoreCase));

		private static string DescribeFailure(string path, Exception e) => $"'{path}': {Unwrap(e).Message}";

		private static Exception Unwrap(Exception e) =>
			e is TypeInitializationException or TargetInvocationException && e.InnerException != null ? Unwrap(e.InnerException) : e;

		private sealed record ComponentHandle(IScriptingComponent Component, ComponentLoadContext LoadContext);

		private sealed class ComponentLoadContext(string mainAssemblyPath) : AssemblyLoadContext(isCollectible: false)
		{
			// A carried assembly has no file, so no dependency manifest beside it: what it needs is carried beside it.
			private readonly AssemblyDependencyResolver resolver = DeploymentPaths.IsCarried(mainAssemblyPath) ? null : new(mainAssemblyPath);

			protected override Assembly Load(AssemblyName assemblyName)
			{
				// The shared assemblies may live in a context other than the default one, such as a host's, where
				// asking the default context for the same name would create a second, type-incompatible identity.
				if (sharedAssemblies.TryGetValue(assemblyName.Name, out var shared)
						&& AssemblyName.ReferenceMatchesDefinition(shared.GetName(), assemblyName))
					return shared;

				if (resolver?.ResolveAssemblyToPath(assemblyName) is { } path)
					return LoadFromAssemblyPath(path);

				var beside = Path.Combine(Path.GetDirectoryName(mainAssemblyPath), assemblyName.Name + ".dll");
				return DeploymentPaths.Exists(beside) ? DeploymentPaths.LoadAssembly(this, beside) : null;
			}

			protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
				// A carried assembly takes a carried native library from the store, never from a search.
				resolver == null ? DeploymentPaths.ResolveCarriedNative(unmanagedDllName)
				: resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path ? LoadUnmanagedDllFromPath(path) : 0;
		}

#if WINDOWS
		private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
#else
		private static readonly StringComparer PathComparer = StringComparer.Ordinal;
#endif
	}
}
