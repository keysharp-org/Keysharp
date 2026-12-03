using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{
		private static bool IsInlineGeneratedName(string name) => name is HolderAlias or NameMangler.ScopeSitesClass
			or NameMangler.ScopeOperatorsClass or Keywords.CheckpointsClassName
			|| name.StartsWith(Keywords.InternalPrefix + "Module_", StringComparison.Ordinal);

		private static StringComparer InlineNameComparer(MemberDeclarationSyntax member) =>
			member is EnumDeclarationSyntax or DelegateDeclarationSyntax or EventDeclarationSyntax or EventFieldDeclarationSyntax
				? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

		private void CheckInlineClassMember(MemberDeclarationSyntax member, string at, bool generatedClass)
		{
			if (InlineExported(member))
				Diag($"{at}#CSharp: [Export] is valid only at module scope");
			CheckInlineClassMemberReceiver(member, at);
			if (member is MethodDeclarationSyntax method && IsScriptVisible(method))
				_ = CheckInlineBoundarySignature(method, at);
			CheckInlineGeneratedNames(member, at, generatedClass);
			CheckInlineBoundaryProperty(member, at);
		}

		private void CheckInlineGeneratedNames(MemberDeclarationSyntax member, string at, bool generatedClass)
		{
			foreach (var name in DeclaredNames(member))
				if ((generatedClass && Keywords.InlineReservedClassNames.Contains(name, InlineNameComparer(member))) || IsInlineGeneratedName(name))
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
		}

		private void CheckInlineBoundaryProperty(MemberDeclarationSyntax member, string at)
		{
			if (member is PropertyDeclarationSyntax property && IsScriptVisible(property) && IsUnsupportedBoundaryReturn(property.Type))
				Diag($"{at}#CSharp: public property '{property.Identifier.Text}' has a type that cannot be handed to a script. "
					+ "Use a supported scalar/reference type or make it non-public.");
		}

		private void CheckInlineScriptTypeMembers(MemberDeclarationSyntax member, UnitSite block, int wrapperOffset)
		{
			if (member is not TypeDeclarationSyntax type || !IsScriptVisible(type) || !InlineFacts(type).ScriptClass)
				return;
			foreach (var child in type.Members)
			{
				var at = MarkBlockLine(block, child.GetLocation().GetLineSpan().StartLinePosition.Line - wrapperOffset);
				if (InlineFacts(type).Hidden)
					CheckInlineGeneratedNames(child, at, false);
				else
					CheckInlineClassMember(child, at, false);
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

		private sealed record InlineEmission(string ClassPath, System.Text.StringBuilder Body);

		// The module's generated field names and declared globals, which its C# cannot declare again.
		private HashSet<string> _moduleGlobals;

		/// <summary>
		/// The module's inline C# as one tree, so its usings reach every block of the module and no other module's. Its
		/// symbols are those the surface holds for emission.
		/// </summary>
		private LoweredInlineSource BuildInlineSource()
		{
			var usings = new List<string>(DefaultInlineUsings);
			var seenUsing = new HashSet<string>(DefaultInlineUsings, StringComparer.Ordinal);

			foreach (var (_, block) in _inlineBlocks)
				foreach (var use in Parsed(block).Usings)
					if (seenUsing.Add(use))
						usings.Add(use);

			var emissions = new List<InlineEmission>();

			// Preserve block order so stateful C# directives such as #nullable and #pragma reach later
			// blocks in this module and naturally stop at the module tree boundary.
			foreach (var (classPath, block) in _inlineBlocks)
			{
				var parsed = Parsed(block);
				var body = new System.Text.StringBuilder();
				var site = SiteOf(block);
				var wrapperOffset = parsed.WrapperOffset;

				foreach (var member in parsed.Members)
				{
					var isFunction = classPath == null && member is MethodDeclarationSyntax function && IsScriptVisible(function)
						&& function.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword));
					var at = MarkBlockLine(site, member.GetLocation().GetLineSpan().StartLinePosition.Line - wrapperOffset);

					if (classPath == null)
					{
						CheckInlineNameCollision(member, isFunction, at);

						if (!isFunction && member is MethodDeclarationSyntax instance && IsScriptVisible(instance)
							&& !instance.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword)))
							Diag($"{at}#CSharp: public method '{instance.Identifier.Text}' at module scope must be 'static' to be callable "
								 + "from a script -- module imports expose static members. "
								 + "Add 'static', or make it non-public if no script was meant to call it.");

						if (!isFunction && InlineExported(member))
							Diag($"{at}#CSharp: [Export] is supported only on public static module methods");
						CheckInlineBoundaryProperty(member, at);
					}
					else
						CheckInlineClassMember(member, at, true);

					CheckInlineScriptTypeMembers(member, site, wrapperOffset);
					if (isFunction && member is MethodDeclarationSyntax method) _ = CheckInlineBoundarySignature(method, at);
					_ = body.AppendLine(FreezeConditionals(MarkInlineBoundary(member, classPath == null)).ToFullString());
				}
				var trailing = parsed.Probe.Members.OfType<ClassDeclarationSyntax>().FirstOrDefault()?.CloseBraceToken.LeadingTrivia ?? default;
				_ = body.Append(inlineConditionalFreezer.VisitList(trailing).ToFullString());

				emissions.Add(new InlineEmission(classPath, body));
			}

			var text = new System.Text.StringBuilder(emissions.Sum(emission => emission.Body.Length + 200) + usings.Sum(use => use.Length));
			_ = text.AppendLine("namespace " + Keywords.MainNamespaceName);
			_ = text.AppendLine("{");

			foreach (var directive in usings)
				_ = text.AppendLine(directive);

			foreach (var emission in emissions)
			{
				var parts = (Keywords.MainClassName + "." + (emission.ClassPath == null ? _currentModuleClass : _currentModuleClass + "." + emission.ClassPath)).Split('.');

				foreach (var part in parts)
				{
					_ = text.AppendLine($"public partial class {part}");
					_ = text.AppendLine("{");
				}

				_ = text.Append(emission.Body);

				for (var i = parts.Length - 1; i >= 0; i--)
					_ = text.AppendLine("}");
			}

			_ = text.AppendLine("}");
			var unit = SyntaxFactory.ParseCompilationUnit(text.ToString(), options: new CSharpParseOptions(
				LanguageVersion.LatestMajor, DocumentationMode.None, SourceCodeKind.Regular, _own.Symbols));
			if (!unit.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
				unit = unit.NormalizeWhitespace("\t", System.Environment.NewLine);
			return new LoweredInlineSource(unit, _own.Symbols);
		}

		private void CheckInlineNameCollision(MemberDeclarationSyntax member, bool isFunction, string at)
		{
			// The last part of a nested module's path names the class the members join. A top-level class is named by the
			// program, which checks that name itself.
			var cut = _currentModuleClass.LastIndexOf('.');
			var className = cut < 0 ? null : _currentModuleClass[(cut + 1)..];
			var comparer = InlineNameComparer(member);
			foreach (var name in DeclaredNames(member))
			{
				if ((_result.HasStartup && comparer.Equals(name, NameMangler.StartupMethod))
					|| Keywords.InlineReservedModuleNames.Contains(name, comparer)
					|| IsInlineGeneratedName(name)
					|| name.StartsWith(Keywords.InternalPrefix, StringComparison.Ordinal) && _moduleGlobals != null
						&& _moduleGlobals.TryGetValue(name, out var generated) && comparer.Equals(name, generated))
				{
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
					continue;
				}
				if (isFunction)
				{
					// Module functions may use script names, but not their generated binding names.
					if (className != null && name.Equals(className, StringComparison.Ordinal))
						Diag(at + ModuleNameFunctionMessage(name));
					continue;
				}

				var visible = InlineDeclaredName(member, name);
				if (_moduleGlobals != null && _moduleGlobals.TryGetValue(visible, out var global) && comparer.Equals(visible, global))
					Diag($"{at}#CSharp: '{visible}' collides with a variable or function the script declares; rename one of them");
				else if (className != null && comparer.Equals(name, className))
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
			}
		}
	}
}
