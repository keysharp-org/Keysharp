using System.Buffers.Binary;
#if WINDOWS
using Microsoft.Win32.SafeHandles;
#endif
using static Keysharp.Internals.Os.StoreFiles;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// Compiled code kept for runs that compile the same input again, by a key that names everything the code was made from,
/// the build included: compiled units and the merged images made of them, with the launch records that name them
/// (<see cref="LaunchRecord"/>), in the per-user cache folder, shared by the compile daemon and compiles in a script's own
/// process, and in the daemon's bounded memory. An entry is checked whole and for its key, and anything wrong with it is a miss.
/// Writing is best effort: a failure costs the next run a compile, never this one. The folder is bounded at
/// <see cref="Limit"/>, least recently used first, and an entry unused for <see cref="MaximumAge"/> is removed whatever the
/// folder's size, as every key holds the build and an update leaves all earlier entries unused.
/// <para>On Windows an entry is labelled with the integrity level of the process that wrote it when it is
/// created, is used only by a process at that level or below, and is read with its label through one handle, on the
/// local system volume. Every folder from the user's local application data down, and every entry, is opened from the
/// handle of the one above it without following a link, and the entry is created, published and deleted through those
/// handles, so nothing can redirect it between a check and its use. It is published by a rename that overwrites
/// nothing; only an entry labelled below the writer or damaged is replaced, and otherwise the writer keeps what it made.
/// What a process above medium integrity creates is owned by its user. On Linux and macOS the folder is used only where it
/// is this user's, closed to others and where no other user can replace it.</para>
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
	private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(7);
	private const string TrimMark = "trimmed";
	private static readonly Lock memoryLock = new();
	// Used is when the entry's last use on disk was last renewed or seen to be recent, which a hit from memory renews again
	// once it is a refresh interval old, so an entry a daemon serves from memory for days does not age out on disk.
	private static readonly LinkedList<(string Key, byte[] Content, DateTime Used)> recent = new();
	private static long memoryUsed;

	/// <summary>The folder of the disk store, or null where there is none to trust, which keeps entries in memory only. Tests
	/// point it elsewhere.</summary>
	internal static string Folder
	{
		get => folder;
		set
		{
			folder = value;
			lastTrimCheck = DateTime.MinValue;
		}
	}

	private static string folder = CacheFolder.Root is { } root ? Path.Combine(root, "compiled") : null;
	// When this process last checked whether the folder is due a trim, which it then does at most daily even where it
	// cannot write the mark that tells other processes.
	private static DateTime lastTrimCheck = DateTime.MinValue;

	/// <summary>Whether entries read and written are kept in memory, which only the compile daemon turns on: its later compiles
	/// take them, while a script that compiled in its own process would hold them for as long as it runs.</summary>
	internal static bool RemembersEntries { get; set; }

	/// <summary>The most the disk store holds, 1 GiB. Tests set less.</summary>
	internal static long Limit { get; set; } = 1L << 30;

	/// <summary>How often a hit renews an entry's last use at most, and an in-process compile trims at most: a day, well
	/// within <see cref="MaximumAge"/>. Tests set less.</summary>
	internal static TimeSpan RefreshInterval { get; set; } = TimeSpan.FromDays(1);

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

	/// <summary>The content kept under <paramref name="key"/>, a 64-digit hexadecimal hash, or null. A one-use reader can
	/// decline retaining a newly read entry in memory.</summary>
	internal static byte[] Read(string key, bool remember = true) => Read(key, out _, remember);

	/// <summary>The content kept under <paramref name="key"/>, or null, and whether the read renewed the entry's last use,
	/// which a read does at most once a <see cref="RefreshInterval"/>.</summary>
	internal static byte[] Read(string key, out bool renewed, bool remember = true)
	{
		renewed = false;
		if (!CompiledUnitFormat.IsCodeId(key)) return null;
		if (FromMemory(key, out renewed) is { } remembered) return remembered;
		byte[] content = null;
		try
		{
			content = Folder == null ? null : ReadEntry(key, out renewed);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentOutOfRangeException)
		{
		}
		if (remember && content != null) Remember(key, content);
		return content;
	}

	/// <summary>The content kept under each of <paramref name="keys"/>, as <see cref="Read(string, bool)"/> gives it, read
	/// through one opening of the folder, or null when one is missing, unless <paramref name="partial"/>, which leaves null
	/// for each one missing.</summary>
	internal static byte[][] ReadAll(IReadOnlyList<string> keys, bool remember, bool partial = false)
	{
		var contents = new byte[keys.Count][];
		var missing = false;
		for (var i = 0; i < keys.Count; i++)
		{
			if (!CompiledUnitFormat.IsCodeId(keys[i])) return null;
			missing |= (contents[i] = FromMemory(keys[i], out _)) == null;
		}
		var fallback = partial ? contents : null;
		if (!missing) return contents;
		if (Folder == null) return fallback;
		try
		{
			using var folder = OpenFolder(create: false);
			if (folder == null) return fallback;
			for (var i = 0; i < keys.Count; i++)
			{
				if (contents[i] != null) continue;
				if ((contents[i] = ReadEntry(folder, keys[i], out _)) == null)
				{
					if (partial) continue;
					return null;
				}
				if (remember) Remember(keys[i], contents[i]);
			}
			return contents;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentOutOfRangeException)
		{
			return fallback;
		}
	}

	// A hit renews the entry's last use on disk once it is a refresh interval old.
	private static byte[] FromMemory(string key, out bool renewed)
	{
		renewed = false;
		byte[] remembered = null;
		lock (memoryLock)
			for (var node = recent.First; node != null; node = node.Next)
				if (node.Value.Key == key)
				{
					recent.Remove(node);
					recent.AddFirst(node);
					if (renewed = DateTime.UtcNow - node.Value.Used > RefreshInterval)
						node.Value = node.Value with { Used = DateTime.UtcNow };
					remembered = node.Value.Content;
					break;
				}
		if (renewed) MarkUsed([key]);
		return remembered;
	}

	/// <summary>Keeps <paramref name="content"/> under <paramref name="key"/>, on disk too unless <paramref name="persist"/> is
	/// false, as for code compiled from source without a file. A key names its content, so an entry is kept as it is unless
	/// <paramref name="replace"/>, as a launch record's key names a script, whose content changes: such an entry is replaced
	/// unless it is labelled above the writer.</summary>
	internal static void Write(string key, byte[] content, bool persist = true, bool replace = false) =>
		WriteAll([(key, content, persist, replace)]);

	/// <summary>Keeps each of <paramref name="entries"/> as <see cref="Write"/> does, writing those kept on disk through
	/// one opening of the folder.</summary>
	internal static void WriteAll(IReadOnlyList<(string Key, byte[] Content, bool Persist, bool Replace)> entries)
	{
		var onDisk = new List<(string Key, byte[] Content, bool Replace)>(entries.Count);
		foreach (var (key, content, persist, replace) in entries)
		{
			if (!CompiledUnitFormat.IsCodeId(key) || content is not { Length: > 0 and <= MaximumContent }) continue;
			// A record changes under the same key, so a writer forgets any earlier read.
			if (replace) Forget(key);
			else Remember(key, content);
			if (persist) onDisk.Add((key, content, replace));
		}
		if (onDisk.Count == 0 || Folder == null) return;
		try
		{
			WriteEntries(onDisk);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
		{
		}
	}

	/// <summary>Restores remembered entries a new launch needs after the disk store was removed.</summary>
	internal static void PersistRemembered(IEnumerable<string> keys)
	{
		if (!RemembersEntries || Folder == null) return;
		var wanted = keys.ToHashSet(StringComparer.Ordinal);
		List<(string Key, byte[] Content, bool Replace)> entries;
		lock (memoryLock)
			entries = [.. recent.Where(entry => wanted.Contains(entry.Key)).Select(entry => (entry.Key, entry.Content, false))];
		if (entries.Count == 0) return;
		try { WriteEntries(entries, missingOnly: true); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { }
	}

	/// <summary>The version of a unit's entry, which starts with the unit's image, as <see cref="UnitImage"/> reads it.</summary>
	internal const int UnitEntryVersion = 5;

	/// <summary>The image of the unit a unit's entry <paramref name="content"/> holds, or null.</summary>
	internal static byte[] UnitImage(byte[] content)
	{
		if (content is not { Length: >= 8 } || BinaryPrimitives.ReadInt32LittleEndian(content) != UnitEntryVersion) return null;
		var length = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(4));
		return length > 0 && length <= content.Length - 8 ? content.AsSpan(8, length).ToArray() : null;
	}

	/// <summary>Renews the last use of the entries under <paramref name="keys"/> on disk, which a caller relies on without
	/// reading them, as a read does: those last used a <see cref="RefreshInterval"/> or more ago. A key with no entry is
	/// passed over.</summary>
	internal static void MarkUsed(IEnumerable<string> keys)
	{
		if (Folder == null) return;
		try
		{
			MarkUsedOnDisk(keys);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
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
		if (!RemembersEntries || content.Length > MemoryBudget) return;
		lock (memoryLock)
		{
			for (var node = recent.First; node != null; node = node.Next)
				if (node.Value.Key == key) return;
			recent.AddFirst((key, content, DateTime.UtcNow));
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

	/// <summary>The content of the entry open on <paramref name="file"/> when it is whole and kept under <paramref name="key"/>,
	/// or null, read into its own array, which no copy follows.</summary>
	internal static byte[] ReadWhole(Microsoft.Win32.SafeHandles.SafeFileHandle file, string key)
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

	/// <summary>Trims the disk store once a day at most, which every compile that may have kept code does.</summary>
	internal static void TrimIfDue()
	{
		if (Folder == null || DateTime.UtcNow - lastTrimCheck < RefreshInterval) return;
		lastTrimCheck = DateTime.UtcNow;
		try
		{
			var mark = new FileInfo(Path.Combine(Folder, TrimMark));
			if (mark.Exists && mark.Length != 0 && DateTime.UtcNow - LastUse(mark) < RefreshInterval) return;
			if (Trim()) MarkTrimmed();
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
	/// Deletes the entries unused for <see cref="MaximumAge"/> and then the least recently used until the disk store is within
	/// <see cref="Limit"/>, and temporary files a writer left an hour or more ago. It deletes only files of the store's own
	/// folder and no link or what one names. An entry it cannot delete, such as one labelled above this process, stays and counts.
	/// </summary>
	internal static bool Trim()
	{
		if (Folder == null) return false;
		try
		{
			return TrimFolder();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
		{
			return false;
		}
	}

	private static bool TrimFolder()
	{
		using var folder = OpenFolder(create: false);
		if (folder == null) return false;
		// Competing cleanups must measure the folder after the preceding cleanup has finished deleting.
#if WINDOWS
		using var trimming = OpenIn(folder, TrimMark, GenericRead | Synchronize, 0, FileOpenIf, null);
		if (trimming == null || !IsPlainFile(trimming, out _)) return false;
#else
		using var trimming = CompileDaemonSecurity.TryLock(Path.Combine(folder.Path, TrimMark), TimeSpan.Zero);
		if (trimming == null) return false;
#endif
		var entries = new List<(string Name, long Length, DateTime Used)>();
		var stale = new List<string>();
		var info = new DirectoryInfo(Folder);
		if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
		foreach (var file in info.EnumerateFiles())
		{
			if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
			if (CompiledUnitFormat.IsCodeId(file.Name)) entries.Add((file.Name, file.Length, LastUse(file)));
			else if (file.Name.EndsWith(".tmp", StringComparison.Ordinal) && DateTime.UtcNow - LastUse(file) > TimeSpan.FromHours(1)) stale.Add(file.Name);
		}
		var total = entries.Sum(entry => entry.Length);
		var expired = DateTime.UtcNow - MaximumAge;
		if (total <= Limit && stale.Count == 0 && entries.All(entry => entry.Used >= expired)) return true;
		foreach (var name in stale) _ = DeleteIn(folder, name);
		foreach (var (name, length, used) in entries.OrderBy(entry => entry.Used))
		{
			if (total <= Limit && used >= expired) break;
			if (DeleteIn(folder, name)) total -= length;
		}
		return true;
	}

	private static byte[] ReadEntry(string key, out bool renewed)
	{
		renewed = false;
		using var folder = OpenFolder(create: false);
		return folder == null ? null : ReadEntry(folder, key, out renewed);
	}

#if WINDOWS
	private static byte[] ReadEntry(SafeFileHandle folder, string key, out bool renewed)
	{
		renewed = false;
		using var file = OpenIn(folder, key, GenericRead | Synchronize, ShareRead | ShareDelete, FileOpen, null);
		if (file == null || !IsPlainFile(file, out var written)) return null;
		var content = ReadTrusted(file, key, Level);
		if (renewed = content != null && IsDue(written))
			Refresh(folder, key);
		return content;
	}

	// The raw times compare, as a time out of DateTime's range is damage, not an error.
	private static bool IsDue(long written) => (ulong)DateTime.UtcNow.ToFileTimeUtc() - (ulong)written > (ulong)RefreshInterval.Ticks;

	private static void MarkUsedOnDisk(IEnumerable<string> keys)
	{
		using var folder = OpenFolder(create: false);
		if (folder == null) return;
		foreach (var key in keys)
		{
			if (!CompiledUnitFormat.IsCodeId(key)) continue;
			using (var file = OpenIn(folder, key, ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null))
				if (file == null || !IsPlainFile(file, out var written) || !IsDue(written)) continue;
			Refresh(folder, key);
		}
	}

	// The content of an open entry, when its label is at the level or above and it is whole.
	private static byte[] ReadTrusted(SafeFileHandle file, string key, uint? level)
	{
		if (level == null || CompileDaemonSecurity.GetLabelLevel(file) is not { } label || label < level) return null;
		return ReadWhole(file, key);
	}

	private static void WriteEntries(List<(string Key, byte[] Content, bool Replace)> entries, bool missingOnly = false)
	{
		if (Level is not { } level) return;
		string account;
		using (var identity = WindowsIdentity.GetCurrent())
			account = identity.User?.Value;
		if (account == null) return;
		using var folder = OpenFolder(create: true, account);
		if (folder == null) return;
		foreach (var (key, content, replace) in entries)
			try
			{
				if (missingOnly)
				{
					using var existing = OpenIn(folder, key, ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null);
					if (existing != null && IsPlainFile(existing, out _)
						&& CompileDaemonSecurity.GetLabelLevel(existing) is { } label && label >= level) continue;
				}
				WriteEntry(folder, key, content, replace, level, account);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
			{
			}
	}

	private static void WriteEntry(SafeFileHandle folder, string key, byte[] content, bool replace, uint level, string account)
	{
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

	// Taking the trim lock can create an empty mark; only a nonempty one records a completed cleanup.
	private static void MarkTrimmed()
	{
		using var folder = OpenFolder(create: false);
		if (folder == null) return;
		using var mark = OpenIn(folder, TrimMark, GenericWrite | ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpenIf, null);
		if (mark != null && IsPlainFile(mark, out _)) RandomAccess.Write(mark, [1], 0);
	}

	private static bool DeleteIn(SafeFileHandle folder, string name)
	{
		using var file = OpenIn(folder, name, Delete | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpen, null);
		return file != null && Dispose(file);
	}

	private static SafeFileHandle OpenFolder(bool create, string account = null) => StoreFiles.OpenFolder(Folder, create, account);
#else
	private static byte[] ReadEntry(PrivateFolder folder, string key, out bool renewed)
	{
		renewed = false;
		var path = Path.Combine(folder.Path, key);
		// This user's regular file in this user's private folder, opened without following a link.
		using var file = CompileDaemonSecurity.OpenOwnFile(path);
		if (file == null) return null;
		var content = ReadWhole(file, key);
		if (renewed = content != null && DateTime.UtcNow - LastUse(new FileInfo(path)) > RefreshInterval)
			try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		return content;
	}

	private static void MarkUsedOnDisk(IEnumerable<string> keys)
	{
		if (!IsOwnFolder(Folder, create: false)) return;
		foreach (var key in keys)
		{
			var path = Path.Combine(Folder, key);
			try
			{
				if (CompiledUnitFormat.IsCodeId(key) && new FileInfo(path) is { Exists: true, LinkTarget: null } file
					&& DateTime.UtcNow - LastUse(file) > RefreshInterval)
					File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
		}
	}

	private static void WriteEntries(List<(string Key, byte[] Content, bool Replace)> entries, bool missingOnly = false)
	{
		if (!IsOwnFolder(Folder, create: true)) return;
		foreach (var (key, content, replace) in entries)
			try
			{
				if (missingOnly)
				{
					using var present = CompileDaemonSecurity.OpenOwnFile(Path.Combine(Folder, key));
					if (present != null) continue;
				}
				WriteEntry(key, content, replace);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
	}

	private static void WriteEntry(string key, byte[] content, bool replace)
	{
		var path = Path.Combine(Folder, key);
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			File.WriteAllBytes(temporary, Encode(key, content));
			// A whole entry of this user's is kept unless it may be replaced. A link, an unreadable file or a damaged entry
			// is replaced, as renaming replaces the name itself.
			using var existing = CompileDaemonSecurity.OpenOwnFile(path);
			if (existing == null || replace || ReadWhole(existing, key) == null)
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
		if (IsOwnFolder(Folder, create: false)) File.WriteAllBytes(Path.Combine(Folder, TrimMark), [1]);
	}

	private static PrivateFolder OpenFolder(bool create) => IsOwnFolder(Folder, create) ? new PrivateFolder(Folder) : null;

	private static bool DeleteIn(PrivateFolder folder, string name)
	{
		var path = Path.Combine(folder.Path, name);
		if (new FileInfo(path) is not { Exists: true, LinkTarget: null }) return false;
		File.Delete(path);
		return true;
	}

	// A private folder is this user's alone, so a path names what was checked and no handle is held.
	private sealed class PrivateFolder(string path) : IDisposable
	{
		internal string Path { get; } = path;
		public void Dispose()
		{
		}
	}
#endif
}
