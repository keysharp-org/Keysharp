using Keysharp.Parsing.Lexing;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Components.Scripting.Parser;

public sealed class ParserComponent : IScriptSyntaxValidator, IScriptTokenizer
{
	public string Id => ScriptingComponentIds.Parser;
	public ScriptingCapability Capabilities => ScriptingCapability.SyntaxValidation | ScriptingCapability.Tokenization;

	public IReadOnlyList<ScriptToken> Tokenize(string source)
	{
		var tokens = TokenizeSource(source ?? "");
		var result = new ScriptToken[tokens.Count];

		for (var i = 0; i < tokens.Count; i++)
			result[i] = new(tokens[i].Kind, tokens[i].Offset, tokens[i].Length);

		return result;
	}

	/// <summary>
	/// Tokenizes a whole source, reading each hotstring body as a compilation does from the #Module and #Hotstring
	/// lines before it. Unlike a compilation it evaluates no #If and reads no #Include.
	/// </summary>
	internal static List<Token> TokenizeSource(string source)
	{
		var context = new ModuleDeclarationContext();
		var module = context.Root;
		HotstringDeclarationOptions options = default;
		var lexer = new Lexer(source);
		var tokens = lexer.Tokenize();

		for (var i = 0; i < tokens.Count; i++)
		{
			if (tokens[i].Kind == Lexer.HotstringBody)
			{
				lexer.Resume(tokens, options.BodyIsCode(lexer.PendingBody));
				i--;   // the body's place now holds the first token lexed after it
			}
			else
				_ = context.Follow(tokens, i, true, ref module, ref options);
		}

		return tokens;
	}

	public ScriptSyntaxValidationResult ValidateSyntax(ScriptSyntaxValidationRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);
		var (program, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(
			request.SourceText ?? "", request.IncludeDirectory, request.ScriptPath, request.Defines, request.ScriptPath, request.IncludeFile);
		return new()
		{
			Diagnostics = diagnostics.Select(diagnostic => ToDiagnostic(diagnostic, request.ScriptPath)).ToArray(),
			ErrorStdOut = program.ErrorStdOut,
		};
	}

	private static ScriptDiagnostic ToDiagnostic(string diagnostic, string defaultFile)
	{
		var match = Regex.Match(diagnostic ?? "", @"^(?:(.*):)?(\d+):(\d+):\s*(.*)$");
		return match.Success
			? new(match.Groups[4].Value, ScriptDiagnosticSeverity.Error,
				match.Groups[1].Success ? match.Groups[1].Value : defaultFile ?? "",
				int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value))
			: new(diagnostic ?? "", FilePath: defaultFile ?? "");
	}
}
