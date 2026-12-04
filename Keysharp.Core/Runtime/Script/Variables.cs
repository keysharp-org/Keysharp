using Keysharp.Builtins;
using Keysharp.Internals.Scripting;

namespace Keysharp.Runtime
{
	public class Variables
	{
		private readonly Script script;

		public LazyDictionary<Type, Prototype> Prototypes;
		public LazyDictionary<Type, Class> Statics;
		internal List<(string, bool)> preloadedDlls = [];
		internal DateTime startTime = DateTime.UtcNow;
		private readonly ConcurrentDictionary<Type, ModuleScope> modules = new();
		// Physical members use (declaring type, CLR name); classes and nested built-in modules use (their type, null).
		internal readonly ConcurrentDictionary<(Type, string), VarRef> VariableRefs = new();
		// The graph's module types, which grow with each run-time import.
		private Type[] ProgramModules => script.Units.ModuleTypes;
		// Defensive fallback for a script with no modules at all (the generated program always has the main module,
		// so this is effectively never used).
		private Dictionary<string, ScriptVar> programVars;
		// The variable store for the module currently executing on this thread (the main module when none is active,
		// e.g. on the UI thread).
		internal Dictionary<string, ScriptVar> GlobalVars => GetModuleVars(script.CurrentModuleType);
		// All modules and their global-variable stores, in declaration order, for ListVars.
		internal IEnumerable<KeyValuePair<Type, KeyValuePair<string, ScriptVar>[]>> AllModuleVars =>
			ProgramModules.Where(script.Units.HasBeenUsed).Select(type => KeyValuePair.Create(type, GetModule(type).OriginalFields));
		private readonly Type defaultModuleType;
		private readonly ConcurrentDictionary<Type, Ahk> ahkObjects = new();
		internal Type DefaultModuleType => defaultModuleType;

		internal Variables(Script script)
		{
			this.script = script ?? throw new ArgumentNullException(nameof(script));
			Prototypes = new(null, RegisterProgramClass);
			Statics = new(null, RegisterProgramClass);
			defaultModuleType = script.Units.EntryModuleType;
		}

		// Only classes the script uses need registry entries. A class is the script's when it and each type around it, up
		// to its module, is public, as generated classes are and as built-in classes are found.
		internal bool RegisterProgramClass(Type type)
		{
			// Nesting is tested first, as it alone settles a lookup of a built-in type which has no entry.
			if (!script.Units.OwnsClass(type)) return false;

			if (!typeof(Any).IsAssignableFrom(type))
				return false;

			// Using a class is using its module, which starts first.
			if (MethodPropertyHolder.ResolveModuleType(type) is { } module)
				Script.UseModule(module);

			Script.InitClass(type);
			return true;
		}

		private sealed class ModuleScope(Type type)
		{
			private readonly Lock sync = new();
			// Module identity is available without reflecting over its variables, functions and classes.
			private ModuleNames names;
			internal readonly Type Type = type;
			internal Module Instance;

			private ModuleNames Names => Volatile.Read(ref names) ?? Build();
			internal Dictionary<string, ScriptVar> Variables => Names.Variables;
			internal KeyValuePair<string, ScriptVar>[] OriginalFields => Names.OriginalFields;
			internal HashSet<string> Imported => Names.Imported;

			private ModuleNames Build()
			{
				lock (sync)
					return names ??= new ModuleNames(Type, Script.TheScript?.Units?.ImportsOf(Type) ?? []);
			}

			/// <summary>
			/// Adds the names a run-time import's sections reopening this module declare. The names are replaced as a whole,
			/// keeping the variables the module has, so a reader sees them before or after.
			/// </summary>
			internal void Extend(ModuleNames extension)
			{
				lock (sync)
					Volatile.Write(ref names, new ModuleNames(Names, extension));
			}
		}

		private sealed class ModuleNames
		{
			internal readonly Dictionary<string, ScriptVar> Variables;
			internal readonly KeyValuePair<string, ScriptVar>[] OriginalFields;
			// The names that are imports, which the module does not declare.
			internal readonly HashSet<string> Imported = new(StringComparer.OrdinalIgnoreCase);

			// A module's names with those reopened sections add: a name the module has stays its own.
			internal ModuleNames(ModuleNames module, ModuleNames extension)
			{
				Variables = new Dictionary<string, ScriptVar>(module.Variables, StringComparer.OrdinalIgnoreCase);
				Imported.UnionWith(module.Imported);
				var fields = module.OriginalFields.ToList();
				foreach (var (name, variable) in extension.Variables)
					if (Variables.TryAdd(name, variable) && extension.Imported.Contains(name))
						Imported.Add(name);
				fields.AddRange(extension.OriginalFields.Where(field => !module.Variables.ContainsKey(field.Key)));
				OriginalFields = [.. fields];
			}

			internal ModuleNames(Type type, ScriptUnits.ImportedName[] imports)
			{
				var declared = GatherTypeVariables(type);
				var builtin = type.Assembly == typeof(Module).Assembly;
				// Avoid LINQ specializations over ScriptVar during startup.
				Variables = new Dictionary<string, ScriptVar>(declared.Count, StringComparer.OrdinalIgnoreCase);
				var fieldCount = 0;

				foreach (var (name, holder) in declared)
				{
					Variables[name] = builtin && holder.pi != null ? ScriptVar.Builtin(holder.pi) : ScriptVar.Of(holder);

					if (holder.fi != null)
						fieldCount++;
				}

				OriginalFields = fieldCount == 0 ? [] : new KeyValuePair<string, ScriptVar>[fieldCount];
				fieldCount = 0;

				foreach (var (name, holder) in declared)
					if (holder.fi != null)
						OriginalFields[fieldCount++] = KeyValuePair.Create(name, ScriptVar.Of(holder));

				// A script module's functions and classes are among its variables, and its other methods are the compiler's own.
				if (builtin)
				{
					foreach (var nested in type.GetNestedTypes(BindingFlags.Public)
						.Where(t => typeof(Any).IsAssignableFrom(t)
							&& !t.IsDefined(typeof(PublicHiddenFromUser), false)))
						Variables[Script.GetUserDeclaredName(nested) ?? nested.Name] = ScriptVar.Class(nested);
					foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
						.Where(m => !m.IsSpecialName && !m.IsDefined(typeof(PublicHiddenFromUser), false)))
						Variables[Script.GetUserDeclaredName(method) ?? method.Name] = ResolveMember(type, method.Name, ModuleBindingKind.Function);
				}

				foreach (var bindings in type.GetCustomAttributes<ModuleBindingsAttribute>())
				{
					var pairs = bindings.NameMemberPairs;
					for (var i = 0; i < pairs.Length; i += 2)
					{
						if (string.IsNullOrEmpty(pairs[i]) || bindings.Owner == null)
							throw new InvalidOperationException($"Invalid module binding on {type.FullName}.");
						Variables[pairs[i]] = ResolveMember(bindings.Owner, pairs[i + 1], bindings.Kind);
					}
				}

				foreach (var (name, owner, member, kind) in imports)
				{
					Variables[name] = ResolveMember(owner, member, kind);
					Imported.Add(name);
				}
			}
		}

		[Flags]
		internal enum VariableType
		{
			Field = 1,
			Property = 2,
			NormalName = 4,
			SpecialName = 8,
		}

		internal static Dictionary<string, MethodPropertyHolder> GatherTypeVariables(Type t, VariableType vartypes = VariableType.Field | VariableType.Property | VariableType.NormalName, string funcName = null)
		{
			// Public only. The lowerer emits a module's variables, functions, classes and SL_ static-local fields `public static`,
			// and a field caching a built-in it uses `private`, which is no script variable. NonPublic would also make C#
			// accessibility meaningless inside a `#CSharp` block, where `private static long[] scratch` would become a script global.
			var flags = BindingFlags.Static | BindingFlags.Public;
			PropertyInfo[] props = null;
			FieldInfo[] fields = null;

			if (vartypes.HasFlag(VariableType.Field))
				fields = t.GetFields(flags);
			if (vartypes.HasFlag(VariableType.Property))
				props = t.GetProperties(flags);

			var vars = new Dictionary<string, MethodPropertyHolder>((fields?.Length ?? 0) + (props?.Length ?? 0), StringComparer.OrdinalIgnoreCase);

			bool wantnormal = vartypes.HasFlag(VariableType.NormalName);
			bool wantspecial = vartypes.HasFlag(VariableType.SpecialName);

			if (vartypes.HasFlag(VariableType.Field))
			{
				// A member's C# name decides what it is, and the name it is known by is its declared spelling where it has one.
				foreach (var field in fields)
				{
					string name = field.Name;
					if (field.IsDefined(typeof(InlineCSharpAttribute), false))
					{
						if (wantspecial) continue;
					}
					else
					{
						if (name.StartsWith("@", StringComparison.Ordinal)) name = name.Substring(1);
						if (name.StartsWith(Keywords.EscapePrefix, StringComparison.Ordinal)) name = name.Substring(Keywords.EscapePrefix.Length);
						if (name.StartsWith(Keywords.StaticLocalFieldPrefix, StringComparison.Ordinal))
						{
							if (wantnormal) continue;
							name = ExtractStaticLocalUserName(name, funcName);
							if (name == null) continue;
						}
						else if (IsSpecialName(name))
						{
							if (wantnormal) continue;
						}
						else if (wantspecial) continue;
					}
					if (field.IsDefined(typeof(PublicHiddenFromUser), false)) continue;
					vars[Script.GetUserDeclaredName(field) ?? name] = MethodPropertyHolder.GetOrAdd(field);
				}
			}

			if (vartypes.HasFlag(VariableType.Property))
			{
				foreach (var prop in props)
				{
					var name = prop.Name;
					if (prop.IsDefined(typeof(InlineCSharpAttribute), false))
					{
						if (wantspecial) continue;
					}
					else
					{
						if (name.StartsWith("@", StringComparison.Ordinal)) name = name.Substring(1);
						bool isSpecial = IsSpecialName(name);
						if (wantspecial && !isSpecial) continue;
						if (wantnormal && isSpecial) continue;
					}
					if (prop.IsDefined(typeof(PublicHiddenFromUser), false)) continue;
					vars[Script.GetUserDeclaredName(prop) ?? name] = MethodPropertyHolder.GetOrAdd(prop);
				}
			}

			return vars;
		}

		internal static bool IsSpecialName(string name) => name.Length > 3 && char.IsAsciiLetterUpper(name[0]) && char.IsAsciiLetterUpper(name[1]) && name[2] == '_';

		internal Dictionary<string, ScriptVar> GetModuleVars(Type moduleType)
		{
			// A null module means "the global scope": resolve to the main module's store. Only a script with no
			// modules at all (never in practice) has nothing to resolve to; gather from the program type then.
			moduleType ??= defaultModuleType;
			if (moduleType == null)
				return programVars ??= GatherTypeVariables(script.ProgramType).ToDictionary(kv => kv.Key, kv => ScriptVar.Of(kv.Value), StringComparer.OrdinalIgnoreCase);

			return GetModule(moduleType).Variables;
		}

		private ModuleScope GetModule(Type type) => modules.GetOrAdd(script.CanonicalModule(type), static type => new(type));

		/// <summary>
		/// Prepares to make <paramref name="extension"/>, which holds a run-time import's sections reopening
		/// <paramref name="module"/>, part of that module, and returns the step that does it: its names join the module's, and
		/// its code runs in the module's scope and context. Only preparing can fail.
		/// </summary>
		internal Action Extend(Type extension, Type module, ScriptUnits.ImportedName[] imports)
		{
			var scope = GetModule(module);
			var names = new ModuleNames(extension, imports);
			// The module's own names are built now too, which leaves the returned step nothing that can fail.
			_ = scope.Variables;
			return () => scope.Extend(names);
		}

		// The one object of a module. A script's module starts when its type is first used, so its object only names the type.
		internal Module ModuleObject(Type type)
		{
			var scope = GetModule(type);
			if (IsCustomAhk(scope.Type)) return AhkObject(scope.Type);
			return scope.Instance ?? Interlocked.CompareExchange(ref scope.Instance, scope.Type.Assembly == typeof(Module).Assembly
				? (Module)FastCtor.Instantiate(scope.Type) : new Module(scope.Type), null) ?? scope.Instance;
		}

		/// <summary>
		/// The names a module declares, in name order: its variables, functions and classes, without what it imports.
		/// </summary>
		internal string[] DeclaredNames(Type type)
		{
			var scope = GetModule(type);
			return Ordered(scope.Variables.Keys.Except(scope.Imported, StringComparer.OrdinalIgnoreCase));
		}

		/// <summary>AHK's names: every global built-in along with what the given custom #Module AHK declares.</summary>
		internal string[] AhkDeclaredNames(Type custom) =>
			Ordered(script.ReflectionsData.GlobalNames.Concat(custom != null ? DeclaredNames(custom) : []));

		private static string[] Ordered(IEnumerable<string> names) => [.. names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

		/// <summary>
		/// Every module with its qualified name: the script's, nested ones included, and the built-in ones. A script's
		/// #Module AHK adds to the built-in AHK module, so it is listed as the AHK object its code has.
		/// </summary>
		internal IEnumerable<(string Name, Module Object)> AllModules => ProgramModules.Concat(Reflections.BuiltinModules)
			.Select(type => (Module.QualifiedName(type), ModuleObject(type)))
			.Concat(ahkObjects.Values.Select(module => ("AHK", (Module)module)));

		/// <summary>Whether <paramref name="type"/> is a script's own #Module AHK, which adds to the built-in one.</summary>
		internal static bool IsCustomAhk(Type type) => type.Name == "AHK" && !Script.IsModule(type.DeclaringType) && Script.IsModule(type);

		/// <summary>
		/// The effective custom AHK owner of <paramref name="module"/>, or null. Source without its own owner follows the
		/// current application; a closed import retains its compiled context.
		/// </summary>
		internal Type AhkTypeOf(Type module) => script.Units.AhkTypeOf(module ?? defaultModuleType);

		/// <summary>
		/// The application's one AHK object, or a sealed library's object keeping its own custom AHK owner.
		/// </summary>
		internal Ahk AhkObject(Type custom)
		{
			custom = custom == null ? null : script.CanonicalModule(custom);
			return custom == null || custom == script.Units.ApplicationAhkType ? (Ahk)ModuleObject(typeof(Ahk))
				: ahkObjects.GetOrAdd(custom, static type => new Ahk(type));
		}

		internal Ahk AhkObjectOf(Type module)
		{
			module ??= defaultModuleType;
			var custom = AhkTypeOf(module);
			return custom != null || script.Units.FollowsApplicationAhk(module) ? AhkObject(custom)
				: ahkObjects.GetOrAdd(typeof(Ahk), static _ => new Ahk(null));
		}

		// Resolve without caching script state, so an import can reject invalid targets before publishing its owners.
		internal static MemberInfo ResolveMemberInfo(Type owner, string member, ModuleBindingKind kind)
		{
			const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
			if (owner != null && (kind is ModuleBindingKind.Class or ModuleBindingKind.Module || !string.IsNullOrEmpty(member)))
			{
				MemberInfo target = kind switch
				{
					ModuleBindingKind.Field => owner.GetField(member, flags),
					ModuleBindingKind.Property or ModuleBindingKind.BuiltinVariable => owner.GetProperty(member, flags),
					ModuleBindingKind.Function => owner.GetMethods(flags).FirstOrDefault(candidate => candidate.Name == member && !candidate.IsSpecialName),
					ModuleBindingKind.Class when typeof(Any).IsAssignableFrom(owner) => owner,
					ModuleBindingKind.Module when Script.IsModule(owner) => owner,
					_ => null,
				};
				if (target != null) return target;
			}

			throw new InvalidOperationException($"Module binding target {owner?.FullName}.{member} ({kind}) does not exist.");
		}

		internal static ScriptVar ResolveMember(Type owner, string member, ModuleBindingKind kind)
		{
			var target = ResolveMemberInfo(owner, member, kind);
			if (target is FieldInfo field) return ScriptVar.Of(MethodPropertyHolder.GetOrAdd(field));
			if (target is PropertyInfo property)
				return kind == ModuleBindingKind.BuiltinVariable ? ScriptVar.Builtin(property) : ScriptVar.Of(MethodPropertyHolder.GetOrAdd(property));
			if (target is Type type) return ScriptVar.Class(type);
			var declared = (MethodInfo)target;
			if (declared.IsDefined(typeof(InlineCSharpAttribute), false)) return ScriptVar.Function(declared);
			var name = Script.GetUserDeclaredName(declared) ?? declared.Name;
			var rd = Script.TheScript.ReflectionsData;
			var method = rd.flatPublicStaticMethods.TryGetValue(name, out var flat) && flat.DeclaringType == owner && flat.Name == member
				? flat : Reflections.FindAndCacheStaticMethod(owner, name, -1)?.mi;
			if (method != null && method.DeclaringType == owner) return ScriptVar.Function(method);
			throw new InvalidOperationException($"Module binding target {owner?.FullName}.{member} ({kind}) does not exist.");
		}

		// Generated code names an inline C# member on every read, write and call, which reflection is too slow to repeat.
		private readonly ConcurrentDictionary<(Type, string, ModuleBindingKind), ScriptVar> members = new();

		internal ScriptVar Member(Type owner, string member, ModuleBindingKind kind) =>
			members.GetOrAdd((owner, member, kind), static key => ResolveMember(key.Item1, key.Item2, key.Item3));

		internal VarRef MemberReference(Type owner, string member, ModuleBindingKind kind)
		{
			if (kind is not (ModuleBindingKind.Class or ModuleBindingKind.Module))
				Script.UseModule(MethodPropertyHolder.ResolveModuleType(owner));
			return VariableRefs.GetOrAdd((owner, kind is ModuleBindingKind.Class or ModuleBindingKind.Module ? null : member),
				static (_, target) => ResolveMember(target.owner, target.member, target.kind).CreateReference(target.member ?? target.owner.Name), (owner, member, kind));
		}

		internal static string ExtractStaticLocalUserName(string staticFieldName, string funcName = null)
		{
			var s = staticFieldName.TrimStart('@');

			// Expect: SL_<lenF>_<func>_<var>
			// Example: SL_7_my__func___a

			var start = s.IndexOf(Keywords.StaticLocalFieldPrefix, StringComparison.Ordinal);

			if (start == -1)
				return null;

			int i = start + Keywords.StaticLocalFieldPrefix.Length;

			// read lenF
			int lenF = 0;
			while (i < s.Length && char.IsDigit(s[i]))
			{
				lenF = (lenF * 10) + (s[i] - '0');
				i++;
			}
			if (i >= s.Length || s[i] != '_') return null;
			i++; // skip '_'

			if (i + lenF > s.Length) return null;
			if (funcName != null)
			{
				var funcInField = s.AsSpan(i, lenF);
				if (!funcInField.Equals(funcName, StringComparison.OrdinalIgnoreCase))
					return null; // function name doesn't match
			}
			i += lenF;
			if (i >= s.Length || s[i] != '_') return null;
			i++; // skip '_'

			if (i >= s.Length) return null;

			return s.Substring(i);
		}

		public void InitClasses()
		{
			var anyType = typeof(Any);
			var types = script.ReflectionsData.stringToTypes.Values
				.Where(type => type.IsClass && !type.IsAbstract && anyType.IsAssignableFrom(type));
			types = types.Concat(
				Reflections.GetNestedTypes(types.ToArray())
					.Where(type => type.IsClass && !type.IsAbstract && anyType.IsAssignableFrom(type))
			);

			// The script's own classes are registered as they are first used (see RegisterProgramClass).
			types = types.Distinct();

			/*
            var types = AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(assembly => assembly.GetTypes())
                .Where(type => type.IsClass && !type.IsAbstract && anyType.IsAssignableFrom(type));
			*/

			// Initiate necessary base types in specific order
			InitClass(typeof(KeysharpFunc));
			// Need to do this so that KeysharpFunc methods contain themselves in the prototype,
			// meaning a circular reference. This shouldn't prevent garbage collection, but
			// I haven't verified that.
			var fop = Prototypes[typeof(KeysharpFunc)];
			KeysharpFunc.PrototypeCall = fop.op["Call"].Call as KeysharpFunc;
			foreach (var op in fop.op)
			{
				var opm = op.Value;
				if (opm.Value is KeysharpFunc fov && fov != null)
				{
					fov.SetBaseInternal(fop);
				}
				if (opm.Get is KeysharpFunc fog && fog != null)
				{
					fog.SetBaseInternal(fop);
				}
				if (opm.Set is KeysharpFunc fos && fos != null)
				{
					fos.SetBaseInternal(fop);
				}
				if (opm.Call is KeysharpFunc foc && foc != null)
				{
					foc.SetBaseInternal(fop);
				}
			}
			InitClass(typeof(Any));
			InitClass(typeof(KeysharpObject));
			InitClass(typeof(Class));

			// Class.Base == Object
			Statics[typeof(Class)].SetBaseInternal(Statics[typeof(KeysharpObject)]);
			// Any.Base == Class.Prototype
			Statics[typeof(Any)].SetBaseInternal(Prototypes[typeof(Class)]);

			// Remove __New because it's only for internal overrides
			Prototypes[typeof(Any)].op.Remove("__New");

			// Manually define Object static instance prototype property to be the Object prototype
			var ksoStatic = Statics[typeof(KeysharpObject)];
			ksoStatic.DefinePropInternal("Prototype", new OwnPropsDesc(Prototypes[typeof(KeysharpObject)]));
			// Object.Base == Any
			ksoStatic.SetBaseInternal(Statics[typeof(Any)]);

			//KeysharpFunc was initialized when Object wasn't, so define the bases
			Prototypes[typeof(KeysharpFunc)].SetBaseInternal(Prototypes[typeof(KeysharpObject)]);
			Statics[typeof(KeysharpFunc)].SetBaseInternal(Statics[typeof(KeysharpObject)]);

			// Runtime module classes are not reflected as script-visible built-ins, but generated
			// module classes derive from them and therefore need prototype entries.
			InitClass(typeof(Module));
			InitClass(typeof(Ahk));

			// Do not initialize the core types again
			var typesToRemoveSet = new HashSet<Type>(new[]
			{
				typeof(Any),
				typeof(KeysharpFunc),
				typeof(KeysharpObject),
				typeof(Class),
				typeof(Module),
				typeof(Ahk)
			});
			// Lazy-initialize all other classes, shallower ones first and each depth in discovery order: what OrderBy gave,
			// without the SIMD helper it compiles at every launch.
			var byDepth = new List<List<Type>>();
			foreach (var type in types)
				if (!typesToRemoveSet.Contains(type))
				{
					var depth = Reflections.GetInheritanceDepth(type);
					while (byDepth.Count <= depth)
						byDepth.Add([]);
					byDepth[depth].Add(type);
				}

			foreach (var level in byDepth)
				foreach (var t in level)
					Script.InitClass(t);
		}

		public bool HasVariable(string key) => HasVariable(script.CurrentModuleType, key);

		public bool HasVariable(Type moduleType, string key) => TryGetGlobal(moduleType, key, out _);

		public object GetVariable(string key) => GetVariable(script.CurrentModuleType, key);

		public object GetVariable(Type moduleType, string key) => TryGetGlobal(moduleType, key, out var v) ? v.Get() : null;

		public object SetVariable(string key, object value) => SetVariable(script.CurrentModuleType, key, value);

		public object SetVariable(Type moduleType, string key, object value)
		{
			if (TryGetModuleWriteTarget(moduleType, key, out var v) && v.RequireWritable(VarUsage.Assign, key))
				v.Set(value);

			return value;
		}

		// A module-level write reaches its own declaration, then a built-in variable.
		internal bool TryGetModuleWriteTarget(Type module, string key, out ScriptVar v) =>
			TryGetModuleVar(module, key, out v) || TryGetBuiltinVar(key, out v);

		// The compiler supplies every effective imported name, so a lookup never traverses an import graph.
		internal bool TryGetModuleVar(Type module, string key, out ScriptVar v)
		{
			v = default;

			return (module ??= defaultModuleType) != null && GetModule(module).Variables.TryGetValue(key, out v);
		}

		internal bool TryGetMember(Type module, string key, out ScriptVar v) => TryGetModuleVar(module, key, out v);

		/// <summary>A module's own variables and their field values, as a debugger lists them.</summary>
		internal IEnumerable<(string Name, object Value)> ModuleVariableValues(Type module)
		{
			if ((module ??= defaultModuleType) == null || !script.Units.HasBeenUsed(module)) yield break;
			foreach (var (name, variable) in GetModule(module).OriginalFields)
				if (variable.TryReadField(out var value)) yield return (name, value);
		}

		/// <summary>Reads a module variable's field without running an accessor.</summary>
		internal bool TryReadModuleVariable(Type module, string key, out object value)
		{
			value = null;
			return TryGetModuleVar(module, key, out var variable) && variable.TryReadField(out value);
		}

		/// <summary>Assigns a module variable's field without running an accessor.</summary>
		internal bool TryWriteModuleVariable(Type module, string key, object value) =>
			TryGetModuleVar(module, key, out var variable) && variable.TryWriteField(value);

		internal bool TryGetBuiltinVar(string key, out ScriptVar v)
		{
			v = script.ReflectionsData.flatPublicStaticProperties.TryGetValue(key, out var prop) ? ScriptVar.Builtin(prop) : default;
			return v.Exists;
		}

		// AHK holds what a custom #Module AHK declares as well as built-in variables, functions and classes.
		internal bool TryGetAhkMember(Type custom, string key, out ScriptVar v)
		{
			v = default;
			return custom != null && TryGetModuleVar(custom, key, out v)
				|| TryGetBuiltinVar(key, out v) || TryGetBuiltinFunction(key, out v) || TryGetGlobalClass(key, out v);
		}

		// Open source can acquire a different application AHK after a runtime import.
		internal bool TryGetGlobal(Type module, string key, out ScriptVar v) =>
			TryGetModuleVar(module, key, out v) || TryGetAhkMember(AhkTypeOf(module), key, out v);

		private bool TryGetBuiltinFunction(string key, out ScriptVar v)
		{
			v = script.ReflectionsData.flatPublicStaticMethods.TryGetValue(key, out var method) ? ScriptVar.Function(method) : default;
			return v.Exists;
		}

		private bool TryGetGlobalClass(string key, out ScriptVar v)
		{
			v = script.ReflectionsData.TryGetGlobalClass(key, out var type) ? ScriptVar.Class(type) : default;
			return v.Exists;
		}
	}
}
