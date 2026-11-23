#if WINDOWS

using System.IO.Pipes;
using System.Security.AccessControl;

namespace Keysharp.Internals.Scripting;

internal static class CompileDaemonSecurity
{
	internal static readonly string AccountId;
	internal static readonly bool IsAboveMedium;
	internal const uint MediumIntegrity = 0x2000;
	private const uint CreateNew = 1;
	private const uint GenericWrite = 0x40000000;
	private const int KernelObject = 6;
	private const int LabelSecurityInformation = 0x10;
	private const int OwnerSecurityInformation = 1;
	private const int GroupSecurityInformation = 2;
	private const int DaclSecurityInformation = 4;
	private const int SecurityIdentification = 1;
	private const int TokenLinkedToken = 19;
	private const uint PersistentAcls = 8;
	private const byte InheritOnlyAce = 8;
	private const byte MandatoryLabelAce = 0x11;
	private const int TokenIntegrityLevel = 25;
	private const int TokenQuery = 8;
	private static readonly uint? ownLevel;
	static CompileDaemonSecurity()
	{
		using var identity = WindowsIdentity.GetCurrent();
		AccountId = identity.User.Value;
		ownLevel = GetIntegrityLevel(identity.AccessToken);
		IsAboveMedium = IsAboveMediumLevel(ownLevel);
	}

	internal static bool HasDaemonArguments(string commandLine, string image, string entryAssembly)
	{
		if (string.IsNullOrEmpty(commandLine))
			return false;
		var arguments = CommandLineToArgvW(commandLine, out var count);
		if (arguments == 0)
			return false;
		try
		{
			var hosted = Path.GetFileNameWithoutExtension(image).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
			return count == (hosted ? 3 : 2) && (!hosted || string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, IntPtr.Size)), entryAssembly, StringComparison.OrdinalIgnoreCase)) && string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(arguments, (count - 1) * IntPtr.Size)), "--daemon", StringComparison.OrdinalIgnoreCase);
		}
		finally
		{
			_ = LocalFree(arguments);
		}
	}

	internal static bool IsExpectedServer(NamedPipeClientStream pipe, string pipeName, string image, string launcherAssembly, string alternateImage = null)
	{
		if (!IsAtClientLevelOrAbove(pipe.SafePipeHandle) || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
			return false;

		// One handle serves every check: Process.GetProcessById snapshots every process on the system to validate an id.
		var process = WindowsAPI.OpenProcess(ProcessAccessTypes.PROCESS_QUERY_INFORMATION | ProcessAccessTypes.PROCESS_VM_READ, false, pid);

		if (process == 0)
			return false;

		try
		{
			if (!HasCompatiblePointerSize(process)
				|| !GetProcessTimes(process, out var created, out _, out _, out _)
				|| !CompileDaemonOwner.IsOwner(pipeName, (int)pid, DateTime.FromFileTimeUtc(created).Ticks)
				|| !IsOwnUserAtOrBelow(process, MediumIntegrity))
				return false;

			var commandLine = ReadCommandLine(process);
			return MatchesServerImage(process, image, launcherAssembly, commandLine)
				|| MatchesServerImage(process, alternateImage, launcherAssembly, commandLine);
		}
		finally
		{
			_ = WindowsAPI.CloseHandle(process);
		}
	}

	private static bool MatchesServerImage(nint process, string image, string launcherAssembly, string commandLine) =>
		!string.IsNullOrEmpty(image) && HasImage(process, image) && HasDaemonArguments(commandLine, image, launcherAssembly);

	internal static unsafe bool HasImage(nint process, string expected)
	{
		if (string.IsNullOrEmpty(expected))
			return false;
		var capacity = expected.Length + 1;
		Span<char> image = capacity <= 1024 ? stackalloc char[capacity] : new char[capacity];
		var length = (uint)capacity;
		// Aliases can change which adjacent managed payload the apphost loads.
		fixed (char* buffer = image)
			return WindowsAPI.QueryFullProcessImageName(process, 0, buffer, ref length)
				&& expected.AsSpan().Equals(image[..(int)length], StringComparison.OrdinalIgnoreCase);
	}

	internal static unsafe string ReadCommandLine(nint process)
	{
		if (NtQueryInformationProcess(process, 0, out var basic, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0
			|| !ReadStructure(process, basic.Peb, out Peb peb)
			|| !ReadStructure(process, peb.Parameters, out ProcessParameters parameters))
			return null;
		var commandLine = parameters.CommandLine;
		if (commandLine.Length == 0 || commandLine.Length % 2 != 0 || commandLine.Buffer == 0)
			return null;
		var bytes = new byte[commandLine.Length];
		fixed (byte* buffer = bytes)
			return ReadProcessMemory(process, commandLine.Buffer, (nint)buffer, (nuint)bytes.Length, out var read)
				&& read == (nuint)bytes.Length ? Encoding.Unicode.GetString(bytes) : null;
	}

	/// <summary>
	/// Whether a client may take code from the pipe of this handle: it is labelled at the client's own level or above, and
	/// both levels can be read. No process can label a pipe above itself, so this holds whatever process id the pipe
	/// reports for its server.
	/// </summary>
	internal static bool IsAtClientLevelOrAbove(SafePipeHandle pipe) => GetLabelLevel(pipe) >= ownLevel;

	/// <summary>Whether a process is this user's and at or below a level. False when either cannot be read.</summary>
	internal static bool IsOwnUserAtOrBelow(nint process, uint? level)
	{
		if (!OpenProcessToken(process, TokenQuery, out var token))
			return false;
		using (token)
		using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
			return identity.User.Value == AccountId && GetIntegrityLevel(token) <= level;
	}

	/// <summary>
	/// Whether a file is this user's. A volume without persistent ACLs keeps no owner, so every file on one counts.
	/// </summary>
	internal static bool IsOwnFile(SafeFileHandle file)
	{
		if (GetSecurityInfo(file, KernelObject, OwnerSecurityInformation, out var owner, 0, 0, out _, out var descriptor) == 0)
		{
			try
			{
				if (owner != 0 && new SecurityIdentifier(owner).Value == AccountId)
					return true;
			}
			finally
			{
				_ = LocalFree(descriptor);
			}
		}

		return GetVolumeInformationByHandleW(file, 0, 0, 0, 0, out var flags, 0, 0) && (flags & PersistentAcls) == 0;
	}

	/// <summary>
	/// Replaces a file with one of this user's, labelled at this process's level from its creation. Writing over it would
	/// keep the old owner and label. A new file without its own gets the token's default owner, which can be a group such
	/// as Administrators, and can inherit a lower label from the folder.
	/// </summary>
	internal static unsafe void ReplaceAtOwnLevel(string path, string text)
	{
		var descriptor = new RawSecurityDescriptor($"O:{AccountId}S:(ML;;NW;;;S-1-16-{ownLevel})");
		var binary = new byte[descriptor.BinaryLength];
		descriptor.GetBinaryForm(binary, 0);
		if (File.Exists(path))
		{
			// Only what could be written over is replaced: a folder can let a lower process delete what it cannot write.
			File.OpenHandle(path, FileMode.Open, FileAccess.Write).Dispose();
			File.Delete(path);
		}
		fixed (byte* pointer = binary)
		{
			var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)pointer };
			using var file = new SafeFileHandle(WindowsAPI.CreateFile(path, GenericWrite, 0, (nint)(&attributes), CreateNew, 0, 0), true);
			if (file.IsInvalid)
				throw new Win32Exception();
			RandomAccess.Write(file, Encoding.UTF8.GetBytes(text), 0);
		}
	}

	// A level that cannot be read counts as above medium.
	internal static bool IsAboveMediumLevel(uint? level) => level is null or > MediumIntegrity;

	/// <summary>
	/// Whether a process of this user without elevation could change what is in <paramref name="folder"/> or what its path
	/// names, judged by Windows' own access check against that process's token: the linked token of an elevated process, or
	/// this process's. Owner and label alone would not do, as a folder an administrator creates below C:\ is the
	/// Administrators' and unlabelled, yet inherits a grant that lets every user modify it. An elevated process without a
	/// linked token, as with UAC off, has no such process of its user, so nothing counts.
	/// </summary>
	internal static bool CanMediumReplace(string folder)
	{
		using var token = MediumToken(out var none);
		return !none && (token == null || CanReplace(folder, token));
	}

	/// <summary>
	/// Whether the token is granted any right that changes <paramref name="folder"/>, a file or folder below it, or one of its
	/// parents' entries on its path. What cannot be read counts as changeable.
	/// </summary>
	internal static bool CanReplace(string folder, SafeAccessTokenHandle token)
	{
		// Writing, appending, attributes, extended attributes, deleting a child or the item itself, and changing its owner or
		// access list. A parent matters only for what replaces the entry on the path.
		const uint changesItem = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000;
		const uint changesPath = 0x40 | 0x10000 | 0x40000 | 0x80000;
		folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
		try
		{
			foreach (var item in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Prepend(folder))
				if ((GrantedAccess(item, token) ?? changesItem) is var granted && (granted & changesItem) != 0)
					return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return true;
		}
		for (var parent = Path.GetDirectoryName(folder); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
			if ((GrantedAccess(parent, token) ?? changesPath) is var granted && (granted & changesPath) != 0)
				return true;
		return false;
	}

	// The token a process of this user at medium integrity has, for an access check; none when an elevated process has no
	// linked token.
	private static unsafe SafeAccessTokenHandle MediumToken(out bool none)
	{
		none = false;
		using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
		if (IsAboveMedium)
		{
			nint linked;
			if (GetTokenInformation(identity.AccessToken, TokenLinkedToken, (nint)(&linked), sizeof(nint), out _))
				return new SafeAccessTokenHandle(linked);
			none = true;
			return null;
		}
		return DuplicateToken(identity.AccessToken, SecurityIdentification, out var duplicate) ? duplicate : null;
	}

	// The rights an access check grants the token to a file or folder, its label included, or null when it cannot be read.
	private static unsafe uint? GrantedAccess(string path, SafeAccessTokenHandle token)
	{
		const uint readControl = 0x20000, shareAll = 7, openExisting = 3, backupSemantics = 0x02000000, maximumAllowed = 0x02000000;
		using var file = new SafeFileHandle(WindowsAPI.CreateFile(path, readControl, shareAll, 0, openExisting, backupSemantics, 0), true);
		if (file.IsInvalid || GetSecurityInfo(file, KernelObject, OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation
			| LabelSecurityInformation, out _, 0, 0, out _, out var descriptor) != 0)
			return null;
		try
		{
			var mapping = new GenericMapping { Read = 0x120089, Write = 0x120116, Execute = 0x1200A0, All = 0x1F01FF };
			var privileges = stackalloc byte[256];
			var length = 256;
			return AccessCheck(descriptor, token, maximumAllowed, ref mapping, (nint)privileges, ref length, out var granted, out var allowed)
				? allowed ? granted : 0 : null;
		}
		finally
		{
			_ = LocalFree(descriptor);
		}
	}

	/// <summary>
	/// The level the mandatory label of a pipe or file gives it, inherited or not, medium without one, or null when it
	/// cannot be read.
	/// </summary>
	internal static unsafe uint? GetLabelLevel(SafeHandle handle)
	{
		if (GetSecurityInfo(handle, KernelObject, LabelSecurityInformation, out _, 0, 0, out var sacl, out var descriptor) != 0)
			return null;
		try
		{
			if (sacl == 0)
				return MediumIntegrity;
			// An 8-byte ACL header with the count at 4, then entries of type, flags, size, mask and SID.
			var ace = (byte*)sacl + 8;
			for (var count = ((ushort*)sacl)[2]; count > 0; count--, ace += ((ushort*)ace)[1])
				if (ace[0] == MandatoryLabelAce)
					return (ace[1] & InheritOnlyAce) != 0 ? null : ReadLevel(ace + 8);
			return MediumIntegrity;
		}
		finally
		{
			_ = LocalFree(descriptor);
		}
	}

	/// <summary>The mandatory integrity level of a token, or null when it cannot be read.</summary>
	internal static unsafe uint? GetIntegrityLevel(SafeAccessTokenHandle token)
	{
		// A TOKEN_MANDATORY_LABEL, followed by the SID its first field points to.
		var label = stackalloc nint[32];
		if (!GetTokenInformation(token, TokenIntegrityLevel, (nint)label, 32 * sizeof(nint), out _))
			return null;
		return ReadLevel((byte*)label[0]);
	}

	// The level is the last subauthority, after the SID's 8-byte header. Its second byte counts them.
	private static unsafe uint? ReadLevel(byte* sid) => sid[1] == 0 ? null : ((uint*)(sid + 8))[sid[1] - 1];

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool AccessCheck(nint descriptor, SafeAccessTokenHandle token, uint desiredAccess, ref GenericMapping mapping,
		nint privileges, ref int privilegesLength, out uint grantedAccess, out bool accessStatus);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint CommandLineToArgvW(string commandLine, out int count);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool DuplicateToken(SafeAccessTokenHandle token, int impersonationLevel, out SafeAccessTokenHandle duplicate);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

	[DllImport("advapi32.dll")]
	private static extern uint GetSecurityInfo(SafeHandle handle, int objectType, int information,
		out nint owner, nint group, nint dacl, out nint sacl, out nint descriptor);

	[DllImport("kernel32.dll")]
	private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, nint name, int nameLength, nint serial,
		nint componentLength, out uint flags, nint fileSystem, int fileSystemLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
		nint information, int informationLength, out int returnLength);

	private static bool HasCompatiblePointerSize(nint process) =>
		!Environment.Is64BitOperatingSystem || (IsWow64Process(process, out var wow64) && wow64 == !Environment.Is64BitProcess);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool IsWow64Process(nint process, out bool wow64);

	[DllImport("kernel32.dll")]
	private static extern nint LocalFree(nint allocation);

	[DllImport("ntdll.dll")]
	private static extern int NtQueryInformationProcess(nint process, int informationClass,
		out ProcessBasicInformation information, int length, out int returnLength);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool OpenProcessToken(nint process, int access, out SafeAccessTokenHandle token);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool ReadProcessMemory(nint process, nint address, nint buffer, nuint size, out nuint read);

	private static unsafe bool ReadStructure<T>(nint process, nint address, out T value) where T : unmanaged
	{
		T buffer = default;
		var success = address != 0 && ReadProcessMemory(process, address, (nint)(&buffer), (nuint)sizeof(T), out var read) && read == (nuint)sizeof(T);
		value = buffer;
		return success;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct GenericMapping
	{
		internal uint Read, Write, Execute, All;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Peb
	{
		internal int Flags;
		internal nint Reserved1, Reserved2, Loader, Parameters;
	}

	// Published winternl layouts require the server and client to have the same pointer size.
	[StructLayout(LayoutKind.Sequential)]
	private struct ProcessBasicInformation
	{
		internal nint Reserved1, Peb, Reserved2, Reserved3, ProcessId, Reserved4;
	}
	[StructLayout(LayoutKind.Sequential)]
	private unsafe struct ProcessParameters
	{
		internal fixed byte Reserved1[16];
		internal nint Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7, Reserved8, Reserved9, Reserved10, Reserved11;
		internal UnicodeString Image, CommandLine;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SecurityAttributes
	{
		internal int Length;
		internal nint Descriptor;
		internal int InheritHandle;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct UnicodeString
	{
		internal ushort Length, MaximumLength;
		internal nint Buffer;
	}
}
#endif
