namespace Keysharp.Builtins
{
	/// <summary>
	/// Public interface for Obj*() functions.
	/// </summary>
	public static class Objects
	{
		/// <summary>
		/// Builds the <c>{ X, Y, Width, Height }</c> rectangle object that is Keysharp's one shape for handing a rectangle
		/// back to a script — <c>WinEvent</c>'s Move/CaretMove <c>A_EventInfo</c>, <c>Monitor.Bounds</c> and
		/// <c>Monitor.WorkArea</c> all use it, so they stay literally the same shape rather than three lookalikes.
		/// </summary>
		internal static KeysharpObject RectObject(long x, long y, long w, long h)
		{
			var o = new KeysharpObject();
			o.DefinePropInternal("X", new OwnPropsDesc(x));
			o.DefinePropInternal("Y", new OwnPropsDesc(y));
			o.DefinePropInternal("Width", new OwnPropsDesc(w));
			o.DefinePropInternal("Height", new OwnPropsDesc(h));
			return o;
		}

		/// <summary>
		/// Returns the current capacity of the object's internal dictionary of properties.
		/// </summary>
		/// <param name="obj">The object for which to query the capacity.</param>
		/// <returns>The capacity</returns>
		public static object ObjGetCapacity(object obj)
		{
			if (obj is KeysharpObject kso)
				return (long)(kso.op?.Capacity ?? 0);

			return Errors.TypeErrorOccurred(obj, typeof(KeysharpObject));
		}

		/// <summary>
		/// Returns whether an object contains an OwnProp by the specified name.
		/// </summary>
		/// <param name="obj">The obj to search for an OwnProp on.</param>
		/// <param name="name">The OwnProp name to search for.</param>
		/// <returns>Returns 1 if an object owns a property by the specified name, otherwise 0.</returns>
		/// <exception cref="TypeError">A <see cref="TypeError"/> exception is thrown if obj is not an object.</exception>
		public static long ObjHasOwnProp(object obj, object name) => obj is Struct
			? (long)Errors.TypeErrorOccurred(obj, typeof(KeysharpObject), 0L) : KeysharpObject.HasOwnProp(obj, name);

		/// <summary>
		/// Returns the number of properties owned by an object.
		/// </summary>
		/// <param name="obj">The object to get the OwnProps count for.</param>
		/// <returns>The number of properties owned by an obj.</returns>
		/// <exception cref="Error">An <see cref="Error"/> exception is thrown if obj was not of type KeysharpObject.</exception>
		public static long ObjOwnPropCount(object obj) => obj is Struct
			? (long)Errors.TypeErrorOccurred(obj, typeof(KeysharpObject), 0L) : KeysharpObject.OwnPropCount(obj);

		/// <summary>
		/// Returns an OwnProps iterator for the given object.
		/// </summary>
		/// <param name="obj">The object whose OwnProps will be retrieved.</param>
		/// <returns>An <see cref="Enumerator"/> object for obj.</returns>
		/// <exception cref="TypeError">A <see cref="TypeError"/> exception is thrown if obj is not an object.</exception>
		public static object ObjOwnProps(object obj) => obj is Struct
			? Errors.TypeErrorOccurred(obj, typeof(KeysharpObject)) : KeysharpObject.OwnProps(obj);

		/// <summary>
		/// Returns a Props iterator for the given value.
		/// </summary>
		public static object Props(object value)
		{
			if (value == null)
				return Errors.UnsetErrorOccurred("Value");

#if WINDOWS
			if (Marshal.IsComObject(value))
				return Errors.ErrorOccurred("Props() does not support ComObject.");
#endif

			var script = Script.TheScript;

			if (Functions.ObjectOrBase(value) is not Any current)
				return Errors.TypeErrorOccurred(value, typeof(Any));

			var props = new List<KeyValuePair<string, object>>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var anyPrototype = script.Vars.Prototypes[typeof(Any)];

			// Built-in properties are registered in their prototypes' own properties, so walking those covers them too.
			for (var cursor = current; cursor != null; cursor = cursor._base)
			{
				if (cursor.op == null)
					continue;

				var levelStart = props.Count;

				// A property is listed when it has a value or a getter the receiver alone satisfies. One that is hidden or
				// cannot be listed is skipped before it is marked seen, so it does not shadow a base's, as in AutoHotkey.
				// Dynamic properties stay in the map even for a Prototype: naming them is harmless and useful, and it is
				// only asking for their VALUE that has no valid receiver, which the enumerator decides per call.
				foreach (var (name, desc) in cursor.op)
				{
					if (!desc.Enumerable
							|| !(desc.Value != null || desc.StructField != null || desc.Get is KeysharpFunc && !desc.NoEnumGet)
							|| name.Equals("__Class", StringComparison.OrdinalIgnoreCase)
							|| name.Equals("__Static", StringComparison.OrdinalIgnoreCase)
							|| ReferenceEquals(cursor, anyPrototype) && name.Equals("Base", StringComparison.OrdinalIgnoreCase))
						continue;

					if (seen.Add(name))
						props.Add(new(name, desc));
				}

				// Each object's own properties come in its own order, before those of its base.
				props.Sort(levelStart, props.Count - levelStart, OwnPropsEnumeration.NameOrder);
			}

			return OwnPropsEnumeration.CreateEnumerator(value, props, true);
		}

		/// <summary>
		/// Sets an object's base object. No meta-functions or property functions are called.
		/// </summary>
		/// <param name="obj">The object</param>
		/// <param name="baseObj">New base</param>
		/// <returns>The default return value</returns>
		public static object ObjSetBase(object obj, object baseObj)
		{
			var objVal = obj as KeysharpObject;
			var baseObjVal = baseObj as KeysharpObject;

			if (obj is Any { nativeData: not null } || obj is Prototype prototype && StructDefinition.Of(prototype).HasClosedData)
				return Errors.ValueErrorOccurred("Property is read-only.");

			if (!StructDefinition.CanBeBase(baseObj as Any))
				return Errors.ValueErrorOccurred("Invalid base.");

			if (objVal == null)
				return Errors.TypeErrorOccurred(obj, typeof(KeysharpObject));

			if (baseObjVal == null)
				return Errors.TypeErrorOccurred(baseObj, typeof(KeysharpObject));

			// find each object's "native" (built‐in) prototype type
			var nativeObj = Script.TheScript.GetNativeType(objVal._base);
			var nativeBase = Script.TheScript.GetNativeType(baseObjVal);
			// For Prototype wrappers, use the underlying runtime type carried by Any.type.
			if (nativeObj == typeof(Prototype))
				nativeObj = Script.NativeKind(objVal.type);
			if (nativeBase == typeof(Prototype))
				nativeBase = Script.NativeKind(baseObjVal.type);

			// As AutoHotkey's CanSetBase, a base of another native type or one that would make a loop is invalid.
			if (nativeObj != nativeBase || baseObjVal == objVal || Types.HasBase(baseObjVal, objVal) != 0)
				return Errors.ValueErrorOccurred("Invalid base.");

			objVal.SetBaseInternal(baseObjVal);

			return DefaultObject;
		}

		/// <summary>
		/// Returns the value's base object. No meta-functions or property functions are called.
		/// </summary>
		/// <param name="value">The object</param>
		/// <returns>The value's base object</returns>
		public static object ObjGetBase(object value)
		{
			if (value is Any obj)
				return (object)obj._base ?? DefaultObject;

			if (Primitive.IsNative(value))
				return Script.TheScript.Vars.Prototypes[Primitive.MapPrimitiveToNativeType(value)];

			return DefaultObject;
		}

		/// <summary>
		/// One slot of a property descriptor, read the way AutoHotkey reads it (script_object.cpp, Object::DefineProp,
		/// through GetOwnProp): as an own value property. A slot inherited from a base object is invisible to it, so is
		/// a dynamic own property, and a Map's items are not own properties — only what was defined on the Map itself.
		/// A slot a descriptor names always carries a value, so null is what "absent" looks like.
		/// </summary>
		private static object DescriptorSlot(Any descriptor, string slot) =>
			descriptor.op != null && descriptor.op.TryGetValue(slot, out var desc) ? desc.Value : null;

		public static object DefineProp(object obj, object name, object descriptor) => DefineProp(obj, name, descriptor, false);

		// The method form numbers its parameters from Name, so its errors name a parameter one lower, as AutoHotkey's do.
		internal static object DefineProp(object obj, object name, object descriptor, bool isMethod)
		{
			var (function, nameIndex) = isMethod ? ("Object.Prototype.DefineProp", 1) : ("DefineProp", 2);

			// As in AutoHotkey, the function rejects a non-Object as an invalid parameter and the method with a TypeError, as both
			// forms reject a struct, which cannot own properties.
			if (!isMethod && obj is not (KeysharpObject or Struct))
				return Errors.InvalidParameterErrorOccurred(1, function, obj);

			if (obj is not KeysharpObject target)
				return Errors.TypeErrorOccurred(obj, typeof(KeysharpObject));

			if (!name.CoerceString(out var nameVal))
				return DefaultObject;

			if (nameVal.Length == 0)
				return Errors.InvalidParameterErrorOccurred(nameIndex, function, name);

			// Each slot is read as an own value property; Get, Set, Call and Type count only when they hold an object.
			// The slots present then have to form exactly one kind of property, as in AutoHotkey.
			if (descriptor is not Any kso)
				return InvalidDescriptorErrorOccurred(nameIndex + 1);

			var value = DescriptorSlot(kso, "Value");
			var get = DescriptorSlot(kso, "Get") as Any;
			var set = DescriptorSlot(kso, "Set") as Any;
			var call = DescriptorSlot(kso, "Call") as Any;
			var type = DescriptorSlot(kso, "Type") as Any;
			var pack = DescriptorSlot(kso, "Pack");
			var offset = DescriptorSlot(kso, "Offset");
			var dynamic = get != null || set != null || call != null;
			var typed = type != null;
			var layout = pack != null || offset != null;
			var isValue = value != null && !dynamic && !typed && !layout;
			// A Pack has to be one of the Integers a struct accepts. [v2.1-alpha.38+]
			var isTyped = typed && !dynamic && value == null && pack is null or 0L or 1L or 2L or 4L or 8L;
			var isDynamic = dynamic && value == null && !typed && !layout;

			if (!(isValue || isTyped || isDynamic))
				return InvalidDescriptorErrorOccurred(nameIndex + 1);

			var enumerable = DescriptorSlot(kso, "Enumerable").Ab(true);

			if (typed)
				return TypedFieldResult(StructDefinition.DefineField(target, nameVal, Struct.TryResolveClass(type, out var fieldType) ? fieldType : null,
										(long?)pack ?? 0, offset, false, enumerable), target, nameIndex + 1);

			var op = target.EnsureOwnProps();

			if (op.TryGetValue(nameVal, out var currProp))
				currProp.Merge(value, get, set, call);
			else
				op[nameVal] = currProp = new OwnPropsDesc(value, get, set, call);

			currProp.Enumerable = enumerable;
			target.OnPropertyChanged(nameVal);

			return target;
		}

		// As AutoHotkey's DefineProp, a descriptor which is not exactly one kind of property names the parameter without the
		// function. [v2.1-alpha.38+]
		private static object InvalidDescriptorErrorOccurred(int position) => Errors.ValueErrorOccurred($"Parameter #{position} invalid.");

		private static object TypedFieldResult(StructFieldDefinition result, Any target, int descriptorPosition) => result switch
		{
			StructFieldDefinition.Defined => target,
			StructFieldDefinition.InvalidArgument => InvalidDescriptorErrorOccurred(descriptorPosition),
			_ => Errors.ErrorOccurred("Cannot add typed property.")
		};

		// A class body's typed fields, which fail as the DefineProp calls AutoHotkey lowers them to do.
		private static object DefineDeclaredField(object obj0, object obj1, object type, long pack, string offsetOf)
		{
			if (obj0 is not Any target)
				return Errors.ArgumentErrorOccurred(obj0, 1);

			if (!obj1.CoerceString(out var fieldName))
				return DefaultObject;

			_ = Struct.TryResolveClass(type, out var fieldType);
			return TypedFieldResult(StructDefinition.DefineField(target, fieldName, fieldType, pack, offsetOf, true), target, 3);
		}

		[PublicHiddenFromUser]
		public static object DefineStructFieldOnPrototype(object obj0, object obj1, object type) => DefineDeclaredField(obj0, obj1, type, 0, null);

		// pack is the #StructPack alignment in effect, and offsetOf names the field whose offset a union block's member after
		// the first shares.
		[PublicHiddenFromUser]
		public static object DefineStructFieldOnPrototype(object obj0, object obj1, object type, long pack, string offsetOf = null) =>
			DefineDeclaredField(obj0, obj1, type, pack, offsetOf);

		/// <summary>Creates an instance without initialization, using a borrowed structured-data address.</summary>
		public static object ObjCreateWithDataPtr(object ClassObj, object Address)
		{
			if (ClassObj is not Class { InstancePrototype: { } proto } || !StructDefinition.CanHoldData(proto))
				return Errors.ErrorOccurred("Invalid class.");

			// An object gives its Ptr and is kept alive by the new instance, and any address is accepted, as Struct.At
			// accepts it. [v2.1-alpha.38+]
			if (!Struct.TryGetAddress(Address, out var address))
				return DefaultObject;

			var definition = StructDefinition.Of(proto);

			if (definition.IsStruct)
				return (object)Struct.CreateView(definition, address, Address as Any, callDelete: true) ?? DefaultObject;

			if (FastCtor.Create(proto) is not { } instance)
				return DefaultObject;

			_ = NativeData.AttachBorrowed(instance, definition, address, Address as Any, embedded: false, noDelete: false);
			return instance;
		}

		/// <summary>Returns the address of the object's structured data (typed properties). [v2.1-alpha.3+]</summary>
		/// <remarks>An object without structured data or a data pointer returns unset. [v2.1-alpha.38+]</remarks>
		public static object ObjGetDataPtr(object obj) => obj switch
		{
			Any { nativeData: { } data } => data.IsBorrowed || data.Ptr != 0 ? (object)data.Ptr : null,
			Any => null,
			_ => Errors.TypeErrorOccurred(obj, typeof(KeysharpObject))
		};

		/// <summary>Returns the size of the object's structure (typed properties), in bytes. [v2.1-alpha.3+]</summary>
		/// <remarks>Asking a prototype closes its structure, as asking AutoHotkey does.</remarks>
		public static object ObjGetDataSize(object obj) => obj switch
		{
			Struct st => Struct.get_Size(st),
			Prototype proto => StructDefinition.Of(proto).Layout.Size,
			Any { nativeData: { } data } => data.Layout.Size,
			KeysharpObject => 0L,
			_ => Errors.TypeErrorOccurred(obj, typeof(KeysharpObject))
		};

		/// <summary>Sets the address used by a Struct.At or ObjCreateWithDataPtr instance.</summary>
		public static object ObjSetDataPtr(object obj, object ptr)
		{
			if (obj is not (Struct or KeysharpObject))
				return Errors.TypeErrorOccurred(obj, typeof(KeysharpObject));

			if (obj is not Any { nativeData: { IsBorrowed: true } data })
				return Errors.ErrorOccurred("Operation failed.");

			if (!ptr.CoerceLong(out var ptrVal))
				return DefaultObject;

			data.SetDataPtr(ptrVal);
			return Script.DefaultObject;
		}

		/// <summary>
		/// Sets the current capacity of the object's internal array of own properties.
		/// </summary>
		/// <param name="obj">The object</param>
		/// <param name="maxProps">New capacity</param>
		/// <returns>The new capacity</returns>
		public static object ObjSetCapacity(object obj, object maxProps)
		{
			if (obj is KeysharpObject kso)
			{
				if (!maxProps.CoerceLong(out var capacity))
					return DefaultObject;

				if (capacity < 0 || capacity > System.Array.MaxLength)
					return Errors.MemoryErrorOccurred();

				try
				{
					return (long)kso.EnsureOwnProps().EnsureCapacity((int)capacity);
				}
				catch (OutOfMemoryException)
				{
					return Errors.MemoryErrorOccurred();
				}
			}

			return Errors.TypeErrorOccurred(obj, typeof(KeysharpObject));
		}

		/// <summary>
		/// Returns the object's IUnknown address without adding a native reference.
		/// The caller must keep the object alive while using this borrowed pointer.
		/// </summary>
		public static long ObjPtr(object obj) => ObjectPointers.GetPointer(obj, addRef: false);

		/// <summary>
		/// Returns the object's IUnknown address and adds a native reference, released with ObjRelease.
		/// </summary>
		public static long ObjPtrAddRef(object obj) => ObjectPointers.GetPointer(obj, addRef: true);

		public static object ObjAddRef(object ptr) => ObjectPointers.ChangeReference(ptr, addRef: true);

		public static object ObjRelease(object ptr) => ObjectPointers.ChangeReference(ptr, addRef: false);

		/// <summary>
		/// Converts one owned native reference to a managed reference or an owning COM wrapper.
		/// </summary>
		public static object ObjFromPtr(object ptr) => ObjectPointers.FromPointer(ptr, takeOwnership: true);

		/// <summary>
		/// Returns an object reference without consuming the caller's native reference.
		/// </summary>
		public static object ObjFromPtrAddRef(object ptr) => ObjectPointers.FromPointer(ptr, takeOwnership: false);
	}
}
