#if WINDOWS
using Microsoft.Win32.SafeHandles;
#endif

namespace Keysharp.Internals.Scripting;

/// <summary>
/// Native libraries that a single-file executable carries, which have to be files to load. A group of them, those that load
/// each other from their own folder, is kept below the store's folder in a folder named by a hash of the whole group, each
/// file under its own name. A file is an entry as D13 has it: labelled with its writer's level when it is created, used only
/// at that level or below, checked against the content it was written from through the handle that is then kept open, so
/// that nothing can write, rename or delete it while the process may load it, and replaced only where it is labelled below
/// the writer or damaged. On Windows the library a load returns must be that file. Where the store has no folder to trust,
/// as above medium integrity when the local application data is not the user's own, nothing is loaded and the error says why.
/// </summary>
internal static partial class CompiledStore
{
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
		var folder = NativeGroupFolder(files.Select(file => (file.Name, file.Hash)));
		lock (nativeLock)
		{
			if (loadedNatives.TryGetValue(folder + "/" + name, out var loaded))
				return loaded;
			if (Folder == null)
				throw NativeRefusal(name, "this process does not trust the per-user cache folder, as above medium integrity when the local application data folder is not inside the user's own profile");
			var path = Path.Combine(Folder, NativeFolder, folder, name);
			var handle = ProvideNatives(folder, files, name, path);
			loadedNatives[folder + "/" + name] = handle;
			return handle;
		}
	}

	/// <summary>The name of a group's folder below <see cref="NativeFolder"/>: a hash of each file's name and content hash.</summary>
	internal static string NativeGroupFolder(IEnumerable<(string Name, byte[] Hash)> files)
	{
		var id = new StringBuilder();
		foreach (var (name, hash) in files.OrderBy(file => file.Name, StringComparer.Ordinal))
			_ = id.Append(name).Append('\0').Append(Convert.ToHexString(hash)).Append('\0');
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString())));
	}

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
	private static nint ProvideNatives(string id, (string Name, byte[] Content, byte[] Hash)[] files, string name, string path)
	{
		if (Level is not { } level)
			throw NativeRefusal(name, "this process's integrity level cannot be read");
		string account;
		using (var identity = WindowsIdentity.GetCurrent())
			account = identity.User?.Value;
		using var store = account == null ? null : OpenFolder(create: true, account);
		using var natives = store == null ? null : OpenSubfolder(store, NativeFolder, account);
		using var group = natives == null ? null : OpenSubfolder(natives, id, account);
		if (group == null)
			throw NativeRefusal(name, $"its folder below {Folder} cannot be opened or created");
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
		var handle = NativeLibrary.Load(path);
		// The file the loader mapped is the one checked and held: a library loaded from anywhere else is not used.
		if (!SameFile(handle, wanted))
		{
			NativeLibrary.Free(handle);
			throw NativeRefusal(name, $"the library loaded from {path} is not the file that was checked");
		}
		return handle;
	}

	private static SafeFileHandle OpenSubfolder(SafeFileHandle parent, string name, string account)
	{
		var folder = OpenIn(parent, name, ListDirectory | Traverse | ReadAttributes | Synchronize, ShareRead | ShareWrite | ShareDelete, FileOpenIf, $"O:{account}", folder: true);
		if (folder != null && !IsFolder(folder))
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
	// The folders are this user's own and closed to others (design 3.5), so a file that matches its content when checked is
	// what is loaded, short of this user's own processes.
	private static nint ProvideNatives(string id, (string Name, byte[] Content, byte[] Hash)[] files, string name, string path)
	{
		var group = Path.GetDirectoryName(path);
		if (!IsOwnFolder(create: true) || !CompileDaemonSecurity.TryEnsurePrivateFolder(Path.GetDirectoryName(group))
				|| !CompileDaemonSecurity.TryEnsurePrivateFolder(group))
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
		return NativeLibrary.Load(path);
	}

	private static bool Matches(string path, byte[] hash)
	{
		using var file = CompileDaemonSecurity.OpenRecord(path);
		return file != null && ContentHash(file).AsSpan().SequenceEqual(hash);
	}
#endif
}
