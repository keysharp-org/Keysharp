using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Keysharp.Internals.Scripting;

// Each record is written field by field in declaration order. A reference may be null and a list null or empty, as the
// records allow, so a reader hands validation exactly what was written. A field added to a record needs a line in
// both its writer and its reader; CompiledUnitGraphTests.EveryRecordFieldRoundTrips catches a missing one.
public static partial class CompiledUnitFormat
{
	// Class nesting is the only recursion in the records; real scripts stay far below this.
	private const int MaximumClassNesting = 64;
	private static readonly UTF8Encoding strictUtf8 = new(false, true);

	// The buffer stays visible, so text decodes in place.
	internal static BinaryReader BlockReader(byte[] block) =>
		new(new MemoryStream(block, 0, block.Length, writable: false, publiclyVisible: true), Encoding.UTF8);

	private static void WriteBlock(BinaryWriter writer, Action<BinaryWriter> write)
	{
		using var block = new MemoryStream();
		using (var blockWriter = new BinaryWriter(block, Encoding.UTF8, leaveOpen: true))
			write(blockWriter);
		WriteBlob(writer, block.ToArray());
	}

	internal static void EndBlock(BinaryReader reader, string what)
	{
		if (reader.BaseStream.Position != reader.BaseStream.Length)
			throw new InvalidDataException($"Unexpected data after the {what}.");
	}

	private static bool Present(BinaryWriter writer, object value)
	{
		writer.Write(value != null);
		return value != null;
	}

	// Every length, -1 for null, is checked here, so corruption is always an InvalidDataException or EndOfStreamException
	// where BinaryReader.ReadString would raise a FormatException. Each element of a list takes at least a byte.
	private static int ReadLength(BinaryReader reader, int limit)
	{
		var length = reader.ReadInt32();
		var stream = reader.BaseStream;
		if (length < -1 || length > limit || stream.CanSeek && length > stream.Length - stream.Position)
			throw new InvalidDataException("Invalid compiled-graph length.");
		return length;
	}

	internal static int ReadCount(BinaryReader reader) =>
		ReadLength(reader, int.MaxValue) is var count and >= 0 ? count : throw new InvalidDataException("Invalid compiled-graph length.");

	internal static void WriteBlob(BinaryWriter writer, byte[] bytes)
	{
		writer.Write(bytes?.Length ?? -1);
		// Written as a span, so the stream gets a copy and cannot keep or change the caller's array, such as a cached
		// code image.
		if (bytes != null)
			writer.Write(bytes.AsSpan());
	}

	internal static byte[] ReadBlob(BinaryReader reader, int limit = MaximumMetadataBytes)
	{
		var length = ReadLength(reader, limit);
		if (length == -1) return null;
		var bytes = GC.AllocateUninitializedArray<byte>(length);
		// The array overload fills the destination directly instead of renting another payload-sized span buffer.
		for (var offset = 0; offset < length;)
		{
			var read = reader.Read(bytes, offset, length - offset);
			if (read == 0) throw new EndOfStreamException("Incomplete compiled-graph record.");
			offset += read;
		}
		return bytes;
	}

	internal static byte[] ReadBytes(BinaryReader reader, int limit) =>
		ReadBlob(reader, limit) ?? throw new InvalidDataException("Missing compiled-graph data.");

	internal static void WriteText(BinaryWriter writer, string value)
	{
		// Most texts are names, which encode without an array.
		Span<byte> buffer = stackalloc byte[256];
		if (value == null || value.Length > buffer.Length / 3)
			WriteBlob(writer, value == null ? null : Encoding.UTF8.GetBytes(value));
		else
		{
			var length = Encoding.UTF8.GetBytes(value, buffer);
			writer.Write(length);
			writer.Write(buffer[..length]);
		}
	}

	internal static string ReadText(BinaryReader reader)
	{
		try
		{
			if (reader.BaseStream is not MemoryStream memory || !memory.TryGetBuffer(out var buffer))
				return ReadBlob(reader) is { } bytes ? strictUtf8.GetString(bytes) : null;
			var length = ReadLength(reader, MaximumMetadataBytes);
			if (length == -1) return null;
			var text = strictUtf8.GetString(buffer.AsSpan((int)memory.Position, length));
			memory.Position += length;
			return text;
		}
		catch (DecoderFallbackException error)
		{
			throw new InvalidDataException("Invalid UTF-8 in compiled-graph text.", error);
		}
	}

	internal static void WriteList<T>(BinaryWriter writer, IReadOnlyList<T> items, Action<BinaryWriter, T> write)
	{
		writer.Write(items?.Count ?? -1);
		if (items != null)
			foreach (var item in items)
				write(writer, item);
	}

	internal static T[] ReadList<T>(BinaryReader reader, Func<BinaryReader, T> read, int limit = int.MaxValue, int minimumBytes = 1)
	{
		var count = ReadLength(reader, limit);
		if (count == -1) return null;
		// Lists come from bounded blocks; references can take more memory than their serialized entries.
		var stream = reader.BaseStream;
		if (!stream.CanSeek || (long)count * minimumBytes > stream.Length - stream.Position
			|| (long)count * Unsafe.SizeOf<T>() > MaximumMetadataBytes)
			throw new InvalidDataException("Invalid compiled-graph collection size.");
		var items = new T[count];
		for (var i = 0; i < items.Length; i++)
			items[i] = read(reader);
		return items;
	}

	private static void WriteInt(BinaryWriter writer, int value) => writer.Write(value);

	private static int ReadInt(BinaryReader reader) => reader.ReadInt32();

	internal static void WriteImmutable<T>(BinaryWriter writer, ImmutableArray<T> items, Action<BinaryWriter, T> write) =>
		WriteList(writer, items.IsDefault ? null : (IReadOnlyList<T>)items, write);

	private static ImmutableArray<T> ReadImmutable<T>(BinaryReader reader, Func<BinaryReader, T> read) =>
		ReadList(reader, read) is { } items ? ImmutableCollectionsMarshal.AsImmutableArray(items) : default;

	private static void WriteDescriptor(BinaryWriter writer, UnitDescriptor descriptor)
	{
		if (!Present(writer, descriptor)) return;
		WriteText(writer, descriptor.CreatorVersion);
		WriteText(writer, descriptor.Key);
		WriteText(writer, descriptor.CodeId);
		WriteImmutable(writer, descriptor.Modules, WriteModule);
		writer.Write(descriptor.SourceSiteCount);
		writer.Write(descriptor.SlotCount);
		WriteList(writer, descriptor.Capabilities, WriteText);
		writer.Write(descriptor.IsPersistent);
		writer.Write(descriptor.HasOperators);
		WriteList(writer, descriptor.RequiredComponents, WriteText);
		WriteList(writer, descriptor.RequiredProviders, WriteText);
	}

	private static UnitDescriptor ReadDescriptor(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		CreatorVersion = ReadText(reader),
		Key = ReadText(reader),
		CodeId = ReadText(reader),
		Modules = ReadImmutable(reader, ReadModule),
		SourceSiteCount = reader.ReadInt32(),
		SlotCount = reader.ReadInt32(),
		Capabilities = ReadList(reader, ReadText, minimumBytes: sizeof(int)),
		IsPersistent = reader.ReadBoolean(),
		HasOperators = reader.ReadBoolean(),
		RequiredComponents = ReadList(reader, ReadText, minimumBytes: sizeof(int)),
		RequiredProviders = ReadList(reader, ReadText, minimumBytes: sizeof(int)),
	};

	// What only a binder needs, a module's export names and its hotstring options, travels separately, so the runtime view
	// can leave it out and its reader skip it.
	private static void WriteModule(BinaryWriter writer, CompiledModuleInterface module)
	{
		if (!Present(writer, module)) return;
		WriteAddress(writer, module.Address);
		WriteText(writer, module.Name);
		WriteText(writer, module.Compatibility);
		writer.Write(module.HasStartup);
		WriteAddress(writer, module.Extends);
	}

	private static CompiledModuleInterface ReadModule(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Address = ReadAddress(reader),
		Name = ReadText(reader),
		Compatibility = ReadText(reader),
		HasStartup = reader.ReadBoolean(),
		Extends = ReadAddress(reader),
	};

	/// <summary>Modules' whole interfaces, their export names included, as the compiler hashes and keeps them.</summary>
	internal static byte[] WriteModules(ImmutableArray<CompiledModuleInterface> modules)
	{
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			WriteImmutable(writer, modules, static (moduleWriter, module) =>
			{
				WriteModule(moduleWriter, module);
				if (module != null) WriteImmutable(moduleWriter, module.Names, WriteName);
			});
		return stream.ToArray();
	}

	private static void WriteInterfaces(BinaryWriter writer, UnitDescriptor descriptor)
	{
		if (descriptor == null || descriptor.Modules.IsDefault) return;
		foreach (var module in descriptor.Modules)
			WriteImmutable(writer, module?.Names ?? default, WriteName);
	}

	private static UnitDescriptor ReadInterfaces(BinaryReader reader, UnitDescriptor descriptor)
	{
		if (descriptor == null || descriptor.Modules.IsDefault) return descriptor;
		var modules = new CompiledModuleInterface[descriptor.Modules.Length];
		for (var i = 0; i < modules.Length; i++)
		{
			var names = ReadImmutable(reader, ReadName);
			modules[i] = descriptor.Modules[i] is { } module ? module with { Names = names } : null;
		}
		return descriptor with { Modules = ImmutableCollectionsMarshal.AsImmutableArray(modules) };
	}

	private static void WriteAddress(BinaryWriter writer, CompiledModuleAddress address)
	{
		if (!Present(writer, address)) return;
		writer.Write(address.UnitSlot);
		writer.Write(address.ModuleSlot);
		WriteText(writer, address.TypeName);
	}

	private static CompiledModuleAddress ReadAddress(BinaryReader reader) =>
		!reader.ReadBoolean() ? null : new(reader.ReadInt32(), reader.ReadInt32(), ReadText(reader));

	private static void WriteName(BinaryWriter writer, CompiledModuleName name)
	{
		if (!Present(writer, name)) return;
		WriteText(writer, name.Name);
		WriteText(writer, name.Provenance);
		writer.Write(name.IsWildcardExport);
		WriteText(writer, name.Kind);
		WriteText(writer, name.Storage);
		WriteText(writer, name.ReadOnlyKind);
		WriteTarget(writer, name.Target);
		WriteTarget(writer, name.ModuleValue);
		WriteCallable(writer, name.Callable);
		WriteClass(writer, name.Class);
	}

	private static CompiledModuleName ReadName(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Name = ReadText(reader),
		Provenance = ReadText(reader),
		IsWildcardExport = reader.ReadBoolean(),
		Kind = ReadText(reader),
		Storage = ReadText(reader),
		ReadOnlyKind = ReadText(reader),
		Target = ReadTarget(reader),
		ModuleValue = ReadTarget(reader),
		Callable = ReadCallable(reader),
		Class = ReadClass(reader, 0),
	};

	private static void WriteTarget(BinaryWriter writer, CompiledBindingTarget target)
	{
		if (!Present(writer, target)) return;
		if (Present(writer, target.Script))
		{
			writer.Write(target.Script.UnitSlot);
			writer.Write(target.Script.ModuleSlot);
			WriteText(writer, target.Script.TypePath);
			WriteText(writer, target.Script.MemberName);
			WriteText(writer, target.Script.Name);
		}
		if (Present(writer, target.External))
		{
			WriteText(writer, target.External.AssemblyName);
			WriteText(writer, target.External.TypeName);
			WriteText(writer, target.External.MemberName);
		}
	}

	private static CompiledBindingTarget ReadTarget(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Script = !reader.ReadBoolean() ? null
			: new(reader.ReadInt32(), reader.ReadInt32(), ReadText(reader), ReadText(reader), ReadText(reader)),
		External = !reader.ReadBoolean() ? null : new(ReadText(reader), ReadText(reader), ReadText(reader)),
	};

	private static void WriteCallable(BinaryWriter writer, CompiledCallable callable)
	{
		if (!Present(writer, callable)) return;
		WriteImmutable(writer, callable.Parameters, WriteParameter);
		WriteText(writer, callable.ImplementationMethodName);
	}

	private static CompiledCallable ReadCallable(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Parameters = ReadImmutable(reader, ReadParameter),
		ImplementationMethodName = ReadText(reader),
	};

	private static void WriteParameter(BinaryWriter writer, CompiledParameter parameter)
	{
		if (!Present(writer, parameter)) return;
		WriteText(writer, parameter.Name);
		writer.Write(parameter.IsVariadic);
	}

	private static CompiledParameter ReadParameter(BinaryReader reader) =>
		!reader.ReadBoolean() ? null : new(ReadText(reader), reader.ReadBoolean());

	private static void WriteClass(BinaryWriter writer, CompiledClass shape)
	{
		if (!Present(writer, shape)) return;
		WriteText(writer, shape.Name);
		WriteText(writer, shape.TypePath);
		writer.Write(shape.IsStruct);
		writer.Write(shape.IsInlineCSharp);
		WriteTarget(writer, shape.Base);
		WriteCallable(writer, shape.Constructor);
		WriteImmutable(writer, shape.NestedClasses, WriteClass);
	}

	private static CompiledClass ReadClass(BinaryReader reader, int depth)
	{
		if (!reader.ReadBoolean()) return null;
		if (depth > MaximumClassNesting) throw new InvalidDataException("Compiled class shapes are nested too deeply.");
		return new()
		{
			Name = ReadText(reader),
			TypePath = ReadText(reader),
			IsStruct = reader.ReadBoolean(),
			IsInlineCSharp = reader.ReadBoolean(),
			Base = ReadTarget(reader),
			Constructor = ReadCallable(reader),
			NestedClasses = ReadImmutable(reader, nested => ReadClass(nested, depth + 1)),
		};
	}

	private static void WriteInstance(BinaryWriter writer, UnitInstance instance)
	{
		if (!Present(writer, instance)) return;
		WriteText(writer, instance.CodeId);
		WriteList(writer, instance.Bindings, WriteInt);
		writer.Write(instance.AssetScope);
		writer.Write(instance.InheritsAhk);
		writer.Write(instance.ImportScope);
		WriteReference(writer, instance.Ahk);
	}

	// The instance's source metadata travels in the compressed metadata block.
	private static UnitInstance ReadInstance(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		CodeId = ReadText(reader),
		Bindings = ReadList(reader, ReadInt, minimumBytes: sizeof(int)),
		AssetScope = reader.ReadInt32(),
		InheritsAhk = reader.ReadBoolean(),
		ImportScope = reader.ReadInt32(),
		Ahk = ReadReference(reader),
	};

	// A merged image's code follows the units' images.
	private static void WriteMerged(BinaryWriter writer, MergedImage merged)
	{
		if (!Present(writer, merged)) return;
		WriteText(writer, merged.CodeId);
		WriteList(writer, merged.Instances, WriteInt);
		WriteList(writer, merged.Dependencies, WriteInt);
	}

	private static MergedImage ReadMerged(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		CodeId = ReadText(reader),
		Instances = ReadList(reader, ReadInt, MaximumUnits, sizeof(int)),
		Dependencies = ReadList(reader, ReadInt, MaximumUnits, sizeof(int)),
	};

	private static void WriteReference(BinaryWriter writer, GraphModuleReference reference)
	{
		if (!Present(writer, reference)) return;
		writer.Write(reference.InstanceIndex);
		writer.Write(reference.ModuleSlot);
	}

	private static GraphModuleReference ReadReference(BinaryReader reader) =>
		!reader.ReadBoolean() ? null : new(reader.ReadInt32(), reader.ReadInt32());

	private static void WriteSchedule(BinaryWriter writer, GraphSchedule schedule)
	{
		if (!Present(writer, schedule)) return;
		WriteReference(writer, schedule.Entry);
		WriteReference(writer, schedule.Ahk);
		WriteList(writer, schedule.Startup, WriteReference);
		WriteList(writer, schedule.Declarations, WriteReference);
		WriteList(writer, schedule.AutoExecute, WriteReference);
		WriteList(writer, schedule.ScriptThread, WriteReference);
	}

	private static GraphSchedule ReadSchedule(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Entry = ReadReference(reader),
		Ahk = ReadReference(reader),
		Startup = ReadList(reader, ReadReference),
		Declarations = ReadList(reader, ReadReference),
		AutoExecute = ReadList(reader, ReadReference),
		ScriptThread = ReadList(reader, ReadReference),
	};

	// The application's resources travel as their own table after the code images.
	private static void WriteApplication(BinaryWriter writer, ApplicationMetadata application)
	{
		if (!Present(writer, application)) return;
		WriteText(writer, application.Name);
		writer.Write(application.IsSourceRun);
		writer.Write(application.IsStdin);
		WriteText(writer, application.ScriptPath);
		WriteText(writer, application.StartupName);
		writer.Write(application.ErrorStdOut);
		writer.Write(application.CapabilityErrorStdOut);
		writer.Write(application.LoadPackages);
		WriteText(writer, application.WarningMode);
		WriteBlob(writer, application.Manifest);
		WriteList(writer, application.Defines, WriteText);
	}

	private static ApplicationMetadata ReadApplication(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Name = ReadText(reader),
		IsSourceRun = reader.ReadBoolean(),
		IsStdin = reader.ReadBoolean(),
		ScriptPath = ReadText(reader),
		StartupName = ReadText(reader),
		ErrorStdOut = reader.ReadBoolean(),
		CapabilityErrorStdOut = reader.ReadBoolean(),
		LoadPackages = reader.ReadBoolean(),
		WarningMode = ReadText(reader),
		Manifest = ReadBlob(reader),
		Defines = ReadList(reader, ReadText, minimumBytes: sizeof(int)),
	};

	// The site table follows as packed integers.
	private static void WriteSource(BinaryWriter writer, SourceMetadata source)
	{
		if (!Present(writer, source)) return;
		WriteText(writer, source.CodeId);
		WriteList(writer, source.Files, WriteFile);
		WriteList(writer, source.GroupFiles, WriteInt);
		WriteList(writer, source.Warnings, WriteWarning);
		WriteList(writer, source.ModuleNames, WriteModuleName);
		WriteList(writer, source.DllLoads, WriteDllLoad);
		WriteList(writer, source.WarningSettings, WriteWarningSettings);
	}

	private static SourceMetadata ReadSource(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		CodeId = ReadText(reader),
		Files = ReadList(reader, ReadFile),
		GroupFiles = ReadList(reader, ReadInt, minimumBytes: sizeof(int)),
		Warnings = ReadList(reader, ReadWarning),
		ModuleNames = ReadList(reader, ReadModuleName),
		DllLoads = ReadList(reader, ReadDllLoad),
		WarningSettings = ReadList(reader, ReadWarningSettings),
	};

	// The text itself is in the graph's source-text block.
	private static void WriteFile(BinaryWriter writer, SourceFile file)
	{
		if (!Present(writer, file)) return;
		WriteText(writer, file.Name);
		WriteText(writer, file.LineFile);
		WriteText(writer, file.LookupPath);
		WriteAddress(writer, file.FileModule);
		writer.Write(file.HasText);
	}

	// A file with text reads with an empty one, which the source-text block replaces.
	private static SourceFile ReadFile(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Name = ReadText(reader),
		LineFile = ReadText(reader),
		LookupPath = ReadText(reader),
		FileModule = ReadAddress(reader),
		Text = reader.ReadBoolean() ? "" : null,
	};

	private static void WriteWarning(BinaryWriter writer, SourceWarning warning)
	{
		if (!Present(writer, warning)) return;
		WriteText(writer, warning.Mode);
		WriteText(writer, warning.Message);
		writer.Write(warning.Site);
		writer.Write(warning.GraphDependent);
	}

	private static SourceWarning ReadWarning(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Mode = ReadText(reader),
		Message = ReadText(reader),
		Site = reader.ReadInt32(),
		GraphDependent = reader.ReadBoolean(),
	};

	private static void WriteWarningSettings(BinaryWriter writer, SourceWarningSettings settings)
	{
		if (!Present(writer, settings)) return;
		WriteText(writer, settings.TypeName);
		WriteText(writer, settings.VarUnset);
		WriteText(writer, settings.Unreachable);
		WriteText(writer, settings.LocalSameAsGlobal);
		WriteText(writer, settings.NamedArg);
		WriteText(writer, settings.Experimental);
	}

	private static SourceWarningSettings ReadWarningSettings(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		TypeName = ReadText(reader),
		VarUnset = ReadText(reader),
		Unreachable = ReadText(reader),
		LocalSameAsGlobal = ReadText(reader),
		NamedArg = ReadText(reader),
		Experimental = ReadText(reader),
	};

	private static void WriteModuleName(BinaryWriter writer, ModuleSourceName name)
	{
		if (!Present(writer, name)) return;
		WriteText(writer, name.TypeName);
		WriteText(writer, name.Name);
	}

	private static ModuleSourceName ReadModuleName(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		TypeName = ReadText(reader),
		Name = ReadText(reader),
	};

	private static void WriteDllLoad(BinaryWriter writer, SourceDllLoad load)
	{
		if (!Present(writer, load)) return;
		WriteText(writer, load.Path);
		writer.Write(load.IgnoreMissing);
		writer.Write(load.Site);
	}

	private static SourceDllLoad ReadDllLoad(BinaryReader reader) => !reader.ReadBoolean() ? null : new()
	{
		Path = ReadText(reader),
		IgnoreMissing = reader.ReadBoolean(),
		Site = reader.ReadInt32(),
	};
}
