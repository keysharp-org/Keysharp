namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{
		// The scope whose code is being built on this thread, which the static syntax helpers number aliases in. It is
		// empty outside UnitLowering.Lower and holds nothing but what that unit's code addressed so far.
		[ThreadStatic] private static CodeScope t_scope;

		internal readonly struct ScopeUse(CodeScope previous) : IDisposable
		{
			public void Dispose() => t_scope = previous;
		}

		internal static ScopeUse UseScope(CodeScope scope)
		{
			var use = new ScopeUse(t_scope);
			t_scope = scope;
			return use;
		}

		/// <summary>What a unit's code calls the top-level module class numbered <paramref name="top"/> in its surface.</summary>
		internal static string TopModuleName(int top) => TopModulePrefix + top.ToString(CultureInfo.InvariantCulture);

		private const string TopModulePrefix = "__KST";

		/// <summary>The number of the top-level class that a surface's module path starts with.</summary>
		internal static int TopModuleNumber(ReadOnlySpan<char> path)
		{
			var end = path.IndexOf('.');
			var first = end < 0 ? path : path[..end];
			return first.StartsWith(TopModulePrefix, StringComparison.Ordinal)
				&& int.TryParse(first[TopModulePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var top) ? top : -1;
		}

		/// <summary>
		/// The alias the scope being built names the module class path <paramref name="dotted"/> (<c>Program.__KSTn...</c>)
		/// through, or null when it names no module or no scope is being built.
		/// </summary>
		private protected static string ModuleAlias(string dotted)
		{
			if (t_scope is not { } scope) return null;
			var rest = dotted.AsSpan(Keywords.MainClassName.Length + 1);
			var top = TopModuleNumber(rest);
			if (top < 0) return null;
			var end = rest.IndexOf('.');
			var alias = ScopeAlias(scope.AliasIndex(top));
			return end < 0 ? alias : alias + rest[end..].ToString();
		}

		// What code generation can't know stays a mark in its messages, which the link step replaces: a node's place, a
		// line within a #CSharp block and the spelling of a declaration in another file.
		private protected const char SiteMark = '\u0001', SpellingMark = '\u0002', BlockLineMark = '\u0003', MarkEnd = '\u0004',
			ParameterMark = '\u0005';

		private protected static string MarkSite(UnitSite site) =>
			$"{SiteMark}{site.Module.ToString(CultureInfo.InvariantCulture)},{site.Ordinal.ToString(CultureInfo.InvariantCulture)}{MarkEnd}";

		// A parameter of what a module binds to a name, which the link step spells as its declaration does.
		private protected static string MarkParameter(int module, int index, string name) =>
			$"{ParameterMark}{module.ToString(CultureInfo.InvariantCulture)},{index.ToString(CultureInfo.InvariantCulture)},{name}{MarkEnd}";

		private protected static string MarkSpelling(int module, string name) =>
			$"{SpellingMark}{module.ToString(CultureInfo.InvariantCulture)},{name}{MarkEnd}";

		/// <param name="line">The line within the block's text, from 0.</param>
		private protected static string MarkBlockLine(UnitSite block, int line) =>
			$"{BlockLineMark}{block.Module.ToString(CultureInfo.InvariantCulture)},{block.Ordinal.ToString(CultureInfo.InvariantCulture)},{line.ToString(CultureInfo.InvariantCulture)}{MarkEnd}";
	}
}
