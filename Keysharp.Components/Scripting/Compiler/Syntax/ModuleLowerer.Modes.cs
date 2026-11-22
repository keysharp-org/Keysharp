using System.Collections.Generic;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{
		// Gives each callable of a module its compatibility mode: the one a #Requires earlier in its statement set, as the
		// parser has it, or else the one in effect where the statement starts.
		private static void ResolveModes(List<Stmt> body, List<bool> modes)
		{
			for (var i = 0; i < body.Count; i++)
				ResolveModes(body[i], modes[i]);
		}

		private static void ResolveModes(Node node, bool start)
		{
			switch (node)
			{
				case null: return;
				case FunctionDecl function: function.BackCompat ??= start; break;
				case FatArrowExpr arrow: arrow.BackCompat ??= start; break;
				case HotkeyDef hotkey: hotkey.BackCompat ??= start; break;
				case HotstringDef hotstring: hotstring.BackCompat ??= start; break;
				case DirectiveStmt directive: directive.BackCompat ??= start; break;
				case ClassDecl type:
					type.StaticBackCompat ??= start;
					type.InstanceBackCompat ??= start;
					foreach (var method in type.Methods) method.BackCompat ??= start;
					foreach (var property in type.Properties)
					{
						property.GetBackCompat ??= start;
						property.SetBackCompat ??= start;
					}
					break;
			}
			foreach (var child in AstChildren.Of(node)) ResolveModes(child, start);
		}

	}
}
