#if WINDOWS
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
#endif

namespace Keysharp.Internals.Os;

/// <summary>
/// The file primitives the per-user stores share (<see cref="CompiledStore"/>, <see cref="NativeLibraryStore"/>). On
/// Windows a folder or file is opened from the handle of the folder above it, never through a link, on the local system
/// volume, and is created with the owner and integrity label its store names. On Linux and macOS a store's folder is this
/// user's own. What a store writes, when it replaces and what it trims is the store's.
/// </summary>
internal static partial class StoreFiles
{
#if WINDOWS
	internal const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x10000, Synchronize = 0x100000, ReadControl = 0x20000;
	internal const uint ListDirectory = 1, Traverse = 0x20, ReadAttributes = 0x80, WriteAttributes = 0x100;
	internal const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
	internal const uint OpenExisting = 3;
	internal const uint FileOpen = 1, FileCreate = 2, FileOpenIf = 3;
	private const uint DirectoryFile = 1, SynchronousIo = 0x20, NonDirectoryFile = 0x40, OpenReparsePointOption = 0x200000;
	internal const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
	private const uint ReparsePointAttribute = 0x400, DirectoryAttribute = 0x10;
	private const uint CaseInsensitive = 0x40;
	private const int RenameInformation = 10, RenameInformationEx = 65, DispositionInformation = 4, BasicInformation = 0;
	private const int RenameReplaceIfExists = 1, RenamePosixSemantics = 2;

	// The last use is the entry's write time. A process below the entry's label cannot change it, which costs nothing.
	internal static unsafe void Refresh(SafeFileHandle folder, string key, bool directory = false)
	{
		using var file = OpenIn(folder, key, WriteAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null, folder: directory);
		if (file == null) return;
		var basic = new FileBasicInfo { LastWriteTime = DateTime.UtcNow.ToFileTimeUtc() };
		_ = SetFileInformationByHandle(file, BasicInformation, &basic, sizeof(FileBasicInfo));
	}

	// Marks an open file for deletion when its handle closes.
	internal static unsafe bool Dispose(SafeFileHandle file)
	{
		byte delete = 1;
		return SetFileInformationByHandle(file, DispositionInformation, &delete, 1);
	}

	/// <summary>
	/// The store's folder <paramref name="path"/>, opened from the anchor down, each level from the handle of the one above
	/// it and none through a link, on the system volume, or null. With <paramref name="create"/> a missing level is created,
	/// owned by <paramref name="account"/>, whatever the process's default owner, as an elevated one's can be a group.
	/// </summary>
	internal static SafeFileHandle OpenFolder(string path, bool create, string account = null)
	{
		if (systemVolume == null) return null;
		var folder = Path.GetFullPath(path);
		// Trust starts at the user's profile folder as the machine names it, and every level below it is opened
		// without following a link. Above medium integrity a folder outside it is not used; below, as tests use, a folder
		// outside it is opened from its volume's root.
		var profile = CacheFolder.ProfileFolder;
		var inProfile = profile != null && folder.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
		if (!inProfile && CompileDaemonSecurity.IsAboveMedium) return null;
		var anchor = inProfile ? profile : Path.GetPathRoot(folder);
		var current = new SafeFileHandle(WindowsAPI.CreateFile(anchor, ListDirectory | Traverse | ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, 0,
			OpenExisting, OpenReparsePoint | BackupSemantics, 0), true);
		if (current.IsInvalid || !IsFolder(current))
		{
			current.Dispose();
			return null;
		}
		foreach (var name in folder[anchor.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
		{
			// Creating in a folder is checked against its access list, not against the rights of the handle it is named from.
			var next = OpenIn(current, name, ListDirectory | Traverse | ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, create ? FileOpenIf : FileOpen, create ? $"O:{account}" : null, folder: true);
			current.Dispose();
			if (next == null || !IsFolder(next))
			{
				next?.Dispose();
				return null;
			}
			current = next;
		}
		return current;
	}

	internal static bool IsFolder(SafeFileHandle handle) => GetFileInformationByHandle(handle, out var information)
		&& (information.Attributes & (ReparsePointAttribute | DirectoryAttribute)) == DirectoryAttribute && information.VolumeSerialNumber == systemVolume;

	internal static bool IsPlainFile(SafeFileHandle handle, out long written)
	{
		var found = GetFileInformationByHandle(handle, out var information);
		written = information.LastWriteTime;
		return found && (information.Attributes & (ReparsePointAttribute | DirectoryAttribute)) == 0 && information.VolumeSerialNumber == systemVolume;
	}

	/// <summary>Opens or creates <paramref name="name"/> in the folder <paramref name="parent"/> is open on, never through a
	/// link, with the security descriptor <paramref name="security"/> if it creates it, or returns null.</summary>
	internal static unsafe SafeFileHandle OpenIn(SafeFileHandle parent, string name, uint access, uint share, uint disposition, string security, bool folder = false)
	{
		byte[] descriptor = null;
		if (security != null)
		{
			var raw = new RawSecurityDescriptor(security);
			descriptor = new byte[raw.BinaryLength];
			raw.GetBinaryForm(descriptor, 0);
		}
		var added = false;
		try
		{
			parent.DangerousAddRef(ref added);
			fixed (char* text = name)
			fixed (byte* securityDescriptor = descriptor)
			{
				var unicode = new UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = (nint)text };
				var attributes = new ObjectAttributes
				{
					Length = sizeof(ObjectAttributes), RootDirectory = parent.DangerousGetHandle(), ObjectName = (nint)(&unicode),
					Attributes = CaseInsensitive, SecurityDescriptor = (nint)securityDescriptor,
				};
				var status = NtCreateFile(out var handle, access, ref attributes, out _, 0, 0, share, disposition,
					(folder ? DirectoryFile : NonDirectoryFile) | SynchronousIo | OpenReparsePointOption, 0, 0);
				if (status >= 0 && !handle.IsInvalid) return handle;
				handle.Dispose();
				return null;
			}
		}
		finally
		{
			if (added) parent.DangerousRelease();
		}
	}

	/// <summary>Renames an open file to <paramref name="name"/> in the folder <paramref name="folder"/> is open on.</summary>
	internal static unsafe bool Rename(SafeFileHandle file, SafeFileHandle folder, string name, bool replace)
	{
		// FILE_RENAME_INFO: a flag padded to a pointer, the folder's handle, the name's length in bytes and the name. Its size
		// counts the structure with its padding, as the call checks it, and then the name.
		var size = 2 * sizeof(nint) + 8 + name.Length * 2;
		var buffer = stackalloc byte[size + 8];
		new Span<byte>(buffer, size + 8).Clear();
		var added = false;
		try
		{
			folder.DangerousAddRef(ref added);
			*(nint*)(buffer + sizeof(nint)) = folder.DangerousGetHandle();
			*(int*)(buffer + 2 * sizeof(nint)) = name.Length * 2;
			name.AsSpan().CopyTo(new Span<char>(buffer + 2 * sizeof(nint) + 4, name.Length));
			// The kernel's own call, as kernel32's takes no folder handle for the name. A replace with POSIX semantics succeeds
			// while another process reads the entry it replaces; a volume or system without them takes the plain replace.
			if (replace)
			{
				*(int*)buffer = RenameReplaceIfExists | RenamePosixSemantics;
				if (NtSetInformationFile(file, out _, buffer, size, RenameInformationEx) >= 0) return true;
			}
			*(int*)buffer = replace ? 1 : 0;
			return NtSetInformationFile(file, out _, buffer, size, RenameInformation) >= 0;
		}
		finally
		{
			if (added) folder.DangerousRelease();
		}
	}

	private static readonly uint? systemVolume = ReadSystemVolume();

	private static uint? ReadSystemVolume() =>
		GetVolumeInformationW(Path.GetPathRoot(Environment.SystemDirectory), 0, 0, out var serial, out _, out _, 0, 0) ? serial : null;

	[StructLayout(LayoutKind.Sequential)]
	private struct UnicodeString
	{
		internal ushort Length, MaximumLength;
		internal nint Buffer;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct ObjectAttributes
	{
		internal int Length;
		internal nint RootDirectory, ObjectName;
		internal uint Attributes;
		internal nint SecurityDescriptor, SecurityQualityOfService;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct IoStatusBlock
	{
		internal nint Status, Information;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct FileBasicInfo
	{
		internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
		internal uint FileAttributes;
	}

	// FILETIME is two DWORDs, so the structure packs at 4.
	[StructLayout(LayoutKind.Sequential, Pack = 4)]
	internal struct FileInformation
	{
		internal uint Attributes;
		internal long CreationTime, LastAccessTime, LastWriteTime;
		internal uint VolumeSerialNumber, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
	}

	// Generated marshalling, which ReadyToRun compiles ahead, where a runtime stub would be compiled on a launch's first read.
	[LibraryImport("ntdll.dll")]
	private static partial int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status, nint allocationSize,
		uint fileAttributes, uint share, uint disposition, uint options, nint extendedAttributes, uint extendedAttributesLength);

	[LibraryImport("ntdll.dll")]
	private static unsafe partial int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status, void* information, int length, int informationClass);

	[LibraryImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	internal static partial bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

	[LibraryImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, void* information, int size);

	[LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool GetVolumeInformationW(string root, nint name, int nameLength, out uint serial, out uint componentLength,
		out uint flags, nint fileSystem, int fileSystemLength);
#else
	// This user's own folder, closed to others, which no other user can replace; created so where it is missing.
	internal static bool IsOwnFolder(string folder, bool create)
	{
		if (OperatingSystem.IsWindows()) return false;
		if (!create) return CompileDaemonSecurity.IsPrivateFolder(folder);
		// The folder above is the cache folder, which a first compile may find missing.
		_ = Directory.CreateDirectory(Path.GetDirectoryName(folder), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		return CompileDaemonSecurity.TryEnsurePrivateFolder(folder);
	}
#endif
}
