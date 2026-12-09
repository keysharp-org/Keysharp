namespace Keysharp.Parsing.Syntax
{
	// A file can name the main script's modules and its own, which are the same when it is the main script. Module names
	// compare ignoring case, as the context does.
	internal readonly record struct ModuleDeclarationKey(bool InMainScript, string Module)
	{
		public bool Equals(ModuleDeclarationKey other) =>
			InMainScript == other.InMainScript && StringComparer.OrdinalIgnoreCase.Equals(Module, other.Module);

		public override int GetHashCode() =>
			HashCode.Combine(InMainScript, StringComparer.OrdinalIgnoreCase.GetHashCode(Module));
	}

	internal enum HotstringDirectiveKind { Options, EndChars, NoMouse }

	// X, and whether T or R sends the replacement raw.
	internal readonly record struct HotstringDeclarationOptions(bool Execute, bool Raw)
	{
		public HotstringDeclarationOptions Apply(ReadOnlySpan<char> options)
		{
			var value = this;
			for (var i = 0; i < options.Length; i++)
			{
				var option = char.ToUpperInvariant(options[i]);
				var enabled = i + 1 >= options.Length || options[i + 1] != '0';
				if (option == 'X') value = value with { Execute = enabled };
				else if (option is 'R' or 'T') value = value with { Raw = enabled };
			}
			return value;
		}

		/// <summary>Whether a body written on the trigger's line is code. A lone `{` opens a block, which T or R sends as text.</summary>
		public bool BodyIsCode(ReadOnlySpan<char> body)
		{
			var text = body.TrimStart(" \t");
			return Execute || !Raw && text.StartsWith("{") && IsBlockTail(text[1..]);
		}

		// Whether only blanks, optionally followed by a comment, come after a body's `{`.
		private static bool IsBlockTail(ReadOnlySpan<char> text)
		{
			if (text.IsEmpty) return true;
			if (text[0] is not (' ' or '\t')) return false;
			text = text.TrimStart(" \t");
			return text.IsEmpty || text[0] == ';';
		}

		/// <summary>
		/// What a #Hotstring argument sets: EndChars followed by a space or tab sets the end characters, NoMouse sets
		/// mouse reset, and anything else sets default options. Option strings may have surrounding quote marks.
		/// </summary>
		public static HotstringDirectiveKind Classify(string arguments, out string value)
		{
			var text = (arguments ?? "").AsSpan().Trim();
			if (text.StartsWith("EndChars", StringComparison.OrdinalIgnoreCase) && text.Length > 8 && text[8] is ' ' or '\t')
			{
				value = text[9..].ToString();
				return HotstringDirectiveKind.EndChars;
			}
			value = text.Trim("\"'").ToString();
			return text.Equals("NoMouse", StringComparison.OrdinalIgnoreCase) ? HotstringDirectiveKind.NoMouse : HotstringDirectiveKind.Options;
		}
	}

	/// <summary>
	/// The #Hotstring options of each module within one file and what it #Includes, which decide whether a hotstring body
	/// on its trigger's line is code. Each file's parse has a context of its own, so another file's options never reach it,
	/// also not in a module both have sections of, and a file reads the same whatever was parsed before it.
	/// </summary>
	/// <param name="imported">Whether the file is an imported one, whose modules are not the main script's.</param>
	internal sealed class ModuleDeclarationContext(bool imported = false)
	{
		private readonly Dictionary<ModuleDeclarationKey, HotstringDeclarationOptions> _options = [];

		/// <summary>The file's initial module.</summary>
		public ModuleDeclarationKey Root { get; } = new(!imported, "");

		/// <summary>Whether a #Module names __Main, which is the initial module only of the main script.</summary>
		public bool NamesMain { get; private set; }

		/// <summary>
		/// Follows the token at <paramref name="index"/>. A hotstring trigger sets <paramref name="trigger"/> to its options
		/// in <paramref name="module"/>, also where the source is inactive, as its body must still be read. In active
		/// source a #Module selects <paramref name="module"/>, and a #Hotstring changes that module's options. Returns
		/// whether the token began a #Module.
		/// </summary>
		public bool Follow(List<Token> tokens, int index, bool active,
			ref ModuleDeclarationKey module, ref HotstringDeclarationOptions trigger)
		{
			var token = tokens[index];
			if (token.Kind == TokenKind.HotstringTrigger)
			{
				var colon = token.Text.IndexOf(':', 1);
				trigger = _options.GetValueOrDefault(module).Apply(colon > 0 ? token.Text.AsSpan(1, colon - 1) : default);
			}
			else if (active && IsDirective(tokens, index, "module"))
			{
				// A nested module is a module of its own, so its whole name is the key.
				var name = tokens[index + 2].Text;
				for (var k = index + 3; k + 1 < tokens.Count && tokens[k].Kind == TokenKind.Colon && !tokens[k].LeadingWhitespace
					&& tokens[k + 1].Kind == TokenKind.Identifier && !tokens[k + 1].LeadingWhitespace; k += 2)
					name += ":" + tokens[k + 1].Text;
				module = Resolve(name);
				NamesMain |= name.Split(':').Any(ModuleNames.IsMain);
				return true;
			}
			else if (active && IsDirective(tokens, index, "hotstring")
				&& HotstringDeclarationOptions.Classify(tokens[index + 2].Text, out var options) == HotstringDirectiveKind.Options)
				_options[module] = _options.GetValueOrDefault(module).Apply(options);
			return false;
		}

		private static bool IsDirective(List<Token> tokens, int index, string name) => tokens[index].Kind == TokenKind.Hash
			&& index + 2 < tokens.Count && tokens[index + 1].IsKeyword(name) && tokens[index + 2].Kind == TokenKind.Identifier;

		public ModuleDeclarationKey Resolve(string name)
		{
			var parts = name.Trim().Split(':');
			var index = ModuleNames.SkipInitialQualifiers(parts, out var main);
			var inMain = main || Root.InMainScript;
			if (index == parts.Length - 1)
			{
				if (ModuleNames.IsMain(parts[index])) return new(true, "");
				if (ModuleNames.IsInitial(parts[index])) return new(inMain, "");
			}
			if (ModuleNames.IsAhk(parts[index])) inMain = true;
			return new(inMain, string.Join(":", parts, index, parts.Length - index));
		}
	}
}
