using Clr = Keysharp.Builtins.Ks.Clr;
using System.Linq.Expressions;
using System.Reflection.Metadata;

namespace Keysharp.Builtins
{
	internal static class ActivatorUtil
	{
		public static object CreateInstanceOrError(Type t, object[] args, Func<object, object> wrapResult)
		{
			try
			{
				var inst = (args == null || args.Length == 0)
					? Activator.CreateInstance(t)
					: Activator.CreateInstance(t, args);
				return wrapResult(inst);
			}
			catch (MissingMethodException)
			{
				// Let caller decide how to message "no matching ctor"
				throw;
			}
			catch (TargetInvocationException ex)
			{
				var ie = ex.InnerException ?? ex;
				_ = Errors.ErrorOccurred(
					$"Constructor on type '{t.FullName}' threw: {ie.GetType().Name}: {ie.Message}");
				return null;
			}
		}
	}

	internal static class TypeResolver
	{
		private static readonly StringComparer DeferredPathComparer =
			OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

		private static readonly ConcurrentDictionary<string, Type> FullNameCache =
			new(StringComparer.OrdinalIgnoreCase);

		// Simple name → possibly many types (ambiguous across assemblies/namespaces)
		private static readonly Dictionary<string, object> SimpleNameIndex =
			new(StringComparer.OrdinalIgnoreCase);
		private static readonly ConcurrentQueue<Assembly> PendingAssemblies = new();
		private static readonly HashSet<Assembly> IndexedAssemblies = [];
		private static readonly Dictionary<Assembly, HashSet<string>> AssemblyNamespaces = [];
		private static readonly HashSet<string> PendingDeferredPaths = new(DeferredPathComparer);

		// Namespaces and namespace prefixes contributed by every indexed assembly; see IsKnownNamespace.
		private static readonly ConcurrentDictionary<string, byte> NamespaceIndex =
			new(StringComparer.Ordinal);

		private static readonly ConcurrentDictionary<string, byte> TriedAssemblyLoads =
			new(StringComparer.OrdinalIgnoreCase);

		// Deferred metadata is read on the first lookup miss. All declaring paths are retained so ambiguity does
		// not depend on which dependency happened to load first.
		private static readonly ConcurrentDictionary<string, ConcurrentBag<string>> DeferredNames =
			new(StringComparer.OrdinalIgnoreCase);

		// Namespaces and namespace prefixes a deferred assembly declares, so IsKnownNamespace can answer for one
		// without loading it. Separate because these carry no paths: walking a namespace must not materialize
		// anything, only reaching a type may.
		private static readonly ConcurrentDictionary<string, byte> DeferredNamespaceIndex =
			new(StringComparer.Ordinal);

		/// <summary>Deferred assemblies that could not be loaded, so a repeat lookup does not retry them forever.</summary>
		private static readonly ConcurrentDictionary<string, byte> DeferredLoadFailures =
			new(DeferredPathComparer);

		private static volatile bool _indexed;
		private static readonly Lock _indexLock = new();

		static TypeResolver()
		{
			AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
			{
				if (ShouldIndex(e.LoadedAssembly))
					PendingAssemblies.Enqueue(e.LoadedAssembly);
			};
		}

		// Resource loads and native call stubs contain no user types and must stay collectible.
		private static bool ShouldIndex(Assembly assembly) =>
			AssemblyLoadContext.GetLoadContext(assembly) is not UnloadableAssemblyLoadContext
			&& !(assembly.IsDynamic && assembly.IsCollectible && assembly.GetName().Name == DllData.InvokerAssemblyName);

		internal static void RegisterDeferredAssembly(string path)
		{
			_ = DeferredLoadFailures.TryRemove(path, out _);
			lock (_indexLock)
				PendingDeferredPaths.Add(path);
		}

		private static void EnsureDeferredNames()
		{
			lock (_indexLock)
			{
				List<string> inspected = [];
				foreach (var path in PendingDeferredPaths)
				{
					try
					{
						using var stream = DeploymentPaths.OpenRead(path);
						using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
						if (!pe.HasMetadata)
						{
							inspected.Add(path);
							continue;
						}
						var metadata = pe.GetMetadataReader();
						var names = new List<(string, string)>();
						foreach (var handle in metadata.TypeDefinitions)
						{
							var type = metadata.GetTypeDefinition(handle);
							if ((type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public)
								names.Add((metadata.GetString(type.Namespace), metadata.GetString(type.Name)));
						}
						foreach (var handle in metadata.ExportedTypes)
						{
							var type = metadata.GetExportedType(handle);
							if (type.IsForwarder)
								names.Add((metadata.GetString(type.Namespace), metadata.GetString(type.Name)));
						}
						RegisterDeferredAssembly(path, names);
						inspected.Add(path);
					}
					// File sharing and transient IO failures must leave the path available for a later lookup.
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
					catch { inspected.Add(path); }
				}
				PendingDeferredPaths.ExceptWith(inspected);
			}
		}

		/// <summary>
		/// Declares that <paramref name="path"/> contains <paramref name="publicTypes"/> but has deliberately not
		/// been loaded. Only the names are taken; nothing in the assembly runs until a lookup needs it.
		/// </summary>
		internal static void RegisterDeferredAssembly(string path, IEnumerable<(string Namespace, string Name)> publicTypes)
		{
			foreach (var (ns, name) in publicTypes)
			{
				DeferredNames.GetOrAdd(name, _ => new ConcurrentBag<string>()).Add(path);

				if (ns.IsNullOrEmpty())
					continue;

				DeferredNames.GetOrAdd(ns + "." + name, _ => new ConcurrentBag<string>()).Add(path);

				foreach (var prefix in EnumeratePrefixes(ns))
					_ = DeferredNamespaceIndex.TryAdd(prefix, 0);
			}
		}

		/// <summary>
		/// Loads every deferred assembly declaring <paramref name="name"/>, full or simple. Loading fires
		/// AssemblyLoad, so <see cref="IndexAssemblySafe"/> populates the real index and the caller can simply retry.
		/// </summary>
		private static bool Materialize(string name)
		{
			EnsureDeferredNames();
			if (!DeferredNames.TryGetValue(name, out var paths))
				return false;

			var any = false;

			foreach (var path in paths.Distinct(DeferredPathComparer))
				any |= LoadDeferred(path);
			EnsureIndex();

			return any;
		}

		private static bool LoadDeferred(string path)
		{
			if (DeferredLoadFailures.ContainsKey(path))
				return false;

			try
			{
				_ = NuGetPackageLoader.LoadPackageAssembly(AssemblyLoadContext.Default, path);
				return true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
			catch (Exception)
			{
				// Invalid images remain suppressed until the path is registered again.
				_ = DeferredLoadFailures.TryAdd(path, 0);
				return false;
			}
		}

		/// <summary>Gets all types with the given simple name from the global index (distinct).</summary>
		internal static IReadOnlyList<Type> GetBySimpleName(string simpleName)
		{
			EnsureIndex();
			lock (_indexLock)
				return !SimpleNameIndex.TryGetValue(simpleName, out var value) ? System.Array.Empty<Type>()
					: value is Type type ? [type] : (Type[])value;
		}

		/// <summary>
		/// Prefer matches from preferredAssemblies; if unique, return it.
		/// Otherwise fall back to the global simple-name index, unless globalFallback says not to -- a caller
		/// holding a better candidate of its own for the same name needs the preferred-set verdict alone, since
		/// the global index answers with any type in the process that happens to share the name.
		/// Returns true if a unique match was found; ambiguous flagged via out param.
		/// </summary>
		internal static bool TryResolveSimpleNameUnique(
			string simpleName,
			IEnumerable<Assembly> preferredAssemblies,
			out Type t,
			out bool ambiguous,
			bool globalFallback = true)
		{
			EnsureIndex();
			t = null;
			ambiguous = false;

			var scriptScope = preferredAssemblies?.Any() != true;
			var module = scriptScope ? CallingModule() : null;
			preferredAssemblies = ResolutionAssemblies(preferredAssemblies, module);
			if (preferredAssemblies != null)
			{
				var pref = GetBySimpleName(simpleName)
					.Where(x => preferredAssemblies.Contains(x.Assembly) && InScope(x, scriptScope, module))
					.Take(2)                      // detect ambiguity cheaply
					.ToArray();

				if (pref.Length == 1) { t = pref[0]; return true; }
				if (pref.Length > 1) { ambiguous = true; return false; }
			}

			// 2) Global simple-name index. Any deferred assembly declaring the name is loaded first, so the
			// unique-vs-ambiguous verdict below accounts for all of them rather than just those already loaded.
			if (!globalFallback)
				return false;

			_ = Materialize(simpleName);
			var global = GetBySimpleName(simpleName).Where(type => !IsUnitAssembly(type.Assembly)).ToArray();
			if (global.Length == 1) { t = global[0]; return true; }
			if (global.Length > 1) { ambiguous = true; return false; }

			return false;
		}

		private static bool IsUnitAssembly(Assembly assembly) => UnitNames.IsUnitName(assembly.GetName().Name);

		private static Type CallingModule()
		{
			if (Script.TheScript is not { } script) return null;
			var stack = CallStack.Current;
			// A reopened module shares its owner's variables, but its code keeps its own CLR types and dependencies.
			return stack.ScriptFrame(stack.Depth - 1, inline: true)?.Function?.moduleType
				?? script.CurrentModuleType ?? script.Units.EntryModuleType;
		}

		// A merged assembly holds the code of several instances. The script's scope finds a type of one of them only where the
		// running instance is that instance or binds it, as when each is an assembly of its own.
		private static bool InScope(Type type, bool scriptScope, Type module) => !scriptScope || Script.TheScript is not { Units: { } units }
			|| units.InResolutionScope(module, type);

		private static Assembly[] ResolutionAssemblies(IEnumerable<Assembly> preferred, Type module)
		{
			var explicitScope = preferred?.Distinct().ToArray();
			if (explicitScope is { Length: > 0 }) return explicitScope;
			return Script.TheScript?.Units?.ResolutionAssemblies(module) ?? [];
		}

		public static Type Resolve(string fullName, IEnumerable<Assembly> preferredAssemblies = null)
		{
			if (string.IsNullOrWhiteSpace(fullName)) return null;
			EnsureIndex();
			var explicitScope = preferredAssemblies?.ToArray();
			var preferOwner = explicitScope is not { Length: > 0 };
			var module = preferOwner ? CallingModule() : null;
			var preferred = ResolutionAssemblies(explicitScope, module);
			var ambiguous = false;
			var complex = fullName.IndexOfAny([',', '[', '*', '&']) >= 0;
			Type type = complex ? null : FindPreferred(fullName);
			if (type != null || ambiguous) return type;
			if (FullNameCache.TryGetValue(fullName, out type)) return type;
			if (complex)
			{
				type = Type.GetType(fullName, ResolveAssembly, ResolveType, throwOnError: false, ignoreCase: true);
				if (type != null || ambiguous) return type;
			}
			_ = Materialize(fullName);
			if (FullNameCache.TryGetValue(fullName, out type)) return type;
			var lastDot = fullName.LastIndexOf('.');
			if (lastDot > 0 && !IsKnownNamespace(fullName))
			{
				foreach (var prefix in EnumeratePrefixes(fullName[..lastDot]))
				{
					if (!TriedAssemblyLoads.TryAdd(prefix, 1)) continue;
					try { Assembly.Load(prefix); } catch { }
				}
				EnsureIndex();
				if (FullNameCache.TryGetValue(fullName, out type)) return type;
			}
			return null;

			Type FindPreferred(string name)
			{
				Type found = null;
				for (var index = 0; index < preferred.Length; index++)
				{
					var candidate = preferred[index].GetType(name, throwOnError: false, ignoreCase: true);
					if (candidate == null || !InScope(candidate, preferOwner, module)) continue;
					if (preferOwner && index == 0) return candidate;
					if (found != null && found != candidate) { ambiguous = true; return null; }
					found = candidate;
				}
				return found;
			}

			Assembly ResolveAssembly(AssemblyName name)
			{
				var matches = preferred.Where(assembly => string.Equals(assembly.FullName, name.FullName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
				if (matches.Length == 1 || matches.Length > 1 && preferOwner && matches[0] == preferred[0]) return matches[0];
				if (matches.Length > 1) { ambiguous = true; return null; }
				if (UnitNames.IsUnitName(name.Name))
				{
					if (preferred.Length == 0) return null;
					return AssemblyLoadContext.GetLoadContext(preferred[0]).LoadFromAssemblyName(name);
				}
				try { return Assembly.Load(name); }
				catch (FileNotFoundException) { return null; }
			}

			Type ResolveType(Assembly assembly, string name, bool ignoreCase) => assembly != null
				? assembly.GetType(name, throwOnError: false, ignoreCase: ignoreCase)
				: FindPreferred(name) ?? (ambiguous ? null : FullNameCache.GetValueOrDefault(name));
		}
		// False when the script continued the error of a type name which does not convert to text.
		internal static bool TryResolveTypeArg(object o, out Type type)
		{
			switch (o)
			{
				case Clr.Type mt:
					type = mt._type;
					return true;

				case Clr.Instance mi:
					type = mi._type;
					return true;

				case Type t:
					type = t;
					return true;

				case string s:
					type = ResolveByNameOrAlias(s);
					return true;
			}

			if (!o.CoerceString(out var name))
			{
				type = null;
				return false;
			}

			type = ResolveByNameOrAlias(name);
			return true;
		}

		internal static Type ResolveByNameOrAlias(string name)
		{
			// Null/empty guard early for clearer errors later.
			if (string.IsNullOrWhiteSpace(name))
				throw new ArgumentException("Generic argument type not found: <empty>");

			var s = name.Trim();

			// Detect trailing '?' and strip it (nullable shorthand).
			// We do NOT try to parse more complex shapes here (like arrays, pointers).
			var wantsNullable = s.Length > 1 && s.EndsWith("?", StringComparison.Ordinal);
			if (wantsNullable)
				s = s.AsSpan(0, s.Length - 1).TrimEnd().ToString();

			Type ResolveNonNullable(string id)
			{
				if (Alias.TryGetValue(id, out var alias)) return alias;
				var resolved = Resolve(id);
				if (resolved != null) return resolved;
				return TryResolveSimpleNameUnique(id, null, out var simple, out _) ? simple : null;
			}
			var inner = ResolveNonNullable(s);
			if (inner == null)
				throw new ArgumentException($"Generic argument type not found: {name}");

			// ---- Nullable wrapping if requested ----
			if (wantsNullable)
			{
				// Already nullable? (e.g., "int?" mapped to Nullable<int> or user gave Nullable<int>?)
				var underlying = Nullable.GetUnderlyingType(inner);
				if (underlying != null)
					return inner; // already Nullable<T>

				// Only value types can be nullable.
				if (!inner.IsValueType)
					throw new ArgumentException($"'{name}' uses '?' but '{s}' is not a value type.");

				// Wrap.
				return typeof(Nullable<>).MakeGenericType(inner);
			}

			return inner;
		}


		private static void EnsureIndex()
		{
			if (_indexed && PendingAssemblies.IsEmpty) return;
			lock (_indexLock)
			{
				if (!_indexed)
				{
					foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
						if (ShouldIndex(assembly))
							PendingAssemblies.Enqueue(assembly);
					_indexed = true;
				}
				// A compiled unit is read only once its program is loaded and registered: before that its references may not bind.
				// One a failed load left is never read.
				List<Assembly> waiting = null;
				while (PendingAssemblies.TryDequeue(out var assembly))
					if (IsUnitAssembly(assembly) && !CompiledUnitLoader.IsRegistered(assembly))
					{
						if (!CompiledUnitLoader.IsAbandoned(assembly)) (waiting ??= []).Add(assembly);
					}
					else if (IndexedAssemblies.Add(assembly)) IndexAssemblySafe(assembly);
				foreach (var assembly in waiting ?? []) PendingAssemblies.Enqueue(assembly);
			}
		}

		/// <summary>Drops collectible assemblies from the index, which keeps them loaded.</summary>
		internal static void ForgetCollectible()
		{
			lock (_indexLock)
			{
				for (var count = PendingAssemblies.Count; count > 0 && PendingAssemblies.TryDequeue(out var assembly); count--)
					if (!assembly.IsCollectible) PendingAssemblies.Enqueue(assembly);
				if (IndexedAssemblies.RemoveWhere(assembly => assembly.IsCollectible) == 0) return;
				foreach (var assembly in AssemblyNamespaces.Keys.Where(assembly => assembly.IsCollectible).ToArray())
					_ = AssemblyNamespaces.Remove(assembly);
				foreach (var pair in FullNameCache)
					if (pair.Value.IsCollectible) _ = FullNameCache.TryRemove(pair);
				foreach (var (name, value) in SimpleNameIndex.ToArray())
					if (value is Type type)
					{
						if (type.IsCollectible) _ = SimpleNameIndex.Remove(name);
					}
					else if (System.Array.Exists((Type[])value, candidate => candidate.IsCollectible))
					{
						var kept = System.Array.FindAll((Type[])value, candidate => !candidate.IsCollectible);
						if (kept.Length == 0) _ = SimpleNameIndex.Remove(name);
						else SimpleNameIndex[name] = kept.Length == 1 ? kept[0] : kept;
					}
			}
		}

		internal static IEnumerable<Type> SafeGetTypes(Assembly a)
		{
			try { return a.GetTypes(); }
			catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null); }
			catch { return System.Array.Empty<Type>(); }
		}

		private static void IndexAssemblySafe(Assembly a)
		{
			var namespaces = new HashSet<string>(StringComparer.Ordinal);
			AssemblyNamespaces[a] = namespaces;
			var cacheFullNames = !IsUnitAssembly(a);

			foreach (var t in SafeGetTypes(a))
			{
				string fullName, name, ns;
				try { fullName = t.FullName; name = t.Name; ns = t.Namespace; }
				catch (Exception ex) when (ex is TypeLoadException or IOException or BadImageFormatException) { continue; }
				if (!string.IsNullOrEmpty(fullName) && cacheFullNames)
					FullNameCache.TryAdd(fullName, t);

				if (!name.Contains('<'))
				{
					if (!SimpleNameIndex.TryGetValue(name, out var existing)) SimpleNameIndex[name] = t;
					else if (existing is Type one && one != t) SimpleNameIndex[name] = new[] { one, t };
					else if (existing is Type[] many && !many.Contains(t)) SimpleNameIndex[name] = many.Append(t).ToArray();
				}
				if (!string.IsNullOrEmpty(ns) && namespaces.Add(ns))
					foreach (var prefix in EnumeratePrefixes(ns))
					{
						namespaces.Add(prefix);
						_ = NamespaceIndex.TryAdd(prefix, 0);
					}
			}
			try
			{
				// The metadata as loaded, which an assembly loaded from memory or a single-file executable has without a file.
				if (a.IsDynamic || DeclaredMembers.MetadataOf(a) is not { } metadata) return;
				foreach (var handle in metadata.ExportedTypes)
				{
					var type = metadata.GetExportedType(handle);
					var ns = metadata.GetString(type.Namespace);
					if (type.IsForwarder && !string.IsNullOrEmpty(ns))
						foreach (var prefix in EnumeratePrefixes(ns))
						{
							namespaces.Add(prefix);
							_ = NamespaceIndex.TryAdd(prefix, 0);
						}
				}
			}
			catch { }
		}

		/// <summary>
		/// Every namespace and namespace prefix seen while indexing. A namespace walk that has left the map is
		/// provably dead, which is what lets <see cref="Ks.Clr.Namespace"/> report a wrong type path at the
		/// point the path goes wrong instead of silently yielding a node that stringifies to the dotted name.
		/// </summary>
		internal static bool IsKnownNamespace(string ns)
		{
			if (string.IsNullOrEmpty(ns))
				return false;

			EnsureIndex();

			if (NamespaceIndex.ContainsKey(ns))
				return true;
			EnsureDeferredNames();

			// A deferred assembly's namespaces count as known without loading it -- the whole point of walking a
			// namespace is to reach a type, and the type's own lookup is what materializes the assembly. Answering
			// "unknown" here would make a live path through a lazily-registered dependency look dead.
			if (DeferredNamespaceIndex.ContainsKey(ns))
				return true;

			return false;
		}

		/// <summary>
		/// True when any type in <paramref name="assemblies"/> lives in namespace <paramref name="ns"/> or below.
		/// Only used where assembly precision matters (deciding what a bare <c>Clr.Load</c> name anchors to).
		/// </summary>
		internal static bool IsKnownNamespaceIn(IEnumerable<Assembly> assemblies, string ns)
		{
			if (string.IsNullOrEmpty(ns))
				return false;

			if (assemblies == null)
				return IsKnownNamespace(ns);

			EnsureIndex();
			lock (_indexLock)
				return assemblies.Any(assembly => AssemblyNamespaces.TryGetValue(assembly, out var namespaces) && namespaces.Contains(ns));
		}

		private static IEnumerable<string> EnumeratePrefixes(string ns)
		{
			int i = ns.IndexOf('.');
			while (i > 0)
			{
				yield return ns.Substring(0, i);
				i = ns.IndexOf('.', i + 1);
			}
			yield return ns;
		}

		internal static readonly Dictionary<string, Type> Alias =
			new(StringComparer.OrdinalIgnoreCase)
			{
				["bool"] = typeof(bool),
				["byte"] = typeof(byte),
				["sbyte"] = typeof(sbyte),
				["char"] = typeof(char),
				["short"] = typeof(short),
				["ushort"] = typeof(ushort),
				["int"] = typeof(int),
				["uint"] = typeof(uint),
				["long"] = typeof(long),
				["ulong"] = typeof(ulong),
				["nint"] = typeof(nint),
				["nuint"] = typeof(nuint),
				["float"] = typeof(float),
				["double"] = typeof(double),
				["decimal"] = typeof(decimal),
				["string"] = typeof(string),
				["object"] = typeof(object)
			};
	}

	internal static class ManagedInvoke
	{
		// -------- Caches --------
		internal static readonly ConcurrentDictionary<(Type t, string name), MemberSet> MemberCache = new();
		internal static readonly ConcurrentDictionary<(Type t, string name, bool idxOnly), PropertyInfo[]> PropertyCache = new();
		internal static readonly ConcurrentDictionary<(Type t, string name), FieldInfo> FieldCache = new();
		private static readonly ConcurrentDictionary<MethodInfo, ByteSpanInvoker> ByteSpanInvokerCache = new();
		private static readonly ConcurrentDictionary<MethodInfo, MethodDescriptor> MethodMetadata = new();

		// False, without calling the method, when the script continued the conversion error of a byte-span argument.
		private delegate bool ByteSpanInvoker(object instance, object[] args, out object result);

		// -------- Public entry points (used by proxies) --------

		// Constructors
		internal static object[] ConvertInArgs(Type context, object[] args)
		{
			// Untyped slots take any value, so nothing here can stop the conversion.
			_ = TryConvertIn(args, null, out var inArgs, out _);
			return inArgs;
		}

		// Static members
		internal static object InvokeStatic(Type t, string name, object[] args)
			=> InvokeCore(null, t, name, args, isSet: false, putValue: null);

		internal static object GetStatic(Type t, string name)
			=> InvokeCore(null, t, name, System.Array.Empty<object>(), isSet: false, putValue: null);

		internal static void SetStatic(Type t, string name, object value)
			=> _ = InvokeCore(null, t, name, System.Array.Empty<object>(), isSet: true, putValue: value);

		// Instance members
		internal static object InvokeInstance(object instance, Type t, string name, object[] args)
			=> InvokeCore(instance, t, name, args, isSet: false, putValue: null);

		internal static object GetInstance(object instance, Type t, string name, object[] args)
			=> InvokeCore(instance, t, name, args, isSet: false, putValue: null);

		internal static void SetInstance(object instance, Type t, string name, object[] args, object value)
			=> _ = InvokeCore(instance, t, name, args, isSet: true, putValue: value);

		// Indexers
		internal static object GetIndexer(object instance, Type t, object[] indexArgs)
			=> TryPropertyCore(instance, t, null, indexArgs, isSet: false, putValue: null, out var res) ? res
			 : Errors.ErrorOccurred($"Indexer getter not found on {t.FullName}");

		internal static void SetIndexer(object instance, Type t, object value, object[] indexArgs)
		{
			if (!TryPropertyCore(instance, t, null, indexArgs, isSet: true, putValue: value, out _))
				_ = Errors.ErrorOccurred($"Indexer setter not found on {t.FullName}");
		}

		// -------- Core dispatch --------

		internal static bool TryGet(object instance, Type type, string name, object[] args, out object result)
		{
			if (args.Length == 0 && TryField(instance, type, name, false, null, out result)
				|| TryPropertyCore(instance, type, name, args, false, null, out result)
				|| TryMethod(instance, type, name, args, out result))
				return true;
			if (MemberCache[(type, name)].Methods.Count == 0
				&& PropertyCache[(type, name ?? "", false)].Length == 0
				&& PropertyCache[(type, name ?? "", true)].Length == 0)
				return false;
			result = Errors.ErrorOccurred(NoMatchMessage(type, name, args));
			return true;
		}

		private static object InvokeCore(object instance, Type type, string name, object[] args, bool isSet, object putValue)
		{
			if (!isSet)
				return TryGet(instance, type, name, args, out var result) ? result : Errors.ErrorOccurred(NoMatchMessage(type, name, args));
			if (args.Length == 0 && TryField(instance, type, name, true, putValue, out var written)
				|| TryPropertyCore(instance, type, name, args, true, putValue, out written))
				return written;
			return Errors.PropertyErrorOccurred(NoMatchMessage(type, name, args));
		}

		/// <summary>
		/// Explains a failed dispatch. A named argument that no overload declares also lands here, and reporting it
		/// as a missing member points at the wrong thing entirely -- the member is there, the name is not.
		/// </summary>
		private static string NoMatchMessage(Type type, string name, object[] args)
		{
			_ = Keysharp.Internals.Invoke.NamedArgBinder.SplitAt(args, out var named);
			var set = MemberCache.GetOrAdd((type, name), k => MemberSet.Create(k.t, k.name));

			if (named == null || set == null || set.Methods.Count == 0)
				return $"Member '{name}' not found on {type.FullName}";

			// Every overload's parameter names, so the caller can see which spelling was meant. Overloads differ,
			// hence the union rather than one list.
			var accepted = set.Methods.SelectMany(m => Keysharp.Internals.Invoke.MethodPropertyHolder.GetOrAdd(m.Method).ParamScan
													 .Where(p => !p.Variadic).Select(p => p.Name))
									  .Distinct(StringComparer.OrdinalIgnoreCase)
									  .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
			var supplied = string.Join(", ", named.Store.Keys.Select(n => $"'{n}'"));
			return $"No overload of {type.FullName}.{name} accepts the named argument(s) {supplied}. "
				   + $"Its named parameters are: {string.Join(", ", accepted)}.";
		}

		// -------- Field --------

		private static bool TryField(object instance, Type type, string name, bool isSet, object value, out object result)
		{
			result = null;
			var key = (type, name);
			var fi = FieldCache.GetOrAdd(key, k =>
				k.t.GetField(k.name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase));

			if (fi == null) return false;

			// Unlike TryMethod, a field access used to run unguarded, so anything the accessor threw escaped as a raw
			// CLR exception. Mapping it keeps every path through Clr catchable by script (see ThrowMapped).
			try
			{
				if (isSet)
				{
					if (!TryConvertScalarToCLR(value, fi.FieldType, out var val))
						return Stopped(out result);

					fi.SetValue(fi.IsStatic ? null : instance, val);
					result = value;
				}
				else
				{
					var v = fi.GetValue(fi.IsStatic ? null : instance);
					result = ConvertOut(v);
				}
			}
			catch (Exception ex)
			{
				result = ThrowMapped(ex, $"{type.FullName}.{fi.Name}");
			}

			return true;
		}

		// -------- Property (incl. indexers) --------

		/// <summary>
		/// Guards <see cref="TryPropertyCoreUnguarded"/>. Property and indexer accessors used to run unguarded, so a
		/// getter or setter that threw escaped as a raw CLR exception and killed the pseudo-thread -- a plain
		/// out-of-range `list[5]` was fatal rather than catchable. The inner recursion (property-then-indexer sugar)
		/// passes back through here, which is harmless: <see cref="ThrowMapped"/> lets an already-mapped
		/// KeysharpException through untouched, so the mapping only ever happens once.
		/// </summary>
		private static bool TryPropertyCore(
			object instance,
			Type type,
			string name,
			object[] args,
			bool isSet,
			object putValue,
			out object result)
		{
			try
			{
				return TryPropertyCoreUnguarded(instance, type, name, args, isSet, putValue, out result);
			}
			catch (Exception ex)
			{
				var member = string.IsNullOrEmpty(name) ? "indexer" : name;
				result = ThrowMapped(ex, $"{type.FullName}.{member}");
				return true;
			}
		}

		// one engine for both named properties and indexers
		private static bool TryPropertyCoreUnguarded(
			object instance,
			Type type,
			string name,               // pass null for pure indexer access
			object[] args,
			bool isSet,
			object putValue,
			out object result)
		{
			result = null;
			args ??= System.Array.Empty<object>();
			int argc = args.Length;
			bool hasName = !string.IsNullOrEmpty(name);

			var keySimple = (type, hasName ? name : "", false);
			var keyIndex = (type, hasName ? name : "", true);


			var idxProps = PropertyCache.GetOrAdd(keyIndex, static k =>
				k.t.GetProperties(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
				 .Where(p => k.name.Length == 0 || p.Name.Equals(k.name, StringComparison.OrdinalIgnoreCase))
				 .Where(p => p.GetIndexParameters().Length > 0).ToArray());

			var simpleProp = PropertyCache.GetOrAdd(keySimple, static k =>
				k.t.GetProperties(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
				 .Where(p => k.name.Length == 0 || p.Name.Equals(k.name, StringComparison.OrdinalIgnoreCase))
				 .Where(p => p.GetIndexParameters().Length == 0).ToArray());

			// -------------------- GET --------------------
			if (!isSet)
			{
				// 1) Named indexer properties (rare, but support them): obj.Prop[...]
				if (hasName && argc > 0)
				{
					var idxCandidates = idxProps.Length == 0 ? System.Array.Empty<PropertyInfo>() : idxProps
						.Where(p => p.CanRead && CanAcceptArgCount(p, argc))
						.OrderBy(p => ScoreParameters(p.GetIndexParameters(), args))
						.ToArray();

					foreach (var p in idxCandidates)
					{
						var idx = p.GetIndexParameters();
						if (!TryConvertIn(args, idx.Select(x => x.ParameterType).ToArray(), out var inArgs, out var boxes))
							return Stopped(out result);

						var val = p.GetValue(p.GetMethod.IsStatic ? null : instance, inArgs);
						WriteBackRefs(args, boxes);
						result = ConvertOut(val);
						return true;
					}

					// 2) Property-then-indexer sugar: obj.Prop[...]
					//    Resolve "Prop" (simple), then apply indexers on the returned object.
					foreach (var p in simpleProp)
					{
						if (!p.CanRead) continue;
						var propVal = p.GetValue(p.GetMethod.IsStatic ? null : instance);
						if (propVal is null) return false;

						if (TryPropertyCore(propVal, propVal.GetType(), /*name*/ null, args, isSet: false, putValue: null, out var idxRes))
						{
							result = idxRes;
							return true;
						}
					}
				}

				// 3) Pure indexer access: obj[...]
				if (!hasName)
				{
					var idxCandidates = idxProps.Length == 0 ? System.Array.Empty<PropertyInfo>() : idxProps
						.Where(p => p.CanRead && CanAcceptArgCount(p, argc))
						.OrderBy(p => ScoreParameters(p.GetIndexParameters(), args))
						.ToArray();

					foreach (var p in idxCandidates)
					{
						var idx = p.GetIndexParameters();
						if (!TryConvertIn(args, idx.Select(x => x.ParameterType).ToArray(), out var inArgs, out var boxes))
							return Stopped(out result);

						var val = p.GetValue(p.GetMethod.IsStatic ? null : instance, inArgs);
						WriteBackRefs(args, boxes);
						result = ConvertOut(val);
						return true;
					}
					return false;
				}

				// 4) Simple property get: obj.Prop
				if (argc == 0)
				{
					foreach (var p in simpleProp)
					{
						if (!p.CanRead) continue;
						var val = p.GetValue(p.GetMethod.IsStatic ? null : instance);
						result = ConvertOut(val);
						return true;
					}
				}

				return false;
			}

			// -------------------- SET --------------------
			{
				// 1) Named indexer set: obj.Prop[...] = value
				if (hasName && argc > 0)
				{
					var idxCandidates = idxProps.Length == 0 ? System.Array.Empty<PropertyInfo>() : idxProps
						.Where(p => p.CanWrite && CanAcceptArgCount(p, argc))
						.OrderBy(p => ScoreParameters(p.GetIndexParameters(), args))
						.ToArray();

					foreach (var p in idxCandidates)
					{
						var idx = p.GetIndexParameters();
						if (!TryConvertIn(args, idx.Select(x => x.ParameterType).ToArray(), out var inArgs, out var boxes)
							|| !TryConvertScalarToCLR(putValue, p.PropertyType, out var v))
							return Stopped(out result);

						p.SetValue(p.SetMethod.IsStatic ? null : instance, v, inArgs);
						WriteBackRefs(args, boxes);
						result = putValue;
						return true;
					}

					// 2) Property-then-indexer set: obj.Prop[...] = value
					foreach (var p in simpleProp)
					{
						if (!p.CanRead) continue; // need the container first
						var propVal = p.GetValue(p.GetMethod.IsStatic ? null : instance);
						if (propVal is null) return false;

						if (TryPropertyCore(propVal, propVal.GetType(), /*name*/ null, args, isSet: true, putValue: putValue, out _))
						{
							result = putValue;
							return true;
						}
					}
				}

				// 3) Pure indexer set: obj[...] = value
				if (!hasName)
				{
					var idxCandidates = idxProps.Length == 0 ? System.Array.Empty<PropertyInfo>() : idxProps
						.Where(p => p.CanWrite && CanAcceptArgCount(p, argc))
						.OrderBy(p => ScoreParameters(p.GetIndexParameters(), args))
						.ToArray();

					foreach (var p in idxCandidates)
					{
						var idx = p.GetIndexParameters();
						if (!TryConvertIn(args, idx.Select(x => x.ParameterType).ToArray(), out var inArgs, out var boxes)
							|| !TryConvertScalarToCLR(putValue, p.PropertyType, out var v))
							return Stopped(out result);

						p.SetValue(p.SetMethod.IsStatic ? null : instance, v, inArgs);
						WriteBackRefs(args, boxes);
						result = putValue;
						return true;
					}
					return false;
				}

				// 4) Simple property set: obj.Prop = value  (only if no args)
				if (argc == 0)
				{
					foreach (var p in simpleProp)
					{
						if (!p.CanWrite) continue;
						if (!TryConvertScalarToCLR(putValue, p.PropertyType, out var v))
							return Stopped(out result);

						p.SetValue(p.SetMethod.IsStatic ? null : instance, v);
						result = putValue;
						return true;
					}
				}

				return false;
			}
		}


		// -------- Method --------

		/// <summary>
		/// Maps a call's named arguments onto one candidate overload's parameters, producing a purely positional
		/// argument array -- or null when this candidate cannot take them, so the caller moves on to the next
		/// overload. This is what makes overload selection name-aware: unlike the positional case, where every
		/// candidate of the right arity is plausible, a name simply does not exist on the wrong overload.
		/// </summary>
		private static object[] ExpandNamedArgs(MethodInfo m, object[] positional, Ks.NamedArgs named, ParameterInfo[] ps)
		{
			// Placed by the same helper the rest of the runtime binds with, against the same name map: that map
			// strips the C# `@` escape (so a CLR `object @class` is reachable as `class`), honours [UserDeclaredName], and
			// excludes the receiver and the params tail -- none of which a local name comparison would get right.
			// A failure here is not an error, just this candidate being wrong; the caller tries the next overload.
			var map = Keysharp.Internals.Invoke.MethodPropertyHolder.GetOrAdd(m).ParamIndexByName;
			var expanded = Keysharp.Internals.Invoke.NamedArgBinder.TryPlace(map, 0, positional, positional.Length, named, out _, out _);

			if (expanded == null || expanded.Length > ps.Length)
				return null;

			// A name that skipped over intervening parameters leaves gaps; they are only fillable from defaults.
			for (var i = positional.Length; i < expanded.Length; i++)
			{
				if (expanded[i] != null)
					continue;

				if (!ps[i].HasDefaultValue)
					return null;

				expanded[i] = ps[i].DefaultValue;
			}

			return expanded;
		}

		private static bool TryMethod(object instance, Type type, string name, object[] args, out object result)
		{
			result = null;
			// Named arguments (`Clr.System.Math.Round(digits: 2, value: x)`) arrive as a trailing container.
			var positional = Keysharp.Internals.Invoke.NamedArgBinder.Split(args, out var named);
			var hasNamed = named != null;

			var key = (type, name);
			var set = MemberCache.GetOrAdd(key, k => MemberSet.Create(k.t, k.name));
			if (set == null || set.Methods.Count == 0) return false;

			var candidates = ArrayPool<MethodCandidate>.Shared.Rent(set.Methods.Count);
			var candidateCount = 0;
			try
			{
				for (var i = 0; i < set.Methods.Count; i++)
				{
					var descriptor = set.Methods[i];
					var callArgs = hasNamed ? ExpandNamedArgs(descriptor.Method, positional, named, descriptor.Parameters) : positional;
					if (callArgs == null || !descriptor.CanAcceptArgCount(callArgs.Length)) continue;
					candidates[candidateCount++] = new(descriptor, callArgs, ScoreMethodCandidate(descriptor, callArgs), i);
				}
				System.Array.Sort(candidates, 0, candidateCount, MethodCandidateComparer.Instance);
				for (var i = 0; i < candidateCount; i++)
				{
					var candidate = candidates[i];
					MethodInfo m;
					try
					{
						m = candidate.Descriptor.GenericDefinition
							? ClrDelegateMarshaler.TryCloseGenericMethod(candidate.Descriptor.Method, candidate.Args, candidate.Descriptor.Parameters)
							: candidate.Descriptor.Method;
					}
					catch (ArgumentException) { continue; }
					if (m.IsGenericMethodDefinition) continue;
					var descriptor = MethodMetadata.GetOrAdd(m, static method => new(method));
					var ps = descriptor.Parameters;
					var callArgs = hasNamed && !ReferenceEquals(m, candidate.Descriptor.Method)
						? ExpandNamedArgs(m, positional, named, ps) : candidate.Args;
					if (callArgs == null) continue;
					if (!TryBuildArguments(callArgs, descriptor, out var inArgs, out var boxes, out var stop))
					{
						if (stop) return Stopped(out result);
						continue;
					}
					object callResult;
					try
					{
						if (!descriptor.UsesByteSpan)
							callResult = m.Invoke(m.IsStatic ? null : instance, inArgs);
						else if (!ByteSpanInvokerCache.GetOrAdd(m, CreateByteSpanInvoker)(instance, inArgs, out callResult))
							return Stopped(out result);
						if (m.ReturnType == typeof(void)) callResult = DefaultObject;
					}
					catch (TargetInvocationException ex) { return ThrowInvokeError(ex.InnerException ?? ex, m); }
					catch (Exception ex) when (descriptor.UsesByteSpan) { return ThrowInvokeError(ex, m); }
					for (var p = 0; p < ps.Length && p < callArgs.Length; p++)
						if (ps[p].ParameterType.IsByRef) callArgs[p] = ConvertOut(inArgs[p]);
					WriteBackRefs(callArgs, boxes);
					result = ConvertOut(callResult);
					return true;
				}
				return false;
			}
			finally
			{
				ArrayPool<MethodCandidate>.Shared.Return(candidates, clearArray: true);
			}
		}

		private readonly record struct MethodCandidate(MethodDescriptor Descriptor, object[] Args, int Score, int Order);

		private sealed class MethodCandidateComparer : IComparer<MethodCandidate>
		{
			internal static readonly MethodCandidateComparer Instance = new();
			public int Compare(MethodCandidate x, MethodCandidate y)
			{
				var comparison = x.Score.CompareTo(y.Score);
				return comparison != 0 ? comparison : x.Order.CompareTo(y.Order);
			}
		}

		private static ByteSpanInvoker CreateByteSpanInvoker(MethodInfo method)
		{
			var instance = Expression.Parameter(typeof(object), "instance");
			var args = Expression.Parameter(typeof(object[]), "args");
			var result = Expression.Parameter(typeof(object).MakeByRefType(), "result");
			var parameters = method.GetParameters();
			var callArgs = new Expression[parameters.Length];
			var variables = new List<ParameterExpression>();
			var before = new List<Expression>();
			var after = new List<Expression>();
			var steps = new ArgCoercer.ArgumentSteps(Expression.Constant(false));

			for (var i = 0; i < parameters.Length; i++)
			{
				// ArrayAccess rather than ArrayIndex: a ref parameter's result is written back through it.
				var value = Expression.ArrayAccess(args, Expression.Constant(i));
				var type = parameters[i].ParameterType;

				if (type.IsByRef)
				{
					var variable = Expression.Variable(type.GetElementType()!);
					variables.Add(variable);
					if (!parameters[i].IsOut)
						before.Add(Expression.Assign(variable, Expression.Convert(value, variable.Type)));
					callArgs[i] = variable;
					after.Add(Expression.Assign(value, Expression.Convert(variable, typeof(object))));
					continue;
				}

				callArgs[i] = ArgCoercer.IsByteSpan(type)
					? steps.Coerce(value, type, boundary: true)
					: Expression.Convert(value, type);
			}

			var call = method.IsStatic
				? Expression.Call(method, callArgs)
				: Expression.Call(Expression.Convert(instance, method.DeclaringType!), method, callArgs);
			var invoke = new List<Expression>
			{
				Expression.Assign(result, method.ReturnType == typeof(void)
					? Expression.Block(call, Expression.Constant(null))
					: (Expression)Expression.Convert(call, typeof(object)))
			};
			invoke.AddRange(after);
			invoke.Add(Expression.Constant(true));
			before.Add(steps.Wrap(Expression.Block(invoke)));

			return Expression.Lambda<ByteSpanInvoker>(Expression.Block(variables, before), instance, args, result).Compile();
		}

		private static bool CanAcceptArgCount(ParameterInfo[] ps, int argc)
		{
			// Handle empty parameter lists quickly.
			if (ps == null || ps.Length == 0) return argc == 0;

			var last = ps[^1];
			bool hasParams = last.GetCustomAttribute<ParamArrayAttribute>() != null;

			// Count required (non-optional) parameters before the params array (if present).
			int required = 0;
			for (int i = 0; i < ps.Length; i++)
			{
				// params array itself is optional
				if (hasParams && i == ps.Length - 1) break;

				var p = ps[i];

				// If the parameter is optional we don't require a supplied arg
				// (covers defaulted optionals). Treat byref same as normal here.
				if (!p.IsOptional)
					required++;
			}

			if (argc < required) return false;
			if (!hasParams && argc > ps.Length) return false;

			// If hasParams: any argc >= required is OK; TryBuildArguments will pack the tail.
			return true;
		}

		// Convenience wrappers to keep call-sites tidy.
		private static bool CanAcceptArgCount(PropertyInfo p, int argc) => CanAcceptArgCount(p.GetIndexParameters(), argc);


		// Build full argument array for MethodInfo.Invoke, handling optionals and params arrays. False when this overload
		// cannot take the arguments, or with stop set when the script continued a conversion error, which ends the call.
		private static bool TryBuildArguments(object[] src, MethodDescriptor descriptor, out object[] finalArgs,
											 out List<(int, object)> boxes, out bool stop)
		{
			stop = false;
			src ??= System.Array.Empty<object>();
			var argc = src.Length;
			var ps = descriptor.Parameters;

			var hasParams = descriptor.HasParams;
			var paramsElemType = descriptor.ParamsElementType;
			var fixedCount = ps.Length - (hasParams ? 1 : 0);

			// If too few for required, fail early (kept in CanAcceptArgCount)
			finalArgs = new object[ps.Length];
			boxes = null;

			// 1) Fixed part
			int i = 0;
			for (; i < fixedCount; i++)
			{
				if (i < argc)
				{
					// An out parameter's incoming value is never read, so a reference standing in for one is only
					// written back: whatever it holds, "" included, must not raise. Its slot stays null, which Invoke
					// passes as the type's default.
					if (ps[i].IsOut && Refs.DeclaresValue(src[i]))
					{
						(boxes ??= []).Add((i, src[i]));
						continue;
					}

					var value = src[i];
					if (Refs.DeclaresValue(value))
					{
						(boxes ??= []).Add((i, value));
						value = Refs.GetValueOrNull(value);
					}
					if (!TryConvertScalarToCLR(value, ps[i].ParameterType, out finalArgs[i]))
					{
						stop = true;
						return false;
					}
				}
				else
				{
					// Optional?
					if (ps[i].IsOptional)
						finalArgs[i] = ps[i].DefaultValue is DBNull ? Type.Missing : ps[i].DefaultValue;
					else
						return false;
				}
			}

			// 2) Params array
			if (hasParams)
			{
				int tail = Math.Max(0, argc - fixedCount);

				// If one tail arg and it's already an array assignable to the params type, allow pass-through
				if (tail == 1 && src[fixedCount] is Array arr && ps[^1].ParameterType.IsInstanceOfType(arr))
				{
					finalArgs[^1] = arr;
				}
				else
				{
					var packed = System.Array.CreateInstance(paramsElemType, tail);
					for (int k = 0; k < tail; k++)
					{
						var value = src[fixedCount + k];
						if (Refs.DeclaresValue(value))
						{
							(boxes ??= []).Add((fixedCount + k, value));
							value = Refs.GetValueOrNull(value);
						}
						if (!TryConvertScalarToCLR(value, paramsElemType, out var converted))
						{
							stop = true;
							return false;
						}
						packed.SetValue(converted, k);
					}
					finalArgs[^1] = packed;
				}
			}

			return true;
		}

		private static int DelegateArity(Type delType)
		{
			// delType is known to be a delegate type
			var inv = delType.GetMethod("Invoke");
			return inv?.GetParameters().Length ?? 0;
		}


		// Lower is better.
		private static int ScoreParameters(
			ParameterInfo[] ps,
			object[] rawArgs,
			bool favorDelegates = false,
			bool penalizeComparerForCallable = false)
		{
			const int Reject = 1_000_000;
			int score = 0;

			for (int i = 0; i < ps.Length; i++)
			{
				var pt = ps[i].ParameterType;
				if (pt.IsByRef) pt = pt.GetElementType();

				var arg = rawArgs != null && i < rawArgs.Length ? rawArgs[i] : null;
				var at = arg?.GetType();

				// exact
				if (at != null && pt == at) { score += 0; continue; }

				// string-friendly
				if (arg is string && (pt == typeof(string) || pt.FullName == "System.ReadOnlySpan`1[System.Char]"))
				{ score += 1; continue; }

				if (favorDelegates && arg is KeysharpFunc fo && IsDelegateType(pt))
				{
					int arity = DelegateArity(pt);

					if (!fo.IsVariadic)
					{
						// Exact-arity functions: must match, otherwise reject
						if (arity < fo.MinParams || arity > fo.MaxParams) { score = Reject; continue; }

						// Prefer exact match (usually 0)
						score += Math.Abs(arity - (int)fo.MinParams);

						// Prefer "delegate param when callable"
						score -= 6;
						continue;
					}
					else
					{
						// Variadic: must satisfy required fixed params
						if (arity < fo.MinParams) { score = Reject; continue; }

						// Heuristic: prefer VariadicIndex + 1
						// p* only: VariadicIndex=0 => prefer 1-arg delegate (Func<T,bool>) over 2-arg (Func<T,int,bool>)
						// a, p*: VariadicIndex=1 => prefer 2-arg delegate (Func<T,int,bool>) over 1-arg
						int preferred = fo.VariadicIndex + 1;
						score += Math.Abs(arity - preferred);

						score -= 6;
						continue;
					}
				}

				// Prefer delegate params when the arg is callable
				if (favorDelegates && IsCallableLike(arg) && IsDelegateType(pt)) { score -= 5; continue; }

				// Penalize comparer-like params when arg is just a callable (not an IComparer)
				if (penalizeComparerForCallable && IsCallableLike(arg) && IsComparerLike(pt)) { score += 5; /* keep evaluating */ }

				// Managed wrappers
				if (arg is Clr.Instance mi)
				{
					if (pt == mi._type) { score += 0; continue; }
					if (pt.IsAssignableFrom(mi._type)) { score += 1; continue; }
				}
				if (arg is Clr.Type)
				{
					if (pt == typeof(Type) || pt.IsAssignableFrom(typeof(Type))) { score += 0; continue; }
				}
				// Overload selection happens before TryConvertScalarToCLR unwraps, so without this a Ks.Task scores
				// as an unrelated object and ties with every candidate -- Task.WhenAny(t) would pick the
				// IEnumerable<Task> overload and fail at Invoke.
				if (arg is Ks.KeysharpTask kt && kt.Underlying is { } ktask)
				{
					var taskType = ktask.GetType();
					if (pt == taskType) { score += 0; continue; }
					if (pt.IsAssignableFrom(taskType)) { score += 1; continue; }
				}
				if (arg is Buffer && pt == typeof(Span<byte>)) { continue; }
				if (arg is Buffer && pt == typeof(ReadOnlySpan<byte>)) { score += 1; continue; }
				if (arg is Buffer && pt == typeof(byte[])) { score += 2; continue; }

				// numeric-ish
				if (IsNumericType(pt) && IsNumericLike(arg)) { score += 1; continue; }

				// assignable
				if (at != null && pt.IsAssignableFrom(at)) { score += 2; continue; }

				// object catch-all
				if (pt == typeof(object)) { score += 10; continue; }

				score += 5;
			}

			return score;
		}

		private static int ScoreMethodCandidate(MethodDescriptor descriptor, object[] rawArgs)
		{
			var ps = descriptor.Parameters;

			if (descriptor.UsesByteSpan && descriptor.ByRefLikeReturn)
				return int.MaxValue;

			int score = ScoreParameters(ps, rawArgs, favorDelegates: true, penalizeComparerForCallable: true);

			// Method-only tie-breakers
			if (descriptor.Method.IsGenericMethod) score += 1;
			if (descriptor.HasParams) score += 2;

			return score;
		}


		private static bool IsNumericType(Type t)
		{
			if (t == null) return false;
			if (t.IsByRef) t = t.GetElementType();
			return t == typeof(byte) || t == typeof(sbyte) ||
				   t == typeof(short) || t == typeof(ushort) ||
				   t == typeof(int) || t == typeof(uint) ||
				   t == typeof(long) || t == typeof(ulong) ||
				   t == typeof(float) || t == typeof(double) || t == typeof(decimal);
		}

		private static bool IsNumericLike(object v)
		{
			return v is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
		}
		private static bool IsDelegateType(Type t) => typeof(Delegate).IsAssignableFrom(t);
		private static bool IsCallableLike(object a) => a is KeysharpFunc || (a is Any kso && Functions.HasMethod(kso) != 0L);
		private static bool IsComparerLike(Type t)
		{
			if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IComparer<>)) return true;
			return t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IComparer<>));
		}

		internal static bool ThrowInvokeError(Exception ex, MethodBase m)
		{
			_ = ThrowMapped(ex, $"{m.DeclaringType?.FullName}.{m.Name}");
			return true;
		}

		/// <summary>
		/// Turns a CLR exception into the Keysharp <see cref="Error"/> representing it, without raising it, so a
		/// failure a script inspects rather than catches -- <c>Task.Error</c> above all -- describes itself with
		/// the same object and wording as one it catches.
		/// Reflection wraps everything in <see cref="TargetInvocationException"/>, so that is peeled off first;
		/// otherwise every message would read "Exception has been thrown by the target of an invocation."
		/// </summary>
		internal static Error MapException(Exception ex, string what)
		{
			ex = Unwind(ex);

			// Already a script error, typically thrown by a script callback the CLR called back into. Re-wrapping
			// would hide its type from `catch`.
			if (ex is KeysharpException kse)
				return kse.DiagnosticError ?? new Error(kse.Message);

			var msg = $"{what} threw {ex.GetType().Name}: {ex.Message}";
			// Order matters: ArgumentOutOfRangeException derives from ArgumentException, so it has to be tested first.
			// OSError is the one that does not take a message: its first parameter is the error number (or the
			// Exception to read one from), and it derives Message itself -- passing a string there would leave the
			// caller reading "The operation completed successfully." So it gets the exception, and the context goes
			// into What, where the other error types put it via the message.
			return ex switch
			{
				ArgumentOutOfRangeException or IndexOutOfRangeException => new IndexError(msg),
				KeyNotFoundException => new UnsetItemError(msg),
				DivideByZeroException => new ZeroDivisionError(msg),
				InvalidCastException => new TypeError(msg),
				FormatException or ArgumentException => new ValueError(msg),
				MissingMethodException => new MethodError(msg),
				MissingMemberException => new PropertyError(msg),
				FileNotFoundException or FileLoadException or BadImageFormatException
					or IOException or UnauthorizedAccessException => new OSError(ex, what),
				_ => new Error(msg),
			};
		}

		/// <summary>
		/// Raises the Keysharp error matching <paramref name="ex"/> so a script `try/catch` can see it. Without
		/// this, anything thrown out of a member reached through <see cref="Ks.Clr"/> escapes as a raw CLR
		/// exception and terminates the pseudo-thread, which makes the escape hatch unusable defensively -- a
		/// script could not probe for an optional assembly or member without risking the whole run.
		/// </summary>
		[StackTraceHidden]
		internal static object ThrowMapped(Exception ex, string what)
		{
			ex = Unwind(ex);

			if (ex is KeysharpException)
				throw ex;

			var err = MapException(ex, what);
			return Errors.ErrorOccurred(err) ? throw err : DefaultObject;
		}

		/// <summary>Peels the <see cref="TargetInvocationException"/> layers reflection adds.</summary>
		private static Exception Unwind(Exception ex)
		{
			while (ex is TargetInvocationException { InnerException: { } inner })
				ex = inner;

			return ex;
		}

		// -------- Conversions (Keysharp <-> CLR) --------

		/// <summary>False when the script continued a conversion error, so the member must not run.</summary>
		private static bool TryConvertIn(object[] src, Type[] desired, out object[] converted, out List<(int i, object box)> boxes)
		{
			boxes = null;

			if (src == null || src.Length == 0)
			{
				converted = System.Array.Empty<object>();
				return true;
			}

			converted = new object[src.Length];

			for (int i = 0; i < src.Length; i++)
			{
				var s = src[i];

				// Keysharp "ByRef": a reference standing in for the argument. Nothing here declares which parameters
				// are by-reference, so the argument must prove it carries a __Value -- an ordinary object being
				// passed to the call, a Clr instance among them, is not one. Its target being unset does not make it
				// any less a reference, though: the call is what fills it in, so the shape decides, not the value.
				if (Refs.DeclaresValue(s))
				{
					(boxes ??= []).Add((i, s));
					s = Refs.GetValueOrNull(s);
				}

				var want = desired != null && i < desired.Length ? desired[i] : null;

				if (!TryConvertScalarToCLR(s, want, out converted[i]))
					return false;
			}

			return true;
		}

		private static void WriteBackRefs(object[] original, List<(int i, object box)> boxes)
		{
			if (boxes == null) return;
			foreach (var (i, kso) in boxes)
				Refs.SetValue(kso, original[i]);
		}

		internal static object CoerceToType(object value, Type target)
		{
			// A continued conversion error leaves the target's empty value, which a delegate's return value needs, having
			// no call to stop.
			_ = TryConvertScalarToCLR(value, target, out var result);
			return result;
		}

		/// <summary>As <see cref="CoerceToType"/>, but false when the script continued a conversion error.</summary>
		internal static bool TryCoerceToType(object value, Type target, out object result) => TryConvertScalarToCLR(value, target, out result);

		/// <summary>False when the script continued a conversion error, so the member must not run.</summary>
		private static bool TryConvertScalarToCLR(object value, Type target, out object result)
		{
			// A by-ref parameter converts as its element type. Unwrapped here, before the try below, so that a TypeError
			// for it is raised rather than swallowed.
			if (target != null && target.IsByRef)
				target = target.GetElementType();

			// unwrap our proxies when targeting CLR
			if (value is Clr.Type mt)
			{
				if (target == null || target == typeof(Type))
					return Converted(mt._type, out result);
			}
			if (value is Clr.Instance mi)
			{
				if (target == null) return Converted(mi._instance, out result);
				return TryConvertScalarToCLR(mi._instance, target, out result);
			}
			// A Ks.Task hands its underlying task to a Task-shaped parameter, so a script task can go back into
			// Task.WhenAll and friends. Unlike Clr.Instance it stays wrapped for an untyped slot: a Ks.Task
			// is a script object in its own right, and an `object` parameter should receive it as one.
			if (value is Ks.KeysharpTask kst && target != null && target != typeof(object) && target.IsInstanceOfType(kst.Underlying))
				return Converted(kst.Underlying, out result);
#if WINDOWS
			if (value is ComValue cv) // allow COM pointer to be passed on
				return Converted(cv.Ptr, out result);
#endif

			if (target != null && typeof(Delegate).IsAssignableFrom(target))
			{
				if (value is null) return Converted(null, out result);
				// value is a Keysharp callable (KeysharpFunc, KeysharpObject, etc.)
				return Converted(ClrDelegateMarshaler.FromKeysharpFunc(target, value), out result);
			}

			// If value is already of the desired reference type, keep it.
			if (target != null && value != null && target.IsInstanceOfType(value))
				return Converted(value, out result);

			if (target == null)
			{
				if (value is long l0 && l0 >= int.MinValue && l0 <= int.MaxValue)
					return Converted((int)l0, out result);

				return Converted(value, out result);
			}

			if (ArgCoercer.IsByteSpan(target))
				return Converted(value, out result);

			if (value is string && (target == typeof(char[]) || target.FullName == "System.ReadOnlySpan`1[System.Char]"))
				return Converted(value, out result);

			// Scalars go through the conversion policy the dynamic-invoke path uses (ArgCoercer), so the two
			// CLR boundaries cannot disagree on the same input. It is deliberately outside the try below: these
			// raise a TypeError for a genuinely non-numeric value, and that is the answer, not something to
			// swallow and retry. Numeric strings still convert, matching `"1" == 1`.
			// A conversion error here, thrown or continued, ends the candidate loop in TryMethod rather than trying
			// the next overload. Nothing is lost as things stand: TryBuildArguments rejects a candidate only for a
			// missing required argument, which is an arity question a conversion could not have answered anyway. If
			// it ever learns to reject a candidate on argument type, this has to move inside the try below.
			if (target == typeof(byte[]))
				return ArgCoercer.TryCoerceCast(value, target, out result);

			var kind = ArgCoercer.KindOf(target);

			if (kind != ArgCoercer.Kind.None && kind != ArgCoercer.Kind.Cast)
				return ArgCoercer.TryCoerceValue(value, target, boundary: false, out result);

			try
			{
				return Converted(Convert.ChangeType(value, target, CultureInfo.InvariantCulture), out result);
			}
			catch
			{
				return Converted(value, out result); // let Invoke surface mismatch
			}
		}

		private static bool Converted(object value, out object result)
		{
			result = value;
			return true;
		}

		// A conversion error the script continued ends the access with the empty value, before the member runs.
		private static bool Stopped(out object result)
		{
			result = DefaultObject;
			return true;
		}

		/// <summary>
		/// Wraps a CLR object as a <c>Ks.Clr</c> instance without the Task interception <see cref="ConvertOut"/>
		/// applies. This is what Clr.Wrap over a Ks.Task hands back, so the raw task surface stays reachable.
		/// </summary>
		internal static object WrapManaged(object value) =>
			value == null ? null : new Clr.Instance(value.GetType(), value);

		internal static object ConvertOut(object value)
		{
			if (value == null) return null;

			// The types a script already has, first: between them they are the overwhelming majority of returns.
			if (value is string or bool or long or double or Any) return value;

			if (value is Type t) return new Clr.Type(t);

			// A task becomes Ks.Task so Ks.Clr and #CSharp agree on what work-in-flight looks like, and so
			// `.Result` is a snapshot rather than a hard block that would freeze the message loop. One isinst,
			// on a path that was already allocating a Clr.Instance. ValueTask is a struct and is deliberately
			// left alone here; Await() and the Task() constructor accept it.
			if (value is Task task) return Ks.KeysharpTask.Wrap(task);

			// Every other numeric gets the same widening ArgCoercer applies to a typed return on the script side, so
			// the two directions of this boundary cannot disagree about what an Int32 or a Single looks like.
			// NormalizeScalar hands back the value itself when there is nothing to widen, which is how a CLR object
			// is told apart here.
			var widened = ArgCoercer.NormalizeScalar(value);

			// Wrap any CLR object as a Clr.Instance for AHK-like behavior
			return ReferenceEquals(widened, value) ? new Clr.Instance(value.GetType(), value) : widened;
		}

		// -------- Overload group cache --------

		internal sealed class MemberSet
		{
			internal List<MethodDescriptor> Methods { get; } = new();

			public static MemberSet Create(Type t, string name)
			{
				var set = new MemberSet();
				var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.IgnoreCase;
				foreach (var m in t.GetMember(name, MemberTypes.Method, flags))
					if (m is MethodInfo mi)
						set.Methods.Add(MethodMetadata.GetOrAdd(mi, static method => new(method)));
				return set;
			}
		}

		internal sealed class MethodDescriptor
		{
			internal readonly MethodInfo Method;
			internal readonly ParameterInfo[] Parameters;
			internal readonly int RequiredCount;
			internal readonly bool HasParams, UsesByteSpan, ByRefLikeReturn, GenericDefinition;
			internal readonly Type ParamsElementType;

			internal MethodDescriptor(MethodInfo method)
			{
				Method = method;
				Parameters = method.GetParameters();
				HasParams = Parameters.Length > 0 && Parameters[^1].IsDefined(typeof(ParamArrayAttribute), false);
				ParamsElementType = HasParams ? Parameters[^1].ParameterType.GetElementType() : null;
				RequiredCount = Parameters.Take(Parameters.Length - (HasParams ? 1 : 0)).Count(p => !p.IsOptional);
				UsesByteSpan = Parameters.Any(p => ArgCoercer.IsByteSpan(p.ParameterType));
				ByRefLikeReturn = method.ReturnType.IsByRefLike;
				GenericDefinition = method.IsGenericMethodDefinition;
			}

			internal bool CanAcceptArgCount(int count) => count >= RequiredCount && (HasParams || count <= Parameters.Length);
		}
	}
}
