using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		// The text each file was parsed from, by path.
		private readonly Dictionary<string, string> _sourceTexts = new(SourcePathComparer);
		// The files statements come from, with their text, by file index: the main script first, then the others in the
		// order the lowering meets them.
		private readonly OrderedDictionary<string, string> _sourceFiles = new(SourcePathComparer);
		private readonly List<SourceSite> _sourceSites = [default];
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
			return System.IO.Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) ? null : relative;
		}
	}
}
