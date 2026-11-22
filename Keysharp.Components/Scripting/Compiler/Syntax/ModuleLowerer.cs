using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	// What code generation starts from and returns. Its inputs are the module's statements, as its token stream parses,
	// and the unit's surface. Its code addresses sites by their ordinals in the module and other modules by their numbers
	// in the surface, through its top-level class's scope, and what only the link step knows it leaves as marks and
	// effects in a LoweredModule.
	internal sealed partial class ModuleLowerer
	{
		private readonly int _number;
		private readonly CodeScope _codeScope;
		private readonly LoweredModule _result = new();
		// The module's statements, those at its top level that are #Imports left out, and their directives at any depth.
		private readonly List<Stmt> _body = [];
		private readonly List<bool> _bodyModes = [];
		private readonly List<Stmt> _elementsInOrder = [];
		private readonly HashSet<Stmt> _topLevel = new(ReferenceEqualityComparer.Instance);
		private readonly List<DirectiveStmt> _bodyDirectives = [];
		private readonly List<ImportDirective> _moduleBindingImports = [];
		private readonly List<DirectiveStmt> _fileOpenings = [];
		private readonly List<(string ClassPath, CSharpDirective Dir)> _inlineBlocks = [];
		private readonly Dictionary<CSharpDirective, ParsedBlock> _parsedBlocks = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<CSharpDirective, IReadOnlyList<string>> _blockSymbols = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<SyntaxNode, InlineMemberFacts> _inlineFacts = new(ReferenceEqualityComparer.Instance);
		private bool _errorStdOutActive;
		private bool _checkingInline;

		internal ModuleLowerer(SurfaceView view, int number, IReadOnlyList<StreamStatement> statements, CodeScope scope)
		{
			(_view, _number, _codeScope, _own) = (view, number, scope, view.Surface.Own[number]);
			_modules = [.. view.Surface.Modules.Select((module, index) => new ModuleRef(index, module))];
			_module = _modules[number];
			_ahkModule = view.Surface.Ahk < 0 ? null : _modules[view.Surface.Ahk];
			_currentModuleClass = _module.CodeName;
			_staticFieldSink = _fieldDecls;
			_moduleCompat = _currentCompat = ModeVersion(_own.BackCompat);
			if (statements.Count != _own.StatementModes.Length)
				throw new InvalidOperationException("A module's statements don't match its surface.");

			var elements = _elementsInOrder;
			for (var i = 0; i < statements.Count; i++)
			{
				if (statements[i].OpensFile)
				{
					_fileOpenings.Add(new DirectiveStmt("Module", "") { SourceOrder = statements[i].SourceOrder });
					continue;
				}
				foreach (var statement in statements[i].Body)
				{
					elements.Add(statement);
					if (statement is ImportDirective import)
					{
						_moduleBindingImports.Add(import);
						continue;
					}
					_body.Add(statement);
					_bodyModes.Add(_own.StatementModes[i]);
					_topLevel.Add(statement);
					CollectModuleStatements(statement);
					CollectNestedImports(statement, _moduleBindingImports);
				}
			}
			var nodes = Parser.SiteOrder(elements);
			ReadSurface(nodes);
			ReadInline(nodes);
			_moduleOwnVars = new(_own.Variables, StringComparer.OrdinalIgnoreCase);
		}

		/// <summary>Lowers the module. The result has diagnostics in place of a class when the module has errors.</summary>
		internal LoweredModule Lower()
		{
			NumberSites();
			ResolveModes(_body, _bodyModes);
			var importMembers = DeclareModuleNames();
			var (members, auto, declarations) = LowerProgramBody();
			if (_result.Diagnostics.Count > 0) return _result;
			// The module's own labels, as LowerProgramBody leaves them.
			_result.Class = BuildModuleClass(_fieldDecls, members, _pendingLambdas, _hotMembers, auto, declarations, importMembers,
				_moduleCompat, LabelsAttribute());
			_result.Experimental.AddRange(_experimentalTypes);
			if (_inlineBlocks.Count != 0)
			{
				_checkingInline = true;
				_result.Inline = BuildInlineSource();
			}
			return _result;
		}

		/// <summary>
		/// Resolves the module's classes' bases as lowering does, for what binding adds to the surface about them: each
		/// class's built-in base, or the surface's path of the script or inline class it extends.
		/// </summary>
		internal List<(ClassDecl Class, Type Builtin, string Type)> ResolveBases()
		{
			_ = DeclareModuleNames();
			RegisterDeclarations(_body);
			var bases = new List<(ClassDecl, Type, string)>();
			foreach (var type in _body.OfType<ClassDecl>()) Visit(type);
			return bases;

			void Visit(ClassDecl type)
			{
				if (type.Base != null && ResolveBaseClass(type.Base, out var isStruct) is { } resolved && isStruct == type.IsStruct)
					bases.Add((type, resolved.Builtin as Type, resolved.Builtin == null ? resolved.Type : null));
				// A nested class's base sees what its enclosing classes import, and its own imports only its body.
				var frame = type.Imports.Count > 0 ? BuildImportScope(type.Imports) : null;
				if (frame != null) _importScopes.Add(frame);
				foreach (var nested in type.Nested) Visit(nested);
				if (frame != null) _importScopes.RemoveAt(_importScopes.Count - 1);
			}
		}

		private List<MemberDeclarationSyntax> DeclareModuleNames()
		{
			RegisterInlineFunctions();
			var importMembers = EmitBoundImports();
			foreach (var name in _own.ExportedVariables) EnsureGlobalField(name);
			return importMembers;
		}

		// A parse of the token stream numbers the sites as the front end's walk of the same statements does.
		private void NumberSites()
		{
			var ordinal = 0;
			var nodes = Parser.SiteOrder(_elementsInOrder);
			foreach (var node in nodes)
				node.Site = ++ordinal;
			_result.SiteShape = Parser.SiteShape(nodes);
		}

		private void CollectModuleStatements(Node node)
		{
			if (node == null) return;
			if (node is DirectiveStmt directive)
				_bodyDirectives.Add(directive);
			foreach (var child in AstChildren.Of(node)) CollectModuleStatements(child);
		}

		private void ReadInline(IReadOnlyList<Node> nodes)
		{
			var blocks = nodes.OfType<CSharpDirective>().ToList();
			if (blocks.Count != _own.BlockSymbols.Length)
				throw new InvalidOperationException("A module's #CSharp blocks don't match its surface.");
			var facts = 0;
			for (var i = 0; i < blocks.Count; i++)
			{
				_blockSymbols.Add(blocks[i], _own.BlockSymbols[i]);
				foreach (var declaration in InlineDeclarationNodes(Parsed(blocks[i]).Members))
					_inlineFacts[declaration] = facts < _own.InlineFacts.Length ? _own.InlineFacts[facts++]
						: throw new InvalidOperationException("A module's inline declarations don't match its surface.");
			}
			if (facts != _own.InlineFacts.Length)
				throw new InvalidOperationException("A surface has more inline declarations than its module.");
			// A class's blocks come before the module's, and all then in the order they are written.
			foreach (var type in _body.OfType<ClassDecl>()) AddClassBlocks(type, null);
			foreach (var block in _body.OfType<CSharpDirective>()) _inlineBlocks.Add((null, block));
			_inlineBlocks.Sort((left, right) => left.Dir.SourceOrder.CompareTo(right.Dir.SourceOrder));

			void AddClassBlocks(ClassDecl type, string outer)
			{
				var path = outer == null ? NameMangler.ClassType(type.Name) : outer + "." + NameMangler.ClassType(type.Name);
				foreach (var block in type.CSharpBlocks ?? []) _inlineBlocks.Add((path, block));
				foreach (var nested in type.Nested) AddClassBlocks(nested, path);
			}
		}

		private ParsedBlock Parsed(CSharpDirective block)
		{
			if (!_parsedBlocks.TryGetValue(block, out var parsed))
				_parsedBlocks.Add(block, parsed = ParseBlock(block.Code, _blockSymbols[block]));
			return parsed;
		}

		private protected override InlineMemberFacts InlineFacts(SyntaxNode member) => _inlineFacts.GetValueOrDefault(member);

		private protected override void Diag(string message) =>
			(_checkingInline ? _result.InlineDiagnostics : _result.Diagnostics).Add(new(message, _errorStdOutActive));

		private UnitSite SiteOf(Node node) => node is { Site: > 0 } ? new(_number, node.Site) : default;

		// A node's "[file:]line:col: ", which the link step writes from its site.
		private string NodeAnchor(Node node) => MarkSite(SiteOf(node));

		private void Warn(WarningKind kind, Node origin, string message) => _result.Warnings.Add(new(kind, message, SiteOf(origin)));
	}
}
