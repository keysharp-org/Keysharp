using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{
		/// <summary>What is bound of an inline declaration: by the compilation that binds it, or as the surface holds that.</summary>
		private protected abstract InlineMemberFacts InlineFacts(SyntaxNode member);

		// The usings every module's inline C# has. Keysharp.Builtins is opt-in because Array, String and Buffer conflict with System.
		private protected static readonly string[] DefaultInlineUsings = ["using System;", "using System.Collections.Generic;",
			"using System.Runtime.CompilerServices;", "using System.Runtime.InteropServices;", "using Keysharp.Runtime;"];

		private protected static ParsedBlock ParseBlock(string code, IEnumerable<string> symbols)
		{
			var options = new CSharpParseOptions(LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular, symbols);
			var (usings, body) = SplitUsings(code ?? "", options);
			var members = ParseInlineMembers(body, options, out var wrapperOffset, out var probe);
			return new ParsedBlock(usings, [.. members], probe, wrapperOffset, body, options);
		}

		// The declarations whose facts the binder binds, in the order a surface lists them.
		private protected static IEnumerable<SyntaxNode> InlineDeclarationNodes(IEnumerable<MemberDeclarationSyntax> members) =>
			members.SelectMany(member => member.DescendantNodesAndSelf().Where(IsInlineDeclaration));

		private protected static bool IsInlineDeclaration(SyntaxNode node) => node is TypeDeclarationSyntax
			or MemberDeclarationSyntax { AttributeLists.Count: > 0 } or ParameterSyntax { AttributeLists.Count: > 0 };

		private protected static string ModuleNameFunctionMessage(string name) =>
			$"#CSharp: a public method cannot have its module's exact name ('{name}') — the generated module class "
			+ "is named that, and C# forbids a member named like its enclosing type. Choose a different CLR name "
			+ "and use UserDeclaredName if the script-visible name must stay the same.";

		// Binding and lowering must assign a block to the same partial class before ordering blocks by source position.
		protected static IEnumerable<(string ClassPath, CSharpDirective Dir)> ModuleInlineBlocks(IEnumerable<Stmt> body)
		{
			foreach (var type in body.OfType<ClassDecl>())
				foreach (var block in ClassBlocks(type, null)) yield return block;
			foreach (var block in body.OfType<CSharpDirective>()) yield return (null, block);

			static IEnumerable<(string, CSharpDirective)> ClassBlocks(ClassDecl type, string outer)
			{
				var path = outer == null ? NameMangler.ClassType(type.Name) : outer + "." + NameMangler.ClassType(type.Name);
				foreach (var block in type.CSharpBlocks ?? []) yield return (path, block);
				foreach (var nested in type.Nested)
					foreach (var block in ClassBlocks(nested, path)) yield return block;
			}
		}

		protected string InlineDeclaredName(SyntaxNode member, string physicalName) => InlineFacts(member).Name ?? physicalName;
		protected bool InlineExported(MemberDeclarationSyntax member) => InlineFacts(member).Exported;

		// What constructs an inline C# class: its first visible __New, static or instance, as the runtime takes it.
		protected MethodDeclarationSyntax InlineConstructor(TypeDeclarationSyntax type) => type.Members.OfType<MethodDeclarationSyntax>()
			.FirstOrDefault(method => IsScriptVisible(method) && !InlineFacts(method).Hidden && method.Identifier.ValueText == "__New");

		/// <summary>
		/// Each parameter of an inline C# method a call passes, with its name and whether it is params. A static
		/// constructor's leading <c>object @this</c> is the new object, as the runtime binds it, which no call passes.
		/// </summary>
		protected List<(string Name, bool IsParams)> InlineParameterSlots(MethodDeclarationSyntax method, bool isConstructor)
		{
			var parameters = method.ParameterList.Parameters;
			var receiver = isConstructor && parameters.Count != 0 && method.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword))
				&& StringComparer.OrdinalIgnoreCase.Equals(parameters[0].Identifier.ValueText, "this");
			var slots = new List<(string, bool)>(parameters.Count);
			for (var i = receiver ? 1 : 0; i < parameters.Count; i++)
				slots.Add((InlineDeclaredName(parameters[i], parameters[i].Identifier.ValueText), parameters[i].Modifiers.Any(token => token.IsKind(SyntaxKind.ParamsKeyword))));
			return slots;
		}

		// The names a call can give an inline C# method, or null where a params object[] takes any.
		protected List<string> InlineParameterNames(MethodDeclarationSyntax method, bool isConstructor) =>
			method.ParameterList.Parameters.Any(IsObjectParams) ? null : [.. InlineParameterSlots(method, isConstructor).Select(slot => slot.Name)];
	}
}
