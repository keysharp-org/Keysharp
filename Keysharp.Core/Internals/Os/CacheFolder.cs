namespace Keysharp.Internals.Os
{
	/// <summary>
	/// The per-user folder for what Keysharp can rebuild, such as the package graphs (D14). Settings and anything that is
	/// the only copy of the user's work stay in the settings folder.
	/// </summary>
	internal static class CacheFolder
	{
		/// <summary>The folder, or null where a process above medium integrity cannot trust it (D13).</summary>
		internal static string Root
		{
			get
			{
#if WINDOWS
				var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
				// The user's registry names the known folder, and any process of the user can change it: above medium
				// integrity it must be the user's own folder below the profile the machine names.
				if (Keysharp.Internals.Scripting.CompileDaemonSecurity.IsAboveMedium && !IsOwnProfileFolder(local))
					return null;
				return Path.Combine(local, "Keysharp", "Cache");
#elif OSX
				return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "org.keysharp.Keysharp");
#else
				// The base directory specification ignores a relative value.
				var root = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
				if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root))
					root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
				return Path.Combine(root, "Keysharp");
#endif
			}
		}

#if WINDOWS
		private static string profile;

		/// <summary>The user's profile folder as the machine's profile list names it, which the user's registry cannot move,
		/// or null.</summary>
		internal static string ProfileFolder => profile ??= ReadProfileFolder();

		private static string ReadProfileFolder()
		{
			using var identity = WindowsIdentity.GetCurrent();
			var size = 0;
			_ = GetUserProfileDirectoryW(identity.Token, null, ref size);
			if (size <= 0) return null;
			var text = new char[size];
			return GetUserProfileDirectoryW(identity.Token, text, ref size)
				? Path.TrimEndingDirectorySeparator(new string(text, 0, Math.Max(0, size - 1))) : null;
		}

		// Inside the profile, no link on the way down from it, and owned by the user.
		private static bool IsOwnProfileFolder(string folder)
		{
			try
			{
				if (ProfileFolder is not { Length: > 0 } top || string.IsNullOrEmpty(folder)) return false;
				var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
				if (!full.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
				for (var current = new DirectoryInfo(full); current.FullName.Length > top.Length; current = current.Parent)
					if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
				using var identity = WindowsIdentity.GetCurrent();
				return new DirectoryInfo(full).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner == identity.User;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
			{
				return false;
			}
		}

		[DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		private static extern bool GetUserProfileDirectoryW(nint token, char[] directory, ref int size);
#endif
	}
}
