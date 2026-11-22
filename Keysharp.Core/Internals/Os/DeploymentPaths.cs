namespace Keysharp.Internals.Os
{
	/// <summary>Path checks for files deployed below a folder, and the content hashes that detect changed files.</summary>
	internal static class DeploymentPaths
	{
		/// <summary>Whether <paramref name="relative"/> names a file below whatever folder it is combined with.</summary>
		internal static bool IsSafeRelative(string relative) =>
			!string.IsNullOrEmpty(relative) && !Path.IsPathRooted(relative) && !(OperatingSystem.IsWindows() && relative.Contains(':'))
			&& !relative.Split('/', '\\').Contains("..");

		internal static string SafePath(string root, string relative) => IsSafeRelative(relative)
			? Path.GetFullPath(Path.Combine(root, relative))
			: throw new InvalidDataException($"'{relative}' is not a path inside the deployment.");

		/// <summary>The file <paramref name="relative"/> names below <paramref name="root"/>, which must exist.</summary>
		internal static string ExistingPath(string root, string relative) => IsSafeRelative(relative)
			&& Path.GetFullPath(Path.Combine(root, relative)) is var path && File.Exists(path)
			? path : throw new InvalidDataException($"'{relative}', listed by the descriptor in '{root}', is missing or outside that folder.");

		internal static bool MatchesHash(string path, string expected)
		{
			try { return HashFile(path).Equals(expected, StringComparison.OrdinalIgnoreCase); }
			catch { return false; }
		}

		internal static string HashFile(string path)
		{
			using var stream = File.OpenRead(path);
			return Convert.ToHexString(SHA256.HashData(stream));
		}
	}
}
