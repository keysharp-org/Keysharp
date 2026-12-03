using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>
	/// A top-level statement of a module: the parsed file and its number there, the modes binding gave what it declares,
	/// what it yields at the module's top level and the places of those among all it yields; or, with no file, where
	/// another file's sections of the module begin.
	/// </summary>
	internal readonly record struct ModuleStatement(ProgramNode Program, int Statement, ImmutableArray<bool> Modes, List<Stmt> Body, List<int> Places)
	{
		public bool OpensFile => Program == null;
	}

	// What code generation starts from and returns. Its inputs are the module's statements and the unit's surface. Its
	// code addresses sites by their ordinals in the module and other modules by their numbers in the surface, through its
	// top-level class's scope, and what only the link step knows it leaves as marks and effects in a LoweredModule. Nothing
	// it gives depends on a file, path or position of the statements, and it writes none of their nodes.
	internal sealed partial class ModuleLowerer
	{
		private readonly int _number;
		private readonly CodeScope _codeScope;
		private readonly LoweredModule _result = new();
		// Each node's ordinal in the program's site order (Lowerer.SiteOrder), and each statement's source order.
		private readonly Dictionary<Node, int> _ordinals = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<Stmt, long> _orders = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<SourceMode, bool> _boundModes = new(ReferenceEqualityComparer.Instance);
		// The body excludes module-level imports; top-level membership distinguishes them from lexical imports.
		private readonly List<Stmt> _body = [];
		private readonly HashSet<Stmt> _topLevel = new(ReferenceEqualityComparer.Instance);
		private readonly List<DirectiveStmt> _bodyDirectives = [];
		private readonly List<ImportDirective> _moduleBindingImports = [];
		private readonly List<DirectiveStmt> _fileOpenings = [];
		private readonly List<(string ClassPath, CSharpDirective Dir)> _inlineBlocks = [];
		// The program's parse of each #CSharp block, whose tree the block's symbols in the surface decide.
		private readonly Func<CSharpDirective, ParsedBlock> _parsed;
		private readonly Dictionary<SyntaxNode, InlineMemberFacts> _inlineFacts = new(ReferenceEqualityComparer.Instance);
		private bool _errorStdOutActive;
		// The order of the module's first #ErrorStdOut at any depth, which routes what lowering reports about a node after it.
		private readonly long _firstErrorStdOut = long.MaxValue;
		private bool _checkingInline;
		// Resolving bases builds no module class, so declarations add no members to one.
		private bool _resolvingBases;

		internal ModuleLowerer(UnitSurface surface, int number, IReadOnlyList<ModuleStatement> statements, IReadOnlyList<Node> nodes, CodeScope scope,
			Func<CSharpDirective, ParsedBlock> parsed, bool numberSites = true)
		{
			DebugInstrumentation = surface.DebugInstrumentation;
			(_surface, _number, _codeScope, _own, _parsed) = (surface, number, scope, surface.Own[number], parsed);
			_currentModuleClass = CodeName(number);
			_staticFieldSink = _fieldDecls;
			_moduleCompat = _currentCompat = ModeVersion(_own.BackCompat);

			// The nodes in site order are each statement's in turn, so a statement's run ends at the next one's first node.
			int at = 0, imports = 0, blocks = 0, facts = 0;
			for (var i = 0; i < statements.Count; i++)
			{
				// A statement's order is first its place in the module, which puts each other file's sections after the owning
				// file's, then its own in its file.
				var order = (long)(i + 1) << 32;
				if (statements[i].OpensFile)
				{
					_fileOpenings.Add(new DirectiveStmt("Module", "") { SourceOrder = order });
					continue;
				}
				var pendingModes = statements[i].Program.Statements[statements[i].Statement - 1].Modes;
				if (pendingModes.Count != statements[i].Modes.Length)
					throw new InvalidOperationException("A statement's compatibility modes don't match its surface.");
				for (var mode = 0; mode < pendingModes.Count; mode++)
				{
					var value = statements[i].Modes[mode];
					if (_boundModes.TryGetValue(pendingModes[mode], out var previous) && previous != value)
						throw new InvalidOperationException("A callable has conflicting compatibility modes.");
					_boundModes[pendingModes[mode]] = value;
				}
				foreach (var statement in statements[i].Body)
				{
					_topLevel.Add(statement);
					if (statement is ImportDirective import)
					{
						_moduleBindingImports.Add(import);
						continue;
					}
					_body.Add(statement);
					CollectNestedImports(statement, _moduleBindingImports);
				}
				Node next = null;
				for (var j = i + 1; j < statements.Count && next == null; j++)
					if (statements[j].Body.Count != 0) next = statements[j].Body[0];
				for (; at < nodes.Count && nodes[at] != next; at++)
				{
					var node = nodes[at];
					if (numberSites) _ordinals[node] = at + 1;
					if (node is Stmt { SourceOrder: > 0 } ordered) _orders[ordered] = order + ordered.SourceOrder;
					if (node is not DirectiveStmt directive) continue;
					if (directive is not ImportDirective || !_topLevel.Contains(directive)) _bodyDirectives.Add(directive);
					if (directive is ImportDirective imported)
					{
						if (imports >= _own.Imports.Length) throw new InvalidOperationException("A module's imports don't match its surface.");
						_importSources.Add(imported, _own.Imports[imports++]);
					}
					else if (directive is CSharpDirective block)
					{
						if (blocks++ >= _own.BlockSymbols.Length) throw new InvalidOperationException("A module's #CSharp blocks don't match its surface.");
						foreach (var declaration in InlineDeclarationNodes(Parsed(block).Members))
							_inlineFacts[declaration] = facts < _own.InlineFacts.Length ? _own.InlineFacts[facts++]
								: throw new InvalidOperationException("A module's inline declarations don't match its surface.");
					}
				}
			}
			if (imports != _own.Imports.Length) throw new InvalidOperationException("A module's imports don't match its surface.");
			if (blocks != _own.BlockSymbols.Length) throw new InvalidOperationException("A module's #CSharp blocks don't match its surface.");
			if (facts != _own.InlineFacts.Length) throw new InvalidOperationException("A surface has more inline declarations than its module.");
			foreach (var directive in _bodyDirectives)
				if (StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "ErrorStdOut")) _firstErrorStdOut = Math.Min(_firstErrorStdOut, Order(directive));
			_inlineBlocks.AddRange(ModuleInlineBlocks(_body));
			_inlineBlocks.Sort((left, right) => Order(left.Dir).CompareTo(Order(right.Dir)));
			_moduleOwnVars = new(_own.Variables, StringComparer.OrdinalIgnoreCase);
		}

		/// <summary>Lowers the module. The result has diagnostics in place of a class when the module has errors.</summary>
		internal LoweredModule Lower()
		{
			var importMembers = DeclareModuleNames();
			var (members, auto, declarations) = LowerProgramBody();
			if (_result.Diagnostics.Count > 0) return _result;
			// The module's own labels, as LowerProgramBody leaves them.
			_result.Class = BuildModuleClass(_fieldDecls, members, _hotMembers, auto, declarations, importMembers,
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
			_resolvingBases = true;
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
			var importMembers = EmitBoundImports();
			foreach (var name in _own.ExportedVariables) EnsureGlobalField(name);
			return importMembers;
		}

		private long Order(Stmt statement) => _orders.TryGetValue(statement, out var order) ? order : statement.SourceOrder;

		private bool? ResolvedMode(SourceMode mode)
		{
			if (mode == null) return null;
			if (mode.Known is { } known) return known;
			return _boundModes.TryGetValue(mode, out var value) ? value
				: throw new InvalidOperationException("A callable's compatibility mode was not supplied by its statement.");
		}

		// A node lowering makes in place of another, at its site.
		private T At<T>(T node, Node origin) where T : Node
		{
			(node.Line, node.Column, node.File, node.Program) = (origin.Line, origin.Column, origin.File, origin.Program);
			if (_ordinals.TryGetValue(origin, out var ordinal)) _ordinals[node] = ordinal;
			return node;
		}

		private ParsedBlock Parsed(CSharpDirective block) => _parsed(block);

		private protected override InlineMemberFacts InlineFacts(SyntaxNode member) => _inlineFacts.GetValueOrDefault(member);

		private protected override void Diag(string message) =>
			(_checkingInline ? _result.InlineDiagnostics : _result.Diagnostics).Add(new(message, _errorStdOutActive));

		// A diagnostic about a node, which lowering can report before its body reaches the module's directives.
		private void Diag(Stmt at, string message) =>
			(_checkingInline ? _result.InlineDiagnostics : _result.Diagnostics).Add(new(message, _errorStdOutActive || ErrorStdOutBefore(at)));

		private bool ErrorStdOutBefore(Stmt at) => _firstErrorStdOut < Order(at);

		private UnitSite SiteOf(Node node) => node != null && _ordinals.TryGetValue(node, out var ordinal) ? new(_number, ordinal) : default;

		// A node's "[file:]line:col: ", which the link step writes from its site.
		private string NodeAnchor(Node node) => MarkSite(SiteOf(node));

		private void Warn(WarningKind kind, Node origin, string message) => _result.Warnings.Add(new(kind, message, SiteOf(origin)));
	}
}
