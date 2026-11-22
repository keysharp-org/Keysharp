using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Keysharp.Internals.Input.Keyboard;
using Keysharp.Internals.Input.Mouse;
using Keysharp.Internals.Interop;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{

		// ---- #CSharp ----
		private void PrescanCSharpDirectives(ModuleInfo module)
		{
			foreach (var s in module.Body)
				if (s is ClassDecl cd)
					PrescanClassCSharp(cd, module, null);

			foreach (var s in module.Body)
			{
				if (s is not CSharpDirective d || !(_csharpSeen ??= new(ReferenceEqualityComparer.Instance)).Add(d))
					continue;

				if (!ResolveInlineBlockSource(d, module))
					continue;

				(_inlineBlocks ??= []).Add((module.CodeName, null, d));
			}
			_inlineBlocks?.Sort((left, right) => left.Dir.SourceOrder.CompareTo(right.Dir.SourceOrder));
		}

		private bool ResolveInlineBlockSource(CSharpDirective d, ModuleInfo module)
		{
			if (d.Args.Length > 0)
				Diag($"{NodeAnchor(d)}#CSharp takes no options"
					 + (d.Args.AsSpan().Trim().Equals("unsafe", System.StringComparison.OrdinalIgnoreCase)
						? " - `unsafe` is no longer needed, pointer code is always allowed"
						: $"; got `{d.Args}`"));

			if (d.IsFileForm)
			{
				var baseDir = d.File != null ? System.IO.Path.GetDirectoryName(d.File) : module.Dir ?? _includeDir;
				var path = ResolveInlineFile(d, baseDir, module.Group);

				if (path == null)
					return false;

				try
				{
					d.Code = System.IO.File.ReadAllText(path);
				}
				catch (System.Exception ex)
				{
					Diag($"{NodeAnchor(d)}#CSharp: cannot read '{path}': {ex.Message}");
					return false;
				}

				d.CodeLine = 1;
				d.CodeFile = path;
			}
			else
				d.CodeFile = d.File ?? _scriptPath;

			return true;
		}

		private string ResolveInlineFile(CSharpDirective d, string baseDir, ModuleGroup group)
		{
			if (d.LibraryForm)
			{
				var name = ModulePaths.NormalizeSeparators((d.FilePath ?? "").Trim());
				var library = Parser.FindLibraryFile(name, _includeDir, [".cs"], baseDir, group.Path, MainScriptPath);

				if (library != null)
					return library;

				Diag($"{NodeAnchor(d)}#CSharp: library not found: <{name}>");
				return null;
			}

			var raw = ModulePaths.NormalizeSeparators(
						  ModulePaths.Expand((d.FilePath ?? "").Trim(), _includeDir, d.File ?? _scriptPath ?? _includeDir, MainScriptPath));

			if (raw.Length == 0)
			{
				Diag($"{NodeAnchor(d)}#CSharp: the file form needs a path, e.g. `#CSharp \"helper.cs\"`");
				return null;
			}

			if (System.IO.Path.IsPathRooted(raw))
			{
				if (raw.IsNamedPipe() || System.IO.File.Exists(raw))
					return System.IO.Path.GetFullPath(raw);

				Diag($"{NodeAnchor(d)}#CSharp: cannot find '{raw}'");
				return null;
			}

			var tried = new List<string>();
			// A file path is used verbatim; module suffix rules do not apply.
			var found = SearchModulePath(baseDir, group, dir => [System.IO.Path.Combine(dir, raw)], tried);

			if (found != null)
				return found;

			Diag($"{NodeAnchor(d)}#CSharp: cannot find '{raw}'. Looked in: {string.Join(", ", tried)}");
			return null;
		}

		private string SearchModulePath(string localDir, ModuleGroup group, System.Func<string, IEnumerable<string>> candidates, List<string> tried = null)
		{
			var dirs = new List<string>();

			if (!string.IsNullOrEmpty(localDir))
				dirs.Add(localDir);

			dirs.AddRange(group.SearchPath ??= ModulePaths.SearchDirectories(false, _includeDir, group.Path, MainScriptPath));

			foreach (var dir in dirs)
			{
				IEnumerable<string> cands;

				// One invalid candidate must not prevent searching later directories.
				try { cands = [.. candidates(dir).Select(System.IO.Path.GetFullPath)]; }
				catch { continue; }

				foreach (var c in cands)
				{
					if (!c.IsNamedPipe() && (System.IO.File.Exists(c) || HostModule(c) != null))
						return c;

					if (tried != null && !tried.Contains(c, SourcePathComparer))
						tried.Add(c);
				}
			}

			return null;
		}

		private void RegisterInlineModuleMembers(ModuleInfo m)
		{
			if (_inlineBlocks == null)
				return;

			foreach (var (module, classPath, d) in _inlineBlocks)
			{
				if (module != m.CodeName || classPath != null)
					continue;

				foreach (var mem in Parsed(d).Members)
				{
					if (!IsScriptVisible(mem) || InlineFacts(mem).Hidden) continue;
					var method = mem as MethodDeclarationSyntax;
					var isPublicStaticMethod = method != null && IsScriptVisible(method)
						&& method.Modifiers.Any(t => t.IsKind(SyntaxKind.StaticKeyword));

					if (isPublicStaticMethod || mem is FieldDeclarationSyntax or PropertyDeclarationSyntax
						|| InlineFacts(mem).ScriptClass)
						foreach (var physical in DeclaredNames(mem))
							(m.InlineMembers ??= new(StringComparer.OrdinalIgnoreCase)).Add(InlineDeclaredName(mem, physical));

					// BuildInlineSources diagnoses invalid [Export] usage.
					if (isPublicStaticMethod && InlineExported(mem))
						m.Exports[InlineDeclaredName(mem, method.Identifier.ValueText)] = ExportK.Function;
				}
			}
		}

		private Dictionary<CSharpDirective, ParsedBlock> _parsedBlocks;

		private ParsedBlock Parsed(CSharpDirective d)
		{
			if (_parsedBlocks?.TryGetValue(d, out var hit) == true)
				return hit;

			return (_parsedBlocks ??= [])[d] = ParseBlock(d.Code, d.Defines ?? _inlineDefines);

		}

		private IReadOnlyCollection<string> _inlineDefines = [];

		// The final tree receives the script's platform symbols; block-local choices are already frozen.
		/// <summary>The symbols the program's inline C# names, which a transpiled project, one assembly, defines for all of it.</summary>
		public IReadOnlyCollection<string> InlineDefines => [.. InlineSources.SelectMany(source => source.Symbols).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

		private void PrescanClassCSharp(ClassDecl cd, ModuleInfo module, string outerPath)
		{
			var path = outerPath == null ? NameMangler.ClassType(cd.Name) : outerPath + "." + NameMangler.ClassType(cd.Name);

			foreach (var d in cd.CSharpBlocks ?? [])
			{
				if (!(_csharpSeen ??= new(ReferenceEqualityComparer.Instance)).Add(d))
					continue;

				if (!ResolveInlineBlockSource(d, module))
					continue;

				(_inlineBlocks ??= []).Add((module.CodeName, path, d));
			}

			foreach (var nested in cd.Nested)
				PrescanClassCSharp(nested, module, path);
		}
	}
}
