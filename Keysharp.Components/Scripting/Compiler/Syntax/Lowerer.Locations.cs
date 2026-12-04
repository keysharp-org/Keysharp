using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		// The files statements come from, with their text, by file index: the main script first, then the others in the
		// order the lowering meets them.
		private readonly OrderedDictionary<string, string> _sourceFiles = new(SourcePathComparer);
		private readonly List<SourceSite> _sourceSites = [default];
		private readonly List<int> _sourceFileModules = [0];
		internal IReadOnlyList<int> SourceFileModules => _sourceFileModules;
		private readonly Dictionary<ProgramNode, ProgramPlacement> _programPlacements = new(ReferenceEqualityComparer.Instance);
		private readonly record struct ProgramPlacement(int SiteOffset, long OrderOffset, int InclusionOffset);
		private readonly List<ModuleSourceName> _moduleSourceNames = [];
		private readonly List<SourceDllLoad> _sourceDllLoads = [];
		public SourceMetadata SourceMetadata => new()
		{
			Files = MetadataFiles(),
			Sites = [.. _sourceSites], Warnings = [.. _warnings], ModuleNames = [.. _moduleSourceNames],
			DllLoads = [.. _sourceDllLoads],
			WarningSettings = [.. _warningSettings],
		};

		private void AddSourceTexts(string file, string text, ProgramNode prog)
		{
			_programPlacements.Add(prog, new(_sourceSites.Count - 1, _lastSourceOrder, _includeParents.Count));
			_lastSourceOrder += prog.LastSourceOrder;
			// A group's root file is listed even when no site falls in it, so a unit can name its member files.
			if (!_sourceFiles.ContainsKey(file)) _sourceFiles.Add(file, text);
			var fileModule = _sourceFiles.IndexOf(file);

			// Consecutive sites are mostly in one file, so a file is looked up only where it changes.
			var sites = prog.SourceSites;
			_sourceSites.EnsureCapacity(_sourceSites.Count + sites.Count);
			string previous = null;
			var index = -1;
			for (var i = 1; i < sites.Count; i++)
			{
				var site = sites[i];
				var path = site.File ?? file;
				if (!ReferenceEquals(path, previous))
				{
					previous = path;
					index = _sourceFiles.IndexOf(path);
					if (index < 0)
					{
						index = _sourceFiles.Count;
						_sourceFiles.Add(path, prog.IncludedSources.GetValueOrDefault(path));
					}
				}
				_sourceSites.Add(new SourceSite(index, site.Line, site.Column));
				_sourceFileModules.Add(fileModule);
			}
		}

		private ProgramPlacement Placement(Node node) => node.Program == null ? default : _programPlacements[node.Program];
		private int SiteOf(Node node) => node == null || node.Site == 0 ? 0 : Placement(node).SiteOffset + node.Site;
		private long Order(Stmt statement) => Placement(statement).OrderOffset + statement.SourceOrder;
		private int InclusionOf(Stmt statement) => Placement(statement).InclusionOffset + statement.Inclusion;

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
				{
					Name = name, LineFile = LineFileValue(pair.Key), LookupPath = LookupPath(pair.Key),
					Text = _output == ScriptCompilationOutput.InMemory ? pair.Value : null,
				};
			}
			return files;
		}

		private string LookupPath(string file) => _output == ScriptCompilationOutput.InMemory || file == "*" ? file
			: System.IO.Path.GetRelativePath(_includeDir ?? System.IO.Path.GetDirectoryName(_scriptPath), file).Replace('\\', '/');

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
			return System.IO.Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) ? null : relative;
		}
	}
}
