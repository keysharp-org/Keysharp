using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The names compiled units are written with and loaded under. A canonical image names itself and each of its dependency
/// slots by placeholders of its own vocabulary, a hash of what it was emitted from: an assembly name and a namespace each.
/// Loading writes the names of the instances over them. Every character of a name but the first is a digit, so no other
/// metadata string, which an identifier or file name is, can be stored as a tail of one and be rewritten with it.
/// </summary>
public static class UnitNames
{
	/// <summary>The width of a placeholder and of an instance's name: a letter, 20 digits of vocabulary and 5 of slot.</summary>
	public const int Width = 26;
	internal const char AssemblyKind = 'A', NamespaceKind = 'N', InstanceKind = 'K';
	private static readonly HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Lock usedLock = new();

	/// <summary>A unit's vocabulary, from its CodeId.</summary>
	public static ulong Vocabulary(string codeId) =>
		BinaryPrimitives.ReadUInt64BigEndian(Convert.FromHexString(codeId.AsSpan(0, 16)));

	/// <summary>The assembly name a unit is compiled under (slot 0) or references dependency slot <c>slot - 1</c> by. A slot
	/// wider than <see cref="Width"/> can take a longer name, as a program's own does (D24).</summary>
	public static string AssemblyPlaceholder(ulong vocabulary, int slot, int width = Width) =>
		Placeholder(AssemblyKind, vocabulary, slot) + new string('0', Math.Max(0, width - Width));

	/// <summary>The namespace of a unit's types (slot 0) or of those of dependency slot <c>slot - 1</c>.</summary>
	public static string NamespacePlaceholder(ulong vocabulary, int slot) => Placeholder(NamespaceKind, vocabulary, slot);

	private static string Placeholder(char kind, ulong vocabulary, int slot) => string.Create(CultureInfo.InvariantCulture,
		$"{kind}{vocabulary:D20}{slot:D5}");

	/// <summary>The slot a placeholder of <paramref name="vocabulary"/> names, 0 being the unit itself, or -1.</summary>
	internal static int SlotOf(ReadOnlySpan<byte> name, char kind, ulong vocabulary)
	{
		if (name.Length < Width || name[0] != kind) return -1;
		Span<byte> head = stackalloc byte[21];
		head[0] = (byte)kind;
		_ = vocabulary.TryFormat(head[1..], out _, "D20", CultureInfo.InvariantCulture);
		if (!name.StartsWith(head)) return -1;
		var slot = 0;
		foreach (var digit in name.Slice(21, 5))
		{
			if (digit is < (byte)'0' or > (byte)'9') return -1;
			slot = slot * 10 + digit - '0';
		}
		foreach (var padding in name[Width..])
			if (padding != '0') return -1;
		return slot;
	}

	/// <summary>
	/// A name for an instance of <paramref name="logical"/>, which no assembly of this process has had, also after a failed
	/// load: the CLR keeps what it bound a name to.
	/// </summary>
	public static string NewInstanceName(string logical)
	{
		var hash = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(logical ?? "")));
		lock (usedLock)
			for (var serial = 0; serial < 100_000; serial++)
			{
				var name = string.Create(CultureInfo.InvariantCulture, $"{InstanceKind}{hash:D20}{serial:D5}");
				if (used.Add(name)) return name;
			}
		throw new InvalidOperationException("Too many instances of one compiled file in this process.");
	}

	/// <summary>Records names a loaded file carries, so no instance is given one of them later.</summary>
	internal static void Reserve(IEnumerable<string> names)
	{
		lock (usedLock)
			foreach (var name in names)
				_ = used.Add(name);
	}

	/// <summary>Whether an assembly has a name this process gave or reserved for compiled code.</summary>
	public static bool IsUnitName(string name)
	{
		if (string.IsNullOrEmpty(name)) return false;
		lock (usedLock)
			return used.Contains(name);
	}
}

/// <summary>
/// Writes names over a compiled unit's placeholders, in one pass over its metadata and nothing else: its own assembly
/// name, its assembly references, the namespaces of its type definitions and references, and type names serialized in
/// attribute, marshalling and security blobs. A linked image also gets version 0.0.0.0, which every reference asks for,
/// and an MVID of its name and content, as the CLR returns the assembly it has for an equal name and MVID.
/// </summary>
public static class UnitLinker
{
	/// <summary>What an instance is known by: its assembly's name and its types' namespace.</summary>
	public readonly record struct Identity(string AssemblyName, string Namespace);

	/// <summary>
	/// The image to load for an instance of <paramref name="image"/>, a unit of <paramref name="vocabulary"/>: the instance
	/// is <paramref name="self"/>, and dependency slot n binds <paramref name="slots"/>[n].
	/// </summary>
	public static byte[] Link(byte[] image, ulong vocabulary, Identity self, IReadOnlyList<Identity> slots)
	{
		var bytes = (byte[])image.Clone();
		using var pe = new PEReader(new MemoryStream(image, writable: false));
		var reader = pe.GetMetadataReader();
		var metadata = pe.PEHeaders.MetadataStartOffset;
		var strings = metadata + reader.GetHeapMetadataOffset(HeapIndex.String);
		var stringsEnd = strings + reader.GetHeapSize(HeapIndex.String);
		var written = new HashSet<int>();

		Identity Bound(int slot) => slot == 0 ? self : slot - 1 < slots.Count ? slots[slot - 1]
			: throw new InvalidDataException($"The compiled unit names dependency slot {slot - 1}, which nothing binds.");

		void WriteString(int at, string value) => WriteHeapString(image, bytes, strings, stringsEnd, at, value);

		void Name(StringHandle handle, char kind, bool always)
		{
			if (handle.IsNil) return;
			var at = strings + MetadataTokens.GetHeapOffset(handle);
			if (!written.Add(at)) return;
			var end = Array.IndexOf(image, (byte)0, at, stringsEnd - at);
			var slot = UnitNames.SlotOf(image.AsSpan(at, (end < 0 ? stringsEnd : end) - at), kind, vocabulary);
			if (always && slot < 0) slot = 0;
			if (slot < 0) return;
			var identity = Bound(slot);
			WriteString(at, kind == UnitNames.NamespaceKind ? identity.Namespace : identity.AssemblyName);
		}

		Name(reader.GetAssemblyDefinition().Name, UnitNames.AssemblyKind, always: true);
		foreach (var handle in reader.AssemblyReferences)
			Name(reader.GetAssemblyReference(handle).Name, UnitNames.AssemblyKind, always: false);
		foreach (var handle in reader.TypeDefinitions)
			Name(reader.GetTypeDefinition(handle).Namespace, UnitNames.NamespaceKind, always: false);
		foreach (var handle in reader.TypeReferences)
			Name(reader.GetTypeReference(handle).Namespace, UnitNames.NamespaceKind, always: false);

		var blobs = metadata + reader.GetHeapMetadataOffset(HeapIndex.Blob);
		var seen = new HashSet<BlobHandle>();
		void Blob(BlobHandle handle)
		{
			if (handle.IsNil || !seen.Add(handle)) return;
			var content = reader.GetBlobReader(handle);
			var length = content.Length;
			var body = blobs + MetadataTokens.GetHeapOffset(handle) + (length < 0x80 ? 1 : length < 0x4000 ? 2 : 4);
			LinkSerializedNames(image, bytes, body, length, vocabulary, Bound);
		}
		foreach (var handle in reader.CustomAttributes)
			Blob(reader.GetCustomAttribute(handle).Value);
		foreach (var handle in reader.FieldDefinitions)
			Blob(reader.GetFieldDefinition(handle).GetMarshallingDescriptor());
		for (var row = 1; row <= reader.GetTableRowCount(TableIndex.Param); row++)
			Blob(reader.GetParameter(MetadataTokens.ParameterHandle(row)).GetMarshallingDescriptor());
		foreach (var handle in reader.DeclarativeSecurityAttributes)
			Blob(reader.GetDeclarativeSecurityAttribute(handle).PermissionSet);

		// The version: four 16-bit fields after the hash algorithm.
		bytes.AsSpan(metadata + reader.GetTableMetadataOffset(TableIndex.Assembly) + 4, 8).Clear();

		var mvidHandle = reader.GetModuleDefinition().Mvid;
		var mvid = metadata + reader.GetHeapMetadataOffset(HeapIndex.Guid) + (MetadataTokens.GetHeapOffset(mvidHandle) - 1) * 16;
		var identity = SHA256.HashData([.. Encoding.UTF8.GetBytes(self.AssemblyName), .. image.AsSpan(mvid, 16)]);
		identity.AsSpan(0, 16).CopyTo(bytes.AsSpan(mvid));
		return bytes;
	}

	/// <summary>
	/// A program's own image under its name: <paramref name="name"/> written over the placeholder its assembly was emitted
	/// under, which its units reference it by and which is as wide as the widest of its names (D24).
	/// </summary>
	public static byte[] WriteName(byte[] image, string name)
	{
		var bytes = (byte[])image.Clone();
		using var pe = new PEReader(new MemoryStream(image, writable: false));
		var reader = pe.GetMetadataReader();
		var strings = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.String);
		WriteHeapString(image, bytes, strings, strings + reader.GetHeapSize(HeapIndex.String),
			strings + MetadataTokens.GetHeapOffset(reader.GetAssemblyDefinition().Name), name);
		return bytes;
	}

	// A name written over a heap entry, padded with NULs: the entry ends at its first NUL, and the run of NULs after it, but
	// the last, is what a wider slot reserved. The layout is read from the image as it was emitted.
	private static void WriteHeapString(byte[] image, byte[] bytes, int strings, int stringsEnd, int at, string value)
	{
		var end = at;
		while (end < stringsEnd && image[end] != 0) end++;
		while (end + 1 < stringsEnd && image[end + 1] == 0) end++;
		var encoded = Encoding.UTF8.GetBytes(value);
		if (encoded.Length > end - at)
			throw new InvalidDataException($"The name '{value}' is wider than the slot it is written into.");
		if (at > strings && image[at - 1] != 0)
			throw new InvalidDataException("A compiled unit's name shares its storage with another string.");
		bytes.AsSpan(at, end - at).Clear();
		encoded.CopyTo(bytes, at);
	}

	/// <summary>
	/// Type names serialized in a blob, which name a namespace at the start of a type name and an assembly after ", " and
	/// before ", Version=". A namespace takes the instance's at its width; an assembly name, escaped as a type name's
	/// assembly part is, is padded with spaces, which the parser of such names drops.
	/// </summary>
	private static void LinkSerializedNames(byte[] image, byte[] bytes, int body, int length, ulong vocabulary, Func<int, Identity> bound)
	{
		var content = image.AsSpan(body, length);
		for (var at = 0; at <= length - UnitNames.Width; at++)
		{
			var kind = content[at];
			if (kind is not ((byte)UnitNames.AssemblyKind or (byte)UnitNames.NamespaceKind)) continue;
			var end = at + UnitNames.Width;
			if (kind == UnitNames.AssemblyKind)
				while (end < length && content[end] == '0') end++;
			var slot = UnitNames.SlotOf(content[at..end], (char)kind, vocabulary);
			if (slot < 0) continue;
			if (kind == UnitNames.NamespaceKind)
			{
				if (end >= length || content[end] != '.') continue;
				Encoding.ASCII.GetBytes(bound(slot).Namespace).CopyTo(bytes, body + at);
			}
			else
			{
				if (at < 2 || content[at - 2] != ',' || content[at - 1] != ' ' || !content[end..].StartsWith(", Version="u8)) continue;
				var name = Encoding.UTF8.GetBytes(EscapeAssemblyName(bound(slot).AssemblyName));
				if (name.Length > end - at)
					throw new InvalidDataException($"The name '{bound(slot).AssemblyName}' is wider than the slot it is written into.");
				bytes.AsSpan(body + at, end - at).Fill((byte)' ');
				name.CopyTo(bytes, body + at);
			}
			at = end - 1;
		}
	}

	/// <summary>An assembly name as the assembly part of a serialized type name spells it.</summary>
	public static string EscapeAssemblyName(string name)
	{
		var escaped = new StringBuilder(name.Length);
		foreach (var c in name)
		{
			if (c is ',' or '=' or '"' or '\'' or '\\' or '[' or ']' or '+' or '&' or '*') escaped.Append('\\');
			escaped.Append(c);
		}
		return escaped.ToString();
	}
}
