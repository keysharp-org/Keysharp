#if !WINDOWS
using Microsoft.Win32.SafeHandles;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The compile daemon's boundary on Linux and macOS is the user: a record counts only as the file of the effective user,
/// in a folder where no other user can replace it.
/// </summary>
internal static class CompileDaemonSecurity
{
	private const int MaximumLinks = 40;
	private const int TypeMask = 0xF000, DirectoryType = 0x4000, RegularType = 0x8000, LinkType = 0xA000;
	private const int WritableByOthers = (int)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
	private const int Sticky = (int)UnixFileMode.StickyBit;
	private const int ReadOnly = 0;
#if OSX
	private const int NonBlocking = 0x4, CloseOnExec = 0x1000000;
	private const int NoFollow = 0x100;
#else
	private const int NonBlocking = 0x800, CloseOnExec = 0x80000;
	// ARM and PowerPC place it two bits below the generic Linux definition.
	private static readonly int NoFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Armv6
		or Architecture.Arm64 or Architecture.Ppc64le ? 0x8000 : 0x20000;
	private const int CurrentDirectory = -100, SymbolicLinkItself = 0x100, EmptyPath = 0x1000;
	private const uint TypeModeAndOwner = 1 | 2 | 8;
	private const int PidfdSendSignal = 424, PidfdOpen = 434; // The same on every architecture.
	private const int KillSignal = 9, NoSuchProcess = 3;
#endif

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
		// A libc without statx cannot tell, so there is no daemon.
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
		{
			return false;
		}
	}

	/// <summary>
	/// Opens a record to read, or returns null unless it is this user's regular file in a safe folder. Opening neither
	/// follows a link nor waits for a FIFO's writer, and the owner and type are those of what was opened.
	/// </summary>
	internal static SafeFileHandle OpenRecord(string path)
	{
		if (!IsSafeFolder(Path.GetDirectoryName(path)))
			return null;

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
		if (!IsSafeFolder(Path.GetDirectoryName(path)))
			throw new UnauthorizedAccessException("Another user can replace the compile daemon's files.");

		File.Delete(path);
		var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };

		if (!OperatingSystem.IsWindows())
			options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

		using var file = new FileStream(path, options);
		file.Write(Encoding.UTF8.GetBytes(text));
	}

	/// <summary>Whether a process has this user's effective id, which is also what the daemon's socket checks.</summary>
	internal static bool IsOwnProcess(int pid) => Platform.Process.GetEffectiveUserId(pid) == Platform.Process.EffectiveUserId();

	[DllImport("libc", EntryPoint = "open", SetLastError = true)]
	private static extern int Open(string path, int flags);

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
