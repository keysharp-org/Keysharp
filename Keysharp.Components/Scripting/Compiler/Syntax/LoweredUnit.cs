using System.Collections.Generic;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>A site as a unit addresses it: a module's number in the unit's surface and the node's ordinal in that module,
	/// or 0 for none. The link step maps it to the request's file, line and column.</summary>
	internal readonly record struct UnitSite(int Module, int Ordinal);

	internal enum WarningKind : byte { VarUnset, Unreachable, LocalSameAsGlobal, NamedArg }

	/// <summary>A warning lowering found, whatever #Warn says: the program's policy selects it and gives it its mode.</summary>
	internal readonly record struct LoweredWarning(WarningKind Kind, string Message, UnitSite Site);

	/// <summary>An error, and whether an #ErrorStdOut of the module's own was in effect at it.</summary>
	internal readonly record struct LoweredDiagnostic(string Message, bool ErrorStdOut);

	internal readonly record struct LoweredDllLoad(string Path, bool IgnoreMissing, UnitSite Site);

	internal readonly record struct LoweredOperatorClass(UnitSite Class, ExpressionSyntax Declaration, bool Declares);

	/// <summary>A module's inline C# as a tree, with the symbols its options define.</summary>
	internal sealed record LoweredInlineSource(CompilationUnitSyntax Unit, IReadOnlyList<string> Symbols);

	/// <summary>What lowering one module gives: its class, its effects and what the link step still has to place.</summary>
	internal sealed class LoweredModule
	{
		public ClassDeclarationSyntax Class;
		public readonly List<LoweredDiagnostic> Diagnostics = [];
		// Reported once every module is lowered, as they don't stop one module's lowering.
		public readonly List<LoweredDiagnostic> InlineDiagnostics = [];
		public readonly List<LoweredWarning> Warnings = [];
		public readonly List<string> DirectiveWarnings = [];
		public readonly List<Type> Experimental = [];
		public readonly List<LoweredDllLoad> DllLoads = [];
		public readonly List<LoweredOperatorClass> Operators = [];
		public readonly SortedSet<string> Components = new(StringComparer.OrdinalIgnoreCase);
		public readonly SortedSet<string> Providers = new(StringComparer.OrdinalIgnoreCase);
		public bool HasStartup, IsPersistent, SetsErrorStdOut;
		/// <summary>The kinds of the nodes the streams parsed to, whose ordinals are the module's sites.</summary>
		public ulong SiteShape;
		public LoweredInlineSource Inline;
	}

	/// <summary>
	/// What one top-level module class addresses outside itself, each numbered by first use while its unit is lowered:
	/// the sites its code writes as its base plus that number, and the top-level module classes, by their numbers in the
	/// surface, that it names through the aliases <c>__KSM&lt;n&gt;</c>.
	/// </summary>
	internal sealed class CodeScope
	{
		public readonly List<UnitSite> Sites = [];
		public readonly List<int> Aliases = [];
		private readonly Dictionary<UnitSite, int> siteIndexes = [];
		private readonly Dictionary<int, int> aliasIndexes = [];

		public int SiteIndex(UnitSite site)
		{
			if (siteIndexes.TryGetValue(site, out var index)) return index;
			siteIndexes.Add(site, index = Sites.Count);
			Sites.Add(site);
			return index;
		}

		public int AliasIndex(int top)
		{
			if (aliasIndexes.TryGetValue(top, out var index)) return index;
			aliasIndexes.Add(top, index = Aliases.Count);
			Aliases.Add(top);
			return index;
		}
	}

	/// <summary>One unit of a program as lowering got it, the bytes a key is made from, and what it gave. <paramref name="Root"/> is
	/// the code name of the file's initial module and <paramref name="Tops"/> the code name of each top-level module class the
	/// surface numbers, which stubs of other units are named from.</summary>
	internal sealed record LoweringInput(string File, IReadOnlyList<byte[]> Streams, byte[] Surface, LoweredUnit Code, string Root, IReadOnlyList<string> Tops);

	/// <summary>What lowering one unit gives: its modules, in the surface's order, and each top-level class's scope.</summary>
	internal sealed record LoweredUnit(LoweredModule[] Modules, IReadOnlyDictionary<int, CodeScope> Scopes);
}
