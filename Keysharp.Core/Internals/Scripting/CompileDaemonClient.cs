using System.IO.Pipes;
using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Scripting;

/// <summary>Reuses a compatible compile daemon without starting or replacing one.</summary>
internal static class CompileDaemonClient
{
	private static readonly Lazy<CompileDaemonEndpoint> installedEndpoint = new(FindInstalledEndpoint);

	internal static bool Enabled => IsRequested && IsPermitted;

	/// <summary>
	/// Whether this process may use, start or be a daemon. On Windows none above medium integrity may, elevated or not:
	/// a client runs the code a daemon returns, and other processes of the user can write a medium one's memory. On Linux
	/// and macOS none may unless the daemon's folder is this user's private one, created here if missing, where no other
	/// user can put a record, a link or a socket.
	/// </summary>
	internal static bool IsPermitted =>
#if WINDOWS
		!CompileDaemonSecurity.IsAboveMedium;
#else
		CompileDaemonSecurity.TryEnsurePrivateFolder(CompileDaemonProtocol.RuntimeDirectory);
#endif

	private static bool IsRequested => Conversions.ParseBoolish(Environment.GetEnvironmentVariable("KEYSHARP_DAEMON")?.Trim())
#if DEBUG
		?? false;
#else
		?? true;
#endif
	// Wait for a recorded owner's pipe between requests, without delaying local compilation when no daemon exists.
	internal static CompileOutcome TryCompile(ScriptCompileRequest request, int connectTimeoutMs = 50) =>
		CompileDaemonOwner.Read() is { } owner && installedEndpoint.Value is { } endpoint && owner.Pipe == endpoint.PipeName
			? TryCompile(request, endpoint, connectTimeoutMs) : CompileOutcome.Unavailable;

	internal static CompileOutcome TryCompile(ScriptCompileRequest request, CompileDaemonEndpoint endpoint,
		int connectTimeoutMs)
	{
		if (!IsPermitted || endpoint?.PipeName == null || request.EmitGeneratedCode)
			return CompileOutcome.Unavailable;
#if WINDOWS
		using var client = new NamedPipeClientStream(".", endpoint.PipeName, PipeDirection.InOut,
			PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
#else
		using var client = new NamedPipeClientStream(".", endpoint.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
#endif
		try
		{
			client.Connect(connectTimeoutMs);
#if WINDOWS
			if (!CompileDaemonSecurity.IsExpectedServer(client, endpoint.PipeName, endpoint.ImagePath, endpoint.LauncherAssembly, endpoint.AlternateImagePath))
				return CompileOutcome.Unavailable;
#endif
		}
		catch (Exception ex) when (ex is TimeoutException or IOException)
		{
			return null;
		}
		catch (Exception ex) when (ex is UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
		{
			return CompileOutcome.Unavailable;
		}

		using var serialized = new MemoryStream();
		using var writer = new BinaryWriter(serialized, Encoding.UTF8, leaveOpen: true);
		// Leave time to receive a reply completed just before the daemon's watchdog expires.
		using var deadline = new CancellationTokenSource(CompileDaemonProtocol.RequestDeadline + TimeSpan.FromSeconds(5));
		using var exchange = new RequestStream(client, deadline.Token);
		using var reader = new BinaryReader(exchange, Encoding.UTF8, leaveOpen: true);
		try
		{
			CompileDaemonProtocol.WriteRequest(writer, request);
			writer.Write(Directory.GetCurrentDirectory());
			writer.Write(CompileInputs.Variable(CompileInputs.ProcessDirectory) ?? "");
			writer.Write(CompileInputs.Variable("A_AhkPath") ?? "");
			writer.Write(CompileInputs.Variable("A_IsCompiled") == bool.TrueString);
			CompileDaemonProtocol.WriteStrings(writer, System.Array.ConvertAll(CompileDaemonProtocol.CompileEnvironment,
				name => Environment.GetEnvironmentVariable(name) ?? ""));
			writer.Flush();
			serialized.WriteTo(exchange);

			switch ((CompileDaemonStatus)reader.ReadByte())
			{
				case CompileDaemonStatus.Compiled:
					CompiledUnitGraph imported = null;
					CompiledUnitLoader.Snapshot graph = null;
					if (request.Output == ScriptCompilationOutput.InMemory)
					{
						// Decoded from memory, where every length is checked against the bytes received.
						using var payload = new MemoryStream(CompiledUnitFormat.ReadBytes(reader, CompiledUnitFormat.MaximumArtifactBytes), writable: false);
						// An import's graph is canonical: it describes the application to the next import.
						if (request.Import != null)
							imported = CompiledUnitFormat.Read(payload);
						else
							graph = CompiledUnitLoader.Snapshot.Read(payload);
						if (payload.Position != payload.Length) throw new InvalidDataException("Unexpected data after the compiled graph.");
					}
					var outcome = request.Output == ScriptCompilationOutput.InMemory ? new CompileOutcome()
						: CompileDaemonProtocol.ReadArtifact(reader);
					var compiledErrorStdOut = reader.ReadBoolean();
					var warnings = reader.ReadString();
					var reuse = reader.ReadString();
					return outcome with { Status = CompileDaemonStatus.Compiled, Graph = imported, Received = graph,
						ErrorStdOut = compiledErrorStdOut, WarningText = warnings, UnitReuseJson = reuse.Length == 0 ? null : reuse };
				case var status and (CompileDaemonStatus.CompileFailed or CompileDaemonStatus.PackageRestoreNeeded):
					var error = reader.ReadString();
					var errorStdOut = reader.ReadBoolean();
					return new() { Status = status, ErrorText = error, WarningText = reader.ReadString(), ErrorStdOut = errorStdOut };
				default:
					return new() { Status = CompileDaemonStatus.Unavailable, ErrorText = reader.ReadString() };
			}
		}
		catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or OperationCanceledException)
		{
			return null;
		}
	}

	// BinaryReader's synchronous protocol reads use cancellable pipe IO, so a stopped server cannot hold its client forever.
	internal sealed class RequestStream(NamedPipeClientStream pipe, CancellationToken cancellation) : Stream
	{
		public override bool CanRead => pipe.CanRead;
		public override bool CanWrite => pipe.CanWrite;
		public override bool CanSeek => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override int Read(byte[] buffer, int offset, int count) =>
			pipe.ReadAsync(buffer, offset, count, cancellation).GetAwaiter().GetResult();
		public override void Write(byte[] buffer, int offset, int count) =>
			pipe.WriteAsync(buffer, offset, count, cancellation).GetAwaiter().GetResult();
		public override void Flush() => pipe.FlushAsync(cancellation).GetAwaiter().GetResult();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
	}

	private static CompileDaemonEndpoint FindInstalledEndpoint()
	{
		try
		{
			var corePath = typeof(Script).Assembly.Location;
			if (string.IsNullOrEmpty(corePath))
				return null;
			var directory = Path.GetDirectoryName(corePath);
			var launcher = Path.Combine(directory, "Keysharp.dll");
			var fingerprint = CompileDaemonFingerprint.Compute(CompileDaemonFingerprint.ReadMvid(launcher), directory);
			if (fingerprint == null)
				return null;
			var image = Path.Combine(directory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");
			var dotnet = Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
				? Environment.ProcessPath : FindDotnetHost();
			if (!File.Exists(image))
				(image, dotnet) = (dotnet, null);
			return image == null ? null : new(CompileDaemonProtocol.CreatePipeName(fingerprint), launcher, image, dotnet);
		}
		catch
		{
			return null;
		}
	}

	internal static string FindDotnetHost()
	{
		var coreLibrary = typeof(object).Assembly.Location;
		if (string.IsNullOrEmpty(coreLibrary))
			return null;
		var version = Directory.GetParent(coreLibrary);
		var family = version?.Parent;
		var shared = family?.Parent;
		if (!Path.GetFileName(coreLibrary).Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase)
			|| version == null || !Version.TryParse(version.Name.Split('-')[0], out _)
			|| !string.Equals(family?.Name, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)
			|| !string.Equals(shared?.Name, "shared", StringComparison.OrdinalIgnoreCase))
			return null;
		var host = Path.Combine(shared.Parent.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
		return File.Exists(host) ? host : null;
	}
}

internal sealed record CompileDaemonEndpoint(string PipeName, string LauncherAssembly, string ImagePath, string AlternateImagePath = null);

internal static class CompileDaemonProtocol
{
	private const int MaximumItems = 65536;

	internal static readonly string[] CompileEnvironment =
	[
		"AhkLibPath", "COMSPEC", "HOME", "TEMP", "TMP", "TMPDIR", "USERPROFILE",
		"XDG_CONFIG_DIRS", "XDG_CONFIG_HOME", "XDG_DESKTOP_DIR", "XDG_DOCUMENTS_DIR"
	];
	internal static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(60);
	/// <summary>The folder of the daemon's lock file, and on Linux and macOS also of its socket and those of scripts.</summary>
	internal static readonly string RuntimeDirectory =
#if WINDOWS
		Path.GetFullPath(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } directory && Directory.Exists(directory)
		? directory : Path.GetTempPath());
#else
		CompileDaemonSecurity.UserFolder;
#endif
	internal static readonly string UserKey = UserKeyFor(CacheFolder.Root);

	/// <summary>The key of this user's daemon whose compiled store is below <paramref name="cacheRoot"/>. A daemon keeps the
	/// store folder it started with, which the environment chooses here, so a client with another one has its own daemon.</summary>
	internal static string UserKeyFor(string cacheRoot) =>
#if WINDOWS
		Key(CompileDaemonSecurity.AccountId + "\n" + (cacheRoot == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot)).ToUpperInvariant()));
#else
		Key(Environment.UserName + "\n" + cacheRoot);
#endif

	private static string Key(string identity) => unchecked((uint)CompileDaemonFingerprint.Hash(Encoding.UTF8.GetBytes(identity))).ToString("X8");
	internal static readonly string LockFile = Path.Combine(RuntimeDirectory, $"keysharp-compile-server-{UserKey}.lock");

	internal static string CreatePipeName(string fingerprint)
	{
		if (fingerprint == null)
			return null;
		var name = $"ksc-{fingerprint}-{UserKey}";
		return OperatingSystem.IsWindows() ? name : Path.Combine(RuntimeDirectory, name);
	}

	internal static void WriteStrings(BinaryWriter writer, IReadOnlyCollection<string> values)
	{
		writer.Write(values.Count);
		foreach (var value in values)
			writer.Write(value);
	}

	internal static string[] ReadStrings(BinaryReader reader)
	{
		var count = reader.ReadInt32();
		if (count is < 0 or > MaximumItems) throw new InvalidDataException("Invalid compile protocol string count.");
		var values = new string[count];

		for (var i = 0; i < values.Length; i++)
			values[i] = reader.ReadString();

		return values;
	}

	internal static void WriteArtifact(BinaryWriter writer, CompileOutcome artifact)
	{
		writer.Write(artifact.Bytes.Length);
		writer.Write(artifact.Bytes);
		writer.Write(artifact.ConsoleApp);
		WriteStrings(writer, artifact.RequiredComponents);
		writer.Write(artifact.SupportFiles.Length);
		foreach (var file in artifact.SupportFiles)
		{
			writer.Write(file.Source);
			writer.Write(file.RelativePath);
		}
	}

	internal static CompileOutcome ReadArtifact(BinaryReader reader)
	{
		var bytes = CompiledUnitFormat.ReadBytes(reader, CompiledUnitFormat.MaximumArtifactBytes);
		if (bytes.Length == 0) throw new InvalidDataException("Invalid compiled artifact length.");
		var consoleApp = reader.ReadBoolean();
		var requiredComponents = ReadStrings(reader);
		var count = reader.ReadInt32();
		if (count is < 0 or > MaximumItems) throw new InvalidDataException("Invalid compiled support-file count.");
		var supportFiles = new ScriptSupportFile[count];
		for (var i = 0; i < supportFiles.Length; i++)
		{
			supportFiles[i] = new(reader.ReadString(), reader.ReadString());
		}
		return new() { Bytes = bytes, ConsoleApp = consoleApp, RequiredComponents = requiredComponents, SupportFiles = supportFiles };
	}

	/// <summary>Writes a request and the original loaded graph an import binds.</summary>
	internal static void WriteRequest(BinaryWriter writer, ScriptCompileRequest request)
	{
		var fromStdin = request.SourceText != null;
		writer.Write(fromStdin);
		writer.Write(fromStdin ? request.SourceText : request.ScriptPath == null ? "" : Path.GetFullPath(request.ScriptPath));
		writer.Write(request.CompilationName != null);
		if (request.CompilationName != null)
			writer.Write(request.CompilationName);
		writer.Write(request.IncludeDirectory ?? "");
		WriteStrings(writer, request.Defines);
		WriteStrings(writer, request.AdditionalComponents);
		WriteStrings(writer, request.ExcludedComponents);
		writer.Write(request.CodePage);
		writer.Write(request.IncludeFile ?? "");
		writer.Write(request.DebugInstrumentation);
		writer.Write(request.ReportUnitReuse);
		writer.Write(request.AllowPackageRestore);
		writer.Write(request.RefreshStore);
		writer.Write((int)request.Output);
		writer.Write(string.IsNullOrEmpty(request.OutputDirectory) ? "" : Path.GetFullPath(request.OutputDirectory));
		var import = request.Import;
		writer.Write(import != null);
		if (import == null)
			return;
		writer.Write(import.ModuleName);
		writer.Write(import.Importer ?? "");
		writer.Write(import.ScriptPath ?? "");
		writer.Write(import.Ahk != null);
		if (import.Ahk != null)
		{
			writer.Write(import.Ahk.InstanceIndex);
			writer.Write(import.Ahk.ModuleSlot);
		}
		writer.Write(import.Caller != null);
		if (import.Caller != null)
		{
			writer.Write(import.Caller.InstanceIndex);
			writer.Write(import.Caller.ModuleSlot);
		}
		// Length-prefixed, so a reader on a pipe decodes it from memory.
		CompiledUnitFormat.WriteBlob(writer, CompiledUnitFormat.Pack(import.Host
			?? throw new InvalidDataException("A runtime import requires the original loaded program.")));
	}

	/// <summary>Reads a request <see cref="WriteRequest"/> wrote, with the receiving host's runtime. A daemon leaves package
	/// restoration to its caller, so it reads a request without that permission.</summary>
	internal static ScriptCompileRequest ReadRequest(BinaryReader reader, string runtimeDirectory, bool leavesRestoreToCaller = false)
	{
		var fromStdin = reader.ReadBoolean();
		var script = reader.ReadString();
		var compilationName = reader.ReadBoolean() ? reader.ReadString() : null;
		var includeDirectory = reader.ReadString();
		var defines = ReadStrings(reader);
		var additional = ReadStrings(reader);
		var excluded = ReadStrings(reader);
		var codePage = reader.ReadInt32();
		var includeFile = reader.ReadString();
		var debugInstrumentation = reader.ReadBoolean();
		var report = reader.ReadBoolean();
		var allowPackageRestore = reader.ReadBoolean() && !leavesRestoreToCaller;
		var refreshStore = reader.ReadBoolean();
		var output = (ScriptCompilationOutput)reader.ReadInt32();
		if (!Enum.IsDefined(output)) throw new InvalidDataException("Unknown compilation output.");
		var outputDirectory = reader.ReadString();
		ScriptImportRequest import = null;
		if (reader.ReadBoolean())
		{
			var moduleName = reader.ReadString();
			var importer = reader.ReadString();
			var scriptPath = reader.ReadString();
			var ahk = reader.ReadBoolean() ? new GraphModuleReference(reader.ReadInt32(), reader.ReadInt32()) : null;
			var caller = reader.ReadBoolean() ? new GraphModuleReference(reader.ReadInt32(), reader.ReadInt32()) : null;
			var host = CompiledUnitFormat.Unpack(CompiledUnitFormat.ReadBytes(reader, CompiledUnitFormat.MaximumArtifactBytes));
			import = new()
			{
				ModuleName = moduleName, Importer = importer.Length == 0 ? null : importer, ScriptPath = scriptPath.Length == 0 ? null : scriptPath,
				Ahk = ahk, Caller = caller, Host = host,
			};
		}
		return new()
		{
			ScriptPath = fromStdin || script.Length == 0 ? null : script,
			SourceText = fromStdin ? script : null,
			CompilationName = compilationName,
			IncludeDirectory = includeDirectory.Length == 0 ? null : includeDirectory,
			Defines = defines,
			AdditionalComponents = additional,
			ExcludedComponents = excluded,
			CodePage = codePage,
			IncludeFile = includeFile,
			DebugInstrumentation = debugInstrumentation,
			ReportUnitReuse = report,
			Import = import,
			RuntimeDirectory = runtimeDirectory,
			Output = output,
			OutputDirectory = outputDirectory.Length == 0 ? null : outputDirectory,
			AllowPackageRestore = allowPackageRestore,
			RefreshStore = refreshStore,
		};
	}
}

internal enum CompileDaemonStatus
{
	Compiled,
	CompileFailed,
	PackageRestoreNeeded,
	Unavailable
}

/// <param name="LabelLevel">On Windows, the level of the lock file's label, or null when it cannot be read.</param>
internal sealed record CompileDaemonOwner(int Pid, string ProcName, long StartStamp, string Pipe, uint? LabelLevel)
{
	private const int MaximumRecordLength = 4096;

	/// <summary>The record in the lock file, or null without one. A file that is not this user's holds none.</summary>
	internal static CompileDaemonOwner Read()
	{
		try
		{
			uint? label = null;
#if WINDOWS
			if (!File.Exists(CompileDaemonProtocol.LockFile))
				return null;
			using var file = new FileStream(CompileDaemonProtocol.LockFile, FileMode.Open, FileAccess.Read, FileShare.Read);
			// Owner and label from the handle the content is read from, as another file can take this one's place at the path.
			if (!CompileDaemonSecurity.IsOwnFile(file.SafeFileHandle))
				return null;
			label = CompileDaemonSecurity.GetLabelLevel(file.SafeFileHandle);
#else
			using var handle = CompileDaemonSecurity.OpenRecord(CompileDaemonProtocol.LockFile);
			if (handle == null)
				return null;
			using var file = new FileStream(handle, FileAccess.Read);
#endif
			using var reader = new StreamReader(file);
			// Whatever is at the path can be of any size.
			var text = new char[MaximumRecordLength];
			var parts = new string(text, 0, reader.ReadBlock(text)).Split('|');
			if (parts.Length >= 4 && int.TryParse(parts[0], out var pid) && long.TryParse(parts[2], out var stamp))
				return new(pid, parts[1], stamp, parts[3], label);
		}
		catch { }
		return null;
	}

	internal static bool IsOwner(string pipeName, int pid, long startStamp) =>
		Read() is { } owner && owner.Pid == pid && owner.StartStamp == startStamp
		&& string.Equals(owner.Pipe, pipeName, StringComparison.Ordinal);
}
