using Keysharp.Builtins;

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
		private readonly Lazy<Type[]> programModules;
		private Type[] importedModules = [];
		private IEnumerable<Type> ProgramModules => programModules.Value.Concat(importedModules).Select(script.CanonicalModule).Distinct();
		// Defensive fallback for a script with no modules at all (the generated program always has the main module,
		// so this is effectively never used).
		private Dictionary<string, ScriptVar> programVars;
		// The variable store for the module currently executing on this thread (the main module when none is active,
		// e.g. on the UI thread).
		internal Dictionary<string, ScriptVar> GlobalVars => GetModuleVars(script.CurrentModuleType);
		// All modules and their global-variable stores, in declaration order, for ListVars.
		internal IEnumerable<KeyValuePair<Type, KeyValuePair<string, ScriptVar>[]>> AllModuleVars =>
			ProgramModules.Select(type => KeyValuePair.Create(type, GetModule(type).OriginalFields));
		private readonly Type defaultModuleType;
		private readonly Lazy<Type> ahkModuleType;
		private Type AhkModuleType => ahkModuleType.Value ?? importedModules.FirstOrDefault(type => type.Name == "AHK");
		internal Type DefaultModuleType => defaultModuleType;

		internal Variables(Script script)
		{
			this.script = script ?? throw new ArgumentNullException(nameof(script));
			programModules = new(FindProgramModules);
			ahkModuleType = new(() => programModules.Value.FirstOrDefault(type => type.Name == "AHK"));
			Prototypes = new(null, RegisterProgramClass);
			Statics = new(null, RegisterProgramClass);
			// Generated programs name their main module, so startup need not enumerate every nested type.
			var main = script.ProgramType?.GetNestedType(Keywords.MainModuleName);
			defaultModuleType = main != null && Script.IsModule(main) ? main : programModules.Value.FirstOrDefault();
		}

		private Type[] FindProgramModules() =>
			FindModules(script.ProgramType, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).ToArray();

		internal static IEnumerable<Type> FindModules(Type program, BindingFlags flags)
		{
			if (program == null) yield break;
			// A module class can be declared inside another: a nested module's in its parent's, and an imported file's other
			// modules' in the file's initial module's.
			foreach (var type in program.GetNestedTypes(flags))
				if (Script.IsModule(type))
				{
					yield return type;
					foreach (var nested in FindModules(type, flags)) yield return nested;
				}
		}

		// Only classes the script uses need registry entries. A class is the script's when it and each type around it, up
		// to the program type, is public, as generated classes are and as built-in classes are found.
		internal bool RegisterProgramClass(Type type)
		{
			if (!script.IsScriptAssembly(type)) return false;
			// Nesting is tested first, as it alone settles a lookup of a built-in type which has no entry.
			for (var nested = type; !script.IsProgramType(nested); nested = nested.DeclaringType)
				if (nested == null || !nested.IsNestedPublic)
					return false;

			if (!typeof(Any).IsAssignableFrom(type))
				return false;

			Script.InitClass(type);
			return true;
		}

		private sealed class ModuleScope(Type type)
		{
			// Module identity is available without reflecting over its variables, functions and classes.
			private readonly Lazy<ModuleNames> names = new(() => new ModuleNames(type));
			internal Module Instance;
			private ModuleNames extended;
			internal Type[] DeclarationTypes = [type];

			internal Dictionary<string, ScriptVar> Variables => (extended ?? names.Value).Variables;
			internal KeyValuePair<string, ScriptVar>[] OriginalFields => (extended ?? names.Value).OriginalFields;
			internal void Extend(ModuleScope addition)
			{
				var combined = new Dictionary<string, ScriptVar>(Variables, StringComparer.OrdinalIgnoreCase);
				foreach (var pair in addition.Variables) combined.TryAdd(pair.Key, pair.Value);
				extended = new(combined, [.. OriginalFields, .. addition.OriginalFields]);
				DeclarationTypes = [.. DeclarationTypes, .. addition.DeclarationTypes];
			}
		}

		private sealed class ModuleNames
		{
			internal readonly Dictionary<string, ScriptVar> Variables;
			internal readonly KeyValuePair<string, ScriptVar>[] OriginalFields;
			internal ModuleNames(Dictionary<string, ScriptVar> variables, KeyValuePair<string, ScriptVar>[] fields)
			{
				Variables = variables;
				OriginalFields = fields;
			}

			internal ModuleNames(Type type)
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

		private ModuleScope GetModule(Type type) => modules.GetOrAdd(script.CanonicalModule(type), static t => new(t));

		internal void AddImportedModules(Type[] added)
		{
			foreach (var type in added)
				if (script.CanonicalModule(type) is { } owner && owner != type)
					GetModule(owner).Extend(new(type));
			importedModules = [.. importedModules, .. added];
		}

		// The one object of a module. Creating it can start the module's initializer, which a circular import leads back
		// here, so the object stored first is the module's.
		internal Module ModuleObject(Type type)
		{
			type = script.CanonicalModule(type);
			var scope = GetModule(type);
			return scope.Instance ?? Interlocked.CompareExchange(ref scope.Instance, (Module)FastCtor.Instantiate(type), null) ?? scope.Instance;
		}

		/// <summary>
		/// The names a module declares, in name order: its variables, functions and classes, without what it imports. AHK's
		/// are every global built-in along with what a script's #Module AHK declares.
		/// </summary>
		internal string[] DeclaredNames(Type type)
		{
			var names = type == typeof(Ahk) ? script.ReflectionsData.GlobalNames.Concat(AhkModuleType != null ? DeclaredNames(AhkModuleType) : [])
				: GetModule(type).Variables.Keys.Except(GetModule(type).DeclarationTypes.SelectMany(owner => owner.GetCustomAttributes<ModuleBindingsAttribute>())
					.Where(bindings => !bindings.Declared).SelectMany(bindings => bindings.NameMemberPairs.Where((_, i) => (i & 1) == 0)),
					StringComparer.OrdinalIgnoreCase);
			return [.. names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
		}

		/// <summary>
		/// Every module with its qualified name: the script's, nested ones included, and the built-in ones. A script's
		/// #Module AHK is the built-in AHK module, whose object answers for both.
		/// </summary>
		internal IEnumerable<(string Name, Module Object)> AllModules =>
			ProgramModules.Where(type => type != AhkModuleType).Concat(Reflections.BuiltinModules)
				.Select(type => (Module.QualifiedName(type), ModuleObject(type)));

		internal static ScriptVar ResolveMember(Type owner, string member, ModuleBindingKind kind)
		{
			const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
			if (owner != null && (kind is ModuleBindingKind.Class or ModuleBindingKind.Module || !string.IsNullOrEmpty(member)))
			{
				switch (kind)
				{
					case ModuleBindingKind.Field when owner.GetField(member, flags) is { } field:
						return ScriptVar.Of(MethodPropertyHolder.GetOrAdd(field));
					case ModuleBindingKind.Property when owner.GetProperty(member, flags) is { } property:
						return ScriptVar.Of(MethodPropertyHolder.GetOrAdd(property));
					case ModuleBindingKind.BuiltinVariable when owner.GetProperty(member, flags) is { } builtin:
						return ScriptVar.Builtin(builtin);
					case ModuleBindingKind.Function:
						var declared = owner.GetMethods(flags).FirstOrDefault(candidate => candidate.Name == member && !candidate.IsSpecialName);
						if (declared != null)
						{
							if (declared.IsDefined(typeof(InlineCSharpAttribute), false))
								return ScriptVar.Function(declared);
							var name = Script.GetUserDeclaredName(declared) ?? declared.Name;
							var rd = Script.TheScript.ReflectionsData;
							var method = rd.flatPublicStaticMethods.TryGetValue(name, out var flat) && flat.DeclaringType == owner && flat.Name == member
								? flat : Reflections.FindAndCacheStaticMethod(owner, name, -1)?.mi;
							if (method != null && method.DeclaringType == owner)
								return ScriptVar.Function(method);
						}
						break;
					case ModuleBindingKind.Class when typeof(Any).IsAssignableFrom(owner):
					case ModuleBindingKind.Module when Script.IsModule(owner):
						return ScriptVar.Class(owner);
				}
			}

			throw new InvalidOperationException($"Module binding target {owner?.FullName}.{member} ({kind}) does not exist.");
		}

		internal VarRef MemberReference(Type owner, string member, ModuleBindingKind kind) =>
			VariableRefs.GetOrAdd((owner, kind is ModuleBindingKind.Class or ModuleBindingKind.Module ? null : member),
				static (_, target) => ResolveMember(target.owner, target.member, target.kind).CreateReference(target.member ?? target.owner.Name), (owner, member, kind));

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
			var orderedTypes = types.Where(type => !typesToRemoveSet.Contains(type)).OrderBy(Reflections.GetInheritanceDepth);

			// Lazy-initialize all other classes
			foreach (var t in orderedTypes)
			{
				Script.InitClass(t);
			}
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

		/// <summary>A module's own variables and their values, read from their fields, as a debugger lists them.</summary>
		internal IEnumerable<(string Name, object Value)> ModuleVariableValues(Type module)
		{
			if ((module ??= defaultModuleType) == null)
				yield break;

			foreach (var (name, variable) in GetModule(module).OriginalFields)
				if (variable.TryReadField(out var value))
					yield return (name, value);
		}

		/// <summary>A variable a module's code names, when a field stores it, read without running any accessor.</summary>
		internal bool TryReadModuleVariable(Type module, string key, out object value)
		{
			value = null;
			return TryGetModuleVar(module, key, out var v) && v.TryReadField(out value);
		}

		/// <summary>Assigns a variable a module's code names, when a field stores it, without running any accessor.</summary>
		internal bool TryWriteModuleVariable(Type module, string key, object value) =>
			TryGetModuleVar(module, key, out var v) && v.TryWriteField(value);

		internal bool TryGetBuiltinVar(string key, out ScriptVar v)
		{
			v = script.ReflectionsData.flatPublicStaticProperties.TryGetValue(key, out var prop) ? ScriptVar.Builtin(prop) : default;
			return v.Exists;
		}

		// AHK holds script-created variables as well as built-in variables, functions and classes.
		internal bool TryGetAhkMember(string key, out ScriptVar v) =>
			AhkModuleType != null && TryGetModuleVar(AhkModuleType, key, out v)
			|| TryGetBuiltinVar(key, out v) || TryGetBuiltinFunction(key, out v) || TryGetGlobalClass(key, out v);

		// What a global name finds from a module: its effective binding, then an AHK name.
		internal bool TryGetGlobal(Type module, string key, out ScriptVar v) =>
			TryGetModuleVar(module, key, out v) || TryGetAhkMember(key, out v);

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
