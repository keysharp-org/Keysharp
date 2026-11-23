using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Keysharp.Tests;

public partial class UnitMergeTests
{
	/// <summary>
	/// Checks that each merged image holds what the units it was merged from hold: every type, member, signature, custom
	/// attribute, local, exception handler and IL token, described by the graph instance it belongs to and its name rather
	/// than by rows. The decoder shares no code with the merger's: it reads signatures with the framework's decoder and IL
	/// with the framework's opcode table. Returns the number of tokens compared.
	/// </summary>
	internal static long AssertMergedImagesAreEquivalent(CompiledUnitGraph graph)
	{
		Assert.That(graph.Merged, Is.Not.Empty, "the graph has merged images");
		long tokens = 0;
		foreach (var merged in graph.Merged)
		{
			var mergedSlots = new Dictionary<int, int>();
			for (var slot = 0; slot < merged.Dependencies.Length; slot++)
				mergedSlots[slot + 1] = merged.Dependencies[slot];
			for (var held = 0; held < merged.Instances.Length; held++)
				mergedSlots[merged.Dependencies.Length + 1 + held] = merged.Instances[held];
			var whole = new ImageView(merged.CodeImage, merged.Vocabulary, mergedSlots, -1);
			Assert.That(whole.AssemblyAttributes(), Is.EqualTo(Describe(graph, merged.Instances[0]).AssemblyAttributes()),
				"the merged image has its parts' assembly and module attributes");
			foreach (var instance in merged.Instances)
			{
				var part = Describe(graph, instance);
				Assert.That(part.AssemblyAttributes(), Is.EqualTo(whole.AssemblyAttributes()), $"instance {instance}'s assembly and module attributes");
				var expected = part.Definitions(instance);
				var actual = whole.Definitions(instance);
				Assert.That(actual.Count, Is.EqualTo(expected.Count), $"instance {instance}'s definitions");
				for (var line = 0; line < expected.Count; line++)
					Assert.That(actual[line], Is.EqualTo(expected[line]), $"instance {instance}, line {line}");
				tokens += part.Tokens;
			}
		}
		return tokens;
	}

	private static ImageView Describe(CompiledUnitGraph graph, int instance)
	{
		var unit = graph.GetUnit(graph.Instances[instance].CodeId);
		var slots = new Dictionary<int, int> { [0] = instance };
		var bindings = graph.Instances[instance].Bindings;
		for (var slot = 0; slot < bindings.Length; slot++)
			slots[slot + 1] = bindings[slot];
		return new ImageView(unit.LoadImage(), unit.Descriptor.Vocabulary, slots, instance);
	}

	/// <summary>One image read in the terms of the graph: a type is the instance holding it and its name.</summary>
	private sealed class ImageView : ISignatureTypeProvider<string, object>
	{
		private static readonly OpCode[] oneByte = new OpCode[256], twoByte = new OpCode[256];
		private readonly PEReader pe;
		private readonly MetadataReader md;
		private readonly ulong vocabulary;
		private readonly Dictionary<int, int> slots;
		// The instance an image of one unit is; -1 for a merged image, whose types say by their namespace.
		private readonly int self;
		internal long Tokens;

		static ImageView()
		{
			foreach (var field in typeof(OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
			{
				var code = (OpCode)field.GetValue(null);
				var value = (ushort)code.Value;
				if (code.Size == 1) oneByte[value] = code;
				else twoByte[value & 0xFF] = code;
			}
		}

		internal ImageView(byte[] image, ulong vocabulary, Dictionary<int, int> slots, int self)
		{
			pe = new PEReader(ImmutableArray.Create(image));
			md = pe.GetMetadataReader();
			this.vocabulary = vocabulary;
			this.slots = slots;
			this.self = self;
		}

		private int SlotOf(string name, char kind)
		{
			if (name.Length < 26 || name[0] != kind || !name.StartsWith(kind + vocabulary.ToString("D20", CultureInfo.InvariantCulture), StringComparison.Ordinal)
				|| name[26..].Any(c => c != '0') || !int.TryParse(name.AsSpan(21, 5), CultureInfo.InvariantCulture, out var slot))
				return -1;
			return slot;
		}

		private int Instance(int slot) => slots.TryGetValue(slot, out var instance) ? instance : throw new AssertionException($"slot {slot} is bound to nothing");

		// The instance a type definition belongs to.
		private int Owner(TypeDefinitionHandle handle)
		{
			var definition = md.GetTypeDefinition(handle);
			while (!definition.GetDeclaringType().IsNil) definition = md.GetTypeDefinition(definition.GetDeclaringType());
			if (self >= 0) return self;
			var slot = SlotOf(md.GetString(definition.Namespace), 'N');
			Assert.That(slot, Is.GreaterThan(0), $"merged type {md.GetString(definition.Name)} is in an instance's namespace");
			return Instance(slot);
		}

		private string TypeName(TypeDefinitionHandle handle)
		{
			var definition = md.GetTypeDefinition(handle);
			return definition.GetDeclaringType().IsNil ? $"T{Owner(handle)}:{md.GetString(definition.Name)}"
				: TypeName(definition.GetDeclaringType()) + "+" + md.GetString(definition.Name);
		}

		private string TypeName(TypeReferenceHandle handle)
		{
			var reference = md.GetTypeReference(handle);
			var name = md.GetString(reference.Name);
			switch (reference.ResolutionScope.Kind)
			{
				case HandleKind.TypeReference:
					return TypeName((TypeReferenceHandle)reference.ResolutionScope) + "+" + name;
				case HandleKind.AssemblyReference:
					var assembly = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name);
					var ns = md.GetString(reference.Namespace);
					var slot = SlotOf(assembly, 'A');
					if (slot < 0) return $"[{assembly}]{ns}.{name}";
					Assert.That(SlotOf(ns, 'N'), Is.EqualTo(slot), $"reference to {name} names one slot's assembly and another's namespace");
					return $"T{Instance(slot)}:{name}";
				default:
					throw new AssertionException($"type reference scope {reference.ResolutionScope.Kind}");
			}
		}

		private string Entity(EntityHandle handle)
		{
			Tokens++;
			switch (handle.Kind)
			{
				case HandleKind.TypeDefinition: return TypeName((TypeDefinitionHandle)handle);
				case HandleKind.TypeReference: return TypeName((TypeReferenceHandle)handle);
				case HandleKind.TypeSpecification: return md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null);
				case HandleKind.FieldDefinition:
					var field = md.GetFieldDefinition((FieldDefinitionHandle)handle);
					return $"{TypeName(field.GetDeclaringType())}::{md.GetString(field.Name)}:{field.DecodeSignature(this, null)}";
				case HandleKind.MethodDefinition:
					var method = md.GetMethodDefinition((MethodDefinitionHandle)handle);
					return $"{TypeName(method.GetDeclaringType())}::{md.GetString(method.Name)}:{Signature(method.DecodeSignature(this, null))}";
				case HandleKind.MemberReference:
					var member = md.GetMemberReference((MemberReferenceHandle)handle);
					var signature = member.GetKind() == MemberReferenceKind.Field ? member.DecodeFieldSignature(this, null)
						: Signature(member.DecodeMethodSignature(this, null));
					return $"{Entity(member.Parent)}::{md.GetString(member.Name)}:{signature}";
				case HandleKind.MethodSpecification:
					var specification = md.GetMethodSpecification((MethodSpecificationHandle)handle);
					return $"{Entity(specification.Method)}<{string.Join(",", specification.DecodeSignature(this, null))}>";
				case HandleKind.StandaloneSignature:
					var standalone = md.GetStandaloneSignature((StandaloneSignatureHandle)handle);
					return standalone.GetKind() == StandaloneSignatureKind.LocalVariables
						? "locals(" + string.Join(",", standalone.DecodeLocalSignature(this, null)) + ")"
						: Signature(standalone.DecodeMethodSignature(this, null));
				default:
					throw new AssertionException($"token of kind {handle.Kind}");
			}
		}

		private static string Signature(MethodSignature<string> signature) =>
			$"{signature.Header}`{signature.GenericParameterCount}({string.Join(",", signature.ParameterTypes)}){signature.ReturnType}";

		// The names serialized in an attribute value, with each placeholder of the image's vocabulary as the instance it binds.
		private string AttributeValue(BlobHandle handle)
		{
			var text = Encoding.Latin1.GetString(md.GetBlobBytes(handle));
			text = Regex.Replace(text, @"N\d{25}(?=\.)", match => SlotOf(match.Value, 'N') is var slot and >= 0 ? $"<T{Instance(slot)}>" : match.Value);
			text = Regex.Replace(text, @"(?<=, )A\d{25}0*(?=, Version=)", match => SlotOf(match.Value, 'A') is var slot and >= 0
				? slot == 0 && self < 0 ? "<merged>" : slot == 0 ? $"<A{self}>" : $"<A{Instance(slot)}>" : match.Value);
			return Convert.ToHexString(Encoding.Latin1.GetBytes(text));
		}

		private IEnumerable<string> Attributes(EntityHandle parent) => md.GetCustomAttributes(parent).Select(handle =>
		{
			var attribute = md.GetCustomAttribute(handle);
			return $"  [{Entity(attribute.Constructor)}={AttributeValue(attribute.Value)}]";
		});

		/// <summary>The assembly's and module's attributes, their constructors named apart from the instance declaring them.</summary>
		internal List<string> AssemblyAttributes() => [.. Attributes(EntityHandle.AssemblyDefinition).Concat(Attributes(EntityHandle.ModuleDefinition))
			.Select(line => Regex.Replace(line, @"^  \[T\d+:", "  [T:")).Order(StringComparer.Ordinal)];

		/// <summary>Every definition of <paramref name="instance"/> in table order, one line per item.</summary>
		internal List<string> Definitions(int instance)
		{
			var lines = new List<string>();
			foreach (var handle in md.TypeDefinitions)
			{
				if (MetadataTokens.GetRowNumber(handle) == 1 || Owner(handle) != instance) continue;
				var type = md.GetTypeDefinition(handle);
				lines.Add($"type {TypeName(handle)} {type.Attributes} : {(type.BaseType.IsNil ? "" : Entity(type.BaseType))} layout {type.GetLayout().PackingSize}/{type.GetLayout().Size}");
				lines.AddRange(Attributes(handle));
				foreach (var implementation in type.GetInterfaceImplementations())
				{
					lines.Add($" implements {Entity(md.GetInterfaceImplementation(implementation).Interface)}");
					lines.AddRange(Attributes(implementation));
				}
				foreach (var parameter in type.GetGenericParameters()) GenericParameter(lines, parameter);
				foreach (var implementation in type.GetMethodImplementations())
				{
					var entry = md.GetMethodImplementation(implementation);
					lines.Add($" methodimpl {Entity(entry.MethodBody)} for {Entity(entry.MethodDeclaration)}");
				}
				foreach (var fieldHandle in type.GetFields())
				{
					var field = md.GetFieldDefinition(fieldHandle);
					lines.Add($" field {md.GetString(field.Name)} {field.Attributes} {field.DecodeSignature(this, null)} offset {field.GetOffset()}"
						+ $" constant {Constant(field.GetDefaultValue())} data {FieldData(field)}");
					lines.AddRange(Attributes(fieldHandle));
				}
				foreach (var methodHandle in type.GetMethods()) Method(lines, methodHandle);
				foreach (var propertyHandle in type.GetProperties())
				{
					var property = md.GetPropertyDefinition(propertyHandle);
					var accessors = property.GetAccessors();
					lines.Add($" property {md.GetString(property.Name)} {property.Attributes} {Signature(property.DecodeSignature(this, null))}"
						+ $" get {(accessors.Getter.IsNil ? "" : Entity(accessors.Getter))} set {(accessors.Setter.IsNil ? "" : Entity(accessors.Setter))}"
						+ $" other {string.Join(",", accessors.Others.Select(other => Entity(other)))} constant {Constant(property.GetDefaultValue())}");
					lines.AddRange(Attributes(propertyHandle));
				}
				foreach (var eventHandle in type.GetEvents())
				{
					var entry = md.GetEventDefinition(eventHandle);
					var accessors = entry.GetAccessors();
					lines.Add($" event {md.GetString(entry.Name)} {entry.Attributes} {Entity(entry.Type)} add {(accessors.Adder.IsNil ? "" : Entity(accessors.Adder))}"
						+ $" remove {(accessors.Remover.IsNil ? "" : Entity(accessors.Remover))} raise {(accessors.Raiser.IsNil ? "" : Entity(accessors.Raiser))}");
					lines.AddRange(Attributes(eventHandle));
				}
			}
			return lines;
		}

		private void GenericParameter(List<string> lines, GenericParameterHandle handle)
		{
			var parameter = md.GetGenericParameter(handle);
			lines.Add($" generic {parameter.Index} {md.GetString(parameter.Name)} {parameter.Attributes} where "
				+ string.Join(",", parameter.GetConstraints().Select(constraint => Entity(md.GetGenericParameterConstraint(constraint).Type))));
			lines.AddRange(Attributes(handle));
		}

		private void Method(List<string> lines, MethodDefinitionHandle handle)
		{
			var method = md.GetMethodDefinition(handle);
			lines.Add($" method {md.GetString(method.Name)} {method.Attributes} {method.ImplAttributes} {Signature(method.DecodeSignature(this, null))}");
			lines.AddRange(Attributes(handle));
			foreach (var parameter in method.GetGenericParameters()) GenericParameter(lines, parameter);
			foreach (var parameterHandle in method.GetParameters())
			{
				var parameter = md.GetParameter(parameterHandle);
				lines.Add($"  param {parameter.SequenceNumber} {md.GetString(parameter.Name)} {parameter.Attributes} constant {Constant(parameter.GetDefaultValue())}");
				lines.AddRange(Attributes(parameterHandle));
			}
			if (method.RelativeVirtualAddress == 0) return;
			var body = pe.GetMethodBody(method.RelativeVirtualAddress);
			lines.Add($"  body stack {body.MaxStack} init {body.LocalVariablesInitialized} locals {(body.LocalSignature.IsNil ? "" : Entity(body.LocalSignature))}");
			foreach (var region in body.ExceptionRegions)
				lines.Add($"  region {region.Kind} {region.TryOffset}+{region.TryLength} {region.HandlerOffset}+{region.HandlerLength} filter {region.FilterOffset}"
					+ $" catch {(region.CatchType.IsNil ? "" : Entity(region.CatchType))}");
			var il = body.GetILBytes();
			for (var at = 0; at < il.Length;)
			{
				var code = il[at] == 0xFE ? twoByte[il[at + 1]] : oneByte[il[at]];
				Assert.That(code.Size, Is.Not.Zero, $"opcode at {at}");
				at += code.Size;
				string operand;
				switch (code.OperandType)
				{
					case OperandType.InlineNone: operand = ""; break;
					case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: operand = il[at].ToString(CultureInfo.InvariantCulture); at += 1; break;
					case OperandType.InlineVar: operand = BitConverter.ToUInt16(il, at).ToString(CultureInfo.InvariantCulture); at += 2; break;
					case OperandType.InlineBrTarget or OperandType.InlineI or OperandType.ShortInlineR: operand = BitConverter.ToInt32(il, at).ToString(CultureInfo.InvariantCulture); at += 4; break;
					case OperandType.InlineI8 or OperandType.InlineR: operand = BitConverter.ToInt64(il, at).ToString(CultureInfo.InvariantCulture); at += 8; break;
					case OperandType.InlineSwitch:
						var count = BitConverter.ToInt32(il, at);
						operand = string.Join(",", Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(il, at + 4 + 4 * i)));
						at += 4 + 4 * count;
						break;
					case OperandType.InlineString:
						Tokens++;
						operand = "\"" + md.GetUserString(MetadataTokens.UserStringHandle(BitConverter.ToInt32(il, at) & 0xFFFFFF)) + "\"";
						at += 4;
						break;
					case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig:
						operand = Entity(MetadataTokens.EntityHandle(BitConverter.ToInt32(il, at)));
						at += 4;
						break;
					default:
						throw new AssertionException($"operand type {code.OperandType}");
				}
				lines.Add($"   {code.Name} {operand}");
			}
		}

		private string Constant(ConstantHandle handle)
		{
			if (handle.IsNil) return "";
			var constant = md.GetConstant(handle);
			return constant.TypeCode + ":" + Convert.ToHexString(md.GetBlobBytes(constant.Value));
		}

		private string FieldData(FieldDefinition field)
		{
			var rva = field.GetRelativeVirtualAddress();
			if (rva == 0) return "";
			var size = field.DecodeSignature(this, null) switch
			{
				"bool" or "i1" or "u1" => 1,
				"char" or "i2" or "u2" => 2,
				"i4" or "u4" or "r4" => 4,
				"i8" or "u8" or "r8" => 8,
				_ => -1,
			};
			if (size < 0)
			{
				var reader = md.GetBlobReader(field.Signature);
				reader.ReadByte();
				reader.ReadByte();
				size = md.GetTypeDefinition((TypeDefinitionHandle)reader.ReadTypeHandle()).GetLayout().Size;
			}
			return Convert.ToHexString(pe.GetSectionData(rva).GetContent(0, size).AsSpan());
		}

		public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
		{
			PrimitiveTypeCode.Boolean => "bool", PrimitiveTypeCode.Char => "char", PrimitiveTypeCode.SByte => "i1", PrimitiveTypeCode.Byte => "u1",
			PrimitiveTypeCode.Int16 => "i2", PrimitiveTypeCode.UInt16 => "u2", PrimitiveTypeCode.Int32 => "i4", PrimitiveTypeCode.UInt32 => "u4",
			PrimitiveTypeCode.Int64 => "i8", PrimitiveTypeCode.UInt64 => "u8", PrimitiveTypeCode.Single => "r4", PrimitiveTypeCode.Double => "r8",
			_ => typeCode.ToString(),
		};
		public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => $"{rawTypeKind}:{Entity(handle)}";
		public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => $"{rawTypeKind}:{Entity(handle)}";
		public string GetTypeFromSpecification(MetadataReader reader, object context, TypeSpecificationHandle handle, byte rawTypeKind) => Entity(handle);
		public string GetSZArrayType(string elementType) => elementType + "[]";
		public string GetArrayType(string elementType, ArrayShape shape) =>
			$"{elementType}[{shape.Rank}:{string.Join(",", shape.Sizes)}:{string.Join(",", shape.LowerBounds)}]";
		public string GetByReferenceType(string elementType) => elementType + "&";
		public string GetPointerType(string elementType) => elementType + "*";
		public string GetPinnedType(string elementType) => elementType + " pinned";
		public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(",", typeArguments)}>";
		public string GetGenericTypeParameter(object context, int index) => "!" + index;
		public string GetGenericMethodParameter(object context, int index) => "!!" + index;
		public string GetFunctionPointerType(MethodSignature<string> signature) => "fn " + Signature(signature);
		public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";
	}
}
