using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// The one carrier of compiled programs: a daemon's reply and a run's program on stdin, the metadata a .cks, .dll,
/// executable or transpiled project carries in its own assembly, and a run-time import's reply. Its writers and readers
/// are the same build, except that a transpiled project's metadata is read by later releases of its minor version. It is
/// a plain binary layout: a preamble, a header of records, the module export names as a separate block, the code
/// images, the resource tables, the compressed source metadata of each instance and, apart from it, the compressed source
/// texts. A unit whose image is empty is the
/// assembly that carries the record, unless a merged image holds it.
/// <para>The preamble is the magic number, the format version and the creator's version as text. It never changes, so
/// that a reader of any format can name the release that wrote a carrier it rejects.</para>
/// </summary>
public static partial class CompiledUnitFormat
{
	/// <summary>The layout this build writes and reads, which the graph's header holds once.</summary>
	public const int Version = 1;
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
	internal const int MaximumImageBytes = 256 << 20;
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

	/// <summary>
	/// Writes a graph. A unit whose every instance loads from a merged image is written without its own image, which no
	/// reader loads. The writers trust their graph: a reader validates whatever it receives.
	/// </summary>
	public static void Write(Stream stream, CompiledUnitGraph graph)
	{
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		WriteText(writer, CreatorVersion);
		WriteBlock(writer, header =>
		{
			WriteList(header, graph.Units, static (unitWriter, unit) => WriteDescriptor(unitWriter, unit.Descriptor));
			WriteList(header, graph.Instances, WriteInstance);
			WriteSchedule(header, graph.Schedule);
			WriteApplication(header, graph.Application);
			WriteList(header, graph.Merged, WriteMerged);
		});
		if (graph.Interfaces != null)
			WriteBlob(writer, graph.Interfaces);
		else
			WriteBlock(writer, names =>
			{
				foreach (var unit in graph.Units)
					WriteInterfaces(names, unit.Descriptor);
			});
		var inMerged = MergedInstances(graph);
		var heldUnits = new HashSet<string>(StringComparer.Ordinal);
		if (inMerged.Count != 0)
		{
			foreach (var instance in graph.Instances) heldUnits.Add(instance.CodeId);
			for (var index = 0; index < graph.Instances.Length; index++)
				if (!inMerged.Contains(index)) heldUnits.Remove(graph.Instances[index].CodeId);
		}
		foreach (var unit in graph.Units)
		{
			var held = heldUnits.Contains(unit.Descriptor.CodeId);
			writer.Write(held ? 0 : unit.GapOffset);
			writer.Write(held ? 0 : unit.GapLength);
			writer.Write(held);
			WriteBlob(writer, held ? [] : unit.CodeImage);
		}
		foreach (var merged in graph.Merged)
			WriteBlob(writer, merged.CodeImage);
		WriteMetadata(writer, graph);
	}

	private static HashSet<int> MergedInstances(CompiledUnitGraph graph)
	{
		var held = new HashSet<int>();
		foreach (var image in graph.Merged)
			foreach (var index in image.Instances)
				held.Add(index);
		return held;
	}

	private static void WriteMetadata(BinaryWriter writer, CompiledUnitGraph graph)
	{
		WriteResources(writer, graph.Application.Resources);
		WriteList(writer, graph.AssetScopes, WriteResources);
		using var metadata = new MemoryStream();
		using (var compressed = new BrotliStream(metadata, CompressionLevel.Fastest, leaveOpen: true))
		using (var sourceWriter = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true))
		{
			foreach (var instance in graph.Instances)
			{
				var source = instance.Source;
				WriteSource(sourceWriter, source);
				sourceWriter.Write(source.Sites.Length);
				if (BitConverter.IsLittleEndian)
					sourceWriter.Write(MemoryMarshal.AsBytes(source.Sites.AsSpan()));
				else
					foreach (var site in source.Sites)
					{
						sourceWriter.Write(site.FileIndex);
						sourceWriter.Write(site.Line);
						sourceWriter.Write(site.Column);
					}
			}
		}
		WriteBlob(writer, metadata.ToArray());
		WriteSourceTexts(writer, graph);
	}

	// The texts of the files that have one, in the order of the instances and their files, compressed apart from the
	// metadata: a reader keeps them encoded until one is asked for.
	private static void WriteSourceTexts(BinaryWriter writer, CompiledUnitGraph graph)
	{
		if (!graph.Instances.Any(instance => instance.Source.Files?.Any(file => file?.HasText == true) == true))
		{
			WriteBlob(writer, []);
			return;
		}
		using var block = new MemoryStream();
		using (var compressed = new BrotliStream(block, CompressionLevel.Fastest, leaveOpen: true))
		using (var textWriter = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true))
			foreach (var instance in graph.Instances)
				foreach (var file in instance.Source.Files ?? [])
					if (file?.HasText == true)
						WriteText(textWriter, file.Text);
		WriteBlob(writer, block.ToArray());
	}

	// Gives every file of the instances that has text the text the block holds for it, decoded when one is first read. A
	// damaged block, which only shows then, leaves the texts missing rather than failing what reads one, such as an error report.
	private static void ReadSourceTexts(UnitInstance[] instances, byte[] block)
	{
		var count = 0;
		foreach (var instance in instances)
			foreach (var file in instance.Source.Files ?? [])
				if (file?.HasText == true) count++;
		if (count == 0 != (block.Length == 0)) throw new InvalidDataException("The source texts do not match the source files.");
		if (count == 0) return;
		var texts = new Lazy<string[]>(() =>
		{
			try
			{
				using var reader = BlockReader(Decompress(block, "compiled source texts"));
				var decoded = new string[count];
				for (var i = 0; i < decoded.Length; i++)
					decoded[i] = ReadText(reader);
				EndBlock(reader, "compiled source texts");
				return decoded;
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
			{
				return new string[count];
			}
		});
		var next = 0;
		foreach (var instance in instances)
		{
			var files = instance.Source.Files ?? [];
			for (var i = 0; i < files.Length; i++)
				if (files[i]?.HasText == true)
				{
					var index = next++;
					files[i] = files[i].WithDeferredText(() => texts.Value[index]);
				}
		}
	}

	private static byte[] Decompress(byte[] packed, string what)
	{
		using var packedStream = new MemoryStream(packed, writable: false);
		using var compressed = new BrotliStream(packedStream, CompressionMode.Decompress);
		using var plain = new MemoryStream((int)Math.Min(packed.Length * 4L, MaximumMetadataBytes));
		var buffer = new byte[8192];
		int count;
		try
		{
			while ((count = compressed.Read(buffer)) != 0)
			{
				if (plain.Length + count > MaximumMetadataBytes) throw new InvalidDataException($"The {what} exceed {MaximumMetadataBytes} bytes.");
				plain.Write(buffer, 0, count);
			}
		}
		// Brotli reports damaged input as an invalid operation.
		catch (InvalidOperationException e)
		{
			throw new InvalidDataException($"Invalid {what}.", e);
		}
		return plain.ToArray();
	}

	/// <summary>Reads and validates a graph. <paramref name="skipInterfaces"/> leaves the export names undecoded and
	/// unchecked, as only an import binds against them (<see cref="WithInterfaces"/>), and a run or a reader of the
	/// application's metadata needs none of them.</summary>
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
		// A creator that even a transpiled project's looser rule rejects fails before its layout is parsed, with the message
		// of the exact rule Validate applies to each unit.
		var creator = ReadText(reader);
		if (CreatorProblem(creator, runtimeVersion, transpiled: true) != null)
			throw new InvalidDataException(CreatorProblem(creator, runtimeVersion, transpiled: false));
		UnitDescriptor[] descriptors;
		UnitInstance[] headers;
		GraphSchedule schedule;
		ApplicationMetadata application;
		MergedImage[] merged;
		using (var header = BlockReader(ReadBytes(reader, MaximumMetadataBytes)))
		{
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
		// Without its names a module's are left default and their block is kept as it was written.
		var interfaces = ReadBytes(reader, MaximumMetadataBytes);
		if (!skipInterfaces)
		{
			using var names = BlockReader(interfaces);
			for (var i = 0; i < descriptors.Length; i++)
				descriptors[i] = ReadInterfaces(names, descriptors[i]);
			EndBlock(names, "compiled-graph module interfaces");
			interfaces = null;
		}
		var units = new CompiledUnit[descriptors.Length];
		for (var i = 0; i < units.Length; i++)
		{
			var gapOffset = reader.ReadInt32();
			var gapLength = reader.ReadInt32();
			var held = reader.ReadBoolean();
			var image = ReadBytes(reader, MaximumImageBytes);
			if (held && image.Length != 0) throw new InvalidDataException("A unit a merged image holds has an image of its own.");
			units[i] = new CompiledUnit { Descriptor = descriptors[i], CodeImage = image, InMergedImage = held, GapOffset = gapOffset, GapLength = gapLength };
		}
		for (var i = 0; i < (merged?.Length ?? 0); i++)
			merged[i] = (merged[i] ?? throw new InvalidDataException("Invalid compiled-graph merged image.")) with { CodeImage = ReadBytes(reader, MaximumImageBytes) };
		var resources = ReadResources(reader);
		var assetScopes = ReadList<IReadOnlyDictionary<string, byte[]>>(reader, ReadResources, MaximumUnits);
		var plain = Decompress(ReadBytes(reader, MaximumMetadataBytes), "compiled-unit metadata");
		using var metadata = new MemoryStream(plain, 0, plain.Length, writable: false, publiclyVisible: true);
		var sourceTexts = ReadBytes(reader, MaximumMetadataBytes);
		using var sourceReader = new BinaryReader(metadata, Encoding.UTF8, leaveOpen: true);
		var instances = new UnitInstance[headers.Length];
		for (var index = 0; index < instances.Length; index++)
		{
			var entry = headers[index] ?? throw new InvalidDataException("Invalid compiled-graph instance.");
			var source = ReadSource(sourceReader) ?? throw new InvalidDataException("Missing compiled-unit source metadata.");
			var siteCount = sourceReader.ReadInt32();
			if (siteCount <= 0 || metadata.Length - metadata.Position < (long)siteCount * 12)
				throw new InvalidDataException("Invalid compiled-unit source table.");
			var sourceSites = new SourceSite[siteCount];
			metadata.ReadExactly(MemoryMarshal.AsBytes(sourceSites.AsSpan()));
			if (!BitConverter.IsLittleEndian)
				foreach (ref var value in MemoryMarshal.Cast<SourceSite, int>(sourceSites.AsSpan()))
					value = BinaryPrimitives.ReverseEndianness(value);
			instances[index] = entry with { Source = source with { Sites = sourceSites } };
		}
		if (metadata.Position != metadata.Length) throw new InvalidDataException("Unexpected data after the compiled-unit metadata.");
		ReadSourceTexts(instances, sourceTexts);
		return new CompiledUnitGraph
		{
			Units = units, Instances = instances, Schedule = schedule,
			Application = application with { Resources = resources },
			AssetScopes = assetScopes,
			Merged = merged,
			Interfaces = interfaces,
		};
	}

	/// <summary>
	/// <paramref name="graph"/> with its modules' export names, decoded and checked as a whole read checks them, for an
	/// import to bind against, or the graph itself when its descriptors hold them. A damaged block is an
	/// <see cref="InvalidDataException"/> or <see cref="EndOfStreamException"/>, as in a whole read.
	/// </summary>
	internal static CompiledUnitGraph WithInterfaces(CompiledUnitGraph graph)
	{
		if (graph.Interfaces is not { } block) return graph;
		var units = new CompiledUnit[graph.Units.Length];
		using (var names = BlockReader(block))
		{
			for (var i = 0; i < units.Length; i++)
			{
				var descriptor = ReadInterfaces(names, graph.Units[i].Descriptor);
				CompiledModuleInterfaces.Validate(descriptor.Modules, descriptor.SlotCount);
				units[i] = graph.Units[i] with { Descriptor = descriptor };
			}
			EndBlock(names, "compiled-graph module interfaces");
		}
		return graph with { Units = units, Interfaces = null };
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
		if (graph.AssetScopes == null || graph.AssetScopes.Length > MaximumUnits || graph.AssetScopes.Any(scope => !IsResourceTable(scope)))
			throw new InvalidDataException("Invalid compiled-graph asset scopes.");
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
			if (instance.AssetScope < -1 || instance.AssetScope >= graph.AssetScopes.Length || instance.InheritsAhk && instance.Ahk != null)
				throw new InvalidDataException($"Compiled-graph instance {index} has an invalid captured context.");
			if (instance.ImportScope < -1 || instance.ImportScope >= graph.Instances.Length || instance.ImportScope >= 0
				&& (!instance.InheritsAhk || graph.Instances[instance.ImportScope] is not { InheritsAhk: false }))
				throw new InvalidDataException($"Compiled-graph instance {index} has an invalid import scope.");
			var bound = new HashSet<int>();
			foreach (var target in instance.Bindings)
				if ((uint)target >= (uint)graph.Instances.Length || target == index || !bound.Add(target))
					throw new InvalidDataException($"Compiled-graph instance {index} binds invalid or repeated instance {target}.");
			Validate(instance.Source, unit.Descriptor);
		}
		if (used.Count != units.Count)
			throw new InvalidDataException("The compiled graph contains a unit no instance uses.");
		ValidateFileModules(graph, units);
		ValidateReopenedModules(graph, units);
		ValidateSchedule(graph, units);
		var application = graph.Application ?? throw new InvalidDataException("The compiled graph has no application metadata.");
		if (application.Name == null || application.Defines == null || application.WarningMode is not ("Off" or "StdOut" or "OutputDebug" or "MsgBox")
			|| !IsResourceTable(application.Resources))
			throw new InvalidDataException("Invalid compiled-graph application metadata.");
		ValidateMerged(graph, units);
		var held = MergedInstances(graph);
		for (var index = 0; index < graph.Instances.Length; index++)
			if (units[graph.Instances[index].CodeId].InMergedImage && !held.Contains(index))
				throw new InvalidDataException($"Compiled-graph instance {index} has no image to load.");
		return graph;
	}

	private static void ValidateFileModules(CompiledUnitGraph graph, Dictionary<string, CompiledUnit> units)
	{
		foreach (var instance in graph.Instances)
			foreach (var file in instance.Source.Files)
				if (file.FileModule is { } module)
				{
					var target = module.UnitSlot < 0 ? instance : graph.Instances[instance.Bindings[module.UnitSlot]];
					if (!units[target.CodeId].Descriptor.Modules.Any(candidate => candidate.Name == null
						&& candidate.Address.ModuleSlot == module.ModuleSlot && candidate.Address.TypeName == module.TypeName))
						throw new InvalidDataException("A compiled-unit source file names an initial module that does not exist.");
				}
	}

	private static void ValidateReopenedModules(CompiledUnitGraph graph, Dictionary<string, CompiledUnit> units)
	{
		Dictionary<(int Instance, int Slot), (int Instance, int Slot)> owners = null;
		for (var index = 0; index < graph.Instances.Length; index++)
		{
			var instance = graph.Instances[index];
			foreach (var module in units[instance.CodeId].Descriptor.Modules)
				if (module.Extends is { } extended)
				{
					var target = instance.Bindings[extended.UnitSlot];
					if (!units[graph.Instances[target].CodeId].Descriptor.Modules
						.Any(candidate => candidate.Address.ModuleSlot == extended.ModuleSlot && candidate.Address.TypeName == extended.TypeName))
						throw new InvalidDataException($"Compiled-graph instance {index} module slot {module.Address.ModuleSlot} reopens a module that does not exist in its bound dependency.");
					(owners ??= []).Add((index, module.Address.ModuleSlot), (target, extended.ModuleSlot));
				}
		}
		if (owners == null) return;
		var settled = new HashSet<(int Instance, int Slot)>();
		var path = new HashSet<(int Instance, int Slot)>();
		foreach (var start in owners.Keys)
		{
			path.Clear();
			var current = start;
			while (!settled.Contains(current) && owners.TryGetValue(current, out var owner))
			{
				if (!path.Add(current)) throw new InvalidDataException("The compiled graph reopens modules in a cycle.");
				current = owner;
			}
			settled.UnionWith(path);
		}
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
		if (schedule.Ahk != null && Module(schedule.Ahk, "AHK fallback") is var ahk
			&& (!StringComparer.OrdinalIgnoreCase.Equals(ahk.Name, "AHK") || ahk.Extends != null))
			throw new InvalidDataException("The compiled graph's AHK fallback is not a custom AHK owner.");
		foreach (var instance in graph.Instances)
			if (instance.Ahk is { } captured && Module(captured, "captured AHK fallback") is var owner
				&& (!StringComparer.OrdinalIgnoreCase.Equals(owner.Name, "AHK") || owner.Extends != null))
				throw new InvalidDataException("The compiled graph's captured AHK fallback is not a custom AHK owner.");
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
			|| descriptor.SourceSiteCount <= 0 || descriptor.SlotCount is < 0 or >= MaximumUnits || descriptor.Capabilities == null
			|| descriptor.Capabilities.Any(string.IsNullOrEmpty) || descriptor.RequiredComponents == null
			|| descriptor.RequiredComponents.Any(string.IsNullOrEmpty) || descriptor.RequiredProviders == null
			|| descriptor.RequiredProviders.Any(string.IsNullOrEmpty) || descriptor.Modules.IsDefault)
			throw new InvalidDataException("Invalid compiled-unit descriptor.");
		if (unit.CodeImage is not { Length: <= MaximumImageBytes })
			throw new InvalidDataException("The compiled-unit image is invalid.");
		if (unit.GapOffset < 0 || unit.GapOffset > unit.CodeImage.Length || unit.GapLength < 0
			|| unit.GapLength > MaximumImageBytes - unit.CodeImage.Length || unit.GapLength == 0 && unit.GapOffset != 0
			|| unit.GapLength != 0 && (unit.IsCarrier || unit.InMergedImage))
			throw new InvalidDataException("The compiled-unit resource gap is invalid.");
		CompiledModuleInterfaces.Validate(descriptor.Modules, descriptor.SlotCount);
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
			|| source.Sites.Length < descriptor.SourceSiteCount || source.Warnings == null || source.WarningSettings == null || source.ModuleNames == null
			|| source.DllLoads == null)
			throw new InvalidDataException("The source metadata does not match its compiled unit's site layout.");
		foreach (var site in source.Sites.AsSpan(1))
			if ((uint)site.FileIndex >= (uint)source.Files.Length || site.Line < 0 || site.Column < 0)
				throw new InvalidDataException("Invalid compiled-unit source site.");
		foreach (var file in source.Files)
			if (file == null || file.Name == null || file.LineFile == null || file.LookupPath == null
				|| file.FileModule is { } module && (module.UnitSlot < -1 || module.UnitSlot >= descriptor.SlotCount
					|| module.ModuleSlot < 0 || string.IsNullOrEmpty(module.TypeName)))
				throw new InvalidDataException("Invalid compiled-unit source file.");
		foreach (var file in source.GroupFiles)
			if ((uint)file >= (uint)source.Files.Length)
				throw new InvalidDataException("Invalid compiled-unit group file.");
		if (source.GroupFiles.Length != descriptor.Modules.Count(module => module.Name == null))
			throw new InvalidDataException("The source groups do not match the compiled unit's file roots.");
		var moduleTypes = descriptor.Modules.Select(module => module.Address.TypeName).ToHashSet(StringComparer.Ordinal);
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
		// The code finds each load by its directive's site.
		var loadSites = new HashSet<int>();
		foreach (var load in source.DllLoads)
			if (load == null || load.Site <= 0 || load.Site >= descriptor.SourceSiteCount || !loadSites.Add(load.Site) || load.Path == null)
				throw new InvalidDataException("Invalid compiled-unit DLL load.");
	}

	internal static bool IsCodeId(string codeId)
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

	private static bool IsResourceTable(IReadOnlyDictionary<string, byte[]> resources)
	{
		if (resources == null) return false;
		foreach (var (name, bytes) in resources)
			if (string.IsNullOrEmpty(name) || bytes == null) return false;
		return true;
	}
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
	/// kinds, and owners outside the unit's modules and its <paramref name="dependencySlots"/> dependency slots.
	/// </summary>
	public static void Validate(IReadOnlyList<CompiledModuleInterface> modules, int dependencySlots)
	{
		ArgumentNullException.ThrowIfNull(modules);
		if (dependencySlots < 0) throw Invalid("negative dependency slot count");
		var slots = new HashSet<int>();
		var types = new HashSet<string>(StringComparer.Ordinal);
		foreach (var module in modules)
		{
			if (module?.Address is not { UnitSlot: -1, ModuleSlot: >= 0, TypeName.Length: > 0 }) throw Invalid("a module has an invalid address");
			if (!slots.Add(module.Address.ModuleSlot) || !types.Add(module.Address.TypeName)) throw Invalid($"module slot {module.Address.ModuleSlot} is not unique");
			if (module.Compatibility is not { Length: > 0 }) throw Invalid($"module slot {module.Address.ModuleSlot} is incomplete");
		}
		foreach (var module in modules)
		{
			var at = new Location(module.Address.ModuleSlot, null);
			// What a module reopens was compiled before it, so it is a module of a dependency.
			if (module.Extends != null && !(module.Extends is { UnitSlot: >= 0, ModuleSlot: >= 0, TypeName.Length: > 0 }
				&& module.Extends.UnitSlot < dependencySlots)) throw Invalid($"{at} reopens a module that is not a dependency's");
			// A graph read for a run leaves the names out.
			for (var i = 0; i < (module.Names.IsDefault ? 0 : module.Names.Length); i++)
			{
				var binding = module.Names[i];
				if (binding is not { Name.Length: > 0 }) throw Invalid($"{at} has an unnamed binding");
				var where = at with { Name = binding.Name };
				if (i != 0 && StringComparer.OrdinalIgnoreCase.Compare(module.Names[i - 1].Name, binding.Name) >= 0)
					throw Invalid($"{where} is duplicated or out of order");
				if (!provenances.Contains(binding.Provenance) || !kinds.Contains(binding.Kind) || !storages.Contains(binding.Storage))
					throw Invalid($"{where} has an unknown provenance, kind or storage");
				Target(binding.Target, where, binding.Storage is CompiledBindingStorage.Class or CompiledBindingStorage.Module);
				var own = binding.Provenance is CompiledNameProvenance.Declared or CompiledNameProvenance.Inline;
				if ((binding.Kind == CompiledNameKind.Module) != (binding.ModuleValue != null)) throw Invalid($"{where} has an inconsistent module value");
				if (binding.ModuleValue != null)
				{
					Target(binding.ModuleValue, where, true);
					if ((binding.ModuleValue.Script != null ? binding.ModuleValue.Script.MemberName : binding.ModuleValue.External.MemberName) != null)
						throw Invalid($"{where} module value names a member");
				}
				var describesShape = own && binding.Target.Script != null;
				if (binding.Callable != null && binding.Kind != CompiledNameKind.Function) throw Invalid($"{where} has a callable shape but is not a function");
				if (binding.Class != null && binding.Kind != CompiledNameKind.Class) throw Invalid($"{where} has a class shape but is not a class");
				if (describesShape && binding.Kind == CompiledNameKind.Function && binding.Callable == null) throw Invalid($"{where} lacks its callable shape");
				if (describesShape && binding.Kind == CompiledNameKind.Class && binding.Class == null) throw Invalid($"{where} lacks its class shape");
				if (binding.Callable != null) Callable(binding.Callable, where);
				if (binding.Class != null) Class(binding.Class, where);
			}
		}

		void Target(CompiledBindingTarget target, Location where, bool typeOnly)
		{
			if (target == null || (target.Script == null) == (target.External == null)) throw Invalid($"{where} needs exactly one owner");
			if (target.Script is { } script)
			{
				if (!(script.UnitSlot == -1 ? slots.Contains(script.ModuleSlot)
					: (uint)script.UnitSlot < (uint)dependencySlots && script.ModuleSlot >= 0))
					throw Invalid($"{where} names module slot {script.ModuleSlot} of unit slot {script.UnitSlot}, which does not exist");
				if (script.TypePath == null || script.MemberName == null && !typeOnly) throw Invalid($"{where} has an incomplete script owner");
			}
			else if (target.External is not { AssemblyName.Length: > 0, TypeName.Length: > 0 } external || external.MemberName == null && !typeOnly)
				throw Invalid($"{where} has an incomplete CLR owner");
		}

		void Callable(CompiledCallable callable, Location where)
		{
			if (callable.Parameters.IsDefault || callable.ImplementationMethodName is not { Length: > 0 }) throw Invalid($"{where} has an incomplete callable shape");
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var i = 0; i < callable.Parameters.Length; i++)
			{
				var parameter = callable.Parameters[i];
				if (parameter == null || !(parameter.Name is { Length: > 0 } ? names.Add(parameter.Name) : parameter.IsVariadic))
					throw Invalid($"{where} has a missing or repeated parameter name");
				if (parameter.IsVariadic && i != callable.Parameters.Length - 1) throw Invalid($"{where} has a parameter after its variadic one");
			}
		}

		void Class(CompiledClass shape, Location where)
		{
			if (shape.Name is not { Length: > 0 } || shape.TypePath is not { Length: > 0 } || shape.NestedClasses.IsDefault)
				throw Invalid($"{where} has an incomplete class shape");

			if (shape.Base != null) Target(shape.Base, where, true);
			if (shape.Constructor != null) Callable(shape.Constructor, where);
			var nested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var inner in shape.NestedClasses)
			{
				if (inner == null || !nested.Add(inner.Name ?? "") || inner.TypePath?.StartsWith(shape.TypePath + "+", StringComparison.Ordinal) != true)
					throw Invalid($"{where} has a malformed nested class");
				Class(inner, where);
			}
		}
	}

	private static InvalidDataException Invalid(string message) =>
		new("Invalid compiled module interface: " + message + ".");

	// A place in an interface, formatted only when a check fails.
	private readonly record struct Location(int Slot, string Name)
	{
		public override string ToString() => Name == null ? $"module slot {Slot}" : $"module slot {Slot} name '{Name}'";
	}
}
