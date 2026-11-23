using System.Buffers.Binary;
#if WINDOWS
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
#endif

namespace Keysharp.Internals.Scripting;

/// <summary>
/// Compiled code kept for runs that compile the same input again, by a key that names everything the code was made from,
/// the build included: bounded memory over the per-user cache folder (D14), shared by the compile daemon and compiles in
/// a script's own process. An entry is checked whole and for its key, and anything wrong with it is a miss. Writing is
/// best effort: a failure costs the next run a compile, never this one.
/// <para>On Windows an entry follows D13. It is labelled with the integrity level of the process that wrote it when it is
/// created, is used only by a process at that level or below, and is read with its label through one handle, on the
/// local system volume and not through a link. It is published by a rename that overwrites nothing; only an entry
/// labelled below the writer or damaged is replaced, and otherwise the writer keeps what it made. What a process above
/// medium integrity creates is owned by its user. Other systems keep entries in memory only.</para>
/// </summary>
internal static class CompiledStore
{
	private const int Magic = 0x5343534b;
	private const int EntryVersion = 1;
	private const int KeyLength = 64;
	private const int HeaderLength = 12 + KeyLength;
	private const int HashLength = 32;
	private const int MaximumContent = 256 << 20;
	private const long MemoryBudget = 64L << 20;
	private static readonly Lock memoryLock = new();
	private static readonly LinkedList<(string Key, byte[] Content)> recent = new();
	private static long memoryUsed;

	/// <summary>The folder of the disk store. Tests point it elsewhere.</summary>
	internal static string Folder { get; set; } = Path.Combine(CacheFolder.Root, "compiled");

#if WINDOWS
	/// <summary>The integrity level entries are written and read at: the process's. Tests set another.</summary>
	internal static uint? Level { get; set; } = OwnLevel();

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
		var content = ReadEntry(key);
		if (content != null) Remember(key, content);
		return content;
	}

	/// <summary>Keeps <paramref name="content"/> under <paramref name="key"/>.</summary>
	internal static void Write(string key, byte[] content)
	{
		if (!IsKey(key) || content is not { Length: > 0 and <= MaximumContent }) return;
		Remember(key, content);
		try
		{
			WriteEntry(key, content);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
		{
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

#if WINDOWS
	private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
	private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
	private const uint CreateNew = 1, OpenExisting = 3;
	private const uint OpenReparsePoint = 0x00200000, SequentialScan = 0x08000000, BackupSemantics = 0x02000000;
	private const uint ReparsePointAttribute = 0x400, DirectoryAttribute = 0x10;
	private const uint MoveReplaceExisting = 1;

	private static byte[] ReadEntry(string key)
	{
		if (!IsTrustedFolder(Folder)) return null;
		using var file = Open(Path.Combine(Folder, key));
		return file == null ? null : ReadTrusted(file, key, Level);
	}

	// The content of an open entry, when its label is at the level or above and it is whole.
	private static byte[] ReadTrusted(SafeFileHandle file, string key, uint? level)
	{
		if (level == null || CompileDaemonSecurity.GetLabelLevel(file) is not { } label || label < level) return null;
		var length = RandomAccess.GetLength(file);
		if (length > HeaderLength + MaximumContent + HashLength) return null;
		var entry = new byte[length];
		return RandomAccess.Read(file, entry, 0) == length ? Decode(key, entry) : null;
	}

	// An existing file on the system volume that is no link, opened for reading, or null.
	private static SafeFileHandle Open(string path)
	{
		var file = new SafeFileHandle(WindowsAPI.CreateFile(path, GenericRead, ShareRead | ShareDelete, 0, OpenExisting,
			OpenReparsePoint | SequentialScan, 0), true);
		if (!file.IsInvalid && GetFileInformationByHandle(file, out var information)
			&& (information.Attributes & (ReparsePointAttribute | DirectoryAttribute)) == 0 && information.VolumeSerialNumber == SystemVolume)
			return file;
		file.Dispose();
		return null;
	}

	private static readonly uint? systemVolume = ReadSystemVolume();
	private static uint SystemVolume => systemVolume ?? 0;

	private static uint? ReadSystemVolume() =>
		GetVolumeInformationW(Path.GetPathRoot(Environment.SystemDirectory), 0, 0, out var serial, out _, out _, 0, 0) ? serial : null;

	// The folder and those above it up to the user's local application data are no links, on the system volume.
	private static bool IsTrustedFolder(string folder)
	{
		var top = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		if (systemVolume == null) return false;
		for (var current = new DirectoryInfo(folder); current != null; current = current.Parent)
		{
			if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
			if (string.Equals(Path.TrimEndingDirectorySeparator(current.FullName), Path.TrimEndingDirectorySeparator(top), StringComparison.OrdinalIgnoreCase))
				break;
		}
		using var probe = new SafeFileHandle(WindowsAPI.CreateFile(folder, GenericRead, ShareRead | ShareWrite | ShareDelete, 0, OpenExisting,
			OpenReparsePoint | BackupSemantics, 0), true);
		return !probe.IsInvalid && GetFileInformationByHandle(probe, out var information) && information.VolumeSerialNumber == SystemVolume;
	}

	private static unsafe void WriteEntry(string key, byte[] content)
	{
		if (Level is not { } level) return;
		string account;
		using (var identity = WindowsIdentity.GetCurrent())
			account = identity.User?.Value;
		if (account == null) return;
		CreateFolders(account);
		if (!IsTrustedFolder(Folder)) return;
		var path = Path.Combine(Folder, key);
		var temporary = Path.Combine(Folder, key + "." + Guid.NewGuid().ToString("N") + ".tmp");
		var descriptor = new RawSecurityDescriptor($"O:{account}S:(ML;;NW;;;S-1-16-{level})");
		var binary = new byte[descriptor.BinaryLength];
		descriptor.GetBinaryForm(binary, 0);
		fixed (byte* pointer = binary)
		{
			var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)pointer };
			using var file = new SafeFileHandle(WindowsAPI.CreateFile(temporary, GenericWrite, 0, (nint)(&attributes), CreateNew, OpenReparsePoint, 0), true);
			if (file.IsInvalid) return;
			try
			{
				RandomAccess.Write(file, Encode(key, content), 0);
			}
			catch
			{
				file.Dispose();
				_ = DeleteFileW(temporary);
				throw;
			}
		}
		if (MoveFileExW(temporary, path, 0))
			return;
		// An entry exists: it is replaced only when it is labelled below this writer or is damaged.
		var replace = false;
		using (var existing = Open(path))
			replace = existing != null && (CompileDaemonSecurity.GetLabelLevel(existing) is not { } label || label < level
				|| ReadTrusted(existing, key, label) == null);
		if (!replace || !MoveFileExW(temporary, path, MoveReplaceExisting))
			_ = DeleteFileW(temporary);
	}

	// Each missing folder is created owned by the user, whatever the process's default owner, as an elevated one's can be
	// a group such as Administrators.
	private static unsafe void CreateFolders(string account)
	{
		var missing = new Stack<string>();
		for (var folder = Folder; !string.IsNullOrEmpty(folder) && !Directory.Exists(folder); folder = Path.GetDirectoryName(folder))
			missing.Push(folder);
		var descriptor = new RawSecurityDescriptor($"O:{account}");
		var binary = new byte[descriptor.BinaryLength];
		descriptor.GetBinaryForm(binary, 0);
		fixed (byte* pointer = binary)
		{
			var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)pointer };
			while (missing.TryPop(out var folder))
				if (!CreateDirectoryW(folder, (nint)(&attributes)) && !Directory.Exists(folder))
					return;
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SecurityAttributes
	{
		internal int Length;
		internal nint Descriptor;
		internal int InheritHandle;
	}

	// FILETIME is two DWORDs, so the structure packs at 4.
	[StructLayout(LayoutKind.Sequential, Pack = 4)]
	private struct FileInformation
	{
		internal uint Attributes;
		internal long CreationTime, LastAccessTime, LastWriteTime;
		internal uint VolumeSerialNumber, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool GetVolumeInformationW(string root, nint name, int nameLength, out uint serial, out uint componentLength,
		out uint flags, nint fileSystem, int fileSystemLength);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool MoveFileExW(string existing, string replacement, uint flags);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool DeleteFileW(string path);

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CreateDirectoryW(string path, nint attributes);
#else
	private static byte[] ReadEntry(string key) => null;

	private static void WriteEntry(string key, byte[] content)
	{
	}
#endif
}
