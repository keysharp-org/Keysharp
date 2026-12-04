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

	/// <summary>Opens a file, or connects to a Unix socket with a Windows pipe name.</summary>
	internal static Stream Open(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize = 4096, FileOptions options = FileOptions.None)
	{
#if !WINDOWS
		if (Path.GetFileName(path).IsNamedPipe())
		{
			// Unix socket addresses have a small byte limit, so use the shorter spelling.
			var full = Path.GetFullPath(path);
			var relative = Path.GetRelativePath(Environment.CurrentDirectory, full);
			var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

			try
			{
				socket.Connect(new UnixDomainSocketEndPoint(Encoding.UTF8.GetByteCount(relative) < Encoding.UTF8.GetByteCount(full) ? relative : full));
				return new NetworkStream(socket, access, ownsSocket: true);
			}
			catch (Exception e) when (e is SocketException or ArgumentException)
			{
				socket.Dispose();
				throw new IOException($"Could not connect to the pipe {path}: {e.Message}", e);
			}
		}
#endif
		return new FileStream(path, mode, access, share, bufferSize, options);
	}
}
