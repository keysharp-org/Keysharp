using Keysharp.Builtins;


namespace Keysharp.Runtime
{
	/// <summary>
	/// A module object. It answers only for the module's own names and its imports, and a name it lacks raises
	/// PropertyError, or MethodError when called. It has no __Item, so indexing one raises PropertyError too.
	/// </summary>
	public class Module : Any, IMetaObject
	{
		// A script module's type, which its object is not an instance of: creating one would start the module.
		private readonly Type declared;

		public Module() { }

		internal Module(Type declared) => this.declared = declared;

		internal virtual Type ModuleType => declared ?? GetType();

		private protected virtual bool TryGetMember(string name, out ScriptVar m) => TheScript.Vars.TryGetMember(ModuleType, name, out m);

		private protected virtual string[] DeclaredNames() => TheScript.Vars.DeclaredNames(ModuleType);

		/// <summary>
		/// Imports a module while the script runs and returns its module object. <paramref name="ModuleName"/> is resolved
		/// as an #Import of it written in the calling code's file would be, and a module the script has loaded, by #Import
		/// or an earlier call, is returned as it is. Otherwise the module and what it imports are compiled and loaded, and
		/// each new module's startup runs before this returns. Bodies run as threads of their own, deferred until the
		/// enclosing startup phase finishes when importing during #Startup.
		/// </summary>
		/// <param name="ModuleName">A module name, path or specifier, as #Import takes it.</param>
		/// <returns>The module object.</returns>
		/// <exception cref="Error">Thrown if the module cannot be found or compiled, or the compiler component is not installed.</exception>
		[Static]
		public static object Import(object @this, object ModuleName)
		{
			if (!ModuleName.CoerceString(out var name))
				return DefaultObject;

			return TheScript.Imports.Import(name);
		}

		/// <summary>Whether an auto-execute body of <paramref name="Mod"/> has begun running.</summary>
		[Static]
		public static object HasStarted(object @this, object Mod) => Mod is Module module
			? TheScript.HasModuleStarted(module.ModuleType)
			: Errors.TypeErrorOccurred(Mod, typeof(Module), DefaultObject);

		/// <summary>Starts the pending auto-execute body of <paramref name="Mod"/>, or requests it after bootstrap finishes.</summary>
		[Static]
		public static object Start(object @this, object Mod)
		{
			if (Mod is not Module module)
				return Errors.TypeErrorOccurred(Mod, typeof(Module), DefaultObject);

			TheScript.Units.UseModule(module.ModuleType, force: true);

			return DefaultObject;
		}

		/// <summary>Returns the module variable's reference, or unset when the module has no such member.</summary>
		public object __Ref(object Name)
		{
			if (!Name.CoerceString(out var name))
				return DefaultObject;

			return TryGetMember(name, out var member) ? member.MakeRef(name) : null;
		}

		/// <summary>
		/// Enumerates what the module declares, in name order: its variables, functions and classes, but not what it
		/// imports. With two variables each name comes with its value, which is unset for a variable without one.
		/// </summary>
		public object __Enum(object Count)
		{
			if (!Count.CoerceInt(out var count, 1))
				return DefaultObject;

			var names = DeclaredNames();
			var position = -1;
			return new Enumerator(this, count, () => ++position < names.Length, () => names[position],
				() => (names[position], TryGetMember(names[position], out var member) ? member.Get() : null), () => position = -1);
		}

		// Reads a member of the module, or is false for a name the module lacks, which its prototype may still have. A
		// module's own names come first, as in AutoHotkey's ScriptModule::Invoke.
		internal bool TryGetProperty(string name, object[] args, out object value)
		{
			value = null;

			if (!TryGetMember(name, out var m))
				return false;

			var target = m.Get();
			value = target == null ? Errors.VarUnsetErrorOccurred(null, m.DeclaredName(name))
					: args != null && args.Length > 0 ? Script.GetIndexOrNull(target, args)
					: target;
			return true;
		}

		// Assigns a member of the module, `args` being any index arguments and then the value, or is false for a name the
		// module lacks.
		internal bool TrySetProperty(string name, object[] args)
		{
			if (!TryGetMember(name, out var m))
				return false;

			if (args.Length == 1)
			{
				if (m.RequireWritable(VarUsage.Assign, name))
					m.Set(args[0]);
			}
			else
			{
				var target = m.Get();
				_ = target == null ? Errors.VarUnsetErrorOccurred(null, m.DeclaredName(name)) : Script.SetObject(target, args);
			}

			return true;
		}

		// Null for a missing member, which the caller raises as for any object without the property.
		object IMetaObject.Get(string name, object[] args) => TryGetProperty(name, args, out var value) ? value : null;
		bool IMetaObject.TryGet(string name, object[] args, out object value) => TryGetProperty(name, args, out value);

		void IMetaObject.Set(string name, object[] args, object value)
		{
			if (!TrySetProperty(name, [.. args ?? [], value]))
				_ = Errors.MissingPropertyErrorOccurred(this, name);
		}

		object IMetaObject.Call(string name, object[] args) => TryCall(name, args, out var result) ? result : Errors.MissingMethodErrorOccurred(this, name);

		/// <summary>
		/// Calls <paramref name="name"/> if the module declares it or its prototype has it, and returns whether it did. A null
		/// name is a call of the module itself, which asks only the prototype for Call, as in AutoHotkey.
		/// </summary>
		internal bool TryCall(string name, object[] args, out object result)
		{
			args ??= System.Array.Empty<object>();

			if (name != null && TryGetMember(name, out var m))
			{
				var target = m.Get();
				// As a named import's call does, so a function's own Call answers and the expression decides whether a missing result is an error.
				result = target == null ? Errors.VarUnsetErrorOccurred(null, m.DeclaredName(name)) : Script.InvokeOrNull(target, null, args);
				return true;
			}

			// The methods every value has, such as HasProp, come from the prototype.
			if (Script.GetMethodOrProperty(this, name ?? "Call", -1, throwIfMissing: false, invokeMeta: false).Item2 is KeysharpFunc method)
			{
				result = method.CallInst(this, args);
				return true;
			}

			result = null;
			return false;
		}

		object IMetaObject.get_Item(object[] indexArgs) => Errors.MissingPropertyErrorOccurred(this, "__Item");

		void IMetaObject.set_Item(object[] indexArgs, object value) => _ = Errors.MissingPropertyErrorOccurred(this, "__Item");

		// A module has no ToString a script can call, as in AutoHotkey.
		[PublicHiddenFromUser]
		public override string ToString() => QualifiedName(declared ?? GetType());

		// A nested module, a script's or a built-in, takes its path from the modules declaring it. The application's file
		// declares its modules as an imported file does, but they are named without it, as AutoHotkey names them.
		internal static string QualifiedName(Type type)
		{
			var name = Script.GetUserDeclaredName(type) ?? type.Name;
			var entry = Script.TheScript?.Vars?.DefaultModuleType;

			while ((type = type.DeclaringType) != null && Script.IsModule(type) && type != entry)
				name = (Script.GetUserDeclaredName(type) ?? type.Name) + ":" + name;

			return name;
		}
	}

	/// <summary>
	/// The AHK module, which holds the built-in variables, functions and classes, and what the custom #Module AHK of the
	/// code that produced the object declares. A sealed library's object keeps its own custom AHK when passed to a host.
	/// </summary>
	[UserDeclaredName("AHK")]
	public class Ahk : Module
	{
		private readonly Type custom;
		private readonly bool capturesOwner;

		public Ahk() { }

		internal Ahk(Type custom) => (this.custom, capturesOwner) = (custom, true);

		private Type Custom => capturesOwner ? custom : TheScript.Units.ApplicationAhkType;

		internal override Type ModuleType => Custom;

		private protected override bool TryGetMember(string name, out ScriptVar m) => TheScript.Vars.TryGetAhkMember(Custom, name, out m);

		private protected override string[] DeclaredNames() => TheScript.Vars.AhkDeclaredNames(Custom);
	}
}
