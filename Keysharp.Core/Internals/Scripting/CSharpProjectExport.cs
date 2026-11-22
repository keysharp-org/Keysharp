using Keysharp.Components.Scripting;
using Keysharp.Internals.Os;

namespace Keysharp.Internals.Scripting;

/// <summary>Writes C# projects for the CLI and Keyview, protecting edited exports with a file-hash record.</summary>
internal static class CSharpProjectExport
{
	internal const string RecordFileName = ".keysharp-export.json";
	private static readonly string[] buildFolders = ["bin", "obj", ".vs", ".vscode", ".idea"];
	private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	internal static string DefaultDirectory(string scriptDirectory, string nameNoExt) =>
		Path.GetFullPath(Path.Combine(string.IsNullOrEmpty(scriptDirectory) ? Environment.CurrentDirectory : scriptDirectory, nameNoExt + "-csharp"));

	/// <summary>Returns an error, or null on success. A refused destination is checked before compiling.</summary>
	internal static string Export(IScriptCompiler compiler, ScriptCompileRequest request, string directory, out IScriptCompilationResult result)
	{
		if (request.Output != ScriptCompilationOutput.CSharpProject)
			throw new ArgumentException("The request does not ask for a C# project.", nameof(request));
		result = null;
		directory = Path.GetFullPath(directory);
		if (CheckDestination(directory, out _) is { } refused)
			return refused;
		result = compiler.Compile(request);
		if (!result.Success)
			return result.ErrorText;
		if (result.ProjectFiles is not { Length: > 0 } files)
			return "The scripting compiler does not support transpiling to a C# project.";
		if (CheckDestination(directory, out var previous) is { } changed)
			return changed;
		return Write(directory, files, previous);
	}

	private static string Write(string directory, IReadOnlyList<ScriptProjectFile> files, Dictionary<string, string> previous)
	{
		var record = new Dictionary<string, string>(previous ?? [], PathComparer);
		string failure = null;
		string Unchanged(string key)
		{
			var path = DeploymentPaths.SafePath(directory, key);
			var unchanged = previous != null && previous.TryGetValue(key, out var hash) ? DeploymentPaths.MatchesHash(path, hash) : !File.Exists(path);
			return unchanged ? path : throw new IOException($"{key} changed while the script was being transpiled to a C# project, so it was left as it is.");
		}
		try
		{
			var keys = files.Select(file => Key(file.RelativePath)).ToHashSet(PathComparer);
			foreach (var stale in record.Keys.Where(path => !keys.Contains(path)).ToArray())
			{
				File.Delete(Unchanged(stale));
				_ = record.Remove(stale);
			}
			foreach (var file in files)
			{
				var key = Key(file.RelativePath);
				var path = Unchanged(key);
				string hash = null;
				ReplaceFile(path, temporary =>
				{
					if (file.Content != null) File.WriteAllBytes(temporary, file.Content);
					else
					{
						using var source = File.OpenRead(file.SourcePath);
						using var target = File.Create(temporary);
						source.CopyTo(target);
					}
					hash = file.Content != null ? Convert.ToHexString(SHA256.HashData(file.Content)) : DeploymentPaths.HashFile(temporary);
					_ = Unchanged(key);
				});
				record[key] = hash;
			}
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
		{
			failure = $"Writing the C# project to {directory} failed: {error.Message}";
		}
		try
		{
			if (record.Count != 0 || File.Exists(Path.Combine(directory, RecordFileName)))
				ReplaceFile(Path.Combine(directory, RecordFileName), temporary => File.WriteAllText(temporary, JsonSerializer.Serialize(
					record.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToDictionary(entry => entry.Key, entry => entry.Value),
					new JsonSerializerOptions { WriteIndented = true })));
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			failure ??= $"Writing the C# project to {directory} failed: {error.Message}";
		}
		return failure;
	}

	// Each replacement preserves the previous file if preparing or committing its successor fails.
	private static void ReplaceFile(string path, Action<string> write)
	{
		_ = Directory.CreateDirectory(Path.GetDirectoryName(path));
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			write(temporary);
			File.Move(temporary, path, true);
		}
		finally { File.Delete(temporary); }
	}

	private static string CheckDestination(string directory, out Dictionary<string, string> previous)
	{
		previous = null;
		try
		{
			if (File.Exists(directory))
				return $"Cannot transpile to a C# project in {directory}: it is a file.";
			if (!Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any())
				return null;
			var recordPath = Path.Combine(directory, RecordFileName);
			if (!File.Exists(recordPath))
				return $"Cannot transpile to a C# project in {directory}: the folder is not empty and holds no project that Keysharp transpiled. Transpile to another folder, or remove it.";
			previous = new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(recordPath)) ?? [], PathComparer);
			var changed = previous.Where(entry => !DeploymentPaths.MatchesHash(DeploymentPaths.SafePath(directory, entry.Key), entry.Value))
				.Select(entry => entry.Key).ToList();
			var top = Directory.EnumerateFiles(directory).Concat(Directory.EnumerateDirectories(directory)
				.Where(folder => !buildFolders.Contains(Path.GetFileName(folder), PathComparer))
				.SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)));
			foreach (var file in top)
			{
				var path = Key(Path.GetRelativePath(directory, file));
				if (path != RecordFileName && !previous.ContainsKey(path))
					changed.Add(path);
			}
			changed.Sort(StringComparer.Ordinal);
			return changed.Count == 0 ? null
				: $"The C# project in {directory} has changed since it was transpiled ({string.Join(", ", changed.Take(5))}{(changed.Count > 5 ? ", ..." : "")}). "
				  + "Transpiling again would overwrite those changes, so transpile to another folder, or remove it first.";
		}
		catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
		{
			return $"Cannot transpile to a C# project in {directory}: its {RecordFileName} is invalid. Transpile to another folder, or remove it.";
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			return $"Cannot transpile to a C# project in {directory}: {error.Message}";
		}
	}

	private static string Key(string relativePath) => relativePath.Replace('\\', '/');
}
