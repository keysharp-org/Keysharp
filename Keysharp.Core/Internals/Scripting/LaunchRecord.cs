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
	private const int Version = 2;

	// The lookups are checked in this order on the launching thread while the hashed inputs, files' bytes, the build's MVIDs
	// and the references' metadata, are checked in parallel beside them.
	private static readonly CompileInputs.Kind[] lookups = [CompileInputs.Kind.Variable, CompileInputs.Kind.Folder, CompileInputs.Kind.File,
		CompileInputs.Kind.Listing];
	private static readonly CompileInputs.Kind[] hashed = [CompileInputs.Kind.Metadata, CompileInputs.Kind.Assembly, CompileInputs.Kind.Content];
	// On one thread the cheapest first, so a changed file fails before the references are hashed.
	private static readonly CompileInputs.Kind[] hashedInOrder = [CompileInputs.Kind.Assembly, CompileInputs.Kind.Content, CompileInputs.Kind.Metadata];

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
	/// the build of Core and of the runtime is part of it, as no record of another build can describe this one, and on Windows
	/// the desktop framework and the integrity level of the process.
	/// </summary>
	internal static string KeyOf(string scriptPath, string compilationName, IEnumerable<string> defines, int codePage, string includeFile)
	{
		var text = new StringBuilder("Keysharp launch record\n");
		void Add(object value) => text.Append(value?.ToString().Replace("\\", "\\\\").Replace("\n", "\\n")).Append('\n');
		Add(Version);
		Add(CompiledUnitFormat.Version);
		Add(typeof(Script).Module.ModuleVersionId);
		Add(typeof(object).Module.ModuleVersionId);
#if WINDOWS
		// The desktop framework rolls forward apart from the runtime, and each integrity level keeps its own record: a level
		// that may neither use nor replace a higher one's still records its launches.
		Add(typeof(Form).Module.ModuleVersionId);
		Add(CompiledStore.Level);
#endif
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
	/// <c>.cks</c> files, whose images the record carries, as no entry holds them. A source file's text that is a file's bytes
	/// as <paramref name="texts"/> says the compile decoded them is left out: a launch decodes it from the bytes it checks.
	/// </summary>
	internal static void Keep(string key, IReadOnlyList<(CompileInputs.Kind Kind, string Name, string Value)> inputs, CompiledUnitGraph graph,
		int sealedInstances, string warnings, IReadOnlyDictionary<string, (string Text, int CodePage)> texts)
	{
		var stored = graph.Instances.Skip(sealedInstances).Select(instance => instance.CodeId).ToHashSet(StringComparer.Ordinal);
		var contents = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var i = 0; i < inputs.Count; i++)
			if (inputs[i].Kind == CompileInputs.Kind.Content) _ = contents.TryAdd(inputs[i].Name, i);
		var byText = new Dictionary<string, (int Input, int CodePage)>(StringComparer.Ordinal);
		foreach (var (path, (text, codePage)) in texts)
			if (contents.TryGetValue(path, out var input)) _ = byText.TryAdd(text, (input, codePage));
		var decoded = new List<(int Instance, int File, int Input, int CodePage)>();
		var instances = graph.Instances.ToArray();
		for (var i = sealedInstances; i < instances.Length; i++)
		{
			var files = instances[i].Source.Files;
			for (var f = 0; f < files.Length; f++)
				if (files[f].Text is { } text && byText.TryGetValue(text, out var source))
				{
					decoded.Add((i, f, source.Input, source.CodePage));
					files = files == instances[i].Source.Files ? (SourceFile[])files.Clone() : files;
					files[f] = files[f] with { Text = null };
				}
			if (files != instances[i].Source.Files)
				instances[i] = instances[i] with { Source = instances[i].Source with { Files = files } };
		}
		var stripped = graph with
		{
			Units = [.. graph.Units.Select(unit => stored.Contains(unit.Descriptor.CodeId) ? unit with { CodeImage = [] } : unit)],
			Merged = [.. graph.Merged.Select(merged => merged with { CodeImage = [] })],
			Instances = instances,
		};
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(Version);
			writer.Write(sealedInstances);
			Text(writer, warnings);
			writer.Write(inputs.Count);
			foreach (var (kind, name, value) in inputs)
			{
				writer.Write((byte)kind);
				writer.Write(name);
				Text(writer, value);
			}
			writer.Write(decoded.Count);
			foreach (var (instance, file, input, codePage) in decoded)
			{
				writer.Write(instance);
				writer.Write(file);
				writer.Write(input);
				writer.Write(codePage);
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
		var phase = LaunchDiagnostics.Start();
		if (CompiledStore.Read(key) is not { } content) return null;
		LaunchDiagnostics.End("launch-record-read", phase);
		StrongBox<bool> abandoned = null;
		try
		{
			using var stream = new MemoryStream(content, writable: false);
			using var reader = new BinaryReader(stream, Encoding.UTF8);
			if (reader.ReadInt32() != Version) return null;
			var sealedInstances = reader.ReadInt32();
			var warnings = Text(reader);
			var inputs = new (CompileInputs.Kind Kind, string Name, string Value)[Count(reader)];
			for (var i = 0; i < inputs.Length; i++)
			{
				inputs[i] = ((CompileInputs.Kind)reader.ReadByte(), reader.ReadString(), Text(reader));
				if (Array.IndexOf(lookups, inputs[i].Kind) < 0 && Array.IndexOf(hashed, inputs[i].Kind) < 0) return null;
			}
			var decoded = new (int Instance, int File, int Input, int CodePage)[Count(reader)];
			// The bytes of the files whose text the launch decodes, which the check of their content keeps.
			var bytes = new byte[inputs.Length][];
			for (var i = 0; i < decoded.Length; i++)
			{
				decoded[i] = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
				if ((uint)decoded[i].Input >= (uint)inputs.Length || inputs[decoded[i].Input].Kind != CompileInputs.Kind.Content) return null;
				bytes[decoded[i].Input] = [];
			}
			// With one processor the hashed inputs are checked after the rest, on this thread, which costs nothing more.
			Task<bool> hashing = null;
			if (Environment.ProcessorCount > 1)
			{
				abandoned = new StrongBox<bool>();
				hashing = CheckHashed(inputs, bytes, abandoned);
			}
			phase = LaunchDiagnostics.Start();
			foreach (var kind in lookups)
				foreach (var input in inputs)
					if (input.Kind == kind && !CompileInputs.Holds(input.Kind, input.Name, input.Value))
						return null;
			LaunchDiagnostics.End("launch-record-lookups", phase);
			phase = LaunchDiagnostics.Start();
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
			LaunchDiagnostics.End("launch-record-images", phase);
			// Nothing of the program is loaded before every hashed input has held.
			phase = LaunchDiagnostics.Start();
			if (!(hashing?.GetAwaiter().GetResult() ?? CheckHashed(inputs, bytes)))
				return null;
			LaunchDiagnostics.End("launch-record-join", phase);
			phase = LaunchDiagnostics.Start();
			var instances = graph.Instances.ToArray();
			foreach (var (instance, file, input, codePage) in decoded)
			{
				if ((uint)instance >= (uint)instances.Length || (uint)file >= (uint)instances[instance].Source.Files.Length) return null;
				var source = instances[instance].Source;
				var files = (SourceFile[])source.Files.Clone();
				using (var text = new StreamReader(new MemoryStream(bytes[input], writable: false), codePage == 0 ? Encoding.UTF8 : Encoding.GetEncoding(codePage), true))
					files[file] = files[file] with { Text = text.ReadToEnd() };
				instances[instance] = instances[instance] with { Source = source with { Files = files } };
			}
			graph = CompiledUnitFormat.Validate(graph with { Units = units, Merged = merged, Instances = instances });
			LaunchDiagnostics.End("launch-record-texts", phase);
			// A unit loaded from a merged image is not read, but a later edit merges it again: it stays as recent as its image.
			CompiledStore.Touch(untouched);
			return new Hit(key, graph, sealedInstances, warnings, inputs);
		}
		catch (Exception e) when (e is EndOfStreamException or IOException or InvalidDataException or ArgumentException or OverflowException
			or FormatException or KeyNotFoundException or AggregateException or NotSupportedException)
		{
			return null;
		}
		finally
		{
			if (abandoned != null) Volatile.Write(ref abandoned.Value, true);
		}
	}

	// Checks the hashed inputs on this thread, the cheapest first, and stops at the first that no longer holds.
	private static bool CheckHashed((CompileInputs.Kind Kind, string Name, string Value)[] inputs, byte[][] bytes)
	{
		foreach (var kind in hashedInOrder)
			for (var i = 0; i < inputs.Length; i++)
				if (inputs[i].Kind == kind && !Holds(inputs, i, bytes))
					return false;
		return true;
	}

	// Checks the hashed inputs in parallel, the references' metadata first, and stops at the first that no longer holds or
	// once the launch has stopped waiting.
	private static Task<bool> CheckHashed((CompileInputs.Kind Kind, string Name, string Value)[] inputs, byte[][] bytes, StrongBox<bool> abandoned)
	{
		var work = Enumerable.Range(0, inputs.Length).Where(i => Array.IndexOf(hashed, inputs[i].Kind) >= 0)
			.OrderBy(i => Array.IndexOf(hashed, inputs[i].Kind)).ToArray();
		if (work.Length == 0) return Task.FromResult(true);
		return Task.Run(() =>
		{
			var phase = LaunchDiagnostics.Start();
			var holds = true;
			_ = Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(work, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), (i, state) =>
			{
				if (Volatile.Read(ref abandoned.Value) || !Holds(inputs, i, bytes))
				{
					holds = false;
					state.Stop();
				}
			});
			LaunchDiagnostics.End("launch-record-hashes", phase);
			return holds;
		});
	}

	// Checks one hashed input, keeping the bytes of a file whose text the launch decodes.
	private static bool Holds((CompileInputs.Kind Kind, string Name, string Value)[] inputs, int i, byte[][] bytes)
	{
		if (bytes[i] == null) return CompileInputs.Holds(inputs[i].Kind, inputs[i].Name, inputs[i].Value);
		return (bytes[i] = CompileInputs.Bytes(inputs[i].Name, inputs[i].Value)) != null;
	}

	private static int Count(BinaryReader reader) => reader.ReadInt32() is var count and >= 0 ? count : throw new InvalidDataException("A negative count.");

	private static void Text(BinaryWriter writer, string text)
	{
		writer.Write(text != null);
		if (text != null) writer.Write(text);
	}

	private static string Text(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
}
