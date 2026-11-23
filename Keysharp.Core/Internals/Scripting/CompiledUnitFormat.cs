using System.Buffers.Binary;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The one carrier of compiled programs: a daemon's reply and a run's program on stdin, the metadata a .cks, .dll,
/// executable or transpiled project carries in its own assembly, and a run-time import's reply. Its writers and readers
/// are the same build, except that a transpiled project's metadata is read by later releases of its minor version. It is
/// a plain binary layout: a preamble, a header of records, the module export names as a separate block, the code
/// images, the resource tables, and the compressed source metadata of each instance. A unit whose image is empty is the
/// assembly that carries the record.
/// <para>The preamble is the magic number, the format version and the creator's version as text. It never changes, so
/// that a reader of any format can name the release that wrote a carrier it rejects.</para>
/// </summary>
public static partial class CompiledUnitFormat
{
	/// <summary>The layout this build writes and reads, which the graph's header holds once.</summary>
	public const int Version = 5;
	/// <summary>The resource a compiled program's assembly carries its graph in.</summary>
	public const string ResourceName = "Keysharp.CompiledProgram";
	/// <summary>The largest compiled artifact, or graph payload in one, a reader accepts.</summary>
	public const int MaximumArtifactBytes = 512 << 20;
	public static string CreatorVersion { get; } = typeof(CompiledUnitFormat).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
	private static readonly System.Version runtimeVersion = System.Version.Parse(CreatorVersion);
	/// <summary>The first release whose transpiled projects later releases of its minor version run.</summary>
	internal static readonly System.Version FirstCompatibleRelease = new(0, 1, 0, 0);
	private const int Magic = 0x3355534b;
	private const int MaximumUnits = 4096;
	private const int MaximumImageBytes = 256 << 20;
	private const int MaximumMetadataBytes = 128 << 20;
	private const int MaximumResources = 4096;

	/// <summary>Whether a carrier's first bytes start a graph rather than, say, an assembly.</summary>
	internal static bool IsGraph(ReadOnlySpan<byte> head) => head.Length >= 4 && BinaryPrimitives.ReadInt32LittleEndian(head) == Magic;

	public static byte[] Pack(CompiledUnitGraph graph, bool interfaces = true)
	{
		using var stream = new MemoryStream();
		Write(stream, graph, interfaces);
		return stream.ToArray();
	}

	public static CompiledUnitGraph Unpack(byte[] bytes)
	{
		using var stream = new MemoryStream(bytes, writable: false);
		var graph = Read(stream);
		if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected data after the compiled graph.");
		return graph;
	}

	/// <summary>
	/// Writes a graph. Without <paramref name="interfaces"/> the module export names, which only an import binds against,
	/// are left out, as a run needs none of them, and so is the image of a unit whose every instance loads from a merged
	/// image. The writers trust their graph: a reader validates whatever it receives.
	/// </summary>
	public static void Write(Stream stream, CompiledUnitGraph graph, bool interfaces = true)
	{
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		WriteText(writer, CreatorVersion);
		WriteBlock(writer, header =>
		{
			header.Write(interfaces);
			WriteList(header, graph.Units, static (unitWriter, unit) => WriteDescriptor(unitWriter, unit.Descriptor));
			WriteList(header, graph.Instances, WriteInstance);
			WriteSchedule(header, graph.Schedule);
			WriteApplication(header, graph.Application);
			WriteList(header, graph.Merged, WriteMerged);
		});
		WriteBlock(writer, names =>
		{
			if (interfaces)
				foreach (var unit in graph.Units)
					WriteInterfaces(names, unit.Descriptor);
		});
		var inMerged = graph.Merged.SelectMany(image => image.Instances).ToHashSet();
		foreach (var unit in graph.Units)
		{
			var held = !interfaces && graph.Instances.Select((instance, index) => (instance, index))
				.Where(entry => entry.instance.CodeId == unit.Descriptor.CodeId).All(entry => inMerged.Contains(entry.index));
			writer.Write(held);
			WriteBlob(writer, held ? [] : unit.CodeImage);
			writer.Write(unit.GapOffset);
			writer.Write(unit.GapLength);
		}
		foreach (var merged in graph.Merged)
			WriteBlob(writer, merged.CodeImage);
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

	/// <summary>Reads and validates a graph. <paramref name="skipInterfaces"/> passes over the export names, which only
	/// an import binds against, as a launch needs none of them.</summary>
	public static CompiledUnitGraph Read(Stream stream, bool skipInterfaces = false) => Validate(Decode(stream, skipInterfaces));

	/// <summary>Reads a graph without validating it, which every reader but a round-trip test does next.</summary>
	internal static CompiledUnitGraph Decode(Stream stream, bool skipInterfaces = false)
	{
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		if (reader.ReadInt32() != Magic)
			throw new InvalidDataException("Unsupported compiled-program format.");
		var format = reader.ReadInt32();
		if (format != Version)
			throw new InvalidDataException($"The compiled program was written by Keysharp {ReadText(reader)} in format {format}, and this runtime, "
				+ $"Keysharp {CreatorVersion}, reads format {Version}.");
		_ = ReadText(reader);
		bool hasInterfaces;
		UnitDescriptor[] descriptors;
		UnitInstance[] headers;
		GraphSchedule schedule;
		ApplicationMetadata application;
		MergedImage[] merged;
		using (var header = BlockReader(ReadBytes(reader, MaximumMetadataBytes)))
		{
			hasInterfaces = header.ReadBoolean();
			descriptors = ReadList(header, ReadDescriptor, MaximumUnits);
			headers = ReadList(header, ReadInstance, MaximumUnits);
			schedule = ReadSchedule(header);
			application = ReadApplication(header);
			merged = ReadList(header, ReadMerged, MaximumUnits);
			EndBlock(header, "compiled-graph header");
		}
		if (descriptors is not { Length: > 0 and <= MaximumUnits } || headers is not { Length: > 0 and <= MaximumUnits })
			throw new InvalidDataException("Invalid compiled-graph header.");
		if (schedule == null || application == null)
			throw new InvalidDataException("The compiled graph has no schedule or application metadata.");
		if (hasInterfaces && !skipInterfaces)
		{
			using var names = BlockReader(ReadBytes(reader, MaximumMetadataBytes));
			for (var i = 0; i < descriptors.Length; i++)
				descriptors[i] = ReadInterfaces(names, descriptors[i]);
			EndBlock(names, "compiled-graph module interfaces");
		}
		else
		{
			// Without the names, a module's are left default, which no import binds against.
			for (var i = 0; i < descriptors.Length; i++)
				if (descriptors[i] is { Modules.IsDefault: false } descriptor)
				{
					var modules = new CompiledModuleInterface[descriptor.Modules.Length];
					for (var m = 0; m < modules.Length; m++)
						modules[m] = descriptor.Modules[m] is { } module ? module with { Names = default } : null;
					descriptors[i] = descriptor with { Modules = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(modules) };
				}
			if (!reader.BaseStream.CanSeek)
				_ = ReadBytes(reader, MaximumMetadataBytes);
			else if (ReadLength(reader, MaximumMetadataBytes) is var skipped and >= 0)
				reader.BaseStream.Seek(skipped, SeekOrigin.Current);
			else
				throw new InvalidDataException("Missing compiled-graph data.");
		}
		var units = new CompiledUnit[descriptors.Length];
		for (var i = 0; i < units.Length; i++)
		{
			var held = reader.ReadBoolean();
			var image = ReadBytes(reader, MaximumImageBytes);
			var gapOffset = reader.ReadInt32();
			var gapLength = reader.ReadInt32();
			if (held && image.Length != 0) throw new InvalidDataException("A unit a merged image holds has an image of its own.");
			units[i] = new CompiledUnit { Descriptor = descriptors[i], CodeImage = image, GapOffset = gapOffset, GapLength = gapLength, InMergedImage = held };
		}
		for (var i = 0; i < (merged?.Length ?? 0); i++)
			merged[i] = (merged[i] ?? throw new InvalidDataException("Invalid compiled-graph merged image.")) with { CodeImage = ReadBytes(reader, MaximumImageBytes) };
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
			Merged = merged,
		};
	}

	/// <summary>
	/// Checks a whole graph before anything in it is loaded or run: every canonical unit, each instance's slot bindings,
	/// and its source metadata against the unit's site layout. One unit at most is the carrying assembly, used once.
	/// <paramref name="transpiled"/> applies the creator rule of a transpiled project's metadata (<see cref="CreatorProblem"/>).
	/// </summary>
	public static CompiledUnitGraph Validate(CompiledUnitGraph graph, bool transpiled = false)
	{
		ArgumentNullException.ThrowIfNull(graph);
		if (graph.Units is not { Length: > 0 } || graph.Instances is not { Length: > 0 })
			throw new InvalidDataException("A compiled graph needs at least one unit and instance.");
		var units = new Dictionary<string, CompiledUnit>(StringComparer.Ordinal);
		foreach (var unit in graph.Units)
		{
			Validate(unit, transpiled);
			if (!units.TryAdd(unit.Descriptor.CodeId, unit))
				throw new InvalidDataException($"The compiled graph repeats unit {unit.Descriptor.CodeId}.");
		}
		var used = new HashSet<string>(StringComparer.Ordinal);
		var carried = 0;
		for (var index = 0; index < graph.Instances.Length; index++)
		{
			var instance = graph.Instances[index] ?? throw new InvalidDataException($"Compiled-graph instance {index} is missing.");
			if (instance.CodeId == null || !units.TryGetValue(instance.CodeId, out var unit))
				throw new InvalidDataException($"Compiled-graph instance {index} names missing unit {instance.CodeId}.");
			used.Add(instance.CodeId);
			if (unit.IsCarrier && ++carried > 1)
				throw new InvalidDataException("The carrying assembly is one instance only.");
			if (instance.Bindings == null || instance.Bindings.Length != unit.Descriptor.SlotCount)
				throw new InvalidDataException($"Compiled-graph instance {index} binds {instance.Bindings?.Length ?? 0} of its unit's {unit.Descriptor.SlotCount} dependency slots.");
			var bound = new HashSet<int>();
			foreach (var target in instance.Bindings)
				if ((uint)target >= (uint)graph.Instances.Length || target == index || !bound.Add(target))
					throw new InvalidDataException($"Compiled-graph instance {index} binds invalid or repeated instance {target}.");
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
		ValidateMerged(graph, units);
		var held = graph.Merged.SelectMany(image => image.Instances).ToHashSet();
		for (var index = 0; index < graph.Instances.Length; index++)
			if (units[graph.Instances[index].CodeId].InMergedImage && !held.Contains(index))
				throw new InvalidDataException($"Compiled-graph instance {index} has no image to load.");
		return graph;
	}

	/// <summary>
	/// Checks the merged images: each holds two or more instances that no other image holds and no carrier is, and binds
	/// every instance outside it that their code binds, once.
	/// </summary>
	private static void ValidateMerged(CompiledUnitGraph graph, Dictionary<string, CompiledUnit> units)
	{
		if (graph.Merged == null)
			throw new InvalidDataException("The compiled graph has no list of merged images.");
		var merged = new HashSet<int>();
		foreach (var image in graph.Merged)
		{
			if (image == null || !IsCodeId(image.CodeId) || image.CodeImage is not { Length: > 0 and <= MaximumImageBytes }
				|| image.Instances is not { Length: > 1 } || image.Dependencies == null)
				throw new InvalidDataException("Invalid compiled-graph merged image.");
			var inside = new HashSet<int>();
			foreach (var index in image.Instances)
				if ((uint)index >= (uint)graph.Instances.Length || !inside.Add(index) || !merged.Add(index) || units[graph.Instances[index].CodeId].IsCarrier)
					throw new InvalidDataException($"A merged image holds invalid or repeated instance {index}.");
			var outside = new HashSet<int>();
			foreach (var index in image.Dependencies)
				if ((uint)index >= (uint)graph.Instances.Length || inside.Contains(index) || !outside.Add(index))
					throw new InvalidDataException($"A merged image binds invalid or repeated instance {index}.");
			foreach (var index in image.Instances)
				foreach (var target in graph.Instances[index].Bindings)
					if (!inside.Contains(target) && !outside.Contains(target))
						throw new InvalidDataException($"Instance {index} binds instance {target}, which its merged image does not.");
		}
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

	/// <summary>Checks one canonical unit: creator version, layout and interfaces.</summary>
	public static void Validate(CompiledUnit unit, bool transpiled = false)
	{
		ArgumentNullException.ThrowIfNull(unit);
		var descriptor = unit.Descriptor ?? throw new InvalidDataException("Invalid compiled-unit descriptor.");
		if (CreatorProblem(descriptor.CreatorVersion, runtimeVersion, transpiled) is { } problem)
			throw new InvalidDataException(problem);
		if (!IsCodeId(descriptor.Key) || !IsCodeId(descriptor.CodeId)
			|| descriptor.SourceSiteCount <= 0 || descriptor.SlotCount < 0 || descriptor.Capabilities == null
			|| descriptor.Capabilities.Any(string.IsNullOrEmpty) || descriptor.RequiredComponents == null
			|| descriptor.RequiredComponents.Any(string.IsNullOrEmpty) || descriptor.RequiredProviders == null
			|| descriptor.RequiredProviders.Any(string.IsNullOrEmpty) || descriptor.Modules.IsDefault)
			throw new InvalidDataException("Invalid compiled-unit descriptor.");
		if (unit.CodeImage is not { Length: <= MaximumImageBytes } || unit.GapOffset < 0 || unit.GapLength < 0 || unit.GapOffset > unit.CodeImage.Length
			|| unit.GapLength > MaximumImageBytes - unit.CodeImage.Length || unit.GapLength != 0 && unit.IsCarrier)
			throw new InvalidDataException("The compiled-unit image is invalid.");
		CompiledModuleInterfaces.Validate(descriptor.Modules, Enumerable.Range(0, descriptor.SlotCount).ToArray());
	}

	/// <summary>
	/// Why code that Keysharp <paramref name="creator"/> wrote cannot run on <paramref name="runtime"/>, or null when it can.
	/// A compiled unit binds the runtime's members in its IL, so only the build that wrote it runs it. A transpiled project
	/// was built from its C# against the runtime, so from <see cref="FirstCompatibleRelease"/> on, a runtime accepts its
	/// metadata from any release of the same major.minor that is not newer than itself. Nothing newer is accepted.
	/// </summary>
	internal static string CreatorProblem(string creator, System.Version runtime, bool transpiled)
	{
		static System.Version Full(System.Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
		var what = transpiled ? "transpiled project" : "compiled program";
		runtime = Full(runtime);
		if (!System.Version.TryParse(creator, out var made))
			return $"The {what} names no valid Keysharp version ('{creator}') as its creator. This runtime is Keysharp {runtime}.";
		made = Full(made);
		if (made == runtime)
			return null;
		if (made > runtime)
			return $"The {what} was made by Keysharp {made}, which is newer than this runtime, Keysharp {runtime}.";
		if (!transpiled)
			return $"The compiled program was made by Keysharp {made}, and this runtime, Keysharp {runtime}, runs only programs it compiled itself. "
				+ "Recompile it with this version.";
		if (runtime >= FirstCompatibleRelease && made.Major == runtime.Major && made.Minor == runtime.Minor)
			return null;
		return $"The transpiled project was made by Keysharp {made}, and this runtime, Keysharp {runtime}, runs only projects transpiled by "
			+ (runtime >= FirstCompatibleRelease ? $"Keysharp {runtime.Major}.{runtime.Minor} releases up to its own" : "itself")
			+ ". Transpile it again with this version.";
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
			Require(module.Compatibility is { Length: > 0 }, $"module slot {module.Address.ModuleSlot} is incomplete");
		}
		foreach (var module in modules)
		{
			var at = $"module slot {module.Address.ModuleSlot}";
			// What a module reopens was compiled before it, so it is a module of a dependency.
			Require(module.Extends == null || module.Extends is { UnitSlot: >= 0, ModuleSlot: >= 0, TypeName.Length: > 0 }
				&& dependencySlots.Contains(module.Extends.UnitSlot), $"{at} reopens a module that is not a dependency's");
			// A graph read for a run leaves the names out.
			for (var i = 0; i < (module.Names.IsDefault ? 0 : module.Names.Length); i++)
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
