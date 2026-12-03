using Keysharp.Internals.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax;

internal sealed partial class Lowerer
{
	internal Func<string, ProjectCompilationCache.Snapshot> FindProjectLibraries { get; set; }
	private ProjectCompilationCache.Snapshot _projectSnapshot;
	private readonly Dictionary<string, ModuleInfo> _projectFiles = new(SourcePathComparer);

	private string ProjectSettings(ProgramNode program, ModuleInfo main)
	{
		using var key = new CompilerHelper.UnitKeyWriter();
		// The main script's final defines reach conditional calls and attributes in imported inline C#.
		key.Add(program.Defines.Count.ToString(CultureInfo.InvariantCulture));
		foreach (var symbol in program.Defines.Order(StringComparer.Ordinal)) key.Add(symbol);
		key.Add(program.IncludedSources.Count.ToString(CultureInfo.InvariantCulture));
		foreach (var path in program.IncludedSources.Keys.Order(StringComparer.Ordinal)) key.Add(path);
		var pending = new Stack<Node>(program.Body.AsEnumerable().Reverse());
		while (pending.TryPop(out var node))
		{
			// Inline facts need source declarations; cached class bases use images instead of declaration stubs.
			if (node is CSharpDirective or ClassDecl { Base: not null }) return null;
			if (node is DirectiveStmt directive)
			{
				key.Add(directive.Name ?? "");
				key.Add(directive.Args ?? "");
				if (directive is AppDirective or StartupDirective)
				{
					if (directive.Span < 1 || directive.Span > program.Statements.Count) return null;
					var statement = program.Statements[directive.Span - 1];
					for (var index = statement.Start; index < statement.End; index++)
					{
						key.Add(program.Tokens[index].Kind.ToString());
						key.Add(program.Tokens[index].Text ?? "");
					}
				}
			}
			foreach (var child in AstChildren.Of(node)) if (child != null) pending.Push(child);
		}

		// CompileInputs checks the file lookups. The same spelling must also start from the same source file and base.
		// AllImports orders execution; expanded source order determines discovery.
		var imports = main.AllImports;
		key.Add(null); // Ends the variable-length directive list.
		try { key.Add(Path.GetFullPath(string.IsNullOrEmpty(_includeDir) ? "." : _includeDir)); }
		catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
		foreach (var import in imports)
		{
			key.Add(import.Module);
			key.Add(import.File);
		}
		foreach (var index in Enumerable.Range(0, imports.Count).OrderBy(index => Order(imports[index])))
			key.Add(index.ToString(CultureInfo.InvariantCulture));
		return key.Finish();
	}

	private void LoadProjectLibraries(ProgramNode program, List<ModuleInfo> modules)
	{
		if (FindProjectLibraries == null || modules.Count != 1 || ProjectSettings(program, modules[0]) is not { } settings) return;
		if ((_projectSnapshot = FindProjectLibraries(settings)) is not { } saved) return;
		var artifact = new SealedArtifact
		{
			Path = MainScriptPath ?? "*", Graph = saved.Libraries, IsCachedSource = true, Files = saved.Libraries.Application.Resources,
		};
		artifact.Instances = [.. artifact.Graph.Instances.Select((instance, index) => new SealedInstance
			{ Artifact = artifact, Index = index, Source = instance.Source })];
		foreach (var instance in artifact.Instances) CreateSealedModules(instance);
		foreach (var instance in artifact.Instances)
		{
			var roots = _sealedInstanceModules[instance].Where(module => module.Enclosing == null && module.Sealed.Name == null).ToArray();
			foreach (var (group, path) in ModulePaths.GroupFiles(instance.Source, saved.SourceDirectory ?? _includeDir))
			{
				if (group >= roots.Length) throw new InvalidOperationException("The project's source groups changed.");
				var root = roots[group];
				root.Group.Path = path;
				foreach (var module in _sealedInstanceModules[instance].Where(module => module.Group == root.Group))
					module.Dir = Path.GetDirectoryName(path);
				_projectFiles.Add(path, root);
			}
			foreach (var module in _sealedInstanceModules[instance])
				BindSealedModule(instance, module);
		}
		if (saved.Libraries.Schedule.Ahk is { } ahk)
			(_ahkModule = SealedModule(artifact, ahk)).IsAhk = true;
		_sealedArtifacts.Add(artifact.Path, artifact);
		_warnDefaultMode = saved.Libraries.Application.WarningMode;
		_errorStdOutActive |= saved.Libraries.Application.ErrorStdOut;
	}

	private string[] ProjectDeclarationOrder(IEnumerable<string> libraries, IReadOnlyList<ModuleInfo> modules)
	{
		var order = libraries.Concat(modules.Select(module => module.CodeName)).ToList();
		if (_projectSnapshot is { } saved)
		{
			order.Remove(_mainGroup.Root.CodeName);
			order.Insert(saved.DeclarationPosition, _mainGroup.Root.CodeName);
		}
		return [.. order];
	}
}
