#if !WINDOWS
using Microsoft.Win32.SafeHandles;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The boundary of the compile daemon and the script endpoint on Linux and macOS is the user: a record, a folder or a
/// socket's peer counts only as the effective user's, and a path only where no other user can replace it.
/// </summary>
internal static class CompileDaemonSecurity
{
	private const int MaximumLinks = 40;
	private const int TypeMask = 0xF000, DirectoryType = 0x4000, RegularType = 0x8000, LinkType = 0xA000;
	private const int WritableByOthers = (int)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
	private const int OpenToOthers = 0x3F;
	private const int Sticky = (int)UnixFileMode.StickyBit;
	private const int ReadOnly = 0;
	private const int ExclusiveLock = 2, DoNotWait = 4, Interrupted = 4;
#if OSX
	private const int NonBlocking = 0x4, CloseOnExec = 0x1000000;
	private const int NoFollow = 0x100;
	private const int WouldBlock = 35;
	// SOL_LOCAL and LOCAL_PEERCRED, whose xucred has the effective user after its version.
	private const int PeerLevel = 0, PeerCredentials = 1, PeerCredentialsSize = 76;
#else
	// SOL_SOCKET and SO_PEERCRED, whose ucred has the effective user after the pid.
	private const int PeerLevel = 1, PeerCredentialsSize = 12;
	private static readonly int PeerCredentials = RuntimeInformation.ProcessArchitecture is Architecture.Ppc64le ? 21 : 17;
	private const int NonBlocking = 0x800, CloseOnExec = 0x80000;
	private const int WouldBlock = 11;
	// ARM and PowerPC place it two bits below the generic Linux definition.
	private static readonly int NoFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Armv6
		or Architecture.Arm64 or Architecture.Ppc64le ? 0x8000 : 0x20000;
	private const int CurrentDirectory = -100, SymbolicLinkItself = 0x100, EmptyPath = 0x1000;
	private const uint TypeModeAndOwner = 1 | 2 | 8;
	private const int PidfdSendSignal = 424, PidfdOpen = 434; // The same on every architecture.
	private const int KillSignal = 9, NoSuchProcess = 3;
#endif

	private static string userFolder;

	/// <summary>
	/// This user's folder for the sockets of scripts and of the compile daemon and for the daemon's lock files, resolved
	/// once. Whether it is private is checked where it is used.
	/// </summary>
	internal static string UserFolder => userFolder ??= ResolveUserFolder();

	private static string ResolveUserFolder()
	{
#if LINUX
		const string usersFolder = "XDG_RUNTIME_DIR";
#else
		// macOS gives each user a temporary folder of their own.
		const string usersFolder = "TMPDIR";
#endif
		var sharedName = $"keysharp-{Platform.Process.EffectiveUserId()}";
		// A full path: file functions drop a ".." before any link is resolved, where a socket's bind would follow the link.
		var path = Path.GetFullPath(Environment.GetEnvironmentVariable(usersFolder) is { Length: > 0 } own
			? Path.Combine(own, "keysharp") : Path.Combine(Path.GetTempPath(), sharedName));
		// Where others can replace the folder, as with sudo -E or WSLg's runtime folder, /tmp's sticky bit still protects one.
		return IsSafeFolder(Path.GetDirectoryName(path)) ? path : Path.Combine("/tmp", sharedName);
	}

	/// <summary>
	/// Whether no other user can change what a folder's path names or replace this user's entries in it. Each component
	/// is root's or this user's, and is not writable by others unless it is sticky, as a shared /tmp is. A link, as
	/// macOS has at /var and /tmp, is as safe as its owner and what it names.
	/// </summary>
	internal static bool IsSafeFolder(string folder)
	{
		try
		{
			var user = Platform.Process.EffectiveUserId();
			var rest = new Stack<string>();
			var path = "/";
			var links = 0;
			Follow(folder);

			while (true)
			{
				if (!TryGetStatus(path, out var status) || (status.Uid != 0 && status.Uid != user))
					return false;

				if ((status.Mode & TypeMask) == LinkType)
				{
					if (++links > MaximumLinks || new FileInfo(path).LinkTarget is not { Length: > 0 } target)
						return false;
					path = target[0] == '/' ? "/" : Path.GetDirectoryName(path);
					Follow(target);
					continue;
				}

				if ((status.Mode & TypeMask) != DirectoryType || ((status.Mode & WritableByOthers) != 0 && (status.Mode & Sticky) == 0))
					return false;

				if (!rest.TryPop(out var name))
					return true;

				path = name switch { "." => path, ".." => Path.GetDirectoryName(path) ?? "/", _ => Path.Combine(path, name) };
			}

			void Follow(string names)
			{
				var parts = names.Split('/', StringSplitOptions.RemoveEmptyEntries);

				for (var i = parts.Length - 1; i >= 0; i--)
					rest.Push(parts[i]);
			}
		}
		// A libc without statx cannot tell, so no folder is safe.
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
		{
			return false;
		}
	}

	/// <summary>Creates this user's private folder, or makes the existing one private. Throws where it is not this user's.</summary>
	internal static void EnsurePrivateFolder(string folder)
	{
		if (!OperatingSystem.IsWindows() && IsSafeFolder(Path.GetDirectoryName(folder)))
		{
			const UnixFileMode permissions = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
			_ = Directory.CreateDirectory(folder, permissions);

			// Changing the mode follows links. In a safe parent nobody else can put one in place of this user's folder.
			if (IsOwnDirectory(folder, out _))
			{
				File.SetUnixFileMode(folder, permissions);
				return;
			}
		}

		throw new UnauthorizedAccessException($"'{folder}' is not this user's folder, or another user can replace it.");
	}

	/// <summary>Whether this user's private folder is there, created if it was not.</summary>
	internal static bool TryEnsurePrivateFolder(string folder)
	{
		try
		{
			EnsurePrivateFolder(folder);
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>Whether a folder is this user's, closed to all others and no link, where no other user can replace it.</summary>
	internal static bool IsPrivateFolder(string folder) => IsSafeFolder(Path.GetDirectoryName(folder))
		&& IsOwnDirectory(folder, out var mode) && (mode & OpenToOthers) == 0;

	private static bool IsOwnDirectory(string path, out int mode)
	{
		var found = TryGetStatus(path, out var status);
		mode = status.Mode;
		return found && (mode & TypeMask) == DirectoryType && status.Uid == Platform.Process.EffectiveUserId();
	}

	/// <summary>Whether a connected socket's other end is this user's. A listener's is the user it started listening as.</summary>
	internal static bool IsOwnPeer(Socket socket)
	{
		Span<byte> credentials = stackalloc byte[PeerCredentialsSize];
		return socket.GetRawSocketOption(PeerLevel, PeerCredentials, credentials) == PeerCredentialsSize
			&& BitConverter.ToUInt32(credentials.Slice(4, 4)) == Platform.Process.EffectiveUserId();
	}

	/// <summary>
	/// Opens a record to read, or returns null unless it is this user's regular file in this user's private folder. Opening
	/// neither follows a link nor waits for a FIFO's writer, and the owner and type are those of what was opened.
	/// </summary>
	internal static SafeFileHandle OpenRecord(string path)
	{
		if (!IsPrivateFolder(Path.GetDirectoryName(path)))
			return null;
		return OpenOwnFile(path);
	}

	/// <summary>Opens this user's regular file without following a link, after its private parent was checked.</summary>
	internal static SafeFileHandle OpenOwnFile(string path)
	{
		var file = new SafeFileHandle(Open(path, ReadOnly | NoFollow | NonBlocking | CloseOnExec), ownsHandle: true);

		if (!file.IsInvalid && TryGetStatus(file, out var status)
			&& (status.Mode & TypeMask) == RegularType && status.Uid == Platform.Process.EffectiveUserId())
			return file;

		file.Dispose();
		return null;
	}

	/// <summary>
	/// Replaces whatever is at a record's path with a new file of this user's. Writing over it would follow a link or
	/// fill another user's file, which deleting and creating exclusively do not.
	/// </summary>
	internal static void ReplaceRecord(string path, string text)
	{
		if (!IsPrivateFolder(Path.GetDirectoryName(path)))
			throw new UnauthorizedAccessException("The compile daemon's folder is not this user's private folder.");

		File.Delete(path);
		using var file = new FileStream(path, NewOwnFile());
		file.Write(Encoding.UTF8.GetBytes(text));
	}

	private static FileStreamOptions NewOwnFile()
	{
		var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };

		if (!OperatingSystem.IsWindows())
			options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

		return options;
	}

	/// <summary>
	/// Takes the lock of a file in this user's private folder, created if missing, or returns null when the folder is not
	/// private or the lock is not had within the timeout. Closing the handle releases it, as the process's end does.
	/// </summary>
	internal static SafeFileHandle TryLock(string path, TimeSpan timeout)
	{
		try
		{
			if (!File.Exists(path) && IsPrivateFolder(Path.GetDirectoryName(path)))
				new FileStream(path, NewOwnFile()).Dispose();
		}
		// Another process created it first, or what is there is refused below.
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}

		var file = OpenRecord(path);

		if (file == null)
			return null;

		var waited = Stopwatch.StartNew();

		while (Lock(file, ExclusiveLock | DoNotWait) != 0)
		{
			if (Marshal.GetLastPInvokeError() is not (WouldBlock or Interrupted) || waited.Elapsed >= timeout)
			{
				file.Dispose();
				return null;
			}

			Thread.Sleep(10);
		}

		return file;
	}

	/// <summary>Whether a process has this user's effective id, which is also what the daemon's socket checks.</summary>
	internal static bool IsOwnProcess(int pid) => Platform.Process.GetEffectiveUserId(pid) == Platform.Process.EffectiveUserId();

	[DllImport("libc", EntryPoint = "open", SetLastError = true)]
	private static extern int Open(string path, int flags);

	[DllImport("libc", EntryPoint = "flock", SetLastError = true)]
	private static extern int Lock(SafeFileHandle file, int operation);

#if OSX
	// x64 keeps the 64-bit inode variants under a suffix.
	private static bool TryGetStatus(string path, out FileState status) => (RuntimeInformation.ProcessArchitecture == Architecture.X64
		? GetLinkStatusX64(path, out status) : GetLinkStatus(path, out status)) == 0;

	private static bool TryGetStatus(SafeFileHandle file, out FileState status) => (RuntimeInformation.ProcessArchitecture == Architecture.X64
		? GetFileStatusX64(file, out status) : GetFileStatus(file, out status)) == 0;

	[DllImport("libc", EntryPoint = "lstat")]
	private static extern int GetLinkStatus(string path, out FileState status);

	[DllImport("libc", EntryPoint = "lstat$INODE64")]
	private static extern int GetLinkStatusX64(string path, out FileState status);

	[DllImport("libc", EntryPoint = "fstat")]
	private static extern int GetFileStatus(SafeFileHandle file, out FileState status);

	[DllImport("libc", EntryPoint = "fstat$INODE64")]
	private static extern int GetFileStatusX64(SafeFileHandle file, out FileState status);

	// struct stat with 64-bit inodes, the same on x64 and arm64.
	[StructLayout(LayoutKind.Explicit, Size = 144)]
	private struct FileState
	{
		[FieldOffset(4)] internal ushort Mode;
		[FieldOffset(16)] internal uint Uid;
	}
#else
	/// <summary>
	/// A descriptor of the process that now has a pid, through which a signal cannot reach a later one with the same pid.
	/// Null where the kernel (before 5.3) or a sandbox has none.
	/// </summary>
	internal static SafeFileHandle PinProcess(int pid)
	{
		var descriptor = SystemCall(PidfdOpen, pid, 0, 0, 0);
		return descriptor < 0 ? null : new SafeFileHandle(descriptor, ownsHandle: true);
	}

	internal static void Kill(System.Diagnostics.Process process, SafeFileHandle pinned)
	{
		if (pinned == null)
		{
			process.Kill();
			return;
		}

		if (SystemCall(PidfdSendSignal, pinned.DangerousGetHandle(), KillSignal, 0, 0) == 0)
			return;

		var error = Marshal.GetLastPInvokeError();

		if (error != NoSuchProcess)
			throw new Win32Exception(error);
	}

	private static bool TryGetStatus(string path, out FileState status) =>
		GetStatus(CurrentDirectory, path, SymbolicLinkItself, TypeModeAndOwner, out status) == 0
		&& (status.Mask & TypeModeAndOwner) == TypeModeAndOwner;

	private static bool TryGetStatus(SafeFileHandle file, out FileState status) =>
		GetStatus((int)file.DangerousGetHandle(), "", EmptyPath, TypeModeAndOwner, out status) == 0
		&& (status.Mask & TypeModeAndOwner) == TypeModeAndOwner;

	[DllImport("libc", EntryPoint = "statx")]
	private static extern int GetStatus(int directory, string path, int flags, uint mask, out FileState status);

	// glibc has wrappers for the pidfd calls only from 2.36.
	[DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
	private static extern nint SystemCall(nint number, nint first, nint second, nint third, nint fourth);

	// Linux defines these offsets for every architecture, unlike struct stat.
	[StructLayout(LayoutKind.Explicit, Size = 256)]
	private struct FileState
	{
		[FieldOffset(0)] internal uint Mask;
		[FieldOffset(20)] internal uint Uid;
		[FieldOffset(28)] internal ushort Mode;
	}
#endif
}
#endif
