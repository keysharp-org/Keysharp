using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal abstract partial class LoweringSyntax
	{

		protected string InlineDeclaredName(SyntaxNode member, string physicalName) => InlineFacts(member).Name ?? physicalName;
		protected bool InlineExported(MemberDeclarationSyntax member) => InlineFacts(member).Exported;
	}
}
