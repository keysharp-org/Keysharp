using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	// Statement locations: before a statement runs, it writes where it is into the frame the dispatcher pushed for its
	// function, as AutoHotkey keeps its current line, so an Error reports the line of every frame without any PDB.
	internal sealed partial class Lowerer
	{
		private const string FrameLocal = "KS_frame";

		/// <summary>
		/// Whether <paramref name="node"/> is location instrumentation, which --transpile leaves out: the frame local,
		/// a stamp, or a case guard. They are recognized by shape rather than annotated, because Roslyn keeps every
		/// annotation in a weak table whose entries make each garbage collection of a large program slower.
		/// </summary>
		internal static bool IsLocationInstrumentation(SyntaxNode node) => node switch
		{
			LocalDeclarationStatementSyntax { Declaration.Variables: [{ Identifier.ValueText: FrameLocal }] } => true,
			ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: var target } } => IsFrameLocation(target),
			BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression,
				Left: BinaryExpressionSyntax { Left: ParenthesizedExpressionSyntax { Expression: AssignmentExpressionSyntax { Left: var target } } } } => IsFrameLocation(target),
			_ => false
		};

		private static bool IsFrameLocation(ExpressionSyntax target) =>
			target is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: FrameLocal }, Name.Identifier.ValueText: "Location" };

		// The dispatcher keeps this frame until return. Capturing the class avoids Roslyn's ref-local handling.
		// Build the local directly to avoid initializing Roslyn's parser.
		private static readonly StatementSyntax LocationDecl = SyntaxFactory.LocalDeclarationStatement(
				SyntaxFactory.VariableDeclaration(Ty("Keysharp.Runtime.CallStack.Frame"))
					.AddVariables(SyntaxFactory.VariableDeclarator(FrameLocal).WithInitializer(SyntaxFactory.EqualsValueClause(
						Access("Keysharp.Runtime.CallStack.Top")))));

		private static readonly System.StringComparer SourcePathComparer = Parser.SourcePathComparer;
		private readonly ObjectStackPool<List<Stmt>> _scratchLowerBody = new(() => [], item => item.Clear());
		// The text each file was parsed from, by path.
		private readonly Dictionary<string, string> _sourceTexts = new(SourcePathComparer);
		// The files statements come from, with their text, by file index: the main script first, then the others in the
		// order the lowering meets them.
		private readonly OrderedDictionary<string, string> _sourceFiles = new(SourcePathComparer);

		/// <summary>
		/// What one top-level module class addresses outside itself, each numbered by first use while it is lowered: the
		/// program-wide sites its code writes as its base plus that number, and the top-level module classes it names
		/// through the aliases <c>__KSM&lt;n&gt;</c>. Its code therefore depends on nothing outside the class.
		/// </summary>
		private sealed class ClassScope
		{
			public readonly List<int> Sites = [];
			public readonly Dictionary<int, int> Locals = [];
			public readonly List<string> Aliases = [];
			public readonly Dictionary<string, int> AliasIndexes = new(StringComparer.Ordinal);
		}

		private readonly Dictionary<string, ClassScope> _classScopes = new(StringComparer.Ordinal);
		// The scope being lowered, null outside a module's lowering, where no location may be written.
		private ClassScope _classScope;
		private string _classScopeName;
		// The top-level module classes, which code names only through its scope's aliases.
		private HashSet<string> _moduleTops;
		// The top-level module class each warning was found in, by warning index.
		private readonly List<string> _warningScopes = [];
		// The lowerer rendering names on this thread, which the static syntax helpers ask for module aliases.
		[ThreadStatic] private static Lowerer t_rendering;

		/// <summary>The sites each top-level module class addresses, in its local order.</summary>
		internal IReadOnlyDictionary<string, int[]> ScopeSites => _classScopes.ToDictionary(scope => scope.Key, scope => scope.Value.Sites.ToArray(), StringComparer.Ordinal);
		/// <summary>The top-level module class each alias of a top-level module class stands for, by alias number.</summary>
		internal IReadOnlyDictionary<string, string[]> ScopeAliases => _classScopes.ToDictionary(scope => scope.Key, scope => scope.Value.Aliases.ToArray(), StringComparer.Ordinal);
		internal IReadOnlyList<string> WarningScopes => _warningScopes;

		private void EnterClassScope(string codeName)
		{
			_classScopeName = codeName.IndexOf('.') is var dot and >= 0 ? codeName[..dot] : codeName;
			if (!_classScopes.TryGetValue(_classScopeName, out _classScope))
				_classScopes.Add(_classScopeName, _classScope = new());
		}

		/// <summary>
		/// The alias the scope being lowered names the module class path <paramref name="dotted"/> (<c>Program.Top...</c>)
		/// through, or null when it names no module or no scope is being lowered.
		/// </summary>
		private static string ModuleAlias(string dotted)
		{
			var lowerer = t_rendering;
			if (lowerer?._classScope is not { } scope) return null;
			var rest = dotted.AsSpan("Program.".Length);
			var top = rest.IndexOf('.') is var dot and >= 0 ? rest[..dot].ToString() : rest.ToString();
			if (!lowerer._moduleTops.Contains(top)) return null;
			if (!scope.AliasIndexes.TryGetValue(top, out var index))
			{
				scope.AliasIndexes.Add(top, index = scope.Aliases.Count);
				scope.Aliases.Add(top);
			}
			return ScopeAlias(index) + rest[top.Length..].ToString();
		}

		internal static string ScopeAlias(int index) => "__KSM" + index.ToString(CultureInfo.InvariantCulture);

		private bool _stamped;
		private readonly List<SourceSite> _sourceSites = [default];
		private readonly List<ModuleSourceName> _moduleSourceNames = [];
		private readonly List<SourceDllLoad> _sourceDllLoads = [];
		public SourceMetadata SourceMetadata => new()
		{
			Files = MetadataFiles(),
			Sites = [.. _sourceSites], Warnings = [.. _warnings], ModuleNames = [.. _moduleSourceNames],
			DllLoads = [.. _sourceDllLoads],
		};

		private void AddSourceTexts(string file, string text, ProgramNode prog)
		{
			_sourceTexts[file] = text;
			// A group's root file is listed even when no site falls in it, so a unit can name its member files.
			if (!_sourceFiles.ContainsKey(file)) _sourceFiles.Add(file, text);

			foreach (var (path, included) in prog.IncludedSources)
				_sourceTexts[path] = included;

			// The parse numbered its sites from the next free one.
			foreach (var site in prog.SourceSites.Skip(1))
			{
				var path = site.File ?? file;
				var index = _sourceFiles.IndexOf(path);
				if (index < 0)
				{
					index = _sourceFiles.Count;
					_sourceFiles.Add(path, _sourceTexts.GetValueOrDefault(path));
				}
				_sourceSites.Add(new SourceSite(index, site.Line, site.Column));
			}
		}

		private static int Location(Node node) => node?.Site ?? 0;

		/// <summary>The location of <paramref name="node"/> as the code being lowered writes it: its scope's base plus the
		/// site's number in that scope, or 0 when the node has none.</summary>
		private ExpressionSyntax SiteLocation(Node node)
		{
			var site = Location(node);
			if (site == 0) return IntLit(0);
			if (_classScope == null)
				throw new InvalidOperationException("A source location was lowered outside a module.");
			if (!_classScope.Locals.TryGetValue(site, out var local))
			{
				_classScope.Locals.Add(site, local = _classScope.Sites.Count);
				_classScope.Sites.Add(site);
			}
			return SyntaxFactory.BinaryExpression(SyntaxKind.AddExpression, ScopeSiteBase, IntLit(local));
		}

		// Every top-level module class declares this; simple-name lookup finds it from any class nested in it.
		private static readonly ExpressionSyntax ScopeSiteBase = SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
			SyntaxFactory.IdentifierName(NameMangler.ScopeSitesClass), SyntaxFactory.IdentifierName(NameMangler.ScopeSiteBaseField));

		/// <summary>
		/// The class each top-level module class holds for its site base: <c>Program.SourceBase</c> plus its offset in its
		/// unit's site table. It is a class of its own, so reading the base never runs the module's type initializer.
		/// </summary>
		internal static ClassDeclarationSyntax ScopeSitesDeclaration(int offset) =>
			SyntaxFactory.ClassDeclaration(NameMangler.ScopeSitesClass).AddModifiers(PrivateTok, StaticTok).AddMembers(
				SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword)))
					.AddVariables(SyntaxFactory.VariableDeclarator(NameMangler.ScopeSiteBaseField).WithInitializer(SyntaxFactory.EqualsValueClause(
						SyntaxFactory.BinaryExpression(SyntaxKind.AddExpression, Access("Program." + NameMangler.SourceBaseField), IntLit(offset))))))
				.AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword), StaticTok, SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)));

		private ExpressionSyntax SetLocation(Node node)
		{
			_stamped = true;
			return Assign(Member(Id(FrameLocal), "Location"), SiteLocation(node));
		}

		private StatementSyntax Stamp(Node node) => ExprStmt(SetLocation(node));

		// A case value evaluated at run time records its own location, as the switch's is left behind by then.
		// `(KS_frame.Location = location) >= int.MinValue && test` does so without changing the test's result.
		private ExpressionSyntax CaseGuard(Expr value, ExpressionSyntax test) => value is LiteralExpr ? test
			: SyntaxFactory.BinaryExpression(SyntaxKind.LogicalAndExpression,
				SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanOrEqualExpression,
					SyntaxFactory.ParenthesizedExpression(SetLocation(value)), Access("System.Int32.MinValue")),
				test);

		// Adds a lowered statement to a body, after its stamp unless it runs nothing able to raise an error.
		private void AddStmt(List<StatementSyntax> body, Stmt s)
		{
			if (LowerStmt(s) is not { } lowered)
				return;

			if (s is not (Block or LabelStmt or FunctionDecl or DirectiveStmt or BreakStmt or ContinueStmt or GotoStmt { Expression: null or LiteralExpr }
				or ReturnStmt { Value: null }))
				body.Add(Stamp(s));

			body.Add(lowered);
		}

		// The body of an if, loop, try or catch, lowered as a statement list so that a single statement records its location too.
		private BlockSyntax LowerBody(Stmt body)
		{
			if (body is Block block)
			{
				return SyntaxFactory.Block(LowerStmtList(block.Body));
			}
			else
			{
				var bodyList = _scratchLowerBody.Get();
				bodyList.Add(body);
				var result = SyntaxFactory.Block(LowerStmtList(bodyList, body));
				_scratchLowerBody.Return(bodyList);
				return result;
			}
		}

		private string LineFileValue(string file)
		{
			if (file == "*" || SourcePathComparer.Equals(file, _scriptPath)) return "";
			return OutputLineFile(file) ?? "";
		}

		/// <summary>
		/// What this request's output records for a file it does not run as its main script: the file itself for a run
		/// from source, nothing for an executable or an exported project, whose files all report the executable, and
		/// otherwise its path relative to where the artifact is written, or null when it has none.
		/// </summary>
		private string OutputLineFile(string file)
		{
			if (_output is ScriptCompilationOutput.Executable or ScriptCompilationOutput.CSharpProject) return "";
			if (_output != ScriptCompilationOutput.Assembly) return file;
			var directory = _outputDirectory ?? _includeDir;
			if (string.IsNullOrEmpty(directory)) return null;
			var relative = System.IO.Path.GetRelativePath(directory, file);
			return System.IO.Path.IsPathRooted(relative) ? null : relative;
		}

		/// <summary>
		/// The files of an imported artifact's instance as this request presents them. Each is found beside the artifact,
		/// its main file being the artifact itself, and is then recorded as this request records its own, so an artifact
		/// written here keeps its imports' origins relative to itself and never the paths it was built from. One that has
		/// no relative path keeps its name, which still tells an import's A_LineFile apart from the application's.
		/// </summary>
		private SourceFile[] SealedFiles(string artifactPath, SourceFile[] files)
		{
			var directory = System.IO.Path.GetDirectoryName(artifactPath) ?? "";
			return [.. files.Select(file =>
			{
				var physical = file.LineFile.Length == 0 ? artifactPath : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.LineFile));
				return file with { LineFile = OutputLineFile(physical) ?? System.IO.Path.GetFileName(physical) };
			})];
		}

		private SourceFile[] MetadataFiles()
		{
			var names = _sourceFiles.Keys.Select(SourceName).ToArray();
			var taken = new HashSet<string>(names, SourcePathComparer);
			var seen = new HashSet<string>(SourcePathComparer);
			var files = new SourceFile[names.Length];
			var index = 0;
			foreach (var pair in _sourceFiles)
			{
				var name = names[index];
				if (!seen.Add(name))
				{
					var extension = System.IO.Path.GetExtension(name);
					var stem = name[..^extension.Length];
					var suffix = 1;
					do name = $"{stem} ({++suffix}){extension}";
					while (!taken.Add(name));
				}
				files[index++] = new SourceFile
				{ Name = name, LineFile = LineFileValue(pair.Key), Text = _output == ScriptCompilationOutput.InMemory ? pair.Value : null };
			}
			return files;
		}

		// A script run from source names its files by full path. Compiled output names library files by their library
		// folder, other files inside the script's folder relative to it, and remaining files by name alone.
		private string SourceName(string file)
		{
			if (_output == ScriptCompilationOutput.InMemory || file == "*")
				return file;

			foreach (var (dir, marker) in ModulePaths.SharedLibraryDirectories())
				if (Below(dir, file) is { } relative)
					return marker + relative;

			if (Below(_includeDir ?? System.IO.Path.GetDirectoryName(_scriptPath), file) is { } local)
				return "./" + local;

			return "<External>/" + System.IO.Path.GetFileName(file);
		}

		// The path of a file inside a folder, with forward slashes, or null when it is not inside.
		private static string Below(string folder, string file)
		{
			if (string.IsNullOrEmpty(folder))
				return null;

			var relative = System.IO.Path.GetRelativePath(folder, file).Replace('\\', '/');
			return System.IO.Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../") ? null : relative;
		}
	}
}
