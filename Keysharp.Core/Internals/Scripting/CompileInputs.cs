using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// What a compile reads from outside its request, kept in its launch record (<see cref="LaunchRecord"/>): the bytes of each
/// file it reads, each lookup with its outcome, a lookup that found nothing included, the folders it lists and the values of
/// the environment it asks for. The parser and compiler reach these through the methods here, which outside a recording do
/// only what they name. A launch checks every input again with <see cref="Holds"/>.
/// </summary>
internal sealed class CompileInputs : IDisposable
{
	internal enum Kind : byte
	{
		/// <summary>A file's bytes, as their SHA-256.</summary>
		Content = 1,
		/// <summary>Whether a path names a file.</summary>
		File,
		/// <summary>Whether a path names a folder.</summary>
		Folder,
		/// <summary>The file names a folder's listing gives for a pattern, named as folder, '|' and pattern.</summary>
		Listing,
		/// <summary>A value of the environment, by one of the names <see cref="Evaluate"/> knows.</summary>
		Variable,
		/// <summary>The MVID of an assembly of the build that compiles.</summary>
		Assembly,
		/// <summary>The SHA-256 of the metadata a reference gives the compile, the bytes Roslyn reads.</summary>
		Metadata,
		/// <summary>The SHA-256 of a tray source's portable icon bytes, selected by its path and selector.</summary>
		TrayIcon,
	}

	/// <summary>The folder of the running executable, where the standard library is.</summary>
	internal const string ProcessDirectory = "ProcessDirectory";
	/// <summary>The working directory.</summary>
	internal const string CurrentDirectory = "CurrentDirectory";
	/// <summary>The folder of Keysharp.Core, beside which are the libraries a script is compiled against.</summary>
	internal const string CoreDirectory = "CoreDirectory";
	// An environment variable is named by this prefix and its name.
	private const char EnvironmentPrefix = '%';

	private static readonly AsyncLocal<CompileInputs> current = new();
	private static readonly AsyncLocal<(string ProcessDirectory, string AhkPath, bool? IsCompiled)> callerPaths = new();
	/// <summary>Paths and launch mode inherited from the client while a daemon compiles.</summary>
	internal static (string ProcessDirectory, string AhkPath, bool? IsCompiled) CallerPaths { get => callerPaths.Value; set => callerPaths.Value = value; }
	private readonly CompileInputs outer;
	private readonly Dictionary<(Kind Kind, string Name), string> inputs = [];
	// The text each file read as text decoded to, and the code page it was decoded with, 0 for UTF-8.
	private readonly Dictionary<string, (string Text, int CodePage)> texts = new(StringComparer.Ordinal);
	private readonly Lock sync = new();
	private bool incomplete;

	private CompileInputs(CompileInputs outer) => this.outer = outer;

	/// <summary>Records what the compiles of this flow of execution read until the result is disposed.</summary>
	internal static CompileInputs Start() => current.Value = new CompileInputs(current.Value);

	public void Dispose()
	{
		if (current.Value == this) current.Value = outer;
	}

	/// <summary>Whether every input had one outcome throughout and can be checked again: a pipe, read once, cannot.</summary>
	internal bool IsComplete
	{
		get
		{
			lock (sync) return !incomplete;
		}
	}

	/// <summary>The text of each file read as text, by its recorded path, with the code page it was decoded with.</summary>
	internal IReadOnlyDictionary<string, (string Text, int CodePage)> Texts
	{
		get
		{
			lock (sync) return new Dictionary<string, (string Text, int CodePage)>(texts, StringComparer.Ordinal);
		}
	}

	internal (Kind Kind, string Name, string Value)[] Entries
	{
		get
		{
			lock (sync) return [.. inputs.Select(entry => (entry.Key.Kind, entry.Key.Name, entry.Value))];
		}
	}

	internal static void Replay(IEnumerable<(Kind Kind, string Name, string Value)> entries,
		IReadOnlyDictionary<string, (string Text, int CodePage)> sourceTexts, bool complete = true)
	{
		if (!complete) Incomplete();
		foreach (var entry in entries) Add(entry.Kind, entry.Name, entry.Value);
		if (current.Value is { } recording)
			lock (recording.sync)
				foreach (var text in sourceTexts) recording.texts[text.Key] = text.Value;
	}

	private static void Add(Kind kind, string name, string value)
	{
		if (current.Value is not { } recording) return;
		lock (recording.sync)
			if (!recording.inputs.TryAdd((kind, name), value) && recording.inputs[(kind, name)] != value)
				recording.incomplete = true;
	}

	private static void Incomplete()
	{
		if (current.Value is not { } recording) return;
		lock (recording.sync) recording.incomplete = true;
	}

	// A recorded path is full. One relative to the working directory records that too.
	internal static string ResolvePath(string path)
	{
		try
		{
			if (Path.IsPathFullyQualified(path)) return path;
			_ = Variable(CurrentDirectory);
			return Path.GetFullPath(path);
		}
		catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or SecurityException)
		{
			return path;
		}
	}

	internal static bool FileExists(string path)
	{
		var exists = System.IO.File.Exists(path);
		if (current.Value != null) Add(Kind.File, ResolvePath(path), exists ? "1" : "0");
		return exists;
	}

	internal static bool DirectoryExists(string path)
	{
		var exists = Directory.Exists(path);
		if (current.Value != null) Add(Kind.Folder, ResolvePath(path), exists ? "1" : "0");
		return exists;
	}

	/// <summary>Reads a file's text as <see cref="System.IO.File.ReadAllText(string, Encoding)"/> does.</summary>
	internal static string ReadAllText(string path, Encoding encoding = null)
	{
		if (current.Value == null || path.IsNamedPipe())
		{
			if (current.Value != null) Incomplete();
			using var source = new StreamReader(FilePaths.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read), encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
			return source.ReadToEnd();
		}
		var bytes = ReadRecorded(path);
		var name = ResolvePath(path);
		Add(Kind.Content, name, Hash(bytes));
		string text;
		using (var reader = new StreamReader(new MemoryStream(bytes, writable: false), encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
			text = reader.ReadToEnd();
		if (current.Value is { } recording)
			lock (recording.sync) recording.texts[name] = (text, encoding == null || encoding.CodePage == Encoding.UTF8.CodePage ? 0 : encoding.CodePage);
		return text;
	}

	// A file that cannot be read leaves no content to compare later, and an optional include goes on without it. A pipe
	// or device gives its bytes once, so a later launch could not compare them either.
	private static byte[] ReadRecorded(string path)
	{
		try
		{
			using var file = FilePaths.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
			if (!file.CanSeek || file.Length == 0)
			{
				using var stream = new MemoryStream();
				file.CopyTo(stream);
				if (!file.CanSeek || stream.Length != 0) Incomplete();
				return stream.ToArray();
			}
			var bytes = new byte[file.Length];
			var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
			return read == bytes.Length ? bytes : bytes[..read];
		}
		catch
		{
			Incomplete();
			throw;
		}
	}

	internal static byte[] ReadAllBytes(string path)
	{
		var bytes = ReadRecorded(path);
		if (current.Value != null)
		{
			if (path.IsNamedPipe()) Incomplete();
			else Add(Kind.Content, ResolvePath(path), Hash(bytes));
		}
		return bytes;
	}

	/// <summary>Records the same portable bytes the manifest embeds, rather than a separate read of their source.</summary>
	internal static void TrayIcon(string path, long? number, string resource, byte[] bytes)
	{
		if (current.Value == null) return;
		path = ResolvePath(path);
		if (path.IsNamedPipe() || !Path.IsPathFullyQualified(path))
		{
			Incomplete();
			return;
		}
		var selector = resource != null ? "R" + resource : number.HasValue
			? "N" + number.Value.ToString(CultureInfo.InvariantCulture) : "D";
		// A length-prefixed path leaves resource names free to contain punctuation, including the separator.
		Add(Kind.TrayIcon, path.Length.ToString(CultureInfo.InvariantCulture) + ":" + path + selector, Hash(bytes));
	}

	internal static string[] GetFiles(string directory, string pattern)
	{
		try
		{
			var found = Directory.GetFiles(directory, pattern);
			if (current.Value != null) Add(Kind.Listing, ResolvePath(directory) + "|" + pattern, Listing(found));
			return found;
		}
		catch
		{
			Incomplete();
			throw;
		}
	}

	/// <summary>A value of the environment the compile depends on: <see cref="ProcessDirectory"/>, <see cref="CurrentDirectory"/>,
	/// '%' and an environment variable's name, or a built-in variable a directive path may name. Null when it has none.</summary>
	internal static string Variable(string name)
	{
		var value = Evaluate(name);
		Add(Kind.Variable, name, value);
		return value;
	}

	/// <summary>The environment variable <paramref name="name"/>, as <see cref="Variable"/> records it.</summary>
	internal static string EnvironmentVariable(string name) => Variable(EnvironmentPrefix + name);

	private static string Evaluate(string name)
	{
		try
		{
			return name switch
			{
				ProcessDirectory => CallerPaths.ProcessDirectory ?? Path.GetDirectoryName(Environment.ProcessPath),
				CurrentDirectory => Directory.GetCurrentDirectory(),
				CoreDirectory => Path.GetDirectoryName(DeploymentPaths.CorePath),
				_ when name.Equals("A_AhkPath", StringComparison.OrdinalIgnoreCase) && CallerPaths.AhkPath is { } path => path,
				_ when name.Equals("A_IsCompiled", StringComparison.OrdinalIgnoreCase) && CallerPaths.IsCompiled is { } compiled => compiled.ToString(),
				// The daemon sets a variable its caller lacks to an empty value, which a search reads as unset too.
				_ when name.Length > 1 && name[0] == EnvironmentPrefix => Environment.GetEnvironmentVariable(name[1..]) is { Length: > 0 } value ? value : null,
				_ => PathVariables.SystemValue(name),
			};
		}
		catch
		{
			return null;
		}
	}

	private static string Listing(string[] files) => string.Join("\n", files.Select(Path.GetFileName));

	/// <summary>The bytes of the file <paramref name="name"/> when their hash is still <paramref name="value"/>, or null.</summary>
	internal static byte[] Bytes(string name, string value)
	{
		try
		{
			var bytes = System.IO.File.ReadAllBytes(name);
			return Hash(bytes) == value ? bytes : null;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
		{
			return null;
		}
	}

	/// <summary>Whether input <paramref name="name"/> of <paramref name="kind"/> still has <paramref name="value"/>.</summary>
	internal static bool Holds(Kind kind, string name, string value)
	{
		try
		{
			switch (kind)
			{
				case Kind.Content:
					return Hash(System.IO.File.ReadAllBytes(name)) == value;
				case Kind.File:
					return (System.IO.File.Exists(name) ? "1" : "0") == value;
				case Kind.Folder:
					return (Directory.Exists(name) ? "1" : "0") == value;
				case Kind.Listing:
					var bar = name.LastIndexOf('|');
					return bar > 0 && Listing(Directory.GetFiles(name[..bar], name[(bar + 1)..])) == value;
				case Kind.Variable:
					return Evaluate(name) == value;
				case Kind.Assembly:
					using (var pe = new PEReader(new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1)))
					{
						var reader = pe.GetMetadataReader();
						return reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString() == value;
					}
				case Kind.Metadata:
					return MetadataHash(name) == value;
				case Kind.TrayIcon:
					return TrayIconHolds(name, value);
				default:
					return false;
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
			or BadImageFormatException or InvalidOperationException or SecurityException)
		{
			return false;
		}
	}

	private static bool TrayIconHolds(string name, string value)
	{
		if (name == null || value?.Length != 64 || value.Any(c => !char.IsAsciiHexDigit(c) || c is >= 'a' and <= 'f')) return false;
		var colon = name.IndexOf(':');
		if (colon is <= 0 or > 10 || name[0] == '0'
			|| !int.TryParse(name.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
			|| length < 1 || length >= name.Length - colon - 1) return false;
		var path = name.Substring(colon + 1, length);
		if (!Path.IsPathFullyQualified(path) || path.IsNamedPipe()) return false;
		var encoded = name.AsSpan(colon + 1 + length);
		object selector;
		switch (encoded[0])
		{
			case 'D' when encoded.Length == 1:
				selector = null;
				break;
			case 'N' when long.TryParse(encoded[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
				&& number != 0 && encoded[1..].SequenceEqual(number.ToString(CultureInfo.InvariantCulture)):
				selector = number;
				break;
			case 'R' when !encoded[1..].Trim().IsEmpty
				&& !long.TryParse(encoded[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out _):
				selector = encoded[1..].ToString();
				break;
			default:
				return false;
		}
		var bytes = Keysharp.Internals.Images.ImageHelper.LoadIconSetBytes(path, selector);
		return bytes is { Length: > 0 } && Hash(bytes) == value;
	}

	private static unsafe string MetadataHash(string path)
	{
		using var pe = new PEReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1));
		var metadata = pe.GetMetadata();
		return Hash(new ReadOnlySpan<byte>(metadata.Pointer, metadata.Length));
	}

	/// <summary>The SHA-256 of <paramref name="bytes"/> as a content or metadata input holds it.</summary>
	internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

	/// <summary>The SHA-256 of <paramref name="text"/>'s UTF-16 code units, which the parser's and lowerer's cache keys hold.</summary>
	internal static string Hash(string text) => Hash(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()));
}
