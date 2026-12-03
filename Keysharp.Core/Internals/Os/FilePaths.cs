namespace Keysharp.Internals.Os;

internal static class FilePaths
{
	/// <summary>Resolves symlinked path components on Unix, or returns the given path when it cannot be resolved.</summary>
	internal static string CanonicalPath(string path)
	{
#if !WINDOWS
		try
		{
			var resolved = RealPath(path, 0);

			if (resolved != 0)
			{
				try { return Marshal.PtrToStringUTF8(resolved) ?? path; }
				finally { Free(resolved); }
			}
		}
		catch { }
#endif
		return path;
	}

#if !WINDOWS
	[DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
	private static extern nint RealPath(string path, nint resolved);

	[DllImport("libc", EntryPoint = "free")]
	private static extern void Free(nint pointer);
#endif
}
