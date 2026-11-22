using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{

		private void CheckInlineClassMember(MemberDeclarationSyntax member, string at, bool generatedClass)
		{
			if (InlineExported(member))
				Diag($"{at}#CSharp: [Export] is valid only at module scope");
			CheckInlineClassMemberReceiver(member, at);
			if (member is MethodDeclarationSyntax method && IsScriptVisible(method))
				_ = CheckInlineBoundarySignature(method, at);
			if (generatedClass)
				foreach (var name in DeclaredNames(member))
					if (Keywords.InlineReservedClassNames.Contains(name))
						Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
			CheckInlineBoundaryProperty(member, at);
		}

		private void CheckInlineBoundaryProperty(MemberDeclarationSyntax member, string at)
		{
			if (member is PropertyDeclarationSyntax property && IsScriptVisible(property) && IsUnsupportedBoundaryReturn(property.Type))
				Diag($"{at}#CSharp: public property '{property.Identifier.Text}' has a type that cannot be handed to a script. "
					+ "Use a supported scalar/reference type or make it non-public.");
		}

		private void CheckInlineScriptTypeMembers(MemberDeclarationSyntax member, UnitSite block, int wrapperOffset)
		{
			if (member is not TypeDeclarationSyntax type || !IsScriptVisible(type) || InlineFacts(type) is not { ScriptClass: true, Hidden: false })
				return;
			foreach (var child in type.Members)
			{
				CheckInlineClassMember(child, MarkBlockLine(block, child.GetLocation().GetLineSpan().StartLinePosition.Line - wrapperOffset), false);
				CheckInlineScriptTypeMembers(child, block, wrapperOffset);
			}
		}

		private MemberDeclarationSyntax MarkInlineBoundary(MemberDeclarationSyntax member, bool moduleScope)
		{
			var emitted = member is TypeDeclarationSyntax type && InlineFacts(type).ScriptClass
				? type.WithMembers(SyntaxFactory.List(type.Members.Select(child => MarkInlineBoundary(child, false)))) : member;
			if (!IsScriptVisible(member) || member is not (MethodDeclarationSyntax or PropertyDeclarationSyntax)
				&& !(moduleScope && member is FieldDeclarationSyntax))
				return emitted;
			// Leading directives must precede the injected attribute and retain their line boundary.
			var leading = emitted.GetLeadingTrivia();
			emitted = emitted.WithoutLeadingTrivia();
			return emitted.WithAttributeLists(emitted.AttributeLists.Insert(0, Attr("Keysharp.Runtime.InlineCSharp")))
				.WithLeadingTrivia(leading);
		}
	}
}
