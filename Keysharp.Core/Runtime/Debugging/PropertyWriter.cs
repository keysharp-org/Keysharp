using Keysharp.Builtins;
using Array = Keysharp.Builtins.Array;

namespace Keysharp.Runtime.Debugging
{
	/// <summary>
	/// Writes values as DBGp properties, in the shape AutoHotkey's engine gives them: strings, integers and floats as
	/// base64 UTF-8 data, unset as <c>undefined</c>, and objects with their base as <c>&lt;base&gt;</c>, their own stored
	/// properties and methods, then an Array's elements as <c>[1]</c> or a Map's items as <c>["key"]</c>. Only stored values
	/// are read: no getter, __Enum, __Item or conversion of the script's runs to show a value.
	/// </summary>
	internal sealed class PropertyWriter(StringBuilder sb, int maxData, int pageSize, int maxDepth)
	{
		// An object's address, which an IDE uses to tell objects apart: a number of its own, kept as long as it lives.
		private static readonly ConditionalWeakTable<object, object> addresses = new();
		private static long lastAddress;

		internal void Write(string name, string fullname, object value, int page, string facet = "") =>
			Write(name, fullname, value, page, maxDepth, facet);

		private void Write(string name, string fullname, object value, int page, int depth, string facet)
		{
			var type = value switch
			{
				null => "undefined",
				string => "string",
				long or int or bool => "integer",
				double or float => "float",
				_ => "object",
			};
			_ = sb.Append($"<property name=\"{Dbgp.Escape(name)}\" fullname=\"{Dbgp.Escape(fullname)}\" type=\"{type}\" facet=\"{facet}\"");

			if (type != "object")
			{
				var (data, size) = Data(Text(value), maxData);
				_ = sb.Append($" children=\"0\" encoding=\"base64\" size=\"{size}\">{data}</property>");
				return;
			}

			var count = ChildCount(value);
			var address = addresses.GetValue(value, static _ => Interlocked.Increment(ref lastAddress));
			_ = sb.Append($" classname=\"{Dbgp.Escape(ClassName(value))}\" address=\"{address}\" size=\"0\" page=\"{page}\"")
				.Append($" pagesize=\"{pageSize}\" children=\"{(count > 0 ? 1 : 0)}\" numchildren=\"{count}\">");

			if (depth > 0 && pageSize > 0)
			{
				var start = (long)page * pageSize;
				var index = 0L;

				foreach (var (childName, suffix, child) in Children(value))
				{
					if (index >= start + pageSize)
						break;

					if (index++ >= start)
						Write(childName, fullname + suffix, child, 0, depth - 1, "");
				}
			}

			_ = sb.Append("</property>");
		}

		internal static string Text(object value) => value switch
		{
			null => "",
			string s => s,
			long l => l.ToString(CultureInfo.InvariantCulture),
			int i => i.ToString(CultureInfo.InvariantCulture),
			bool b => b ? "1" : "0",
			double d => Script.FormatFloat(d),
			float f => Script.FormatFloat(f),
			_ => "",
		};

		/// <summary>
		/// The base64 of a value's UTF-8 text, cut at a character boundary to at most <paramref name="limit"/> bytes, and the
		/// size of the whole text, which DBGp reports so an IDE can tell the data was cut.
		/// </summary>
		internal static (string Data, int Size) Data(string text, int limit)
		{
			var bytes = Encoding.UTF8.GetBytes(text);

			if (limit <= 0 || bytes.Length <= limit)
				return (Convert.ToBase64String(bytes), bytes.Length);

			var cut = limit;

			while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
				cut--;

			return (Convert.ToBase64String(bytes, 0, cut), bytes.Length);
		}

		/// <summary>The class a value belongs to, from the __Class its prototype stores, never from a getter.</summary>
		internal static string ClassName(object value)
		{
			if (value is Any any)
			{
				if (StoredProperty(any, "__Class", out var own) && own is string prototypeOf)
					return prototypeOf + ".Prototype";

				for (var b = any._base; b != null; b = b._base)
					if (StoredProperty(b, "__Class", out var name) && name is string className)
						return className;
			}

			return Types.TypeName(value.GetType());
		}

		/// <summary>An own property holding a value, as opposed to one with a getter, setter or method.</summary>
		internal static bool StoredProperty(Any any, string name, out object value)
		{
			value = null;

			if (any.op == null || !any.op.TryGetValue(name, out var desc) || (desc.Type & Script.OwnPropsMapType.Value) == 0)
				return false;

			value = desc.Value;
			return true;
		}

		// The value an own property shows: its stored value, or the function of a method, which is stored too. A property with
		// a getter shows nothing, since showing it would run the getter.
		internal static bool Shown(OwnPropsDesc desc, out object value)
		{
			value = (desc.Type & Script.OwnPropsMapType.Value) != 0 ? desc.Value
				: (desc.Type & (Script.OwnPropsMapType.Call | Script.OwnPropsMapType.Get)) == Script.OwnPropsMapType.Call ? desc.Call
				: null;
			return value != null;
		}

		private static long ChildCount(object value)
		{
			var own = value is Any any ? (any._base != null ? 1 : 0) + (any.op?.Values.LongCount(desc => Shown(desc, out _)) ?? 0) : 0;
			return own + value switch
			{
				Array array => array.Count,
				Map map => map.Count,
				_ => 0,
			};
		}

		private static IEnumerable<(string Name, string Suffix, object Value)> Children(object value)
		{
			// As AutoHotkey, the base comes first, as <base>.
			if (value is Any { _base: { } baseObject })
				yield return ("<base>", ".<base>", baseObject);

			if (value is Any { op: { } op })
				foreach (var (key, desc) in op.ToArray())
					if (Shown(desc, out var shown))
						yield return (key, "." + key, shown);

			switch (value)
			{
				case Array array:
					for (var i = 0; i < array.Count; i++)
					{
						var key = "[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "]";
						yield return (key, key, array.array[i]);
					}

					break;

				case Map map:
					foreach (var (key, item) in ((IEnumerable<(object, object)>)map).ToArray())
					{
						var text = KeyText(key);
						yield return (text, text, item);
					}

					break;
			}
		}

		// A key as AutoHotkey writes it: a number bare, a string quoted with its quotes doubled, an object by its identity.
		private static string KeyText(object key) => key switch
		{
			long or int => "[" + Text(key) + "]",
			double d => "[" + Script.FormatFloat(d) + "]",
			string s => "[\"" + s.Replace("\"", "\"\"") + "\"]",
			null => "[\"\"]",
			_ => "[Object(" + RuntimeHelpers.GetHashCode(key).ToString(CultureInfo.InvariantCulture) + ")]",
		};
	}

	/// <summary>
	/// A property name an IDE sends back, as <see cref="PropertyWriter"/> writes them: a variable, then <c>.name</c>,
	/// <c>[1]</c> or <c>["key"]</c> steps.
	/// </summary>
	internal static class PropertyPath
	{
		internal static bool TryParse(string fullname, out string root, out List<object> steps)
		{
			steps = [];
			var i = 0;

			while (i < fullname.Length && fullname[i] is not ('.' or '['))
				i++;

			root = fullname[..i].Trim();

			if (root.Length == 0)
				return false;

			while (i < fullname.Length)
			{
				if (fullname[i] == '.')
				{
					var start = ++i;

					while (i < fullname.Length && fullname[i] is not ('.' or '['))
						i++;

					if (i == start)
						return false;

					steps.Add(new Member(fullname[start..i]));
					continue;
				}

				// '['
				i++;

				if (i < fullname.Length && fullname[i] == '"')
				{
					var sb = new StringBuilder();
					i++;

					while (true)
					{
						if (i >= fullname.Length)
							return false;

						if (fullname[i] == '"')
						{
							if (i + 1 < fullname.Length && fullname[i + 1] == '"')
							{
								_ = sb.Append('"');
								i += 2;
								continue;
							}

							break;
						}

						_ = sb.Append(fullname[i++]);
					}

					if (++i >= fullname.Length || fullname[i] != ']')
						return false;

					i++;
					steps.Add(sb.ToString());
					continue;
				}

				var close = fullname.IndexOf(']', i);

				if (close < 0)
					return false;

				var text = fullname[i..close].Trim();
				i = close + 1;

				if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
					steps.Add(number);
				else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
					steps.Add(real);
				else
					return false;
			}

			return true;
		}

		private sealed record Member(string Name);

		internal static object Navigate(object value, List<object> steps, out bool found)
		{
			found = true;

			foreach (var step in steps)
			{
				switch (step)
				{
					case Member { Name: "<base>" } when value is Any { _base: { } baseObject }:
						value = baseObject;
						continue;

					case Member member when value is Any { op: { } props } && props.TryGetValue(member.Name, out var desc) && PropertyWriter.Shown(desc, out var stored):
						value = stored;
						continue;

					case long index when value is Array array:
						var position = index > 0 ? index - 1 : array.Count + index;

						if (position >= 0 && position < array.Count)
						{
							value = array.array[(int)position];
							continue;
						}

						break;

					case not Member when value is Map map && map.TryGetValue(step, out var item):
						value = item;
						continue;
				}

				found = false;
				return null;
			}

			return value;
		}

		/// <summary>
		/// Replaces what a step finds in <paramref name="parent"/>: a stored property, an Array element or a Map item that
		/// already exists. An Array element may be made unset; a property or Map item may not, as neither can hold unset.
		/// </summary>
		internal static bool TrySet(object parent, object step, object value)
		{
			switch (step)
			{
				case Member member when value != null && parent is Any { op: { } props } && props.TryGetValue(member.Name, out var desc)
					&& (desc.Type & Script.OwnPropsMapType.Value) != 0:
					desc.Value = value;
					return true;

				case long index when parent is Array array:
					var position = index > 0 ? index - 1 : array.Count + index;

					if (position < 0 || position >= array.Count)
						return false;

					array.array[(int)position] = value;
					return true;

				case not Member when value != null && parent is Map map && map.TryGetValue(step, out _):
					map.map[step] = value;
					return true;
			}

			return false;
		}
	}
}
