using Microsoft.Win32.SafeHandles;
#if WINDOWS
using System.Security.AccessControl;
#endif

namespace Keysharp.Internals.Os;

/// <summary>
/// Native libraries that a single-file executable carries, which have to be files to load. A group of them, those that load
/// each other from their own folder, is kept below the store's folder in a folder named by a hash of the whole group, each
/// file under its own name; on Windows below a folder of the writer's integrity level, so that each level keeps its own and a
/// process never has to replace a file that a lower one holds. A file is labelled with its writer's
/// level when it is created, used only at that level or below, checked against the content it was written from through the
/// handle that is then kept open, so that nothing can write, rename or delete it while the process may load it, and replaced
/// only where it is labelled below the writer or damaged. On Windows the library a load returns must be that file. A group
/// counts toward the store's bound as one entry, last used when its folder was. Where the store has no folder to trust, as
/// above medium integrity when the local application data is not the user's own, nothing is loaded and the error says why.
/// </summary>
internal static partial class NativeLibraryStore
{
	internal static string Folder { get; set; } = CacheFolder.Root is { } root ? Path.Combine(root, "deployment") : null;
	internal static long Limit { get; set; } = 1L << 30;
	private static bool trimmed;
	private static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);
#if WINDOWS
	internal static uint? Level { get; set; } = CompileDaemonSecurity.IntegrityLevel;
#endif

	internal const string NativeFolder = "natives";
	private static readonly Lock nativeLock = new();
	private static readonly Dictionary<string, nint> loadedNatives = new(StringComparer.Ordinal);
	// The open files that keep the loaded libraries as they were checked, for the life of the process.
	private static readonly List<IDisposable> heldNatives = [];

	/// <summary>
	/// Loads <paramref name="name"/> of <paramref name="group"/>, the native libraries of one folder with their contents, and
	/// returns its handle. Throws <see cref="DllNotFoundException"/> naming why it cannot.
	/// </summary>
	internal static nint LoadNative(IReadOnlyList<(string Name, byte[] Content)> group, string name)
	{
		var files = group.Select(file => (file.Name, file.Content, Hash: SHA256.HashData(file.Content))).OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();
		var id = NativeGroupFolder(files.Select(file => (file.Name, file.Hash)));
		lock (nativeLock)
		{
			if (loadedNatives.TryGetValue(id + "/" + name, out var loaded))
				return loaded;
			if (Folder == null)
				throw NativeRefusal(name, "this process does not trust the per-user cache folder, as above medium integrity when the local application data folder is not inside the user's own profile");
			nint handle;
			try
			{
				handle = ProvideNatives(NativeGroupPath(id), files, name);
			}
			catch (DllNotFoundException)
			{
				// A trim in another process can delete the group between this process's checks, which a second try writes again.
				Thread.Sleep(100);
				handle = ProvideNatives(NativeGroupPath(id), files, name);
			}
			loadedNatives[id + "/" + name] = handle;
			if (!trimmed) { trimmed = true; Trim(); }
			return handle;
		}
	}

	/// <summary>The name of a group's folder: a hash of each file's name and content hash.</summary>
	internal static string NativeGroupFolder(IEnumerable<(string Name, byte[] Hash)> files)
	{
		var id = new StringBuilder();
		foreach (var (name, hash) in files.OrderBy(file => file.Name, StringComparer.Ordinal))
			_ = id.Append(name).Append('\0').Append(Convert.ToHexString(hash)).Append('\0');
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString())));
	}

	/// <summary>The folders from the store's folder down to the group <paramref name="id"/> of this process.</summary>
	internal static string[] NativeGroupPath(string id) =>
#if WINDOWS
		[NativeFolder, Level?.ToString(CultureInfo.InvariantCulture) ?? "unknown", id];
#else
		[NativeFolder, id];
#endif

	// The groups kept below the store's folder, of every level, with their size and last use, none through a link.
	private static List<(string[] Path, long Length, DateTime Used)> NativeGroups(DirectoryInfo store)
	{
		var groups = new List<(string[] Path, long Length, DateTime Used)>();
		var natives = new DirectoryInfo(Path.Combine(store.FullName, NativeFolder));
		if (!natives.Exists || IsLink(natives))
			return groups;
		void Add(DirectoryInfo group, string[] path) =>
			groups.Add((path, group.EnumerateFiles().Where(file => !IsLink(file)).Sum(file => file.Length), LastUse(group)));
		foreach (var child in natives.EnumerateDirectories().Where(child => !IsLink(child)))
		{
#if WINDOWS
			foreach (var group in child.EnumerateDirectories().Where(group => !IsLink(group)))
				Add(group, [NativeFolder, child.Name, group.Name]);
#else
			Add(child, [NativeFolder, child.Name]);
#endif
		}
		return groups;
	}

	private static bool IsLink(FileSystemInfo item) => (item.Attributes & FileAttributes.ReparsePoint) != 0;

	// Read through the handle, which stays open and keeps its position for whoever reads it next.
	private static byte[] ContentHash(Microsoft.Win32.SafeHandles.SafeFileHandle file)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		var buffer = new byte[81920];
		long offset = 0;
		for (int read; (read = RandomAccess.Read(file, buffer, offset)) > 0; offset += read)
			hash.AppendData(buffer, 0, read);
		return hash.GetHashAndReset();
	}

	private static DllNotFoundException NativeRefusal(string name, string reason) =>
		new($"The native library {name}, which this program carries, was not loaded: {reason}.");

#if WINDOWS
	private static nint ProvideNatives(string[] groupPath, (string Name, byte[] Content, byte[] Hash)[] files, string name)
	{
		var path = Path.Combine([Folder, .. groupPath, name]);
		if (Level is not { } level)
			throw NativeRefusal(name, "this process's integrity level cannot be read");
		string account;
		using (var identity = WindowsIdentity.GetCurrent())
			account = identity.User?.Value;
		var folders = new List<SafeFileHandle>();
		try
		{
			var current = account == null ? null : OpenFolder(create: true, account);
			for (var index = 0; index < groupPath.Length && current != null; index++)
			{
				folders.Add(current);
				// The level's folder and the group's are labelled as their files are, so that no lower process can add a file
				// that a library's own imports would be found as.
				current = OpenSubfolder(current, groupPath[index], account, index == 0 ? null : level);
			}
			if (current == null)
				throw NativeRefusal(name, $"its folder below {Folder} cannot be opened or created, or is labelled below this process");
			using var group = current;
			SafeFileHandle wanted = null;
			foreach (var file in files)
			{
				var held = OpenNative(group, file.Name, file.Hash, level);
				if (held == null)
				{
					WriteNative(group, file.Name, file.Content, file.Hash, level, account);
					held = OpenNative(group, file.Name, file.Hash, level);
				}
				if (held == null)
					throw NativeRefusal(name, $"{Path.Combine(Path.GetDirectoryName(path), file.Name)} cannot be written, or is labelled below this process or damaged and cannot be replaced");
				heldNatives.Add(held);
				if (file.Name == name)
					wanted = held;
			}
			// A library's own imports are taken from its folder, which only this level writes, and from System32, never from the
			// working folder or the path.
			nint handle;
			try
			{
				handle = Keysharp.Internals.Os.DeploymentPaths.LoadNativeFile(path);
			}
			catch (DllNotFoundException error)
			{
				throw NativeRefusal(name, error.Message.TrimEnd('.'));
			}
			// The file the loader mapped is the one checked and held: a library loaded from anywhere else is not used.
			if (!SameFile(handle, wanted))
			{
				NativeLibrary.Free(handle);
				throw NativeRefusal(name, $"the library loaded from {path} is not the file that was checked");
			}
			// The group's last use, as a hit refreshes an entry's; a process below its label cannot change it, which costs nothing.
			if (GetFileInformationByHandle(group, out var information)
					&& (ulong)DateTime.UtcNow.ToFileTimeUtc() - (ulong)information.LastWriteTime > (ulong)RefreshInterval.Ticks)
				Refresh(folders[^1], groupPath[^1], directory: true);
			return handle;
		}
		finally
		{
			foreach (var folder in folders)
				folder.Dispose();
		}
	}

	// A folder opened or created below parent; with a level, created with that label and refused when labelled below it.
	private static SafeFileHandle OpenSubfolder(SafeFileHandle parent, string name, string account, uint? level = null)
	{
		var folder = OpenIn(parent, name, ListDirectory | Traverse | ReadAttributes | ReadControl | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpenIf,
			level is { } label ? $"O:{account}S:(ML;;NW;;;S-1-16-{label})" : $"O:{account}", folder: true);
		if (folder != null && (!IsFolder(folder) || level != null && (CompileDaemonSecurity.GetLabelLevel(folder) is not { } found || found < level)))
		{
			folder.Dispose();
			return null;
		}
		return folder;
	}

	// The file, open so that no other open can write, rename or delete it, when it is plain, labelled at the level or above
	// and holds exactly the content hashed, or null.
	private static SafeFileHandle OpenNative(SafeFileHandle folder, string name, byte[] hash, uint level)
	{
		var file = OpenIn(folder, name, GenericRead | Synchronize, ShareRead, FileOpen, null);
		if (file == null)
			return null;
		if (IsPlainFile(file, out _) && CompileDaemonSecurity.GetLabelLevel(file) is { } label && label >= level && MatchesHash(file, hash))
			return file;
		file.Dispose();
		return null;
	}

	private static bool MatchesHash(SafeFileHandle file, byte[] hash) => ContentHash(file).AsSpan().SequenceEqual(hash);

	// Published by a rename that overwrites nothing; an existing file is replaced only when it is labelled below the writer or
	// does not hold the content, as an entry is.
	private static void WriteNative(SafeFileHandle folder, string name, byte[] content, byte[] hash, uint level, string account)
	{
		using var file = OpenIn(folder, name + "." + Guid.NewGuid().ToString("N") + ".tmp", GenericWrite | Delete | Synchronize, 0, FileCreate,
			$"O:{account}S:(ML;;NW;;;S-1-16-{level})");
		if (file == null)
			return;
		try
		{
			RandomAccess.Write(file, content, 0);
			if (Rename(file, folder, name, replace: false))
				return;
			bool replaces;
			using (var existing = OpenIn(folder, name, GenericRead | Synchronize, ShareRead | ShareDelete, FileOpen, null))
				replaces = existing != null && IsPlainFile(existing, out _)
					&& (CompileDaemonSecurity.GetLabelLevel(existing) is not { } label || label < level || !MatchesHash(existing, hash));
			if (replaces && Rename(file, folder, name, replace: true))
				return;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
		_ = Dispose(file);
	}

	/// <summary>
	/// Deletes a group whose files no process holds, each folder and file opened from the one above without following a link.
	/// A group a process holds, or one labelled above this process, is left whole and stays counted.
	/// </summary>
	private static bool DeleteNativeGroup(SafeFileHandle store, string[] groupPath)
	{
		var folders = new List<SafeFileHandle>();
		var files = new List<SafeFileHandle>();
		try
		{
			var current = store;
			foreach (var segment in groupPath[..^1])
			{
				current = OpenIn(current, segment, ListDirectory | Traverse | ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null, folder: true);
				if (current == null)
					return false;
				folders.Add(current);
				if (!IsFolder(current))
					return false;
			}
			var group = OpenIn(current, groupPath[^1], ListDirectory | Traverse | ReadAttributes | Delete | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null, folder: true);
			if (group == null)
				return false;
			folders.Add(group);
			if (!IsFolder(group))
				return false;
			// Every file is opened for deletion before any is deleted: a held file refuses, which keeps the group whole.
			foreach (var name in Directory.EnumerateFiles(Path.Combine([Folder, .. groupPath])).Select(Path.GetFileName))
			{
				var file = OpenIn(group, name, Delete | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null);
				if (file == null)
					return false;
				files.Add(file);
			}
			foreach (var file in files)
				if (!Dispose(file))
					return false;
			foreach (var file in files)
				file.Dispose();
			files.Clear();
			return Dispose(group);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
		finally
		{
			foreach (var file in files)
				file.Dispose();
			for (var i = folders.Count - 1; i >= 0; i--)
				folders[i].Dispose();
		}
	}

	// Whether the module is mapped from the file the handle is open on, by volume and file index.
	private static bool SameFile(nint module, SafeFileHandle file)
	{
		var buffer = new char[32768];
		var length = GetModuleFileNameW(module, buffer, buffer.Length);
		if (length <= 0 || length >= buffer.Length || file == null)
			return false;
		using var mapped = new SafeFileHandle(WindowsAPI.CreateFile(new string(buffer, 0, length), ReadAttributes, ShareRead | ShareWrite | ShareDelete, 0,
			OpenExisting, BackupSemantics, 0), true);
		return !mapped.IsInvalid && GetFileInformationByHandle(mapped, out var loaded) && GetFileInformationByHandle(file, out var held)
			&& loaded.VolumeSerialNumber == held.VolumeSerialNumber && loaded.IndexHigh == held.IndexHigh && loaded.IndexLow == held.IndexLow;
	}

	[LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
	private static partial int GetModuleFileNameW(nint module, [Out] char[] fileName, int size);
#else
	// The folders are this user's own and closed to others, so a file that matches its content when checked is
	// what is loaded, short of this user's own processes.
	private static nint ProvideNatives(string[] groupPath, (string Name, byte[] Content, byte[] Hash)[] files, string name)
	{
		var group = Path.Combine([Folder, .. groupPath]);
		if (!IsOwnFolder(create: true))
			throw NativeRefusal(name, $"{Folder} is not this user's own folder, closed to others");
		for (var depth = 1; depth <= groupPath.Length; depth++)
			if (!CompileDaemonSecurity.TryEnsurePrivateFolder(Path.Combine([Folder, .. groupPath[..depth]])))
				throw NativeRefusal(name, $"{group} is not this user's own folder, closed to others");
		foreach (var file in files)
		{
			var target = Path.Combine(group, file.Name);
			if (Matches(target, file.Hash))
				continue;
			var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllBytes(temporary, file.Content);
				File.Move(temporary, target, overwrite: true);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
			finally
			{
				try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
			}
			if (!Matches(target, file.Hash))
				throw NativeRefusal(name, $"{target} cannot be written");
		}
		var handle = Keysharp.Internals.Os.DeploymentPaths.LoadNativeFile(Path.Combine(group, name));
		try
		{
			if (DateTime.UtcNow - LastUse(new DirectoryInfo(group)) > RefreshInterval)
				Directory.SetLastWriteTimeUtc(group, DateTime.UtcNow);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
		return handle;
	}

	private static bool Matches(string path, byte[] hash)
	{
		using var file = CompileDaemonSecurity.OpenRecord(path);
		return file != null && ContentHash(file).AsSpan().SequenceEqual(hash);
	}

	// A loaded library keeps its mapping when its file is deleted, so nothing here holds a group.
	private static bool DeleteNativeGroup(object store, string[] groupPath)
	{
		try
		{
			var group = new DirectoryInfo(Path.Combine([Folder, .. groupPath]));
			if (!group.Exists || IsLink(group))
				return false;
			foreach (var file in group.EnumerateFiles())
				file.Delete();
			group.Delete();
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}
#endif
	private static DateTime LastUse(FileSystemInfo item) => item.LastWriteTimeUtc;

	internal static void Trim()
	{
		if (Folder == null || !Directory.Exists(Folder)) return;
		try
		{
			var groups = NativeGroups(new DirectoryInfo(Folder));
			var total = groups.Sum(group => group.Length);
			if (total <= Limit) return;
#if WINDOWS
			using var store = OpenFolder(create: false);
			if (store == null) return;
#else
			if (!IsOwnFolder(create: false)) return;
			object store = null;
#endif
			foreach (var group in groups.OrderBy(group => group.Used))
			{
				if (total <= Limit) break;
				if (DeleteNativeGroup(store, group.Path)) total -= group.Length;
			}
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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

	private static unsafe void Refresh(SafeFileHandle folder, string key, bool directory = false)
	{
		using var file = OpenIn(folder, key, WriteAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null, folder: directory);
		if (file == null) return;
		var basic = new FileBasicInfo { LastWriteTime = DateTime.UtcNow.ToFileTimeUtc() };
		_ = SetFileInformationByHandle(file, BasicInformation, &basic, sizeof(FileBasicInfo));
	}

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
	private static bool IsOwnFolder(bool create)
	{
		if (!create) return CompileDaemonSecurity.IsPrivateFolder(Folder);
		_ = Directory.CreateDirectory(Path.GetDirectoryName(Folder), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		return CompileDaemonSecurity.TryEnsurePrivateFolder(Folder);
	}
#endif
}
