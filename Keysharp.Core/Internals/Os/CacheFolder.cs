namespace Keysharp.Internals.Os
{
	/// <summary>
	/// The per-user folder for what Keysharp can rebuild, such as the package graphs (D14). Settings and anything that is
	/// the only copy of the user's work stay in the settings folder.
	/// </summary>
	internal static class CacheFolder
	{
		internal static string Root
		{
			get
			{
#if WINDOWS
				return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Keysharp", "Cache");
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
	}
}
