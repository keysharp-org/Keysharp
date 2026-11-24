using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// A launch record (stage K, D20, D25): the program a successful compile of a script file loaded, as its graph and the keys
/// of the store's entries that hold its code, with every input that decided it (<see cref="CompileInputs"/>): the build, the
/// bytes of each file read, the references compiled against, the environment and each lookup, those that found nothing
/// included. It is one more entry of the store, under the script's path and the settings of its compile. A launch finds it,
/// checks each input again and loads the recorded program, with neither the compile daemon nor the compiler. Any input that
/// differs, and any entry that is missing or not usable at the process's integrity level, is a miss: the launch then compiles
/// as usual, which still takes unchanged units from the store, and the compile writes the record again.
/// </summary>
internal static class LaunchRecord
{
	private const int Version = 1;

	// Cheap inputs are checked first, so a changed file fails before the larger ones are hashed.
	private static readonly CompileInputs.Kind[] checkOrder = [CompileInputs.Kind.Variable, CompileInputs.Kind.Folder, CompileInputs.Kind.File,
		CompileInputs.Kind.Listing, CompileInputs.Kind.Assembly, CompileInputs.Kind.Content, CompileInputs.Kind.Metadata];

	/// <summary>A program a launch record describes, its images taken from the store and checked.</summary>
	internal sealed record Hit(string Key, CompiledUnitGraph Graph, int SealedInstances, string Warnings,
		(CompileInputs.Kind Kind, string Name, string Value)[] Inputs)
	{
		/// <summary>The reuse report of a launch from the record, which compiled and merged nothing.</summary>
		internal UnitReuseReport Report() => UnitReuseReport.Create(Graph, SealedInstances,
			Graph.Instances.Select((instance, index) => index < SealedInstances ? UnitImageReport.Pinned(Graph.GetUnit(instance.CodeId))
				: UnitImageReport.Reused(Graph.GetUnit(instance.CodeId))),
			Graph.Merged.Select(merged => new MergedImageReport { CodeId = merged.CodeId, Instances = merged.Instances, CodeImageSize = merged.CodeImage.LongLength, Status = "kept" }))
			with { LaunchRecord = Key };
	}

	/// <summary>
	/// The key of the record of a compile of the file <paramref name="scriptPath"/> with these settings, the ones a launch has:
	/// the build of Core and of the runtime is part of it, as no record of another build can describe this one.
	/// </summary>
	internal static string KeyOf(string scriptPath, string compilationName, IEnumerable<string> defines, int codePage, string includeFile)
	{
		var text = new StringBuilder("Keysharp launch record\n");
		void Add(object value) => text.Append(value?.ToString().Replace("\\", "\\\\").Replace("\n", "\\n")).Append('\n');
		Add(Version);
		Add(CompiledUnitFormat.Version);
		Add(typeof(Script).Module.ModuleVersionId);
		Add(typeof(object).Module.ModuleVersionId);
		Add(RuntimeInformation.ProcessArchitecture);
		Add(CompiledUnitLoader.MergingOverride);
		Add(Path.GetFullPath(scriptPath));
		Add(compilationName);
		Add(codePage);
		Add(includeFile);
		var list = defines?.ToArray() ?? [];
		Add(list.Length);
		foreach (var define in list) Add(define);
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
	}

	/// <summary>The key of the record of <paramref name="request"/>'s compile, or null for source without a file.</summary>
	internal static string KeyOf(ScriptCompileRequest request) => request.SourceText != null || string.IsNullOrEmpty(request.ScriptPath) || request.ScriptPath.IsNamedPipe()
		? null : KeyOf(request.ScriptPath, request.CompilationName, request.Defines, request.CodePage, request.IncludeFile);

	/// <summary>
	/// Keeps the record of a compile under <paramref name="key"/>: its inputs, its graph without the code that the store's
	/// entries hold, and its warning text. The first <paramref name="sealedInstances"/> instances come from imported
	/// <c>.cks</c> files, whose images the record carries, as no entry holds them.
	/// </summary>
	internal static void Keep(string key, IEnumerable<(CompileInputs.Kind Kind, string Name, string Value)> inputs, CompiledUnitGraph graph,
		int sealedInstances, string warnings)
	{
		var stored = graph.Instances.Skip(sealedInstances).Select(instance => instance.CodeId).ToHashSet(StringComparer.Ordinal);
		var stripped = graph with
		{
			Units = [.. graph.Units.Select(unit => stored.Contains(unit.Descriptor.CodeId) ? unit with { CodeImage = [] } : unit)],
			Merged = [.. graph.Merged.Select(merged => merged with { CodeImage = [] })],
		};
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(Version);
			writer.Write(sealedInstances);
			Text(writer, warnings);
			var list = inputs.ToArray();
			writer.Write(list.Length);
			foreach (var (kind, name, value) in list)
			{
				writer.Write((byte)kind);
				writer.Write(name);
				Text(writer, value);
			}
			writer.Write(stored.Count);
			foreach (var codeId in stored) writer.Write(codeId);
		}
		CompiledUnitFormat.Write(stream, stripped, interfaces: false);
		CompiledStore.Write(key, stream.ToArray(), replace: true);
	}

	/// <summary>The program the record of <paramref name="request"/> describes when every input still holds and every entry
	/// it names is there and usable, or null.</summary>
	internal static Hit Find(ScriptCompileRequest request) => KeyOf(request) is { } key ? Find(key) : null;

	internal static Hit Find(string key)
	{
		if (CompiledStore.Read(key) is not { } content) return null;
		try
		{
			using var stream = new MemoryStream(content, writable: false);
			using var reader = new BinaryReader(stream, Encoding.UTF8);
			if (reader.ReadInt32() != Version) return null;
			var sealedInstances = reader.ReadInt32();
			var warnings = Text(reader);
			var inputs = new (CompileInputs.Kind Kind, string Name, string Value)[Count(reader)];
			for (var i = 0; i < inputs.Length; i++)
				inputs[i] = ((CompileInputs.Kind)reader.ReadByte(), reader.ReadString(), Text(reader));
			if (inputs.Any(input => Array.IndexOf(checkOrder, input.Kind) < 0)) return null;
			foreach (var kind in checkOrder)
			{
				var phase = LaunchDiagnostics.Start();
				foreach (var input in inputs)
					if (input.Kind == kind && !CompileInputs.Holds(input.Kind, input.Name, input.Value))
						return null;
				if (phase != 0) LaunchDiagnostics.End("launch-record-" + kind.ToString().ToLowerInvariant(), phase);
			}
			var images = LaunchDiagnostics.Start();
			var stored = new HashSet<string>(StringComparer.Ordinal);
			for (var count = Count(reader); count > 0; count--) _ = stored.Add(reader.ReadString());
			var graph = CompiledUnitFormat.Decode(stream, skipInterfaces: true);
			if (stream.Position != stream.Length) return null;
			// The code is in the entries the record names, which the store gives only where they are usable at this level.
			var units = new CompiledUnit[graph.Units.Length];
			var untouched = new List<string>();
			for (var i = 0; i < units.Length; i++)
			{
				var unit = graph.Units[i];
				if (!stored.Contains(unit.Descriptor.CodeId))
					units[i] = unit;
				else if (unit.InMergedImage)
				{
					units[i] = unit;
					untouched.Add(unit.Descriptor.Key);
				}
				else if (CompiledStore.ReadUnitImage(unit.Descriptor.Key) is { } image)
					units[i] = unit with { CodeImage = image };
				else
					return null;
			}
			var merged = new MergedImage[graph.Merged.Length];
			for (var i = 0; i < merged.Length; i++)
				if (CompiledStore.Read(graph.Merged[i].CodeId) is { } image)
					merged[i] = graph.Merged[i] with { CodeImage = image };
				else
					return null;
			graph = CompiledUnitFormat.Validate(graph with { Units = units, Merged = merged });
			LaunchDiagnostics.End("launch-record-images", images);
			// A unit loaded from a merged image is not read, but a later edit merges it again: it stays as recent as its image.
			CompiledStore.Touch(untouched);
			return new Hit(key, graph, sealedInstances, warnings, inputs);
		}
		catch (Exception e) when (e is EndOfStreamException or IOException or InvalidDataException or ArgumentException or OverflowException
			or FormatException or KeyNotFoundException)
		{
			return null;
		}
	}

	private static int Count(BinaryReader reader) => reader.ReadInt32() is var count and >= 0 ? count : throw new InvalidDataException("A negative count.");

	private static void Text(BinaryWriter writer, string text)
	{
		writer.Write(text != null);
		if (text != null) writer.Write(text);
	}

	private static string Text(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
}
