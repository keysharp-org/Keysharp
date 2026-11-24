namespace Keysharp.Parsing.Syntax
{
	/// <summary>
	/// The module names a script can use without declaring them, which the parser and the lowerer resolve by the same
	/// rules: __Init names a file's initial module, __Main the main script's, and AHK the one module every file shares.
	/// </summary>
	internal static class ModuleNames
	{
		public const string Initial = "__Init";
		public const string Main = Keysharp.Language.Keywords.MainModuleName;
		public const string Ahk = "AHK";

		public static bool IsInitial(string name) => StringComparer.OrdinalIgnoreCase.Equals(name, Initial);
		public static bool IsMain(string name) => StringComparer.OrdinalIgnoreCase.Equals(name, Main);
		public static bool IsAhk(string name) => StringComparer.OrdinalIgnoreCase.Equals(name, Ahk);

		/// <summary>
		/// Where a nested name's own segments begin, after leading __Init and __Main segments that only select a file's
		/// initial module; <paramref name="main"/> is whether one of them selected the main script's. The last segment is
		/// the name itself, so it is never skipped.
		/// </summary>
		public static int SkipInitialQualifiers(IReadOnlyList<string> segments, out bool main)
		{
			main = false;
			var index = 0;
			for (; index + 1 < segments.Count; index++)
				if (IsMain(segments[index])) main = true;
				else if (!IsInitial(segments[index])) break;
			return index;
		}
	}
}
