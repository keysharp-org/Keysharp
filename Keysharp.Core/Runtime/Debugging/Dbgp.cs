namespace Keysharp.Runtime.Debugging
{
	/// <summary>DBGp error codes, as the protocol and AutoHotkey's engine number them.</summary>
	internal static class DbgpError
	{
		internal const int Parse = 1;
		internal const int InvalidOptions = 3;
		internal const int Unimplemented = 4;
		internal const int Unavailable = 5;
		internal const int CannotOpenFile = 100;
		internal const int BreakpointType = 201;
		internal const int BreakpointInvalid = 202;
		internal const int BreakpointState = 204;
		internal const int BreakpointNotFound = 205;
		internal const int UnknownProperty = 300;
		internal const int StackDepth = 301;
		internal const int Context = 302;
		internal const int Internal = 998;
	}

	/// <summary>
	/// One DBGp command as the IDE sent it: <c>name -i id -x value ... -- base64</c>. Values extend to the next
	/// <c>" -"</c> unless quoted, where <c>\\</c> and <c>\"</c> escape, as AutoHotkey's engine parses them.
	/// </summary>
	internal sealed class DbgpCommand
	{
		internal string Name = "";
		internal string TransactionId = "";
		internal readonly Dictionary<char, string> Args = [];
		internal string Data;
		internal bool Malformed;

		internal string Arg(char name) => Args.GetValueOrDefault(name);

		internal bool TryInt(char name, out int value)
		{
			value = 0;
			return Args.TryGetValue(name, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
		}

		internal static DbgpCommand Parse(string line)
		{
			var command = new DbgpCommand();
			var space = line.IndexOf(' ');
			command.Name = space < 0 ? line : line[..space];
			var rest = space < 0 ? "" : line[(space + 1)..];
			var i = 0;

			while (i < rest.Length)
			{
				if (rest[i] != '-' || i + 1 >= rest.Length)
				{
					command.Malformed = true;
					break;
				}

				var name = rest[i + 1];

				if (name == '-')
				{
					var data = rest[(i + 2)..].Trim();

					try
					{
						command.Data = Encoding.UTF8.GetString(Convert.FromBase64String(data));
					}
					catch (FormatException)
					{
						command.Malformed = true;
					}

					break;
				}

				i += 2;

				if (i < rest.Length && rest[i] == ' ')
					i++;

				string value;

				if (i < rest.Length && rest[i] == '"')
				{
					var sb = new StringBuilder();
					i++;

					while (i < rest.Length && rest[i] != '"')
					{
						if (rest[i] == '\\' && i + 1 < rest.Length)
							i++;

						_ = sb.Append(rest[i++]);
					}

					if (i >= rest.Length)
					{
						command.Malformed = true;
						break;
					}

					value = sb.ToString();
					i++;

					if (i < rest.Length && rest[i] == ' ')
						i++;
				}
				else
				{
					var next = rest.IndexOf(" -", i, StringComparison.Ordinal);
					value = next < 0 ? rest[i..] : rest[i..next];
					i = next < 0 ? rest.Length : next + 1;
				}

				if (name == 'i')
					command.TransactionId = value;
				else
					command.Args[name] = value;
			}

			return command;
		}
	}

	/// <summary>Encoding helpers shared by the engine's responses.</summary>
	internal static class Dbgp
	{
		internal const string XmlDeclaration = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>";

		/// <summary>A packet as the engine sends it: the byte length, a null, the XML, and a null.</summary>
		internal static byte[] Frame(string xml)
		{
			var body = Encoding.UTF8.GetBytes(XmlDeclaration + xml);
			var length = Encoding.ASCII.GetBytes(body.Length.ToString(CultureInfo.InvariantCulture));
			var packet = new byte[length.Length + body.Length + 2];
			length.CopyTo(packet, 0);
			body.CopyTo(packet, length.Length + 1);
			return packet;
		}

		internal static string Escape(string text)
		{
			if (string.IsNullOrEmpty(text))
				return "";

			var sb = new StringBuilder(text.Length + 8);

			foreach (var c in text)
				_ = c switch
				{
					'&' => sb.Append("&amp;"),
					'<' => sb.Append("&lt;"),
					'>' => sb.Append("&gt;"),
					'"' => sb.Append("&quot;"),
					'\'' => sb.Append("&apos;"),
					< ' ' when c is not ('\t' or '\n' or '\r') => sb.Append("&#").Append((int)c).Append(';'),
					_ => sb.Append(c),
				};

			return sb.ToString();
		}

		internal static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));

		/// <summary>
		/// A file URI as AutoHotkey writes one: <c>file:///</c> and the path with forward slashes, everything but
		/// letters, digits and <c>-_.!~*'()/</c> percent-encoded as UTF-8.
		/// </summary>
		internal static string FileUri(string path)
		{
			if (string.IsNullOrEmpty(path))
				return "";

			var normalized = path.Replace('\\', '/');
			var sb = new StringBuilder(normalized.Length + 16).Append(normalized.StartsWith('/') ? "file://" : "file:///");

			foreach (var b in Encoding.UTF8.GetBytes(normalized))
			{
				var c = (char)b;

				if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || "-_.!~*'()/".Contains(c)))
					_ = sb.Append(c);
				else
					_ = sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
			}

			return sb.ToString();
		}

		/// <summary>
		/// The path a file URI names: <c>file:///C%3A/x</c> as VS Code sends a drive path, <c>file:///home/x</c>, or
		/// <c>file://server/share/x</c> for a UNC path. Anything else is taken as a path already.
		/// </summary>
		internal static string PathFromUri(string uri)
		{
			if (string.IsNullOrEmpty(uri) || !uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
				return uri ?? "";

			var path = Uri.UnescapeDataString(uri[7..]);

			// A drive path keeps no slash in front of its letter; a Unix path keeps its root; an authority names a server.
			if (path.Length > 2 && path[0] == '/' && path[2] == ':')
				path = path[1..];
			else if (path.Length > 0 && path[0] != '/' && OperatingSystem.IsWindows())
				path = "//" + path;

			return OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
		}
	}
}
