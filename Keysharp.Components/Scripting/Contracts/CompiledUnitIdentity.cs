using System;
using System.Collections.Immutable;
using System.Reflection;

namespace Keysharp.Components.Scripting;

/// <summary>The immutable definition and dependency-slot identities of compiled units. Public signing supplies identity, not trust.</summary>
public static class CompiledUnitIdentity
{
	public const string Prefix = "KSU_";
	// A same-named dependency must miss the context's own assembly before its slot resolver runs.
	public static Version CanonicalVersion { get; } = new(0, 0, 0, 0);
	// The fixed public-signing key and its token identify compiled units.
	public static ImmutableArray<byte> PublicKey { get; } =
	[
		0x00, 0x24, 0x00, 0x00, 0x04, 0x80, 0x00, 0x00, 0x94, 0x00, 0x00, 0x00, 0x06, 0x02, 0x00, 0x00,
		0x00, 0xA4, 0x00, 0x00, 0x52, 0x53, 0x41, 0x31, 0x00, 0x04, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00,
		0xB1, 0xA5, 0x7E, 0x28, 0x71, 0xEB, 0xAF, 0x29, 0xA9, 0x7C, 0x7E, 0xBC, 0x91, 0xC7, 0x5B, 0xD9,
		0xB5, 0xE1, 0x11, 0xE3, 0x01, 0xCE, 0xB0, 0xF6, 0x3F, 0xD4, 0xD7, 0x64, 0x8B, 0x8D, 0x69, 0xCD,
		0x7C, 0xB4, 0x6F, 0x0A, 0x8E, 0x45, 0xD2, 0x21, 0x08, 0x60, 0xFB, 0x1E, 0x5B, 0xE4, 0xD6, 0x62,
		0x4B, 0x11, 0x8A, 0x08, 0xD9, 0x73, 0x5E, 0x0E, 0x5E, 0x15, 0x85, 0x0D, 0x11, 0xD1, 0xAE, 0x25,
		0xF6, 0x06, 0x91, 0x89, 0x4C, 0x0E, 0x63, 0xC8, 0xB0, 0xA2, 0xC0, 0x32, 0xBA, 0x6B, 0x07, 0x8B,
		0xF4, 0xEB, 0x59, 0x19, 0x31, 0x41, 0x96, 0xF3, 0x49, 0xB2, 0xD2, 0x77, 0xFB, 0x5A, 0xD3, 0xB3,
		0x49, 0xBD, 0xB4, 0xF3, 0xD9, 0x92, 0x8E, 0xF4, 0xCF, 0x05, 0x8F, 0xA5, 0xC3, 0x81, 0x5B, 0x43,
		0xDF, 0x41, 0x3B, 0xAE, 0x76, 0xCC, 0xB4, 0x75, 0x55, 0x30, 0xB8, 0x47, 0xF1, 0xEA, 0x47, 0xAC,
	];
	public static ImmutableArray<byte> PublicKeyToken { get; } = [0xC5, 0x0A, 0x01, 0x69, 0x04, 0xA4, 0x44, 0xF4];

	/// <summary>A unit's assembly name, from its NameId.</summary>
	public static string CanonicalName(string nameId)
	{
		if (nameId?.Length != 64 || !IsHex(nameId)) throw new ArgumentException("Invalid compiled-unit name id.", nameof(nameId));
		return Prefix + nameId.ToUpperInvariant();
	}

	public static bool IsUnitName(string name) => name?.Length == Prefix.Length + 64
		&& name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && IsHex(name.AsSpan(Prefix.Length));

	public static bool HasUnitKey(ReadOnlySpan<byte> publicKeyOrToken) =>
		publicKeyOrToken.SequenceEqual(PublicKey.AsSpan()) || publicKeyOrToken.SequenceEqual(PublicKeyToken.AsSpan());

	public static bool HasUnitKey(AssemblyName identity)
	{
		var key = identity.GetPublicKey();
		return key is { Length: > 0 } ? HasUnitKey(key) : HasUnitKey(identity.GetPublicKeyToken());
	}

	public static Version SlotVersion(int slot)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(slot);
		return new(65533, 65534, 10000 + slot / 55535, 10000 + slot % 55535);
	}

	public static bool TryGetSlotVersion(Version version, out int slot)
	{
		slot = -1;
		if (version is not { Major: 65533, Minor: 65534, Build: >= 10000 and <= 65534, Revision: >= 10000 and <= 65534 }) return false;
		var value = (long)(version.Build - 10000) * 55535 + version.Revision - 10000;
		if (value > int.MaxValue) return false;
		slot = (int)value;
		return true;
	}

	public static AssemblyName DependencyName(string nameId, int slot)
	{
		var name = new AssemblyName { Name = CanonicalName(nameId), Version = SlotVersion(slot), CultureName = "" };
		name.SetPublicKeyToken(PublicKeyToken.AsSpan().ToArray());
		return name;
	}

	private static bool IsHex(ReadOnlySpan<char> value)
	{
		foreach (var character in value)
			if (!Uri.IsHexDigit(character)) return false;
		return true;
	}

}
