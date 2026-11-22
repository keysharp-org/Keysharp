using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The graph carrier shared by daemon transport, compiled artifacts and the runtime loader. Its writers and readers are
/// always the same build, so it is a plain binary layout: a header of records, the module export names as a separate
/// block, the code images, the resource tables, and the compressed source metadata of each instance.
/// </summary>
public static partial class CompiledUnitFormat
{
	public const int Version = UnitDescriptor.CurrentFormatVersion;
	public const string ResourceName = "Keysharp.CompiledUnit";
	/// <summary>The metadata of a program compiled outside Keysharp, from an exported C# project: one instance whose code is
	/// the assembly carrying the resource.</summary>
	public const string ProgramResourceName = "Keysharp.CompiledProgram";
	/// <summary>The largest compiled artifact, or graph payload in one, a reader accepts.</summary>
	public const int MaximumArtifactBytes = 512 << 20;
	public static string CreatorVersion { get; } = typeof(CompiledUnitFormat).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
	private static readonly System.Version runtimeVersion = System.Version.Parse(CreatorVersion);
	private const int Magic = 0x3155534b;
	private const int MaximumUnits = 4096;
	private const int MaximumImageBytes = 256 << 20;
	private const int MaximumMetadataBytes = 128 << 20;
	private const int MaximumResources = 4096;

	/// <summary>Whether a carrier's first bytes start a graph rather than, say, an assembly.</summary>
	internal static bool IsGraph(ReadOnlySpan<byte> head) => head.Length >= 4 && BinaryPrimitives.ReadInt32LittleEndian(head) == Magic;

	public static byte[] Pack(CompiledUnitGraph graph)
	{
		using var stream = new MemoryStream();
		Write(stream, graph);
		return stream.ToArray();
	}

	public static CompiledUnitGraph Unpack(byte[] bytes)
	{
		using var stream = new MemoryStream(bytes, writable: false);
		var graph = Read(stream);
		if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected data after the compiled graph.");
		return graph;
	}

	// The writers trust their graph: a reader validates whatever it receives.
	public static void Write(Stream stream, CompiledUnitGraph graph) => WriteGraph(stream, graph, runtime: false);

	/// <summary>
	/// The canonical graph carrier with the export shapes omitted for execution, which needs module addresses, startup
	/// declarations and what a module reopens. Export shapes stay in the canonical artifact.
	/// </summary>
	internal static void WriteRuntime(Stream stream, CompiledUnitGraph graph) => WriteGraph(stream, graph, runtime: true);

	private static void WriteGraph(Stream stream, CompiledUnitGraph graph, bool runtime)
	{
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		WriteBlock(writer, header =>
		{
			header.Write(runtime);
			WriteList(header, graph.Units, static (unitWriter, unit) => WriteDescriptor(unitWriter, unit.Descriptor));
			WriteList(header, graph.Instances, WriteInstance);
			WriteSchedule(header, graph.Schedule);
			WriteApplication(header, graph.Application);
		});
		WriteBlock(writer, interfaces =>
		{
			if (!runtime)
				foreach (var unit in graph.Units)
					WriteInterfaces(interfaces, unit.Descriptor);
		});
		foreach (var unit in graph.Units) WriteBlob(writer, unit.CodeImage);
		WriteMetadata(writer, graph);
	}

	private static void WriteMetadata(BinaryWriter writer, CompiledUnitGraph graph)
	{
		WriteResources(writer, graph.Application.Resources);
		writer.Write(graph.AssetScopes.Count);
		foreach (var scope in graph.AssetScopes) WriteResources(writer, scope);
		using var metadata = new MemoryStream();
		using (var compressed = new BrotliStream(metadata, CompressionLevel.Fastest, leaveOpen: true))
		using (var sourceWriter = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true))
		{
			Span<byte> sites = stackalloc byte[12 * 256];
			foreach (var instance in graph.Instances)
			{
				var source = instance.Source;
				WriteSource(sourceWriter, source);
				sourceWriter.Write(source.Sites.Length);
				for (var offset = 0; offset < source.Sites.Length; offset += 256)
				{
					var count = Math.Min(256, source.Sites.Length - offset);
					for (var i = 0; i < count; i++)
					{
						var site = source.Sites[offset + i];
						BinaryPrimitives.WriteInt32LittleEndian(sites[(i * 12)..], site.FileIndex);
						BinaryPrimitives.WriteInt32LittleEndian(sites[(i * 12 + 4)..], site.Line);
						BinaryPrimitives.WriteInt32LittleEndian(sites[(i * 12 + 8)..], site.Column);
					}
					sourceWriter.Write(sites[..(count * 12)]);
				}
			}
		}
		WriteBlob(writer, metadata.ToArray());
	}

	public static CompiledUnitGraph Read(Stream stream) => Validate(Decode(stream, runtime: false), images: true);

	/// <summary>
	/// Reads a runtime view. <paramref name="fromDaemon"/> marks the compile daemon's reply, whose images this build's
	/// compiler emitted moments ago: only a compiler bug could make them disagree with their descriptors, which Debug builds
	/// still check. Hashing the images and reading their metadata would start both readers, about 10 ms of a launch.
	/// </summary>
	internal static CompiledUnitGraph ReadRuntime(Stream stream, bool fromDaemon = false) =>
		Validate(Decode(stream, runtime: true), images: !fromDaemon || isDebugBuild);

#if DEBUG
	private const bool isDebugBuild = true;
#else
	private const bool isDebugBuild = false;
#endif

	/// <summary>
	/// Writes the execution metadata of a single-instance graph whose code is compiled elsewhere: the carrier
	/// <see cref="WriteRuntime"/> writes, with no code image and no image hash.
	/// </summary>
	internal static void WriteProgram(Stream stream, CompiledUnitGraph graph) => WriteRuntime(stream, graph with
	{
		Units = [.. graph.Units.Select(unit => unit with { CodeImage = [], Descriptor = unit.Descriptor with { CodeImageHash = "" } })],
		Application = graph.Application with { Resources = new Dictionary<string, byte[]>(StringComparer.Ordinal) },
		AssetScopes = [],
	});

	/// <summary>Reads what <see cref="WriteProgram"/> wrote. The code it describes is the assembly carrying it, so only
	/// the metadata's own consistency is checked here, and the type lookups at registration check it against the code.</summary>
	internal static CompiledUnitGraph ReadProgram(Stream stream) => Validate(Decode(stream, runtime: true), images: false, program: true);

	/// <summary>Reads a graph without validating it, which every reader but a round-trip test does next.</summary>
	internal static CompiledUnitGraph Decode(Stream stream, bool runtime)
	{
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
			throw new InvalidDataException("Unsupported compiled-unit format.");
		bool runtimeView;
		UnitDescriptor[] descriptors;
		UnitInstance[] headers;
		GraphSchedule schedule;
		ApplicationMetadata application;
		using (var header = BlockReader(ReadBytes(reader, MaximumMetadataBytes)))
		{
			runtimeView = header.ReadBoolean();
			descriptors = ReadList(header, ReadDescriptor, MaximumUnits);
			headers = ReadList(header, ReadInstance, MaximumUnits);
			schedule = ReadSchedule(header);
			application = ReadApplication(header);
			EndBlock(header, "compiled-graph header");
		}
		if (descriptors is not { Length: > 0 and <= MaximumUnits } || headers is not { Length: > 0 and <= MaximumUnits })
			throw new InvalidDataException("Invalid compiled-graph header.");
		if (schedule == null || application == null)
			throw new InvalidDataException("The compiled graph has no schedule or application metadata.");
		if (runtimeView && !runtime)
			throw new InvalidDataException("An execution metadata view is not an importable compiled artifact.");
		if (!runtime)
		{
			using var names = BlockReader(ReadBytes(reader, MaximumMetadataBytes));
			for (var i = 0; i < descriptors.Length; i++)
				descriptors[i] = ReadInterfaces(names, descriptors[i]);
			EndBlock(names, "compiled-graph module interfaces");
		}
		else if (!reader.BaseStream.CanSeek)
			_ = ReadBytes(reader, MaximumMetadataBytes);
		// A launch from an artifact passes over the export names, which only an import binds against.
		else if (ReadLength(reader, MaximumMetadataBytes) is var skipped and >= 0)
			reader.BaseStream.Seek(skipped, SeekOrigin.Current);
		else
			throw new InvalidDataException("Missing compiled-graph data.");
		var units = new CompiledUnit[descriptors.Length];
		for (var i = 0; i < units.Length; i++)
			units[i] = new CompiledUnit { Descriptor = descriptors[i], CodeImage = ReadBytes(reader, MaximumImageBytes) };
		var resources = ReadResources(reader);
		var scopeCount = reader.ReadInt32();
		if (scopeCount is < 0 or > MaximumUnits) throw new InvalidDataException("Invalid compiled-graph asset scopes.");
		var scopes = new IReadOnlyDictionary<string, byte[]>[scopeCount];
		for (var i = 0; i < scopeCount; i++) scopes[i] = ReadResources(reader);
		using var packedMetadata = new MemoryStream(ReadBytes(reader, MaximumMetadataBytes), writable: false);
		using var compressed = new BrotliStream(packedMetadata, CompressionMode.Decompress);
		using var metadata = new MemoryStream();
		var buffer = new byte[8192];
		int count;
		while ((count = compressed.Read(buffer)) != 0)
		{
			if (metadata.Length + count > MaximumMetadataBytes) throw new InvalidDataException("Compiled-unit metadata is too large.");
			metadata.Write(buffer, 0, count);
		}
		metadata.Position = 0;
		using var sourceReader = new BinaryReader(metadata, Encoding.UTF8, leaveOpen: true);
		var instances = new UnitInstance[headers.Length];
		var sites = new byte[12 * 256];
		for (var index = 0; index < instances.Length; index++)
		{
			var entry = headers[index] ?? throw new InvalidDataException("Invalid compiled-graph instance.");
			var source = ReadSource(sourceReader) ?? throw new InvalidDataException("Missing compiled-unit source metadata.");
			var siteCount = sourceReader.ReadInt32();
			if (siteCount <= 0 || metadata.Length - metadata.Position < (long)siteCount * 12)
				throw new InvalidDataException("Invalid compiled-unit source table.");
			var sourceSites = new SourceSite[siteCount];
			for (var offset = 0; offset < siteCount; offset += 256)
			{
				var entries = Math.Min(256, siteCount - offset);
				metadata.ReadExactly(sites, 0, entries * 12);
				for (var i = 0; i < entries; i++)
					sourceSites[offset + i] = new SourceSite(BinaryPrimitives.ReadInt32LittleEndian(sites.AsSpan(i * 12)),
						BinaryPrimitives.ReadInt32LittleEndian(sites.AsSpan(i * 12 + 4)), BinaryPrimitives.ReadInt32LittleEndian(sites.AsSpan(i * 12 + 8)));
			}
			instances[index] = entry with { Source = source with { Sites = sourceSites } };
		}
		if (metadata.Position != metadata.Length) throw new InvalidDataException("Unexpected data after the compiled-unit metadata.");
		return new CompiledUnitGraph
		{
			Units = units, Instances = instances, Schedule = schedule,
			Application = application with { Resources = resources },
			AssetScopes = scopes,
		};
	}

	/// <summary>
	/// Checks a whole graph before anything in it is loaded or run: every canonical unit, each instance's slot bindings
	/// against its unit's declared dependencies, and its source metadata against the unit's site layout.
	/// </summary>
	public static void Validate(CompiledUnitGraph graph) => Validate(graph, images: true);

	// A program's metadata carries no image to check, and its one instance has no dependencies to bind.
	private static CompiledUnitGraph Validate(CompiledUnitGraph graph, bool images, bool program = false)
	{
		ArgumentNullException.ThrowIfNull(graph);
		if (graph.Units is not { Length: > 0 } || graph.Instances is not { Length: > 0 })
			throw new InvalidDataException("A compiled graph needs at least one unit and instance.");
		if (program && (graph.Units.Length != 1 || graph.Instances.Length != 1 || graph.AssetScopes.Count != 0))
			throw new InvalidDataException("A program's metadata describes exactly one unit and instance.");
		var units = new Dictionary<string, CompiledUnit>(StringComparer.Ordinal);
		foreach (var unit in graph.Units)
		{
			Validate(unit, images, program);
			if (!units.TryAdd(unit.Descriptor.CodeId, unit))
				throw new InvalidDataException($"The compiled graph repeats unit {unit.Descriptor.CodeId}.");
		}
		var used = new HashSet<string>(StringComparer.Ordinal);
		for (var index = 0; index < graph.Instances.Length; index++)
		{
			var instance = graph.Instances[index] ?? throw new InvalidDataException($"Compiled-graph instance {index} is missing.");
			if (instance.CodeId == null || !units.TryGetValue(instance.CodeId, out var unit))
				throw new InvalidDataException($"Compiled-graph instance {index} names missing unit {instance.CodeId}.");
			used.Add(instance.CodeId);
			var dependencies = unit.Descriptor.Dependencies;
			if (instance.Bindings == null || instance.Bindings.Length != dependencies.Length)
				throw new InvalidDataException($"Compiled-graph instance {index} binds {instance.Bindings?.Length ?? 0} of its unit's {dependencies.Length} dependency slots.");
			var bound = new HashSet<int>();
			for (var slot = 0; slot < dependencies.Length; slot++)
			{
				var target = instance.Bindings[slot];
				if ((uint)target >= (uint)index || !bound.Add(target))
					throw new InvalidDataException($"Compiled-graph instance {index} slot {slot} binds invalid or repeated instance {target}.");
				if (units[graph.Instances[target].CodeId].Descriptor is var targetUnit && (targetUnit.InterfaceId != dependencies[slot].InterfaceId || targetUnit.NameId != dependencies[slot].NameId))
					throw new InvalidDataException($"Compiled-graph instance {index} slot {slot} needs interface {dependencies[slot].InterfaceId} but binds unit {graph.Instances[target].CodeId}.");
			}
			// A dependency's own dependencies are reachable through its signatures, so each must be the instance this unit's
			// code was compiled to share with it: the one its own slot for it binds.
			for (var slot = 0; slot < dependencies.Length; slot++)
			{
				var inner = graph.Instances[instance.Bindings[slot]].Bindings;
				var map = dependencies[slot].Slots;
				if (map.Length != inner.Length)
					throw new InvalidDataException($"Compiled-graph instance {index} slot {slot} maps {map.Length} of its dependency's {inner.Length} slots.");
				for (var position = 0; position < map.Length; position++)
					if (instance.Bindings[map[position]] != inner[position])
						throw new InvalidDataException($"Compiled-graph instance {index} slot {slot} shares instance {instance.Bindings[map[position]]} where its dependency binds {inner[position]}.");
			}
			foreach (var module in unit.Descriptor.Modules)
				if (module.Extends is { } extended && !units[graph.Instances[instance.Bindings[extended.UnitSlot]].CodeId].Descriptor.Modules
					.Any(target => target.Address.ModuleSlot == extended.ModuleSlot && target.Address.TypeName == extended.TypeName))
					throw new InvalidDataException($"Compiled-graph instance {index} module slot {module.Address.ModuleSlot} reopens a module that does not exist in its bound dependency.");
			Validate(instance.Source, unit.Descriptor);
		}
		if (used.Count != units.Count)
			throw new InvalidDataException("The compiled graph contains a unit no instance uses.");
		ValidateSchedule(graph, units);
		var application = graph.Application ?? throw new InvalidDataException("The compiled graph has no application metadata.");
		if (application.Name == null || application.WarningMode is not ("Off" or "StdOut" or "OutputDebug" or "MsgBox")
			|| !IsResourceTable(application.Resources))
			throw new InvalidDataException("Invalid compiled-graph application metadata.");
		if (graph.AssetScopes == null || !graph.AssetScopes.All(IsResourceTable)
			|| graph.Instances.Any(instance => instance.AssetScope < -1 || instance.AssetScope >= graph.AssetScopes.Count))
			throw new InvalidDataException("Invalid compiled-graph asset scopes.");
		return graph;
	}

	/// <summary>
	/// Checks that the schedule names an entry and runs every module once in each required phase, with a
	/// <c>#Startup</c> section exactly when its interface declares one.
	/// </summary>
	private static void ValidateSchedule(CompiledUnitGraph graph, Dictionary<string, CompiledUnit> units)
	{
		var schedule = graph.Schedule ?? throw new InvalidDataException("The compiled graph has no schedule.");
		if (schedule.Startup == null || schedule.Declarations == null || schedule.AutoExecute == null || schedule.ScriptThread == null)
			throw new InvalidDataException("The compiled graph has an incomplete schedule.");
		CompiledModuleInterface Module(GraphModuleReference module, string role) =>
			module != null && (uint)module.InstanceIndex < (uint)graph.Instances.Length
				&& units[graph.Instances[module.InstanceIndex].CodeId].Descriptor.Modules.FirstOrDefault(candidate => candidate.Address.ModuleSlot == module.ModuleSlot) is { } found
				? found : throw new InvalidDataException($"The compiled graph's {role} names a module that does not exist.");
		_ = Module(schedule.Entry, "entry");
		foreach (var (phase, role) in new[] { (schedule.Startup, "startup"), (schedule.Declarations, "declaration"), (schedule.AutoExecute, "auto-execute"), (schedule.ScriptThread, "script-thread") })
		{
			var seen = new HashSet<GraphModuleReference>();
			foreach (var module in phase)
			{
				_ = Module(module, role + " schedule");
				if (!seen.Add(module)) throw new InvalidDataException($"The compiled graph's {role} schedule repeats a module.");
			}
		}
		foreach (var module in schedule.Startup)
			if (!Module(module, "startup schedule").HasStartup)
				throw new InvalidDataException("The compiled graph's startup schedule names a module without a #Startup section.");
		var modules = graph.Instances.SelectMany(instance => units[instance.CodeId].Descriptor.Modules).ToArray();
		if (schedule.Declarations.Length != modules.Length)
			throw new InvalidDataException("The compiled graph's declaration schedule omits a module.");
		if (schedule.AutoExecute.Length != modules.Length)
			throw new InvalidDataException("The compiled graph's auto-execute schedule omits a module.");
		if (schedule.Startup.Length != modules.Count(module => module.HasStartup))
			throw new InvalidDataException("The compiled graph's startup schedule omits a #Startup section.");
	}

	/// <summary>
	/// Checks one canonical unit: creator and format versions, image hash, layout and interfaces. Unit code binds runtime
	/// members directly, and before 1.0 any release may change them, so a prerelease accepts only its own units.
	/// </summary>
	public static void Validate(CompiledUnit unit) => Validate(unit, images: true);

	// Without images, the image's hash and metadata are not checked against the descriptor; a program has no image.
	private static void Validate(CompiledUnit unit, bool images, bool program = false)
	{
		ArgumentNullException.ThrowIfNull(unit);
		var descriptor = unit.Descriptor;
		var runtime = runtimeVersion;
		if (descriptor == null || !System.Version.TryParse(descriptor.CreatorVersion, out var creator)
			|| (runtime.Major == 0 ? creator != runtime : creator.Major != runtime.Major))
			throw new InvalidDataException($"Compiled unit was created by incompatible Keysharp version '{descriptor?.CreatorVersion}'. This runtime is {CreatorVersion}.");
		if (descriptor.FormatVersion != Version || !IsCodeId(descriptor.CodeId) || !IsCodeId(descriptor.InterfaceId) || !IsCodeId(descriptor.NameId) || string.IsNullOrEmpty(descriptor.ProgramTypeName)
			|| descriptor.SourceSiteCount <= 0 || descriptor.Capabilities == null
			|| descriptor.Capabilities.Any(string.IsNullOrEmpty) || descriptor.RequiredComponents == null
			|| descriptor.RequiredComponents.Any(string.IsNullOrEmpty) || descriptor.RequiredProviders == null
			|| descriptor.RequiredProviders.Any(string.IsNullOrEmpty))
			throw new InvalidDataException("Invalid compiled-unit descriptor.");
		if (program ? unit.CodeImage.Length != 0
			: !IsCodeId(descriptor.CodeImageHash) || unit.CodeImage is not { Length: > 0 and <= MaximumImageBytes }
			|| images && !string.Equals(descriptor.CodeImageHash, Convert.ToHexString(SHA256.HashData(unit.CodeImage)), StringComparison.Ordinal))
			throw new InvalidDataException("The compiled-unit image does not match its descriptor.");
		if (descriptor.Modules.IsDefaultOrEmpty || descriptor.Dependencies == null || program && descriptor.Dependencies.Length != 0)
			throw new InvalidDataException("Invalid compiled-unit layout.");
		for (var slot = 0; slot < descriptor.Dependencies.Length; slot++)
			if (descriptor.Dependencies[slot] is not { } dependency || dependency.Slot != slot || !IsCodeId(dependency.InterfaceId) || !IsCodeId(dependency.NameId)
				|| dependency.Slots == null || dependency.Slots.Any(target => (uint)target >= (uint)descriptor.Dependencies.Length || target == slot)
				|| dependency.Slots.Distinct().Count() != dependency.Slots.Length)
				throw new InvalidDataException("Invalid compiled-unit dependency.");
		CompiledModuleInterfaces.Validate(descriptor.Modules, Enumerable.Range(0, descriptor.Dependencies.Length).ToArray());
		if (images)
			ValidateImage(unit);
	}

	/// <summary>Checks an instance's source metadata against the layout its unit's code addresses.</summary>
	public static void Validate(SourceMetadata source, UnitDescriptor descriptor)
	{
		ArgumentNullException.ThrowIfNull(descriptor);
		if (source == null || source.CodeId != descriptor.CodeId)
			throw new InvalidDataException("The source metadata belongs to another compiled unit.");
		if (source.Files == null || source.Sites is not { Length: > 0 } || source.Sites[0] != default || source.GroupFiles == null
			|| source.Sites.Length < descriptor.SourceSiteCount || source.Warnings == null || source.WarningSettings == null || source.ImportTables == null || source.ModuleNames == null
			|| source.DllLoads == null)
			throw new InvalidDataException("The source metadata does not match its compiled unit's site layout.");
		foreach (var site in source.Sites.AsSpan(1))
			if ((uint)site.FileIndex >= (uint)source.Files.Length || site.Line < 0 || site.Column < 0)
				throw new InvalidDataException("Invalid compiled-unit source site.");
		foreach (var file in source.Files)
			if (file == null || file.Name == null || file.LineFile == null)
				throw new InvalidDataException("Invalid compiled-unit source file.");
		foreach (var file in source.GroupFiles)
			if ((uint)file >= (uint)source.Files.Length)
				throw new InvalidDataException("Invalid compiled-unit group file.");
		var moduleTypes = descriptor.ModuleTypeNames.ToHashSet(StringComparer.Ordinal);
		var moduleNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var module in source.ModuleNames)
			if (module == null || !moduleTypes.Contains(module.TypeName ?? "") || module.Name == null || !moduleNames.Add(module.TypeName))
				throw new InvalidDataException("Invalid compiled-unit module name.");
		foreach (var warning in source.Warnings)
			if (warning == null || (uint)warning.Site >= (uint)source.Sites.Length || warning.Message == null
				|| warning.Mode is not ("On" or "StdOut" or "OutputDebug" or "MsgBox"))
				throw new InvalidDataException("Invalid compiled-unit warning.");
		static bool IsWarningMode(string mode) => mode is "Off" or "On" or "StdOut" or "OutputDebug" or "MsgBox";
		foreach (var settings in source.WarningSettings)
			if (settings == null || !moduleTypes.Contains(settings.TypeName ?? "") || !IsWarningMode(settings.VarUnset) || !IsWarningMode(settings.Unreachable)
				|| !IsWarningMode(settings.LocalSameAsGlobal) || !IsWarningMode(settings.NamedArg) || !IsWarningMode(settings.Experimental))
				throw new InvalidDataException("Invalid compiled-unit warning settings.");
		foreach (var table in source.ImportTables)
			if (table == null || !moduleTypes.Contains(table.TypeName ?? "") || table.Data == null)
				throw new InvalidDataException("Invalid compiled-unit import table.");
		// The code finds each load by its directive's site.
		var loadSites = new HashSet<int>();
		foreach (var load in source.DllLoads)
			if (load == null || load.Site <= 0 || load.Site >= descriptor.SourceSiteCount || !loadSites.Add(load.Site) || load.Path == null)
				throw new InvalidDataException("Invalid compiled-unit DLL load.");
	}

	/// <summary>Validates the canonical PE's definition and every unit reference against its descriptor, without loading it.</summary>
	private static void ValidateImage(CompiledUnit unit)
	{
		try
		{
			using var pe = new PEReader(new MemoryStream(unit.CodeImage, writable: false));
			if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } cor || (cor.Flags & CorFlags.ILOnly) == 0)
				throw new InvalidDataException("The compiled unit is not a managed IL image.");
			var reader = pe.GetMetadataReader();
			if (!reader.IsAssembly || reader.MetadataKind != MetadataKind.Ecma335)
				throw new InvalidDataException("The compiled unit is not an ECMA assembly.");
			var definition = reader.GetAssemblyDefinition();
			if (!string.Equals(reader.GetString(definition.Name), CompiledUnitIdentity.CanonicalName(unit.Descriptor.NameId), StringComparison.OrdinalIgnoreCase)
				|| definition.Version != CompiledUnitIdentity.CanonicalVersion || !reader.GetString(definition.Culture).Equals("", StringComparison.Ordinal)
				|| (definition.Flags & AssemblyFlags.PublicKey) == 0
				|| !reader.GetBlobBytes(definition.PublicKey).AsSpan().SequenceEqual(CompiledUnitIdentity.PublicKey.AsSpan())
				|| (cor.Flags & CorFlags.StrongNameSigned) == 0)
				throw new InvalidDataException("The compiled-unit definition does not match its canonical identity policy.");
			foreach (var handle in reader.AssemblyReferences)
			{
				var reference = reader.GetAssemblyReference(handle);
				var name = reader.GetString(reference.Name);
				var key = reader.GetBlobBytes(reference.PublicKeyOrToken);
				if (!CompiledUnitIdentity.IsUnitName(name) && !CompiledUnitIdentity.HasUnitKey(key)) continue;
				if (!CompiledUnitIdentity.TryGetSlotVersion(reference.Version, out var slot) || (uint)slot >= (uint)unit.Descriptor.Dependencies.Length
					|| !string.Equals(name, CompiledUnitIdentity.CanonicalName(unit.Descriptor.Dependencies[slot].NameId), StringComparison.OrdinalIgnoreCase)
					|| !reader.GetString(reference.Culture).Equals("", StringComparison.Ordinal)
					|| !key.AsSpan().SequenceEqual(
						(reference.Flags & AssemblyFlags.PublicKey) != 0 ? CompiledUnitIdentity.PublicKey.AsSpan() : CompiledUnitIdentity.PublicKeyToken.AsSpan()))
					throw new InvalidDataException($"The compiled-unit reference '{name}, Version={reference.Version}' has an invalid dependency-slot binding.");
			}
		}
		catch (Exception error) when (error is BadImageFormatException or ArgumentException or OverflowException)
		{
			throw new InvalidDataException("The compiled-unit image has invalid metadata.", error);
		}
	}

	private static bool IsCodeId(string codeId)
	{
		if (codeId?.Length != 64) return false;
		foreach (var c in codeId)
			if (!Uri.IsHexDigit(c)) return false;
		return true;
	}

	private static void WriteResources(BinaryWriter writer, IReadOnlyDictionary<string, byte[]> resources)
	{
		writer.Write(resources.Count);
		foreach (var (name, bytes) in resources.OrderBy(resource => resource.Key, StringComparer.Ordinal))
		{
			WriteText(writer, name);
			WriteBlob(writer, bytes);
		}
	}

	private static Dictionary<string, byte[]> ReadResources(BinaryReader reader)
	{
		var count = reader.ReadInt32();
		if (count is < 0 or > MaximumResources) throw new InvalidDataException("Invalid compiled-graph resource table.");
		var resources = new Dictionary<string, byte[]>(count, StringComparer.Ordinal);
		for (var i = 0; i < count; i++)
			if (!resources.TryAdd(ReadText(reader) ?? "", ReadBytes(reader, MaximumImageBytes)))
				throw new InvalidDataException("The compiled graph repeats a resource.");
		return resources;
	}

	private static bool IsResourceTable(IReadOnlyDictionary<string, byte[]> resources) =>
		resources != null && resources.All(resource => !string.IsNullOrEmpty(resource.Key) && resource.Value != null);
}

public static class CompiledModuleInterfaces
{
	private static readonly string[] provenances = [CompiledNameProvenance.Declared, CompiledNameProvenance.Inline, CompiledNameProvenance.Synthetic,
		CompiledNameProvenance.Imported, CompiledNameProvenance.Wildcard];
	private static readonly string[] kinds = [CompiledNameKind.Variable, CompiledNameKind.Function, CompiledNameKind.Class, CompiledNameKind.Module];
	private static readonly string[] storages = [CompiledBindingStorage.Field, CompiledBindingStorage.Property, CompiledBindingStorage.BuiltinVariable,
		CompiledBindingStorage.Function, CompiledBindingStorage.Class, CompiledBindingStorage.Module];

	/// <summary>
	/// Rejects interfaces a binder must not use: missing or malformed parts, unsorted or duplicate names, unknown
	/// kinds, and owners outside the unit's modules or <paramref name="dependencySlots"/>.
	/// </summary>
	public static void Validate(IReadOnlyList<CompiledModuleInterface> modules, IReadOnlyCollection<int> dependencySlots)
	{
		ArgumentNullException.ThrowIfNull(modules);
		ArgumentNullException.ThrowIfNull(dependencySlots);
		var slots = new HashSet<int>();
		var types = new HashSet<string>(StringComparer.Ordinal);
		foreach (var module in modules)
		{
			Require(module?.Address is { UnitSlot: -1, ModuleSlot: >= 0, TypeName.Length: > 0 }, "a module has an invalid address");
			Require(slots.Add(module.Address.ModuleSlot) && types.Add(module.Address.TypeName), $"module slot {module.Address.ModuleSlot} is not unique");
			Require(module.Compatibility is { Length: > 0 } && !module.Names.IsDefault, $"module slot {module.Address.ModuleSlot} is incomplete");
		}
		foreach (var module in modules)
		{
			var at = $"module slot {module.Address.ModuleSlot}";
			// What a module reopens was compiled before it, so it is a module of a dependency.
			Require(module.Extends == null || module.Extends is { UnitSlot: >= 0, ModuleSlot: >= 0, TypeName.Length: > 0 }
				&& dependencySlots.Contains(module.Extends.UnitSlot), $"{at} reopens a module that is not a dependency's");
			for (var i = 0; i < module.Names.Length; i++)
			{
				var binding = module.Names[i];
				Require(binding is { Name.Length: > 0 }, $"{at} has an unnamed binding");
				var where = $"{at} name '{binding.Name}'";
				Require(i == 0 || StringComparer.OrdinalIgnoreCase.Compare(module.Names[i - 1].Name, binding.Name) < 0, $"{where} is duplicated or out of order");
				Require(provenances.Contains(binding.Provenance) && kinds.Contains(binding.Kind)
					&& storages.Contains(binding.Storage), $"{where} has an unknown provenance, kind or storage");
				Require(!binding.CanReference || binding.IsWritable, $"{where} is referenceable but read-only");
				Target(binding.Target, where, binding.Storage is CompiledBindingStorage.Class or CompiledBindingStorage.Module);
				var own = binding.Provenance is CompiledNameProvenance.Declared or CompiledNameProvenance.Inline;
				Require(binding.Kind == CompiledNameKind.Module == (binding.ModuleValue != null), $"{where} has an inconsistent module value");
				if (binding.ModuleValue != null)
				{
					Target(binding.ModuleValue, where, true);
					Require((binding.ModuleValue.Script != null ? binding.ModuleValue.Script.MemberName : binding.ModuleValue.External.MemberName) == null,
						$"{where} module value names a member");
				}
				var describesShape = own && binding.Target.Script != null;
				Require(binding.Callable == null || binding.Kind == CompiledNameKind.Function, $"{where} has a callable shape but is not a function");
				Require(binding.Class == null || binding.Kind == CompiledNameKind.Class, $"{where} has a class shape but is not a class");
				Require(!describesShape || binding.Kind != CompiledNameKind.Function || binding.Callable != null, $"{where} lacks its callable shape");
				Require(!describesShape || binding.Kind != CompiledNameKind.Class || binding.Class != null, $"{where} lacks its class shape");
				if (binding.Callable != null) Callable(binding.Callable, where);
				if (binding.Class != null) Class(binding.Class, where);
			}
		}

		void Target(CompiledBindingTarget target, string where, bool typeOnly)
		{
			Require(target != null && (target.Script == null) != (target.External == null), $"{where} needs exactly one owner");
			if (target.Script is { } script)
			{
				Require(script.UnitSlot == -1 ? slots.Contains(script.ModuleSlot) : script.UnitSlot >= 0 && dependencySlots.Contains(script.UnitSlot) && script.ModuleSlot >= 0,
					$"{where} names module slot {script.ModuleSlot} of unit slot {script.UnitSlot}, which does not exist");
				Require(script.TypePath != null && (script.MemberName != null || typeOnly), $"{where} has an incomplete script owner");
			}
			else
				Require(target.External is { AssemblyName.Length: > 0, TypeName.Length: > 0 } external && (external.MemberName != null || typeOnly),
					$"{where} has an incomplete CLR owner");
		}

		void Callable(CompiledCallable callable, string where, bool setter = false)
		{
			Require(!callable.Parameters.IsDefault && callable.ImplementationMethodName is { Length: > 0 }, $"{where} has an incomplete callable shape");
			if (setter)
				Require(callable.Parameters is [.., { Name: "value", IsOptional: false, IsByRef: false, IsVariadic: false }], $"{where} setter lacks its value parameter");
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var i = 0; i < callable.Parameters.Length; i++)
			{
				var parameter = callable.Parameters[i];
				Require(parameter != null && (parameter.Name is { Length: > 0 } ? names.Add(parameter.Name) : parameter.IsVariadic),
					$"{where} has a missing or repeated parameter name");
				Require(!parameter.IsVariadic || i == callable.Parameters.Length - 1 || setter && i == callable.Parameters.Length - 2,
					$"{where} has a parameter after its variadic one");
			}
		}

		void Class(CompiledClass shape, string where)
		{
			Require(shape.Name is { Length: > 0 } && shape.TypePath is { Length: > 0 } && !shape.Members.IsDefault && !shape.NestedClasses.IsDefault,
				$"{where} has an incomplete class shape");

			if (shape.Base != null) Target(shape.Base, where, true);
			if (shape.Constructor != null) Callable(shape.Constructor, where);
			var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in shape.Members)
			{
				Require(member is { Name.Length: > 0 } && (member.Call != null) != (member.Get != null || member.Set != null), $"{where} has a malformed class member");
				var kind = member.Call != null ? " method " : " property ";
				Require(members.Add((member.IsStatic ? "static" : "") + kind + member.Name), $"{where} repeats class member {member.Name}");
				if (member.Call != null) Callable(member.Call, where);
				if (member.Get != null) Callable(member.Get, where);
				if (member.Set != null) Callable(member.Set, where, setter: true);
			}
			var nested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var inner in shape.NestedClasses)
			{
				Require(inner != null && nested.Add(inner.Name ?? "") && inner.TypePath?.StartsWith(shape.TypePath + "+", StringComparison.Ordinal) == true,
					$"{where} has a malformed nested class");
				Class(inner, where);
			}
		}
	}

	private static void Require(bool condition, string message)
	{
		if (!condition) throw new InvalidDataException("Invalid compiled module interface: " + message + ".");
	}
}
