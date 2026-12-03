using Keysharp.Components.Scripting;
using Keysharp.Internals.Os;

namespace Keysharp.Internals.Scripting;

internal static class CompiledScriptDeployment
{
	private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	/// <summary>
	/// Checks the support files and returns them in <paramref name="verified"/>, each deployment path once, or returns an
	/// error: a missing file, a path outside the deployment, or two files at one path. <paramref name="files"/> is a
	/// function so that an error enumerating it is reported as well.
	/// </summary>
	internal static string Verify(Func<IEnumerable<ScriptSupportFile>> files, out List<ScriptSupportFile> verified)
	{
		verified = [];
		// Paths differing only in case clash on case-insensitive file systems and as assembly names on every system.
		var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		try
		{
			foreach (var file in files())
			{
				if (!File.Exists(file.Source))
					return $"Support file {file.Source} was not found.";
				if (!DeploymentPaths.IsSafeRelative(file.RelativePath))
					return $"Support file {file.Source} is deployed outside the compiled script's folder, to {file.RelativePath}.";
				var relative = file.RelativePath.Replace('\\', '/');
				var source = Path.GetFullPath(file.Source);
				if (sources.TryAdd(relative, source))
					verified.Add(file);
				else if (!PathComparer.Equals(sources[relative], source))
					return $"Support files {sources[relative]} and {file.Source} are both deployed to {relative}.";
			}
		}
		catch (Exception error) { return $"Preparing compiled script support files failed: {error.Message}"; }
		return null;
	}

	internal static string Copy(Func<IEnumerable<ScriptSupportFile>> files, string destination) =>
		string.IsNullOrWhiteSpace(destination) ? null : Verify(files, out var verified) ?? Copy(verified, destination);

	/// <summary>Copies files that <see cref="Verify"/> returned below <paramref name="destination"/>, or returns an error.</summary>
	internal static string Copy(IReadOnlyList<ScriptSupportFile> verified, string destination)
	{
		try
		{
			foreach (var file in verified)
			{
				var target = DeploymentPaths.SafePath(destination, file.RelativePath);
				var source = Path.GetFullPath(file.Source);
				if (PathComparer.Equals(source, target) || (!OperatingSystem.IsWindows()
					&& PathComparer.Equals(FilePaths.CanonicalPath(source), FilePaths.CanonicalPath(target))))
					continue;
				Directory.CreateDirectory(Path.GetDirectoryName(target));
				File.Copy(file.Source, target, true);
			}
		}
		catch (Exception copyError) { return $"Copying compiled script support files to {destination} failed: {copyError.Message}"; }
		return null;
	}
}
