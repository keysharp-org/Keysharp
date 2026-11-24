using System.Buffers.Binary;
#if WINDOWS
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
#endif

namespace Keysharp.Internals.Scripting;

/// <summary>
/// Compiled code kept for runs that compile the same input again, by a key that names everything the code was made from,
/// the build included: compiled units and the merged images made of them (D10, D18), with the launch records that name them
/// (<see cref="LaunchRecord"/>), in bounded memory over the per-user cache folder (D14), shared by the compile daemon and
/// compiles in a script's own process. An entry is checked whole and for its key, and anything wrong with it is a miss.
/// Writing is best effort: a failure costs the next run a compile, never this one. The folder is bounded at
/// <see cref="Limit"/>, least recently used first.
/// <para>On Windows an entry follows D13. It is labelled with the integrity level of the process that wrote it when it is
/// created, is used only by a process at that level or below, and is read with its label through one handle, on the
/// local system volume. Every folder from the user's local application data down, and every entry, is opened from the
/// handle of the one above it without following a link, and the entry is created, published and deleted through those
/// handles, so nothing can redirect it between a check and its use. It is published by a rename that overwrites
/// nothing; only an entry labelled below the writer or damaged is replaced, and otherwise the writer keeps what it made.
/// What a process above medium integrity creates is owned by its user. On Linux and macOS the folder is used only where it
/// is this user's, closed to others and where no other user can replace it.</para>
/// </summary>
internal static partial class CompiledStore
{
	private const int Magic = 0x5343534b;
	private const int EntryVersion = 1;
	private const int KeyLength = 64;
	private const int HeaderLength = 12 + KeyLength;
	private const int HashLength = 32;
	private const int MaximumContent = 256 << 20;
	private const long MemoryBudget = 64L << 20;
	// A hit refreshes an entry's last use at most this often, and an in-process compile trims at most this often.
	private static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);
	private const string TrimMark = "trimmed";
	private static readonly Lock memoryLock = new();
	private static readonly LinkedList<(string Key, byte[] Content)> recent = new();
	private static long memoryUsed;

	/// <summary>The folder of the disk store, or null where there is none to trust, which keeps entries in memory only. Tests
	/// point it elsewhere.</summary>
	internal static string Folder { get; set; } = CacheFolder.Root is { } root ? Path.Combine(root, "compiled") : null;
	// When this process last checked whether the folder is due a trim, which it then does at most daily even where it
	// cannot write the mark that tells other processes.
	private static DateTime lastTrimCheck = DateTime.MinValue;

	/// <summary>The most the disk store holds, 1 GiB (D16). Tests set less.</summary>
	internal static long Limit { get; set; } = 1L << 30;

#if WINDOWS
	/// <summary>The integrity level entries are written and read at: the process's. Tests set another.</summary>
	internal static uint? Level { get; set; } = OwnLevel();

	/// <summary>Runs between opening the folder and creating an entry in it, for a test to change what the path names.</summary>
	internal static Action BeforeCreate { get; set; }

	private static uint? OwnLevel()
	{
		using var identity = WindowsIdentity.GetCurrent();
		return CompileDaemonSecurity.GetIntegrityLevel(identity.AccessToken);
	}
#endif

	/// <summary>The content kept under <paramref name="key"/>, a 64-digit hexadecimal hash, or null.</summary>
	internal static byte[] Read(string key)
	{
		if (!IsKey(key)) return null;
		lock (memoryLock)
			for (var node = recent.First; node != null; node = node.Next)
				if (node.Value.Key == key)
				{
					recent.Remove(node);
					recent.AddFirst(node);
					return node.Value.Content;
				}
		byte[] content = null;
		try
		{
			content = Folder == null ? null : ReadEntry(key);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentOutOfRangeException)
		{
		}
		if (content != null) Remember(key, content);
		return content;
	}

	/// <summary>Keeps <paramref name="content"/> under <paramref name="key"/>, on disk too unless <paramref name="persist"/> is
	/// false, as for code compiled from source without a file. A key names its content, so an entry is kept as it is unless
	/// <paramref name="replace"/>, as a launch record's key names a script, whose content changes: such an entry is replaced
	/// unless it is labelled above the writer.</summary>
	internal static void Write(string key, byte[] content, bool persist = true, bool replace = false)
	{
		if (!IsKey(key) || content is not { Length: > 0 and <= MaximumContent }) return;
		// Only a launch reads a record, from the disk: a writer keeps none in memory, and forgets one it read before.
		if (replace) Forget(key);
		else Remember(key, content);
		if (!persist || Folder == null) return;
		try
		{
			WriteEntry(key, content, replace);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
		{
		}
	}

	/// <summary>The version of a unit's entry, which starts with the unit's image, as <see cref="ReadUnitImage"/> reads it.</summary>
	internal const int UnitEntryVersion = 2;

	/// <summary>The image of the unit whose entry is kept under <paramref name="key"/>, or null.</summary>
	internal static byte[] ReadUnitImage(string key)
	{
		if (Read(key) is not { Length: >= 8 } content || BinaryPrimitives.ReadInt32LittleEndian(content) != UnitEntryVersion) return null;
		var length = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(4));
		return length > 0 && length <= content.Length - 8 ? content.AsSpan(8, length).ToArray() : null;
	}

	/// <summary>Refreshes the last use of the entries under <paramref name="keys"/> that a launch depends on without reading
	/// them, so they age with the entries it reads.</summary>
	internal static void Touch(IEnumerable<string> keys)
	{
		if (Folder == null) return;
		try
		{
			using var folder = OpenFolder(create: false);
			if (folder == null) return;
			foreach (var key in keys)
				if (IsKey(key)) TouchIn(folder, key);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentOutOfRangeException)
		{
		}
	}

	private static void Forget(string key)
	{
		lock (memoryLock)
			for (var node = recent.First; node != null; node = node.Next)
				if (node.Value.Key == key)
				{
					memoryUsed -= node.Value.Content.Length;
					recent.Remove(node);
					return;
				}
	}

	private static void Remember(string key, byte[] content)
	{
		if (content.Length > MemoryBudget) return;
		lock (memoryLock)
		{
			for (var node = recent.First; node != null; node = node.Next)
				if (node.Value.Key == key) return;
			recent.AddFirst((key, content));
			memoryUsed += content.Length;
			while (memoryUsed > MemoryBudget && recent.Last is { } oldest)
			{
				memoryUsed -= oldest.Value.Content.Length;
				recent.RemoveLast();
			}
		}
	}

	/// <summary>Forgets what memory holds, as a new process would.</summary>
	internal static void ClearMemory()
	{
		lock (memoryLock)
		{
			recent.Clear();
			memoryUsed = 0;
		}
	}

	private static bool IsKey(string key)
	{
		if (key?.Length != KeyLength) return false;
		foreach (var c in key)
			if (!char.IsAsciiHexDigit(c)) return false;
		return true;
	}

	/// <summary>An entry: a header naming its key and content length, the content and its SHA-256.</summary>
	internal static byte[] Encode(string key, byte[] content)
	{
		var entry = new byte[HeaderLength + content.Length + HashLength];
		BinaryPrimitives.WriteInt32LittleEndian(entry, Magic);
		BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(4), EntryVersion);
		BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(8), content.Length);
		Encoding.ASCII.GetBytes(key, entry.AsSpan(12));
		content.CopyTo(entry, HeaderLength);
		SHA256.HashData(content, entry.AsSpan(HeaderLength + content.Length));
		return entry;
	}

	/// <summary>The content of an entry when it is whole and kept under <paramref name="key"/>, or null.</summary>
	internal static byte[] Decode(string key, ReadOnlySpan<byte> entry)
	{
		if (entry.Length < HeaderLength + HashLength || BinaryPrimitives.ReadInt32LittleEndian(entry) != Magic
			|| BinaryPrimitives.ReadInt32LittleEndian(entry[4..]) != EntryVersion)
			return null;
		var length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
		if (length < 0 || entry.Length != HeaderLength + length + HashLength
			|| !entry.Slice(12, KeyLength).SequenceEqual(Encoding.ASCII.GetBytes(key)))
			return null;
		var content = entry.Slice(HeaderLength, length);
		Span<byte> hash = stackalloc byte[HashLength];
		SHA256.HashData(content, hash);
		return hash.SequenceEqual(entry[(HeaderLength + length)..]) ? content.ToArray() : null;
	}

	// The content of the entry open on file when it is whole and kept under key, read into its own array, which no copy follows.
	private static byte[] ReadWhole(Microsoft.Win32.SafeHandles.SafeFileHandle file, string key)
	{
		var length = RandomAccess.GetLength(file);
		if (length < HeaderLength + HashLength || length > HeaderLength + MaximumContent + HashLength) return null;
		Span<byte> header = stackalloc byte[HeaderLength];
		if (RandomAccess.Read(file, header, 0) != HeaderLength || BinaryPrimitives.ReadInt32LittleEndian(header) != Magic
			|| BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != EntryVersion || !header[12..].SequenceEqual(Encoding.ASCII.GetBytes(key)))
			return null;
		var size = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
		if (size < 0 || length != HeaderLength + (long)size + HashLength) return null;
		var content = new byte[size];
		Span<byte> hash = stackalloc byte[HashLength], kept = stackalloc byte[HashLength];
		if (RandomAccess.Read(file, content, HeaderLength) != size || RandomAccess.Read(file, kept, HeaderLength + size) != HashLength) return null;
		SHA256.HashData(content, hash);
		return hash.SequenceEqual(kept) ? content : null;
	}

	/// <summary>Trims the disk store once a day at most, which a compile in a script's own process does after keeping code.</summary>
	internal static void TrimIfDue()
	{
		if (Folder == null || DateTime.UtcNow - lastTrimCheck < RefreshInterval) return;
		lastTrimCheck = DateTime.UtcNow;
		try
		{
			var mark = new FileInfo(Path.Combine(Folder, TrimMark));
			if (mark.Exists && DateTime.UtcNow - LastUse(mark) < RefreshInterval) return;
			Trim();
			MarkTrimmed();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
		{
		}
	}

	// A file's last use, its write time. A time out of range is damage, which makes the file the least recently used.
	private static DateTime LastUse(FileSystemInfo file)
	{
		try
		{
			return file.LastWriteTimeUtc;
		}
		catch (ArgumentOutOfRangeException)
		{
			return DateTime.MinValue;
		}
	}

	/// <summary>
	/// Deletes the least recently used entries until the disk store is within <see cref="Limit"/>, and temporary files a
	/// writer left an hour or more ago. It deletes only files of the store's own folder and no link or what one names. An
	/// entry it cannot delete, such as one labelled above this process, stays and counts.
	/// </summary>
	internal static void Trim()
	{
		if (Folder == null) return;
		try
		{
			TrimFolder();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
		{
		}
	}

	private static void TrimFolder()
	{
		var entries = new List<(string Name, long Length, DateTime Used)>();
		var stale = new List<string>();
		var info = new DirectoryInfo(Folder);
		if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
		foreach (var file in info.EnumerateFiles())
		{
			if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
			if (IsKey(file.Name)) entries.Add((file.Name, file.Length, LastUse(file)));
			else if (file.Name.EndsWith(".tmp", StringComparison.Ordinal) && DateTime.UtcNow - LastUse(file) > TimeSpan.FromHours(1)) stale.Add(file.Name);
		}
		// A group of native libraries counts as one entry, last used when its folder was (CompiledStore.Natives.cs).
		var groups = NativeGroups(info);
		var total = entries.Sum(entry => entry.Length) + groups.Sum(group => group.Length);
		if (total <= Limit && stale.Count == 0) return;
		using var folder = OpenFolder(create: false);
		if (folder == null) return;
		foreach (var name in stale) _ = DeleteIn(folder, name);
		foreach (var (name, path, length, _) in entries.Select(entry => (entry.Name, (string[])null, entry.Length, entry.Used))
			.Concat(groups.Select(group => ((string)null, group.Path, group.Length, group.Used))).OrderBy(item => item.Item4))
		{
			if (total <= Limit) break;
			if (path == null ? DeleteIn(folder, name) : DeleteNativeGroup(folder, path)) total -= length;
		}
	}

#if WINDOWS
	private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x10000, Synchronize = 0x100000, ReadControl = 0x20000;
	private const uint ListDirectory = 1, Traverse = 0x20, ReadAttributes = 0x80, WriteAttributes = 0x100;
	private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
	private const uint OpenExisting = 3;
	private const uint FileOpen = 1, FileCreate = 2, FileOpenIf = 3;
	private const uint DirectoryFile = 1, SynchronousIo = 0x20, NonDirectoryFile = 0x40, OpenReparsePointOption = 0x200000;
	private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
	private const uint ReparsePointAttribute = 0x400, DirectoryAttribute = 0x10;
	private const uint CaseInsensitive = 0x40;
	private const int RenameInformation = 10, DispositionInformation = 4, BasicInformation = 0;

	private static byte[] ReadEntry(string key)
	{
		using var folder = OpenFolder(create: false);
		if (folder == null) return null;
		using var file = OpenIn(folder, key, GenericRead | Synchronize, ShareRead | ShareDelete, FileOpen, null);
		if (file == null || !IsPlainFile(file, out var written)) return null;
		var content = ReadTrusted(file, key, Level);
		// The raw times compare, as a time out of DateTime's range is damage, not an error.
		if (content != null && (ulong)DateTime.UtcNow.ToFileTimeUtc() - (ulong)written > (ulong)RefreshInterval.Ticks)
			Refresh(folder, key);
		return content;
	}

	// The content of an open entry, when its label is at the level or above and it is whole.
	private static byte[] ReadTrusted(SafeFileHandle file, string key, uint? level)
	{
		if (level == null || CompileDaemonSecurity.GetLabelLevel(file) is not { } label || label < level) return null;
		return ReadWhole(file, key);
	}

	// The last use is the entry's write time. A process below the entry's label cannot change it, which costs nothing.
	private static unsafe void Refresh(SafeFileHandle folder, string key, bool directory = false)
	{
		using var file = OpenIn(folder, key, WriteAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null, folder: directory);
		if (file == null) return;
		var basic = new FileBasicInfo { LastWriteTime = DateTime.UtcNow.ToFileTimeUtc() };
		_ = SetFileInformationByHandle(file, BasicInformation, &basic, sizeof(FileBasicInfo));
	}

	private static void TouchIn(SafeFileHandle folder, string key)
	{
		bool due;
		using (var file = OpenIn(folder, key, ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null))
			due = file != null && IsPlainFile(file, out var written) && (ulong)DateTime.UtcNow.ToFileTimeUtc() - (ulong)written > (ulong)RefreshInterval.Ticks;
		if (due) Refresh(folder, key);
	}

	private static unsafe void WriteEntry(string key, byte[] content, bool replace)
	{
		if (Level is not { } level) return;
		string account;
		using (var identity = WindowsIdentity.GetCurrent())
			account = identity.User?.Value;
		if (account == null) return;
		using var folder = OpenFolder(create: true, account);
		if (folder == null) return;
		BeforeCreate?.Invoke();
		var temporary = key + "." + Guid.NewGuid().ToString("N") + ".tmp";
		using var file = OpenIn(folder, temporary, GenericWrite | Delete | Synchronize, 0, FileCreate, $"O:{account}S:(ML;;NW;;;S-1-16-{level})");
		if (file == null) return;
		try
		{
			RandomAccess.Write(file, Encode(key, content), 0);
			if (Rename(file, folder, key, replace: false)) return;
			// An entry exists: it is replaced only when it is labelled below this writer or is damaged, or at the writer's level
			// when it may be replaced.
			bool replaces;
			using (var existing = OpenIn(folder, key, GenericRead | Synchronize, ShareRead | ShareDelete, FileOpen, null))
				replaces = existing != null && IsPlainFile(existing, out _) && (CompileDaemonSecurity.GetLabelLevel(existing) is not { } label || label < level
					|| replace && label == level || ReadTrusted(existing, key, label) == null);
			if (replaces && Rename(file, folder, key, replace: true)) return;
		}
		catch
		{
			_ = Dispose(file);
			throw;
		}
		_ = Dispose(file);
	}

	// The mark's write time is when the store was last trimmed. It is written through the folder's handle, as an entry is.
	private static void MarkTrimmed()
	{
		using var folder = OpenFolder(create: false);
		if (folder == null) return;
		using (var mark = OpenIn(folder, TrimMark, GenericWrite | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpenIf, null)) { }
		Refresh(folder, TrimMark);
	}

	private static bool DeleteIn(SafeFileHandle folder, string name)
	{
		using var file = OpenIn(folder, name, Delete | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null);
		return file != null && Dispose(file);
	}

	// Marks an open file for deletion when its handle closes.
	private static unsafe bool Dispose(SafeFileHandle file)
	{
		byte delete = 1;
		return SetFileInformationByHandle(file, DispositionInformation, &delete, 1);
	}

	/// <summary>
	/// The store's folder, opened from the anchor down, each level from the handle of the one above it and none through a
	/// link, on the system volume, or null. With <paramref name="create"/> a missing level is created, owned by
	/// <paramref name="account"/>, whatever the process's default owner, as an elevated one's can be a group.
	/// </summary>
	private static SafeFileHandle OpenFolder(bool create, string account = null)
	{
		if (systemVolume == null) return null;
		var folder = Path.GetFullPath(Folder);
		// Trust starts at the user's profile folder as the machine names it (design 3.5), and every level below it is opened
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

	private static bool IsFolder(SafeFileHandle handle) => GetFileInformationByHandle(handle, out var information)
		&& (information.Attributes & (ReparsePointAttribute | DirectoryAttribute)) == DirectoryAttribute && information.VolumeSerialNumber == systemVolume;

	private static bool IsPlainFile(SafeFileHandle handle, out long written)
	{
		var found = GetFileInformationByHandle(handle, out var information);
		written = information.LastWriteTime;
		return found && (information.Attributes & (ReparsePointAttribute | DirectoryAttribute)) == 0 && information.VolumeSerialNumber == systemVolume;
	}

	/// <summary>Opens or creates <paramref name="name"/> in the folder <paramref name="parent"/> is open on, never through a
	/// link, with the security descriptor <paramref name="security"/> if it creates it, or returns null.</summary>
	private static unsafe SafeFileHandle OpenIn(SafeFileHandle parent, string name, uint access, uint share, uint disposition, string security, bool folder = false)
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
	private static unsafe bool Rename(SafeFileHandle file, SafeFileHandle folder, string name, bool replace)
	{
		// FILE_RENAME_INFO: a flag padded to a pointer, the folder's handle, the name's length in bytes and the name. Its size
		// counts the structure with its padding, as the call checks it, and then the name.
		var size = 2 * sizeof(nint) + 8 + name.Length * 2;
		var buffer = stackalloc byte[size + 8];
		new Span<byte>(buffer, size + 8).Clear();
		*(int*)buffer = replace ? 1 : 0;
		var added = false;
		try
		{
			folder.DangerousAddRef(ref added);
			*(nint*)(buffer + sizeof(nint)) = folder.DangerousGetHandle();
			*(int*)(buffer + 2 * sizeof(nint)) = name.Length * 2;
			name.AsSpan().CopyTo(new Span<char>(buffer + 2 * sizeof(nint) + 4, name.Length));
			// The kernel's own call, as kernel32's takes no folder handle for the name.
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
	private struct FileInformation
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
	private static partial bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

	[LibraryImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, void* information, int size);

	[LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool GetVolumeInformationW(string root, nint name, int nameLength, out uint serial, out uint componentLength,
		out uint flags, nint fileSystem, int fileSystemLength);
#else
	// This user's own folder, closed to others, which no other user can replace; created so where it is missing.
	private static bool IsOwnFolder(bool create)
	{
		if (!create) return CompileDaemonSecurity.IsPrivateFolder(Folder);
		// The folder above is the cache folder, which a first compile may find missing.
		_ = Directory.CreateDirectory(Path.GetDirectoryName(Folder), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		return CompileDaemonSecurity.TryEnsurePrivateFolder(Folder);
	}

	private static byte[] ReadEntry(string key)
	{
		var path = Path.Combine(Folder, key);
		// This user's regular file in this user's private folder, opened without following a link.
		using var file = CompileDaemonSecurity.OpenRecord(path);
		if (file == null) return null;
		var content = ReadWhole(file, key);
		if (content != null && DateTime.UtcNow - LastUse(new FileInfo(path)) > RefreshInterval)
			try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		return content;
	}

	private static void TouchIn(PrivateFolder folder, string key)
	{
		var file = new FileInfo(Path.Combine(Folder, key));
		if (file.Exists && file.LinkTarget == null && DateTime.UtcNow - LastUse(file) > RefreshInterval)
			File.SetLastWriteTimeUtc(file.FullName, DateTime.UtcNow);
	}

	private static void WriteEntry(string key, byte[] content, bool replace)
	{
		if (!IsOwnFolder(create: true)) return;
		var path = Path.Combine(Folder, key);
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		File.WriteAllBytes(temporary, Encode(key, content));
		try
		{
			if (!File.Exists(path))
			{
				File.Move(temporary, path, overwrite: false);
				return;
			}
			// An entry exists: it is replaced only when it is damaged, or when it may be replaced.
			var existing = new FileInfo(path);
			if (existing.LinkTarget == null && (replace || Decode(key, File.ReadAllBytes(path)) == null))
				File.Move(temporary, path, overwrite: true);
		}
		catch (IOException)
		{
		}
		finally
		{
			File.Delete(temporary);
		}
	}

	private static void MarkTrimmed()
	{
		if (IsOwnFolder(create: false)) File.WriteAllBytes(Path.Combine(Folder, TrimMark), []);
	}

	private static PrivateFolder OpenFolder(bool create) => IsOwnFolder(create) ? new PrivateFolder() : null;

	private static bool DeleteIn(PrivateFolder folder, string name)
	{
		var path = Path.Combine(Folder, name);
		if (new FileInfo(path).LinkTarget != null) return false;
		File.Delete(path);
		return true;
	}

	// A private folder is this user's alone, so a path names what was checked and no handle is held.
	private sealed class PrivateFolder : IDisposable
	{
		public void Dispose()
		{
		}
	}
#endif
}
