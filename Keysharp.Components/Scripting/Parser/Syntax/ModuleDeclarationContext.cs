namespace Keysharp.Parsing.Syntax
{
	// Keys compare as the context does: groups by the file system's path rule, module names ignoring case.
	internal readonly record struct ModuleDeclarationKey(string Group, string Module)
	{
		public bool Equals(ModuleDeclarationKey other) =>
			Parser.SourcePathComparer.Equals(Group, other.Group) && StringComparer.OrdinalIgnoreCase.Equals(Module, other.Module);

		public override int GetHashCode() =>
			HashCode.Combine(Parser.SourcePathComparer.GetHashCode(Group), StringComparer.OrdinalIgnoreCase.GetHashCode(Module));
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
		/// What a #Hotstring argument sets, by AutoHotkey's rule: the end characters when the word EndChars appears
		/// anywhere, mouse reset when it starts with NoMouse, and otherwise default options. <paramref name="value"/> is
		/// the end characters, what follows the first space or tab after EndChars with any quote marks kept as in
		/// AutoHotkey, or null when nothing does, which changes nothing. Otherwise it is the options without surrounding
		/// quote marks, which AutoHotkey ignores as unknown letters but Keysharp's option parser rejects.
		/// </summary>
		public static HotstringDirectiveKind Classify(string arguments, out string value)
		{
			var text = (arguments ?? "").AsSpan().Trim();
			var word = text.IndexOf("EndChars", StringComparison.OrdinalIgnoreCase);
			if (word >= 0)
			{
				var rest = text[(word + "EndChars".Length)..];
				var blank = rest.IndexOfAny(' ', '\t');
				value = blank < 0 ? null : rest[(blank + 1)..].ToString();
				return HotstringDirectiveKind.EndChars;
			}
			value = text.Trim("\"'").ToString();
			return text.StartsWith("NoMouse", StringComparison.OrdinalIgnoreCase) ? HotstringDirectiveKind.NoMouse : HotstringDirectiveKind.Options;
		}
	}

	/// <summary>
	/// The #Hotstring options of each module, which decide whether a hotstring body on its trigger's line is code. A
	/// compilation continues a fork of its main parse's context through the parses of the files it imports, and includes
	/// keep their caller's group. An imported file's sections of __Main or AHK therefore read the options the main
	/// script's sections of them left, so the reading of their bodies depends on the main script as well as on the file.
	/// </summary>
	internal sealed class ModuleDeclarationContext
	{
		private readonly string _mainGroup;
		private readonly Dictionary<ModuleDeclarationKey, HotstringDeclarationOptions> _options = [];

		public ModuleDeclarationContext(string mainScriptPath = null) => _mainGroup = GetGroupPath(mainScriptPath);
		private ModuleDeclarationContext(string mainGroup, Dictionary<ModuleDeclarationKey, HotstringDeclarationOptions> options) =>
			(_mainGroup, _options) = (mainGroup, new(options));
		private static string GetGroupPath(string path) => string.IsNullOrEmpty(path) || path == "*" ? "*" : Path.GetFullPath(path);

		/// <summary>A copy to continue from, which leaves this context as it is.</summary>
		public ModuleDeclarationContext Fork() => new(_mainGroup, _options);
		public ModuleDeclarationKey GetRoot(string scriptFile) => new(GetGroupPath(scriptFile), "");

		/// <summary>The options <paramref name="module"/>'s sections ended with, as option letters, or null for the defaults.</summary>
		public string RecordHotstringOptions(ModuleDeclarationKey module) => _options.GetValueOrDefault(module) is var options && options != default
			? (options.Execute ? "X" : "") + (options.Raw ? "R" : "") : null;

		/// <summary>Continues the options a compiled module recorded, which a run-time import reopening it starts from.</summary>
		public void ResumeHotstringOptions(ModuleDeclarationKey module, string options) =>
			_options[module] = default(HotstringDeclarationOptions).Apply(options);

		/// <summary>
		/// Follows the token at <paramref name="index"/>. A hotstring trigger sets <paramref name="trigger"/> to its options
		/// in <paramref name="module"/>, also where the source is inactive, as its body must still be read. In active
		/// source a #Module selects <paramref name="module"/>, and a #Hotstring changes that module's options. Returns
		/// whether the token began a #Module.
		/// </summary>
		public bool Follow(ModuleDeclarationKey root, List<Token> tokens, int index, bool active,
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
				module = Resolve(root, name);
				return true;
			}
			else if (active && IsDirective(tokens, index, "hotstring")
				&& HotstringDeclarationOptions.Classify(tokens[index + 2].Text, out var options) == HotstringDirectiveKind.Options)
				_options[module] = _options.GetValueOrDefault(module).Apply(options);
			return false;
		}

		private static bool IsDirective(List<Token> tokens, int index, string name) => tokens[index].Kind == TokenKind.Hash
			&& index + 2 < tokens.Count && tokens[index + 1].IsKeyword(name) && tokens[index + 2].Kind == TokenKind.Identifier;

		public ModuleDeclarationKey Resolve(ModuleDeclarationKey root, string name)
		{
			var parts = name.Trim().Split(':');
			var index = ModuleNames.SkipInitialQualifiers(parts, out var main);
			var group = main ? _mainGroup : root.Group;
			if (index == parts.Length - 1)
			{
				if (ModuleNames.IsMain(parts[index])) return new(_mainGroup, "");
				if (ModuleNames.IsInitial(parts[index])) return new(group, "");
			}
			if (ModuleNames.IsAhk(parts[index])) group = _mainGroup;
			return new(group, string.Join(":", parts, index, parts.Length - index));
		}
	}
}
