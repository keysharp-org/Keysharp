using System.Collections.Generic;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>
	/// Lowers one unit, a file with its #Includes, from its modules' statements and its surface: what it reads of other
	/// modules and of the request is in the surface. A cache's key is the build, the surface and what decides the
	/// statements (see Lowerer.SourceKey).
	/// </summary>
	internal static class UnitLowering
	{
		/// <param name="statements">Each module's statements, in the surface's order of the unit's modules.</param>
		/// <param name="nodes">Each module's nodes of those statements in site order.</param>
		/// <param name="parsed">The parse of each of their #CSharp blocks, which units lowering in parallel only read.</param>
		internal static LoweredUnit Lower(IReadOnlyList<IReadOnlyList<ModuleStatement>> statements, IReadOnlyList<IReadOnlyList<Node>> nodes,
			UnitSurface surface, Func<CSharpDirective, LoweringSyntax.ParsedBlock> parsed)
		{
			if (statements.Count != surface.Own.Length)
				throw new InvalidOperationException("A unit's modules don't match its surface.");

			var modules = new LoweredModule[statements.Count];
			var scopes = new Dictionary<int, CodeScope>();
			for (var index = 0; index < statements.Count; index++)
			{
				var top = surface.TopOf(index);
				if (!scopes.TryGetValue(top, out var scope))
					scopes.Add(top, scope = new CodeScope { ImportName = target => surface.ImportName(top, target) });
				using (LoweringSyntax.UseScope(scope))
					modules[index] = new ModuleLowerer(surface, index, statements[index], nodes[index], scope, parsed).Lower();
			}
			foreach (var scope in scopes.Values) scope.ImportName = null;
			return new(modules, scopes);
		}
	}
}
