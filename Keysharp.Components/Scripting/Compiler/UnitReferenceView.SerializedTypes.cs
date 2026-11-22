using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Keysharp.Components.Scripting;

namespace Keysharp.Compilation;


internal static partial class UnitReferenceView
{
	internal static class NativeMarshallingTypeName
	{
		internal const int SafeArray = 0x1D;
		internal const int CustomMarshaler = 0x2C;
		internal static (int Start, int Length)? Read(BlobReader descriptor)
		{
			var nativeType = descriptor.ReadCompressedInteger();
			(int Start, int Length)? managed;
			switch (nativeType)
			{
				case CustomMarshaler:
					_ = ReadString(ref descriptor); // GUID and native type name are not managed type identities.
					_ = ReadString(ref descriptor);
					managed = ReadString(ref descriptor);
					_ = ReadString(ref descriptor); // The cookie is user data.
					break;
				case SafeArray:
					if (descriptor.RemainingBytes == 0)
						return null;
					_ = descriptor.ReadCompressedInteger(); // Optional VarEnum subtype precedes the managed type.
					if (descriptor.RemainingBytes == 0)
						return null;
					managed = ReadString(ref descriptor);
					break;
				default:
					return null;
			}

			if (descriptor.RemainingBytes != 0)
				throw new BadImageFormatException("Unexpected data after a native marshalling descriptor.");
			return managed is { Length: > 0 } ? managed : null;
		}

		private static (int Start, int Length)? ReadString(ref BlobReader reader)
		{
			if (reader.ReadByte() == 0xFF)
				return null;
			reader.Offset--;
			var length = reader.ReadCompressedInteger();
			var start = reader.Offset;
			if (length > reader.RemainingBytes)
				throw new BadImageFormatException("A native marshalling string exceeds its descriptor.");
			reader.Offset += length;
			return (start, length);
		}
	}

	private static string RemapTypeName(ReadOnlySpan<byte> text, IReadOnlyDictionary<(string Name, Version Version), Version> versions)
	{
		var parser = new SerializedTypeNameParser(text);
		if (!parser.Parse())
			throw new BadImageFormatException("Invalid serialized type name.");
		string output = null;
		foreach (var (start, length) in parser.Assemblies.OrderByDescending(entry => entry.Start))
		{
			var name = Encoding.UTF8.GetString(text.Slice(start, length));
			if (!versions.Keys.Any(identity => identity.Name == name))
				continue;
			var after = text[(start + length)..];
			var versionKey = after.IndexOf(", Version="u8);
			if (versionKey < 0)
				throw new BadImageFormatException("A serialized unit type has no version.");
			var versionStart = start + length + versionKey + 10;
			var versionEnd = versionStart;
			while (versionEnd < text.Length && (text[versionEnd] == '.' || text[versionEnd] is >= (byte)'0' and <= (byte)'9'))
				versionEnd++;
			var oldVersion = Version.Parse(Encoding.ASCII.GetString(text[versionStart..versionEnd]));
			if (!versions.TryGetValue((name, oldVersion), out var replacement))
				throw new InvalidDataException($"The serialized unit identity {name}, Version={oldVersion} has no consumer slot.");
			output ??= Encoding.UTF8.GetString(text);
			// Assembly version text is ASCII; use decoded prefix lengths for names containing non-ASCII characters.
			var decodedStart = Encoding.UTF8.GetCharCount(text[..versionStart]);
			var decodedEnd = Encoding.UTF8.GetCharCount(text[..versionEnd]);
			output = output[..decodedStart] + replacement + output[decodedEnd..];
		}

		return output;
	}

	/// <summary>Decodes custom-attribute values to find assembly names inside their serialized type names.</summary>
	private sealed class AttributeScanner(MetadataReader reader, byte[] image, int blobsStart, AssemblyName selfIdentity,
		IReadOnlyDictionary<(string Name, Version Version), Version> versions,
		Func<AssemblyName, string, PrimitiveTypeCode?> resolveEnum)
	{
		private readonly Dictionary<string, TypeDefinitionHandle> definitions = Definitions(reader);
		private List<(int Offset, int Length, byte[] Replacement)> found;
		private int contentStart;
		private ReadOnlyMemory<byte> content;
		internal List<(int Offset, int Length, byte[] Replacement)> Scan(CustomAttributeHandle handle)
		{
			var attribute = reader.GetCustomAttribute(handle);
			var heapOffset = MetadataTokens.GetHeapOffset(attribute.Value);
			var first = image[blobsStart + heapOffset];
			contentStart = blobsStart + heapOffset + ((first & 0x80) == 0 ? 1 : (first & 0xC0) == 0x80 ? 2 : 4);
			content = image.AsMemory(contentStart, reader.GetBlobReader(attribute.Value).Length);
			found = [];
			var row = MetadataTokens.GetRowNumber(handle);
			Decode(attribute);
			return found;
		}

		private void Decode(CustomAttribute attribute)
		{
			var (signature, genericArguments) = Constructor(attribute.Constructor);
			var header = signature.ReadSignatureHeader();
			if (header.Kind != SignatureKind.Method || !header.IsInstance || header.IsGeneric)
				throw new BadImageFormatException("Invalid attribute constructor signature.");
			var count = signature.ReadCompressedInteger();
			if (signature.ReadSignatureTypeCode() != SignatureTypeCode.Void)
				throw new BadImageFormatException("Attribute constructors return void.");
			var parameters = new ArgumentType[count];
			for (var i = 0; i < count; i++)
				parameters[i] = DecodeType(ref signature, genericArguments);
			var value = reader.GetBlobReader(attribute.Value);
			if (value.ReadUInt16() != 1)
				throw new BadImageFormatException("Invalid custom attribute prolog.");
			foreach (var parameter in parameters)
				ReadValue(ref value, parameter);
			var named = value.ReadUInt16();
			for (var i = 0; i < named; i++)
			{
				if (value.ReadByte() is not (0x53 or 0x54))
					throw new BadImageFormatException("Invalid named custom attribute argument.");
				var type = ReadFieldOrPropertyType(ref value);
				_ = ReadSerializedString(ref value);
				ReadValue(ref value, type);
			}

			if (value.RemainingBytes != 0)
				throw new BadImageFormatException("Unexpected data after the custom attribute value.");
		}

		private (BlobReader Signature, BlobReader[] GenericArguments) Constructor(EntityHandle constructor)
		{
			if (constructor.Kind == HandleKind.MethodDefinition)
				return (reader.GetBlobReader(reader.GetMethodDefinition((MethodDefinitionHandle)constructor).Signature), []);
			if (constructor.Kind != HandleKind.MemberReference)
				throw new BadImageFormatException("Invalid attribute constructor.");
			var reference = reader.GetMemberReference((MemberReferenceHandle)constructor);
			if (reference.Parent.Kind != HandleKind.TypeSpecification)
				return (reader.GetBlobReader(reference.Signature), []);
			// A generic attribute's parameters may be its type parameters; the TypeSpec supplies their arguments.
			var instance = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).Signature);
			if (instance.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
				throw new BadImageFormatException("Invalid generic attribute type.");
			if (instance.ReadByte() != 0x12 || instance.ReadTypeHandle().IsNil)
				throw new BadImageFormatException("Invalid generic attribute class.");
			var count = instance.ReadCompressedInteger();
			if (count <= 0 || count > instance.RemainingBytes)
				throw new BadImageFormatException("Invalid generic attribute argument count.");
			var arguments = new BlobReader[count];
			for (var i = 0; i < arguments.Length; i++)
			{
				arguments[i] = instance;
				SkipSignatureType(ref instance, 0);
			}

			if (instance.RemainingBytes != 0)
				throw new BadImageFormatException("Unexpected data after a generic attribute type.");
			return (reader.GetBlobReader(reference.Signature), arguments);
		}

		private ArgumentType DecodeType(ref BlobReader signature, BlobReader[] genericArguments)
		{
			while (true)
			{
				var code = signature.ReadByte();
				switch (code)
				{
					case >= 0x02 and <= 0x0D:
						return ArgumentType.Primitive(code);
					case 0x0E:
						return ArgumentType.String;
					case 0x1C:
						return ArgumentType.Object;
					case 0x12:
						return IsSystemType(signature.ReadTypeHandle()) ? ArgumentType.Type : ArgumentType.Invalid;
					case 0x11:
						return ArgumentType.Enum(EnumSize(signature.ReadTypeHandle()));
					case 0x1D:
						return ArgumentType.Array(DecodeType(ref signature, genericArguments));
					// An enum nested in a generic class, such as Outer<int>.E, is an instance of that generic enum. Its type
					// arguments cannot change the underlying type, which the definition's value__ field declares.
					case 0x15:
						var category = signature.ReadByte();
						if (category is not (0x11 or 0x12))
							throw new BadImageFormatException("Invalid generic type category.");
						var definition = signature.ReadTypeHandle();
						SkipGenericArguments(ref signature, 0);
						return category == 0x11 ? ArgumentType.Enum(EnumSize(definition)) : ArgumentType.Invalid;
					case 0x13:
						var index = signature.ReadCompressedInteger();
						if (index >= genericArguments.Length)
							throw new BadImageFormatException("Invalid generic parameter.");
						var argument = genericArguments[index];
						return DecodeType(ref argument, []);
					case 0x1F or 0x20:
						_ = signature.ReadTypeHandle();
						continue;
					default:
						return ArgumentType.Invalid;
				}
			}
		}

		private static void SkipGenericArguments(ref BlobReader signature, int depth)
		{
			var count = signature.ReadCompressedInteger();
			if (count <= 0 || count > signature.RemainingBytes)
				throw new BadImageFormatException("Invalid generic argument count.");
			for (var i = 0; i < count; i++)
				SkipSignatureType(ref signature, depth + 1);
		}

		// Generic arguments may be arbitrary structs; their signatures say nothing about attribute value widths.
		private static void SkipSignatureType(ref BlobReader signature, int depth, bool allowVoid = false)
		{
			if (depth > 128)
				throw new BadImageFormatException("Generic argument signature is too deeply nested.");
			while (true)
			{
				var code = signature.ReadByte();
				switch (code)
				{
					case 0x01 when allowVoid:
					case >= 0x02 and <= 0x0E:
					case 0x16 or 0x18 or 0x19 or 0x1C:
						return;
					case 0x11 or 0x12:
						SkipHandle(ref signature);
						return;
					case 0x13 or 0x1E:
						_ = signature.ReadCompressedInteger();
						return;
					case 0x1F or 0x20:
						SkipHandle(ref signature);
						continue;
					case 0x0F:
						SkipSignatureType(ref signature, depth + 1, allowVoid: true);
						return;
					case 0x10:
					case 0x1D:
						SkipSignatureType(ref signature, depth + 1);
						return;
					case 0x14:
						SkipSignatureType(ref signature, depth + 1);
						var rank = signature.ReadCompressedInteger();
						if (rank <= 0)
							throw new BadImageFormatException("Invalid generic argument array rank.");
						var sizes = signature.ReadCompressedInteger();
						if (sizes > rank || sizes > signature.RemainingBytes)
							throw new BadImageFormatException("Invalid generic argument array sizes.");
						for (var i = 0; i < sizes; i++)
							_ = signature.ReadCompressedInteger();
						var bounds = signature.ReadCompressedInteger();
						if (bounds > rank || bounds > signature.RemainingBytes)
							throw new BadImageFormatException("Invalid generic argument array bounds.");
						for (var i = 0; i < bounds; i++)
							_ = signature.ReadCompressedSignedInteger();
						return;
					case 0x15:
						if (signature.ReadByte() is not (0x11 or 0x12))
							throw new BadImageFormatException("Invalid generic argument type category.");
						SkipHandle(ref signature);
						SkipGenericArguments(ref signature, depth);
						return;
					case 0x1B:
						var header = signature.ReadSignatureHeader();
						if (header.Kind != SignatureKind.Method || header.IsGeneric && signature.ReadCompressedInteger() <= 0)
							throw new BadImageFormatException("Invalid function pointer signature.");
						var parameters = signature.ReadCompressedInteger();
						if (parameters >= signature.RemainingBytes)
							throw new BadImageFormatException("Invalid function pointer parameter count.");
						SkipSignatureType(ref signature, depth + 1, allowVoid: true);
						var sentinel = false;
						for (var i = 0; i < parameters; i++)
						{
							var next = signature;
							if (next.ReadByte() == 0x41)
							{
								if (sentinel || header.CallingConvention != SignatureCallingConvention.VarArgs)
									throw new BadImageFormatException("Invalid function pointer sentinel.");
								signature = next;
								sentinel = true;
							}

							SkipSignatureType(ref signature, depth + 1);
						}

						return;
					default:
						throw new BadImageFormatException($"Invalid generic argument signature type 0x{code:X2}.");
				}
			}

			static void SkipHandle(ref BlobReader signature)
			{
				if (signature.ReadTypeHandle().IsNil)
					throw new BadImageFormatException("A generic argument signature has a null type handle.");
			}
		}

		private ArgumentType ReadFieldOrPropertyType(ref BlobReader value)
		{
			var code = value.ReadByte();
			return code switch
			{
				>= 0x02 and <= 0x0D => ArgumentType.Primitive(code),
				0x0E => ArgumentType.String,
				0x50 => ArgumentType.Type,
				0x51 => ArgumentType.Object,
				0x55 => ArgumentType.Enum(EnumSize(ReadTypeName(ref value))),
				0x1D => ArgumentType.Array(ReadFieldOrPropertyType(ref value)),
				_ => throw new BadImageFormatException($"Invalid custom attribute type code 0x{code:X2}.")
			};
		}

		private void ReadValue(ref BlobReader value, ArgumentType type)
		{
			switch (type.Kind)
			{
				case ArgumentKind.Primitive:
				case ArgumentKind.Enum:
					value.Offset += type.Size;
					break;
				case ArgumentKind.String:
					_ = ReadSerializedString(ref value);
					break;
				case ArgumentKind.Type:
					_ = ReadTypeName(ref value);
					break;
				case ArgumentKind.Object:
					ReadValue(ref value, ReadFieldOrPropertyType(ref value));
					break;
				case ArgumentKind.Array:
					var count = value.ReadUInt32();
					if (count != uint.MaxValue)
						for (var i = 0u; i < count; i++)
							ReadValue(ref value, type.Element);
					break;
				default:
					throw new BadImageFormatException("Invalid custom attribute parameter type.");
			}
		}

		/// <summary>Reads a serialized type name and records its unit assembly names. Returns the top-level type and assembly.</summary>
		private (string TypeName, AssemblyName Assembly) ReadTypeName(ref BlobReader value)
		{
			var prefixStart = value.Offset;
			if (ReadSerializedString(ref value) is not { } range)
				return (null, null);
			var text = content.Span.Slice(range.Start, range.Length);
			var parser = new SerializedTypeNameParser(text);
			if (!parser.Parse())
				throw new FormatException("Invalid serialized type name.");
			var remapped = RemapTypeName(text, versions);
			if (remapped != null)
			{
				var blob = new BlobBuilder();
				blob.WriteSerializedString(remapped);
				found.Add((prefixStart, value.Offset - prefixStart, blob.ToArray()));
			}

			return (Unescape(text[..parser.TopNameEnd]), parser.TopAssemblyStart is { } start
				? new AssemblyName(Encoding.UTF8.GetString(text[start..]).Trim()) : null);
		}

		private static (int Start, int Length)? ReadSerializedString(ref BlobReader value)
		{
			if (value.ReadByte() == 0xFF)
				return null;
			value.Offset--;
			var length = value.ReadCompressedInteger();
			var start = value.Offset;
			if (length > value.RemainingBytes)
				throw new BadImageFormatException("Serialized string exceeds its custom attribute.");
			value.Offset += length;
			return (start, length);
		}

		private bool IsSystemType(EntityHandle handle) => handle.Kind == HandleKind.TypeReference
			&& reader.GetTypeReference((TypeReferenceHandle)handle) is var reference
			&& reader.StringComparer.Equals(reference.Namespace, "System")
			&& reader.StringComparer.Equals(reference.Name, "Type")
			&& reference.ResolutionScope.Kind == HandleKind.AssemblyReference;
		private int EnumSize(EntityHandle handle)
		{
			if (handle.Kind == HandleKind.TypeDefinition)
				return EnumSize((TypeDefinitionHandle)handle);
			if (handle.Kind != HandleKind.TypeReference)
				throw new BadImageFormatException("Invalid enum type.");
			var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
			var name = Name(reference.Namespace, reference.Name);
			var scope = reference.ResolutionScope;
			while (scope.Kind == HandleKind.TypeReference)
			{
				var outer = reader.GetTypeReference((TypeReferenceHandle)scope);
				name = Name(outer.Namespace, outer.Name) + "+" + name;
				scope = outer.ResolutionScope;
			}

			return scope.Kind switch
			{
				HandleKind.AssemblyReference => EnumSize((name, ReferenceIdentity(reader, (AssemblyReferenceHandle)scope))),
				HandleKind.ModuleDefinition => EnumSize((name, null as AssemblyName)),
				_ => throw new BadImageFormatException("Unsupported enum resolution scope.")
			};
		}

		private int EnumSize((string TypeName, AssemblyName Assembly) type)
		{
			if (type.TypeName == null)
				throw new BadImageFormatException("A null enum type.");
			// Unqualified names resolve in the attribute's own assembly first, then in the core library.
			if ((type.Assembly == null || type.Assembly.Version == selfIdentity.Version && IdentityMatches(type.Assembly, selfIdentity))
				&& definitions.TryGetValue(type.TypeName, out var definition))
				return EnumSize(definition);
			var code = resolveEnum(type.Assembly, type.TypeName) ?? throw new InvalidOperationException($"Cannot determine the underlying type of enum {type.TypeName}.");
			return Size(code);
		}

		private int EnumSize(TypeDefinitionHandle handle)
		{
			foreach (var field in reader.GetTypeDefinition(handle).GetFields())
			{
				var definition = reader.GetFieldDefinition(field);
				if ((definition.Attributes & FieldAttributes.Static) != 0)
					continue;
				var signature = reader.GetBlobReader(definition.Signature);
				if (signature.ReadSignatureHeader().Kind != SignatureKind.Field)
					break;
				return Size((PrimitiveTypeCode)signature.ReadByte());
			}

			throw new BadImageFormatException("Invalid enum definition.");
		}

		private static int Size(PrimitiveTypeCode code) => code switch
		{
			PrimitiveTypeCode.Boolean or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte => 1,
			PrimitiveTypeCode.Char or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16 => 2,
			PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Single => 4,
			PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double => 8,
			_ => throw new BadImageFormatException("Invalid enum underlying type.")
		};
		private string Name(StringHandle ns, StringHandle name) => ns.IsNil || reader.GetString(ns).Length == 0
			? reader.GetString(name) : reader.GetString(ns) + "." + reader.GetString(name);
		private static Dictionary<string, TypeDefinitionHandle> Definitions(MetadataReader reader)
		{
			var result = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
			foreach (var handle in reader.TypeDefinitions)
				_ = result.TryAdd(FullName(handle), handle);
			return result;
			string FullName(TypeDefinitionHandle handle)
			{
				var type = reader.GetTypeDefinition(handle);
				var name = reader.GetString(type.Name);
				var declaring = type.GetDeclaringType();
				if (!declaring.IsNil)
					return FullName(declaring) + "+" + name;
				var ns = reader.GetString(type.Namespace);
				return ns.Length == 0 ? name : ns + "." + name;
			}
		}

		private static string Unescape(ReadOnlySpan<byte> text)
		{
			var decoded = Encoding.UTF8.GetString(text);
			if (!decoded.Contains('\\'))
				return decoded;
			var builder = new StringBuilder(decoded.Length);
			for (var i = 0; i < decoded.Length; i++)
				_ = builder.Append(decoded[i] == '\\' && i + 1 < decoded.Length ? decoded[++i] : decoded[i]);
			return builder.ToString();
		}

		private static int Size(byte code) => Size((PrimitiveTypeCode)code);
		private enum ArgumentKind
		{
			Invalid,
			Primitive,
			String,
			Type,
			Object,
			Enum,
			Array
		}

		private sealed record ArgumentType(ArgumentKind Kind, int Size = 0, ArgumentType Element = null)
		{
			internal static readonly ArgumentType String = new(ArgumentKind.String);
			internal static readonly ArgumentType Type = new(ArgumentKind.Type);
			internal static readonly ArgumentType Object = new(ArgumentKind.Object);
			internal static readonly ArgumentType Invalid = new(ArgumentKind.Invalid);
			internal static ArgumentType Primitive(byte code) => new(ArgumentKind.Primitive, AttributeScanner.Size(code));
			internal static ArgumentType Enum(int size) => new(ArgumentKind.Enum, size);
			internal static ArgumentType Array(ArgumentType element) => new(ArgumentKind.Array, 0, element);
		}
	}

	/// <summary>
	/// Locates the assembly names in a CLR serialized type name, including those of generic arguments:
	/// <c>Ns.Outer+Inner`1[[Arg, ArgAssembly, Version=...]][], Assembly, Version=...</c>. Works on the UTF-8
	/// bytes so that positions are blob offsets; every delimiter is ASCII.
	/// </summary>
	private ref struct SerializedTypeNameParser(ReadOnlySpan<byte> text)
	{
		private readonly ReadOnlySpan<byte> text = text;
		private int position;
		internal List<(int Start, int Length)> Assemblies { get; } = [];
		internal int TopNameEnd { get; private set; }
		internal (int Start, int Length)? TopAssembly { get; private set; }
		internal int? TopAssemblyStart { get; private set; }

		internal bool Parse()
		{
			if (!TypeWithoutAssembly(out var nameEnd))
				return false;
			TopNameEnd = nameEnd;
			if (position < text.Length && text[position] == (byte)',')
			{
				position++;
				TopAssemblyStart = position;
				if (!Assembly(nested: false))
					return false;
				TopAssembly = Assemblies[^1];
			}

			return position == text.Length;
		}

		private bool Qualified()
		{
			if (!TypeWithoutAssembly(out _))
				return false;
			if (position < text.Length && text[position] == (byte)',')
			{
				position++;
				return Assembly(nested: true);
			}

			return true;
		}

		private bool TypeWithoutAssembly(out int nameEnd)
		{
			nameEnd = 0;
			if (!Name())
				return false;
			while (position < text.Length && text[position] == (byte)'+')
			{
				position++;
				if (!Name())
					return false;
			}

			nameEnd = position;
			var generic = false;
			while (position < text.Length)
			{
				var c = text[position];
				if (c == (byte)'[')
				{
					if (position + 1 >= text.Length)
						return false;
					var next = text[position + 1];
					if (next is (byte)']' or (byte)',' or (byte)'*')
					{
						position++;
						while (position < text.Length && text[position] is (byte)',' or (byte)'*')
							position++;
						if (position >= text.Length || text[position] != (byte)']')
							return false;
						position++;
					}
					else if (!generic)
					{
						generic = true;
						position++;
						while (true)
						{
							if (position < text.Length && text[position] == (byte)'[')
							{
								position++;
								if (!Qualified() || position >= text.Length || text[position] != (byte)']')
									return false;
								position++;
							}
							else if (!TypeWithoutAssembly(out _))
								return false;
							if (position < text.Length && text[position] == (byte)',')
							{
								position++;
								continue;
							}

							if (position < text.Length && text[position] == (byte)']')
							{
								position++;
								break;
							}

							return false;
						}
					}
					else
						return false;
				}
				else if (c is (byte)'*' or (byte)'&')
					position++;
				else
					break;
			}

			return true;
		}

		private bool Name()
		{
			var start = position;
			while (position < text.Length)
			{
				var c = text[position];
				if (c == (byte)'\\')
				{
					position += 2;
					continue;
				}

				if (c is (byte)',' or (byte)'+' or (byte)'[' or (byte)']' or (byte)'&' or (byte)'*')
					break;
				position++;
			}

			return position <= text.Length && position > start;
		}

		private bool Assembly(bool nested)
		{
			while (position < text.Length && text[position] == (byte)' ')
				position++;
			int start, end;
			if (position < text.Length && text[position] == (byte)'"')
			{
				start = ++position;
				while (position < text.Length && text[position] != (byte)'"')
					position += text[position] == (byte)'\\' ? 2 : 1;
				if (position >= text.Length)
					return false;
				end = position++;
			}
			else
			{
				start = position;
				while (position < text.Length && text[position] != (byte)',' && !(nested && text[position] == (byte)']'))
					position += text[position] == (byte)'\\' ? 2 : 1;
				if (position > text.Length)
					return false;
				end = position;
				while (end > start && text[end - 1] == (byte)' ')
					end--;
			}

			if (end <= start)
				return false;
			Assemblies.Add((start, end - start));
			while (position < text.Length && !(nested && text[position] == (byte)']'))
			{
				if (text[position] == (byte)'"')
				{
					position++;
					while (position < text.Length && text[position] != (byte)'"')
						position += text[position] == (byte)'\\' ? 2 : 1;
				}
				else if (text[position] == (byte)'\\')
					position++;
				position++;
			}

			return position <= text.Length;
		}
	}
}
