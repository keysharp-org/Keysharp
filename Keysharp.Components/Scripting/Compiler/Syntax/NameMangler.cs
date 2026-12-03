using System.Globalization;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>
	/// Front-end-agnostic naming policy for the lowered C# identifiers, matching the conventions the
	/// Keysharp runtime relies on. This is the single source of truth for the back-end's names;
	/// it has no dependency on parse-tree types.
	/// </summary>
	internal static class NameMangler
	{
		/// <summary>The entry point of a compiled artifact's bootstrap program, a name generated code keeps clear of.</summary>
		public const string EntryPointMethod = "Main";

		/// <summary>Generated module phase methods, which the runtime's schedule calls.</summary>
		public const string AutoExecMethod = Keywords.AutoExecSectionName;
		public const string StartupMethod = Keywords.StartupSectionName;
		public const string DeclarationsMethod = Keywords.DeclarationsSectionName;

		/// <summary>Generated unit program field containing its classes' operator manifest.</summary>
		public const string OperatorManifestField = Keywords.OperatorManifestFieldName;
		public const string SourceBaseField = "SourceBase";
		/// <summary>The class in each top-level module class holding its site base, and that field. TitleCase cannot spell it.</summary>
		public const string ScopeSitesClass = Keywords.InternalPrefix + "Sites";
		public const string ScopeSiteBaseField = "Base";
		/// <summary>The class in each top-level module class holding its classes' operator declarations, and that field.</summary>
		public const string ScopeOperatorsClass = Keywords.InternalPrefix + "Operators";
		public const string ScopeOperatorsField = "Declarations";

		/// <summary>
		/// A global slot — variable, function object, or class singleton: the ASCII-lowercased identifier,
		/// C#-escaped.
		/// </summary>
		public static string Global(string name) => Escape(AsciiLower(name));
		private static string AsciiLower(string name) => string.Create(name.Length, name, static (target, source) =>
		{
			for (var i = 0; i < source.Length; i++)
				target[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + ('a' - 'A')) : source[i];
		});

		/// <summary>Top-level function implementation method: <c>FN_&lt;TitleCase&gt;</c>.</summary>
		public static string FunctionMethod(string name) => Keywords.TopLevelFunctionPrefix + TitleCase(name);

		/// <summary>Class instance method implementation: <c>&lt;TitleCase&gt;</c>.</summary>
		public static string Method(string name) => TitleCase(name);

		/// <summary>User class C# type name, disambiguated from its singleton slot and framework roots.</summary>
		public static string ClassType(string name)
		{
			var typeName = TitleCase(name);
			if (!IsTextIdentifier(typeName)) return Encode(typeName, Keywords.InternalPrefix + "Type");
			return typeName == AsciiLower(name) ? typeName + "_KS" : AvoidReserved(typeName);
		}

		/// <summary>Module C# class name. A name with no uppercase ASCII letter gets its first one uppercased, so no lowercased
		/// field of the module or its enclosing one can share it. A name with no ASCII letter, one a generated member could
		/// take, or one <paramref name="taken"/> reports uses the collision-resistant encoding.</summary>
		public static string ModuleClass(string moduleName, System.Func<string, bool> taken)
		{
			var name = moduleName;
			if (!name.AsSpan().ContainsAnyInRange('A', 'Z'))
			{
				var at = name.AsSpan().IndexOfAnyInRange('a', 'z');
				if (at < 0) return Encode(moduleName, ModulePathEncoding);
				name = name[..at] + char.ToUpperInvariant(name[at]) + name[(at + 1)..];
			}
			return IsTextIdentifier(name) && !GeneratedPrefixes.Any(prefix => name.StartsWith(prefix, System.StringComparison.Ordinal))
				&& !ReservedTypeNames.Contains(name) && !taken(name) ? name : Encode(moduleName, ModulePathEncoding);
		}

		private const string ModulePathEncoding = Keywords.InternalPrefix + "Path";

		// What a module class's own members start with: hotkey callbacks, functions, internals and encoded names, static locals.
		private static readonly string[] GeneratedPrefixes = ["__", Keywords.TopLevelFunctionPrefix, Keywords.InternalPrefix, Keywords.StaticLocalFieldPrefix];


		// C# removes formatting characters when it lexes a textual identifier.
		private static bool IsTextIdentifier(string name) => SyntaxFacts.IsValidIdentifier(name)
			&& !name.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format);

		// Inline C# wrappers are parsed from text, so their owners need valid identifiers. Reserved prefixes prevent
		// literal script names from colliding with an encoded name; ClassType's prefix cannot be produced by TitleCase.
		private static string Encode(string name, string prefix)
		{
			var encoded = new System.Text.StringBuilder(prefix);
			foreach (var c in name)
				encoded.Append('_').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
			return encoded.ToString();
		}

		// Framework namespace roots and generated structural identifiers, which inline C# and parts of the generated code
		// name bare, and the module classes the runtime finds by name. Conflicting class names get a "_KS" suffix, which
		// TitleCase cannot produce; module classes use the collision-resistant encoding in ModuleClass instead.
		// [UserDeclaredName] retains the original AHK name.
		private static readonly System.Collections.Generic.HashSet<string> ReservedTypeNames =
			new(System.StringComparer.Ordinal)
			{
				"System", "Keysharp", Keywords.MainClassName, "MainScript", "__Main", "AHK",
				EntryPointMethod, AutoExecMethod, StartupMethod, DeclarationsMethod,
				OperatorManifestField, SourceBaseField, ScopeSitesClass, ScopeOperatorsClass
			};
		private static string AvoidReserved(string csName) => ReservedTypeNames.Contains(csName) ? csName + "_KS" : csName;

		/// <summary>Class static method implementation: <c>static&lt;TitleCase&gt;</c>.</summary>
		public static string StaticMethod(string name) => Keywords.ClassStaticPrefix + TitleCase(name);

		/// <summary>Property getter: <c>get_&lt;TitleCase&gt;</c>.</summary>
		public static string Getter(string name) => "get_" + TitleCase(name);

		/// <summary>Property setter: <c>set_&lt;TitleCase&gt;</c>.</summary>
		public static string Setter(string name) => "set_" + TitleCase(name);

		/// <summary>Static property getter: <c>static get_&lt;TitleCase&gt;</c>.</summary>
		public static string StaticGetter(string name) => Keywords.ClassStaticPrefix + "get_" + TitleCase(name);

		/// <summary>Static property setter: <c>static set_&lt;TitleCase&gt;</c>.</summary>
		public static string StaticSetter(string name) => Keywords.ClassStaticPrefix + "set_" + TitleCase(name);

		/// <summary>Instance field-initializer method: <c>__Init</c>.</summary>
		public const string InstanceInit = "__Init";

		/// <summary>Static field-initializer method: <c>static__Init</c>.</summary>
		public static string StaticInit() => Keywords.ClassStaticPrefix + "__Init";

		/// <summary>
		/// Static-local field, preserving the implementation name's case to separate methods and property accessors.
		/// The length prefix lets ExtractStaticLocalUserName recover the variable name.
		/// </summary>
		public static string StaticLocalField(string funcImplName, string varName) =>
			$"{Keywords.StaticLocalFieldPrefix}{funcImplName.Length}_{funcImplName}_{AsciiLower(varName)}";

		// The uppercase flag suffix cannot collide with a user's lowercased variable suffix.
		public static string StaticInitFlag(string funcImplName, int ordinal) =>
			$"{Keywords.StaticLocalFieldPrefix}{funcImplName.Length}_{funcImplName}_{Keywords.InternalPrefix}init{ordinal}";

		/// <summary>Escapes a C# (contextual) keyword by prefixing '@' (e.g. <c>class</c> -> <c>@class</c>). Only a whole
		/// identifier needs it: '@' is valid only at the start, and a prefixed name such as <c>FN_class</c> is no keyword. Non-ASCII
		/// AHK identifier characters (including emoji/symbols) are emitted verbatim: the lowered syntax tree is built
		/// programmatically so it compiles, even though the emitted C# *text* is then not directly re-parseable.</summary>
		public static string Escape(string ident) =>
			(SyntaxFacts.GetKeywordKind(ident) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(ident) != SyntaxKind.None)
				? "@" + ident : ident;

		/// <summary>A script's local or parameter name as its C# identifier. A name that starts with the prefix of the compiler's
		/// own names, such as its temporaries and a module class's aliases, has the prefix doubled, so no script name can hide
		/// one of them. Only script names come here: a name the compiler makes keeps its prefix.</summary>
		public static string Local(string name) =>
			Escape(name.StartsWith(Keywords.InternalPrefix, System.StringComparison.Ordinal) ? Keywords.InternalPrefix + name : name);

		/// <summary>The name an <see cref="Escape">escaped</see> identifier declares or binds: C# reads <c>@name</c> as <c>name</c>.
		/// Generated tokens, module interfaces and the source-less binder all use this one rule.</summary>
		public static string MetadataName(string ident) => ident.Length > 1 && ident[0] == '@' ? ident[1..] : ident;

		// ASCII title-casing separates user methods from generated get_/set_ prefixes without folding Unicode names.
		private static string TitleCase(string s) => string.Create(s.Length, s, static (target, source) =>
		{
			var wordStart = true;
			for (var i = 0; i < source.Length; i++)
			{
				var character = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + ('a' - 'A')) : source[i];
				target[i] = wordStart && character is >= 'a' and <= 'z' ? (char)(character - ('a' - 'A')) : character;
				wordStart = !char.IsLetterOrDigit(character);
			}
		});
	}
}
