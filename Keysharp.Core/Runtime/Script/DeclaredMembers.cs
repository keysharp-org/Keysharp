using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Keysharp.Runtime;

/// <summary>The public members a class declares itself, as reflection orders them.</summary>
internal readonly struct DeclaredMembers
{
	private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;

	private static readonly ConditionalWeakTable<Assembly, MetadataReader> readers = new();

	private readonly Type type;
	private readonly MetadataReader reader;
	private readonly TypeDefinition definition;

	// Reflection fills a type's member caches from all its bases, also with DeclaredOnly, which metadata avoids. It still
	// answers for a generic type, whose tokens name the open definition's members, and where no metadata can be read.
	internal DeclaredMembers(Type type, bool fromMetadata)
	{
		this.type = type;

		if (!fromMetadata || type.IsGenericType || (reader = readers.GetValue(type.Assembly, Read)) == null)
			return;

		definition = reader.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.EntityHandle(type.MetadataToken));
	}

	private static unsafe MetadataReader Read(Assembly assembly) =>
		assembly.TryGetRawMetadata(out var blob, out var length) ? new MetadataReader(blob, length) : null;

	internal MethodInfo[] GetMethods()
	{
		if (reader == null)
			return type.GetMethods(Declared);

		var handles = definition.GetMethods();
		var methods = new List<MethodInfo>(handles.Count);

		foreach (var handle in handles)
		{
			var attributes = reader.GetMethodDefinition(handle).Attributes;

			// RTSpecialName marks the constructors.
			if ((attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public && (attributes & MethodAttributes.RTSpecialName) == 0)
				methods.Add((MethodInfo)type.Module.ResolveMethod(MetadataTokens.GetToken(handle)));
		}

		return [.. methods];
	}

	internal PropertyInfo[] GetProperties() =>
		reader != null && definition.GetProperties().Count == 0 ? [] : type.GetProperties(Declared);

	internal Type[] GetNestedTypes() =>
		reader != null && definition.GetNestedTypes().IsEmpty ? [] : type.GetNestedTypes(BindingFlags.Public);
}
