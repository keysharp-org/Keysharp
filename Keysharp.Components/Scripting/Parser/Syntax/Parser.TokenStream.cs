using System.IO;

namespace Keysharp.Parsing.Syntax
{
	/// <summary>The tokens one top-level statement of a parsed file was parsed from, and the parser state it started in.</summary>
	internal readonly record struct SourceStatement(int Start, int End, long StructPack);

	/// <summary>A top-level statement as a token stream parses it.</summary>
	/// <param name="Body">What the statement yields at the module's top level, in order.</param>
	/// <param name="OpensFile">Whether it is no statement and marks where another file's sections of the module begin.</param>
	/// <param name="SourceOrder">Its place among the module's directives and registrations.</param>
	internal readonly record struct StreamStatement(List<Stmt> Body, bool OpensFile, long SourceOrder);

	internal sealed partial class Parser
	{
		[Flags]
		private enum TokenFlags : byte { None = 0, SpaceBefore = 1, SameLine = 2, OtherSplice = 4 }

		/// <summary>
		/// Writes a top-level statement of <paramref name="program"/> without its place: each token's kind and text, whether
		/// whitespace precedes it, whether it shares a line with the one before, and the #Include splice it is in, numbered
		/// within the statement. Runs of line breaks are one, and the statement's surroundings are not in it, so comments,
		/// blank lines, indentation, line endings, files and positions are not either. What a statement's parse needs from
		/// before it is written with it, as is what follows it on its line, which decides where and how it ends.
		/// </summary>
		/// <param name="fileTexts">The text of each <c>#CSharp "File.cs"</c> in the statement, which is code of the module.</param>
		internal static void WriteStatement(BinaryWriter writer, ProgramNode program, SourceStatement statement,
			IReadOnlyList<string> fileTexts)
		{
			var tokens = program.Tokens;
			var end = statement.End;
			while (end > statement.Start && tokens[end - 1].Kind is TokenKind.Newline or TokenKind.EOF) end--;

			writer.Write(false);
			writer.Write7BitEncodedInt64(statement.StructPack);
			var splices = new List<int> { tokens[statement.Start].Inclusion };
			var last = end;
			while (last < tokens.Count && tokens[last].Kind is not (TokenKind.Newline or TokenKind.EOF)) last++;
			var count = 0;
			for (var i = statement.Start; i < end; i++)
				if (tokens[i].Kind != TokenKind.Newline || tokens[i - 1].Kind != TokenKind.Newline) count++;
			writer.Write7BitEncodedInt(count);
			writer.Write7BitEncodedInt(last - end);

			for (var i = statement.Start; i < last; i++)
			{
				var token = tokens[i];
				if (token.Kind == TokenKind.Newline)
				{
					if (tokens[i - 1].Kind == TokenKind.Newline) continue;
					writer.Write7BitEncodedInt((int)token.Kind);
					continue;
				}
				writer.Write7BitEncodedInt((int)token.Kind);
				var flags = TokenFlags.None;
				if (i > statement.Start)
				{
					var before = tokens[i - 1];
					// A line break is whitespace, whatever indents the line after it.
					if (before.Kind == TokenKind.Newline) flags = TokenFlags.SpaceBefore;
					else
					{
						if (token.LeadingWhitespace) flags = TokenFlags.SpaceBefore;
						if (before.Line == token.Line && before.File == token.File) flags |= TokenFlags.SameLine;
					}
				}
				var splice = LocalSplice(token.Inclusion);
				if (splice != 0) flags |= TokenFlags.OtherSplice;
				writer.Write((byte)flags);
				if (splice != 0) writer.Write7BitEncodedInt(splice);
				// A block's text keeps its lines and not what ends them.
				writer.Write(token.Kind == TokenKind.CSharpBlock ? token.Text.Replace("\r\n", "\n", StringComparison.Ordinal) : token.Text ?? "");
			}

			writer.Write7BitEncodedInt(splices.Count - 1);
			for (var i = 1; i < splices.Count; i++)
				writer.Write7BitEncodedInt(System.Math.Max(splices.IndexOf(program.IncludeParents[splices[i] - 1]), 0));
			writer.Write7BitEncodedInt(fileTexts.Count);
			foreach (var text in fileTexts)
				writer.Write(text.Replace("\r\n", "\n", StringComparison.Ordinal));

			int LocalSplice(int inclusion)
			{
				var local = splices.IndexOf(inclusion);
				if (local >= 0) return local;
				// The splice it is in comes first, when that began within the statement.
				if (inclusion > 0 && program.IncludeParents[inclusion - 1] is var parent && parent >= tokens[statement.Start].Inclusion)
					_ = LocalSplice(parent);
				splices.Add(inclusion);
				return splices.Count - 1;
			}
		}

		/// <summary>
		/// Writes where another file's sections of a module begin: declaration settings are a file's own.
		/// </summary>
		internal static void WriteFileBoundary(BinaryWriter writer) => writer.Write(true);

		/// <summary>
		/// Parses the statements of one module's token stream, with no lexing, preprocessing or file access. The syntax has
		/// no file, and its lines only tell which tokens share one.
		/// </summary>
		internal static List<StreamStatement> ParseTokenStream(BinaryReader reader)
		{
			var parser = new Parser(null, null, null, new ModuleDeclarationContext());
			var statements = reader.Read7BitEncodedInt();
			var parsed = new List<StreamStatement>(statements);
			var line = 0;

			for (var index = 0; index < statements; index++)
			{
				var order = ++parser._nextSourceOrder;
				if (reader.ReadBoolean())
				{
					parsed.Add(new([], true, order));
					continue;
				}
				var structPack = reader.Read7BitEncodedInt64();
				var length = reader.Read7BitEncodedInt();
				var written = length + reader.Read7BitEncodedInt();
				var tokens = new List<Token>(written + 2);
				line++;
				for (var remaining = written; remaining > 0; remaining--)
				{
					var kind = (TokenKind)reader.Read7BitEncodedInt();
					var column = tokens.Count + 1;
					if (kind == TokenKind.Newline)
					{
						tokens.Add(new Token(kind, "\n", line, column, 0, 0, false));
						continue;
					}
					var flags = (TokenFlags)reader.ReadByte();
					var splice = (flags & TokenFlags.OtherSplice) != 0 ? reader.Read7BitEncodedInt() : 0;
					if (tokens.Count > 0 && (flags & TokenFlags.SameLine) == 0) line++;
					tokens.Add(new Token(kind, reader.ReadString(), line, column, 0, 0, (flags & TokenFlags.SpaceBefore) != 0) { Inclusion = splice });
				}
				tokens.Add(new Token(TokenKind.Newline, "\n", line, tokens.Count + 1, 0, 0, false));
				tokens.Add(new Token(TokenKind.EOF, "", line + 1, 1, 0, 0, false));

				parser._includeParents.Clear();
				for (var parents = reader.Read7BitEncodedInt(); parents > 0; parents--)
					parser._includeParents.Add(reader.Read7BitEncodedInt());
				(parser._t, parser._pos, parser._structPack) = (tokens, 0, structPack);

				var body = new List<Stmt>();
				_ = parser.ParseTopLevel(body, index + 1);
				var end = parser._pos;
				while (end > 0 && tokens[end - 1].Kind is TokenKind.Newline or TokenKind.EOF) end--;
				if (end != length)
					throw new InvalidOperationException("A token stream's statement doesn't end where its source's does.");

				var texts = reader.Read7BitEncodedInt();
				if (texts > 0)
				{
					var files = SiteOrder(body).OfType<CSharpDirective>().Where(directive => directive.IsFileForm).ToList();
					if (files.Count != texts)
						throw new InvalidOperationException("A token stream's #CSharp files don't match its statement.");
					foreach (var directive in files)
						directive.Code = reader.ReadString();
				}
				parsed.Add(new(body, false, order));
			}
			return parsed;
		}

		/// <summary>
		/// A value of the kinds of <paramref name="nodes"/>, by which the parse of a token stream is checked against the
		/// parse of the files it was written from.
		/// </summary>
		internal static ulong SiteShape(IEnumerable<Node> nodes)
		{
			var shape = 14695981039346656037UL;
			foreach (var node in nodes)
			{
				foreach (var c in node.GetType().Name)
					shape = (shape ^ c) * 1099511628211UL;
				shape = (shape ^ '/') * 1099511628211UL;
			}
			return shape;
		}

		/// <summary>
		/// The nodes of <paramref name="body"/> in the order a parse numbers their sites. A site is its ordinal in this order
		/// over its module's statements, which a parse of the files and one of the module's token stream agree on.
		/// </summary>
		internal static List<Node> SiteOrder(IEnumerable<Stmt> body)
		{
			var order = new List<Node>();
			var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
			void Visit(Node node)
			{
				if (node == null || !visited.Add(node)) return;
				order.Add(node);
				foreach (var child in AstChildren.Of(node)) Visit(child);
				if (node is DeclarationSite declaration) Visit(declaration.Declaration);
			}
			foreach (var statement in body) Visit(statement);
			return order;
		}
	}
}
