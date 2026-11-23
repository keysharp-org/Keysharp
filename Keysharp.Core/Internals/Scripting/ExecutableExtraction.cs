using Keysharp.Internals.Os;

namespace Keysharp.Internals.Scripting
{
	/// <summary>
	/// An executable written by --compile:exe runs its code from the files the .NET host extracted on first run, and later
	/// runs reuse them unchecked. Until the code loads from the executable itself, an elevated run refuses an extraction
	/// folder that a process without elevation could change: the files could have been replaced before it started.
	/// </summary>
	internal static class ExecutableExtraction
	{
		/// <summary>Why this program does not start, or null. Checked before any of its code or packages run.</summary>
		internal static string Refusal() =>
			PackageResolver.Elevated && RunsFromExtraction(AppContext.BaseDirectory, Environment.ProcessPath)
				? Refusal(AppContext.BaseDirectory, IsReplaceable(AppContext.BaseDirectory)) : null;

		/// <summary>
		/// Whether the application's files are elsewhere than the process's own image, as for a bundle the host extracted. A
		/// program run by dotnet has its files beside its assembly instead.
		/// </summary>
		internal static bool RunsFromExtraction(string baseDirectory, string processPath)
		{
			if (string.IsNullOrEmpty(baseDirectory) || string.IsNullOrEmpty(processPath)
					|| Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
				return false;
			var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			return !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)),
				Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(processPath)) ?? ""), comparison);
		}

		/// <summary>
		/// Whether what is in the folder, or what its path names, could be changed by a process of this user without
		/// elevation on Windows, or by another user than the effective one on Linux and macOS.
		/// </summary>
		internal static bool IsReplaceable(string folder) =>
#if WINDOWS
			CompileDaemonSecurity.CanMediumReplace(folder);
#else
			!CompileDaemonSecurity.IsSafeFolder(folder);
#endif

		/// <summary>The error for an elevated run from <paramref name="folder"/>, or null when nothing else can change it.</summary>
		internal static string Refusal(string folder, bool replaceable) => !replaceable ? null
#if WINDOWS
			: $"This program runs elevated from the files it extracted to {folder}, which a process without elevation can change. "
			  + "Set DOTNET_BUNDLE_EXTRACT_BASE_DIR to a folder only administrators can write, or run it without elevation.";
#else
			: $"This program runs from the files it extracted to {folder}, which another user than the one it runs as can change, "
			  + "as under sudo -E. Set DOTNET_BUNDLE_EXTRACT_BASE_DIR to a folder no other user can write, or run it as the user "
			  + "whose home folder it uses.";
#endif
	}
}
