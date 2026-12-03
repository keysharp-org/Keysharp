using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Keysharp.Runtime;

/// <summary>The public members a class declares itself, as reflection orders them.</summary>
internal readonly struct DeclaredMembers
{
	private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;

	private static readonly ConditionalWeakTable<Assembly, Image> images = new();

	private readonly Type type;
	private readonly Image image;
	private readonly TypeDefinitionHandle handle;

	// Reflection fills a type's member caches from all its bases, also with DeclaredOnly, which metadata avoids. It still
	// answers for a generic type, whose tokens name the open definition's members, and where no metadata can be read.
	internal DeclaredMembers(Type type, bool fromMetadata)
	{
		this.type = type;

		if (!fromMetadata || type.IsGenericType || (image = images.GetValue(type.Assembly, Image.Read)) == null)
			return;

		handle = (TypeDefinitionHandle)MetadataTokens.EntityHandle(type.MetadataToken);
	}

	internal MethodInfo[] GetMethods()
	{
		if (image == null)
			return type.GetMethods(Declared);

		var reader = image.Reader;
		var handles = reader.GetTypeDefinition(handle).GetMethods();
		var methods = new List<MethodInfo>(handles.Count);

		foreach (var method in handles)
		{
			var attributes = reader.GetMethodDefinition(method).Attributes;

			// RTSpecialName marks the constructors.
			if ((attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public && (attributes & MethodAttributes.RTSpecialName) == 0)
				methods.Add((MethodInfo)type.Module.ResolveMethod(MetadataTokens.GetToken(method)));
		}

		return [.. methods];
	}

	internal PropertyInfo[] GetProperties() =>
		image != null && image.Reader.GetTypeDefinition(handle).GetProperties().Count == 0 ? [] : type.GetProperties(Declared);

	internal Type[] GetNestedTypes() =>
		image != null && !image.Encloses(handle) ? [] : type.GetNestedTypes(BindingFlags.Public);

	/// <summary>The metadata of an assembly, or null where none can be read.</summary>
	internal static MetadataReader MetadataOf(Assembly assembly) => images.GetValue(assembly, Image.Read)?.Reader;

	private sealed class Image(MetadataReader reader)
	{
		internal readonly MetadataReader Reader = reader;
		private bool[] enclosing;

		internal static unsafe Image Read(Assembly assembly) =>
			assembly.TryGetRawMetadata(out var blob, out var length) ? new(new MetadataReader(blob, length)) : null;

		// TypeDefinition.GetNestedTypes maps every nesting of the image, in generic code which no ReadyToRun image holds
		// for its handle types, so each class's own declaring type is looked up instead.
		internal bool Encloses(TypeDefinitionHandle type)
		{
			var map = Volatile.Read(ref enclosing);

			if (map == null)
			{
				map = new bool[Reader.TypeDefinitions.Count + 1];

				foreach (var nested in Reader.TypeDefinitions)
					if (Reader.GetTypeDefinition(nested).GetDeclaringType() is { IsNil: false } declaring)
						map[MetadataTokens.GetRowNumber(declaring)] = true;

				Volatile.Write(ref enclosing, map);
			}

			return map[MetadataTokens.GetRowNumber(type)];
		}
	}
}
