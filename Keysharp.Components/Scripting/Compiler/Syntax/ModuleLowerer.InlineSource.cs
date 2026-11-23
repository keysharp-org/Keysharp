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
		private sealed record InlineEmission(string ClassPath, System.Text.StringBuilder Body);

		// The module's generated field names and declared globals, which its C# cannot declare again.
		private HashSet<string> _moduleGlobals;

		private void RegisterInlineFunctions()
		{
			foreach (var (classPath, block) in _inlineBlocks)
			{
				if (classPath != null) continue;
				var parsed = Parsed(block);
				foreach (var member in parsed.Members)
				{
					if (member is not MethodDeclarationSyntax method || !IsScriptVisible(method) || InlineFacts(member).Hidden
						|| !method.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword)))
						continue;

					var name = InlineDeclaredName(method, method.Identifier.ValueText);

					if (_userFuncByLower.TryGetValue(name, out var existing))
					{
						// The script-function pre-pass reports the opposite collision direction.
						var at = MarkBlockLine(SiteOf(block), method.GetLocation().GetLineSpan().StartLinePosition.Line - parsed.WrapperOffset);
						Diag($"{at}#CSharp: public method '{name}' collides with another #CSharp function, '{existing}' (function names are case-insensitive); rename one of them");
						continue;
					}

					_userFuncByLower[name] = name;
					_ = (_inlineFuncNames ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);
				}
			}
		}

		/// <summary>
		/// The module's inline C# as one tree, so its usings reach every block of the module and no other module's. Its
		/// symbols are those the surface holds, so a define reaches it only where its text names it.
		/// </summary>
		private LoweredInlineSource BuildInlineSource()
		{
			var usings = new List<string>();
			var seenUsing = new HashSet<string>(StringComparer.Ordinal);

			// Keysharp.Builtins is opt-in because Array, String and Buffer conflict with System.
			foreach (var name in new[] { "System", "System.Collections.Generic", "System.Runtime.CompilerServices", "System.Runtime.InteropServices", "Keysharp.Runtime" })
			{
				var directive = "using " + name + ";";

				if (seenUsing.Add(directive))
					usings.Add(directive);
			}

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
				var parts = (Keywords.MainClassName + "." + (emission.ClassPath == null ? _module.CodeName : _module.CodeName + "." + emission.ClassPath)).Split('.');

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
			var cut = _module.CodeName.LastIndexOf('.');
			var className = cut < 0 ? null : _module.CodeName[(cut + 1)..];
			foreach (var name in DeclaredNames(member))
			{
				if ((_result.HasStartup && StringComparer.OrdinalIgnoreCase.Equals(name, NameMangler.StartupMethod))
					|| Keywords.InlineReservedModuleNames.Contains(name)
					|| name.StartsWith(Keywords.InternalPrefix, StringComparison.Ordinal) && _moduleGlobals?.Contains(name) == true)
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
				if (_moduleGlobals?.Contains(visible) == true)
					Diag($"{at}#CSharp: '{visible}' collides with a variable or function the script declares; rename one of them");
				else if (className != null && StringComparer.OrdinalIgnoreCase.Equals(name, className))
					Diag($"{at}#CSharp: '{name}' is a name Keysharp generates into this class; rename it");
			}
		}
	}
}
