using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// A launch record: the program a successful compile of a script file loaded, as its graph and the keys
/// of the store's entries that hold its code, with every input that decided it (<see cref="CompileInputs"/>): the build, the
/// bytes of each file read, the references compiled against, the environment and each lookup, those that found nothing
/// included. It is one more entry of the store, under the script's path and the settings of its compile. A launch finds it,
/// checks each input again and loads the recorded program, with neither the compile daemon nor the compiler. Any input that
/// differs, and any entry that is missing or not usable at the process's integrity level, is a miss: the launch then compiles
/// as usual, which still takes unchanged units from the store, and the compile writes the record again. The compiler takes
/// the libraries of a record whose only changed input is the script's own bytes, as its project cache does in memory.
/// </summary>
internal static class LaunchRecord
{
	private const int Version = 7;

	// The lookups are checked in this order on the launching thread while the hashed inputs, the build's MVIDs, files' bytes
	// and the references' metadata, are checked in parallel beside them, the cheapest first, so that a changed file fails
	// before the references are hashed and a launch stops before it reads the program.
	private static readonly CompileInputs.Kind[] lookups = [CompileInputs.Kind.Variable, CompileInputs.Kind.Folder, CompileInputs.Kind.File,
		CompileInputs.Kind.Listing, CompileInputs.Kind.TrayIcon];
	private static readonly CompileInputs.Kind[] hashed = [CompileInputs.Kind.Assembly, CompileInputs.Kind.Content, CompileInputs.Kind.Metadata];

	/// <summary>A program a launch record describes, its images taken from the store and checked.</summary>
	internal sealed record Hit(string Key, CompiledUnitGraph Graph, int SealedInstances, string Warnings,
		(CompileInputs.Kind Kind, string Name, string Value)[] Inputs, Lazy<IReadOnlyDictionary<string, (string Text, int CodePage)>> DecodedTexts)
	{
		/// <summary>The text of each file the launch decoded from the bytes it checked, by path, which only a compile reads.</summary>
		internal IReadOnlyDictionary<string, (string Text, int CodePage)> Texts => DecodedTexts.Value;

		/// <summary>The reuse report of a launch from the record, which compiled and merged nothing.</summary>
		internal UnitReuseReport Report() => UnitReuseReport.Create(Graph, SealedInstances,
			Graph.Instances.Select((instance, index) => index < SealedInstances && !instance.InheritsAhk ? UnitImageReport.Pinned(Graph.GetUnit(instance.CodeId))
				: UnitImageReport.Reused(Graph.GetUnit(instance.CodeId))),
			Graph.Merged.Select(merged => new MergedImageReport { CodeId = merged.CodeId, Instances = merged.Instances, CodeImageSize = merged.CodeImage.LongLength, Status = "kept" }))
			with { LaunchRecord = Key };
	}

	/// <summary>
	/// The key of the record of a compile of the file <paramref name="scriptPath"/> with these settings, the ones a launch has:
	/// the build of Core and of the runtime is part of it, as no record of another build can describe this one, and on Windows
	/// the desktop framework and the integrity level of the process.
	/// </summary>
	internal static string KeyOf(string scriptPath, string compilationName, IEnumerable<string> defines, int codePage, string includeFile, bool debugInstrumentation = false)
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
		Add(string.IsNullOrEmpty(includeFile) ? includeFile : CompileInputs.ResolvePath(includeFile));
		Add(debugInstrumentation);
		var list = defines?.ToArray() ?? [];
		Add(list.Length);
		foreach (var define in list) Add(define);
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
	}

	/// <summary>The key of the record of <paramref name="request"/>'s compile, or null for source without a file.</summary>
	internal static string KeyOf(ScriptCompileRequest request) => request.SourceText != null || string.IsNullOrEmpty(request.ScriptPath) || request.ScriptPath.IsNamedPipe()
		? null : KeyOf(request.ScriptPath, request.CompilationName, request.Defines, request.CodePage, request.IncludeFile, request.DebugInstrumentation);

	/// <summary>
	/// Keeps the record of a compile under <paramref name="key"/>: its inputs, its graph without the code that the store's
	/// entries hold, and its warning text. The first <paramref name="sealedInstances"/> instances are the sealed ones the
	/// compile took as they were, whose images the record carries. A source file's text that is a file's bytes
	/// as <paramref name="texts"/> says the compile decoded them is left out: a launch decodes it from the bytes it checks.
	/// <paramref name="settings"/> are those of the script's own directives when the compiler can take the libraries.
	/// </summary>
	internal static void Keep(string key, IReadOnlyList<(CompileInputs.Kind Kind, string Name, string Value)> inputs, CompiledUnitGraph graph,
		int sealedInstances, string warnings, IReadOnlyDictionary<string, (string Text, int CodePage)> texts, string settings = null)
	{
		var stored = graph.Instances.Skip(sealedInstances).Select(instance => instance.CodeId).ToHashSet(StringComparer.Ordinal);
		var contents = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var i = 0; i < inputs.Count; i++)
			if (inputs[i].Kind == CompileInputs.Kind.Content) _ = contents.TryAdd(inputs[i].Name, i);
		var decoded = new List<(int Instance, int File, int Input, int CodePage)>();
		var instances = graph.Instances.ToArray();
		for (var i = sealedInstances; i < instances.Length; i++)
		{
			var files = instances[i].Source.Files;
			for (var f = 0; f < files.Length; f++)
				// An edited main drops only its own input, even when a library had the same text.
				if (files[f] is { Text: { } text, LookupPath: { Length: > 0 } path } && contents.TryGetValue(path, out var input)
					&& texts.TryGetValue(path, out var source) && source.Text == text)
				{
					decoded.Add((i, f, input, source.CodePage));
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
		byte[] content;
		using (var stream = new MemoryStream())
		{
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				writer.Write(Version);
				writer.Write(sealedInstances);
				CompiledUnitFormat.WriteText(writer, warnings);
				CompiledUnitFormat.WriteText(writer, settings);
				CompiledUnitFormat.WriteList(writer, inputs, static (entry, input) =>
				{
					entry.Write((byte)input.Kind);
					CompiledUnitFormat.WriteText(entry, input.Name);
					CompiledUnitFormat.WriteText(entry, input.Value);
				});
				CompiledUnitFormat.WriteList(writer, decoded, static (entry, text) =>
				{
					entry.Write(text.Instance);
					entry.Write(text.File);
					entry.Write(text.Input);
					entry.Write(text.CodePage);
				});
			}
			CompiledUnitFormat.Write(stream, stripped);
			content = stream.ToArray();
		}
		var images = graph.Units.Select(unit => unit.Descriptor.Key).Concat(graph.Merged.Select(merged => merged.CodeId)).ToArray();
		CompiledStore.PersistRemembered(images);
		CompiledStore.Write(key, content, replace: true);
		// The program's entries stay in use with the record, including units a merged image holds unread.
		CompiledStore.MarkUsed(images);
	}

	/// <summary>The program the record of <paramref name="request"/> describes when every input still holds and every entry
	/// it names is there and usable, or null.</summary>
	internal static Hit Find(ScriptCompileRequest request) => KeyOf(request) is { } key ? Find(key) : null;

	/// <summary>
	/// The record under <paramref name="key"/> as <see cref="Find(ScriptCompileRequest)"/> takes it, or, for the compiler, one
	/// kept with the script's <paramref name="settings"/> whose inputs hold apart from the bytes of the file
	/// <paramref name="script"/>, whose text is then left out.
	/// </summary>
	internal static Hit Find(string key, string script = null, string settings = null)
	{
		var phase = LaunchDiagnostics.Start();
		if (CompiledStore.Read(key, out var renewed, remember: script != null) is not { } content) return null;
		LaunchDiagnostics.End("launch-record-read", phase);
		StrongBox<bool> abandoned = null;
		try
		{
			using var reader = CompiledUnitFormat.BlockReader(content);
			var stream = reader.BaseStream;
			if (!ReadHeader(reader, out var sealedInstances, out var warnings, out var recordedSettings, out var inputs, out var decoded)
				|| settings != null && recordedSettings != settings) return null;
			if (inputs == null || inputs.Any(input => input.Name == null
				|| Array.IndexOf(lookups, input.Kind) < 0 && Array.IndexOf(hashed, input.Kind) < 0)) return null;
			if (decoded == null) return null;
			if (script != null && Array.FindIndex(inputs, input => input.Kind == CompileInputs.Kind.Content && input.Name == script) is var skipped and >= 0)
			{
				inputs = [.. inputs.Where((_, index) => index != skipped)];
				decoded = [.. decoded.Where(text => text.Input != skipped).Select(text => text.Input > skipped ? text with { Input = text.Input - 1 } : text)];
			}
			// The bytes of the files whose text the launch decodes, which the check of their content keeps.
			var bytes = new byte[inputs.Length][];
			foreach (var text in decoded)
			{
				if ((uint)text.Input >= (uint)inputs.Length || inputs[text.Input].Kind != CompileInputs.Kind.Content) return null;
				bytes[text.Input] = [];
			}
			// With one processor the hashed inputs are checked on this thread before the program is read, which costs nothing more.
			Task<bool> hashing = null;
			if (Environment.ProcessorCount > 1)
			{
				abandoned = new StrongBox<bool>();
				hashing = CheckHashed(inputs, bytes, abandoned);
			}
			bool? hashesHold = null;
			bool HashesHold() => hashesHold ??= hashing?.GetAwaiter().GetResult() ?? CheckHashed(inputs, bytes);
			// The parallel check marks the launch abandoned at the first input that no longer holds.
			bool Failed() => abandoned != null && Volatile.Read(ref abandoned.Value);
			phase = LaunchDiagnostics.Start();
			foreach (var kind in lookups)
				foreach (var input in inputs)
					if (input.Kind == kind && !CompileInputs.Holds(input.Kind, input.Name, input.Value))
						return null;
			LaunchDiagnostics.End("launch-record-lookups", phase);
			// The compiler asks after an edit, which most often changed a file the record has: the program is read once it holds.
			// A launch reads it while the hashing runs, unless that has failed already.
			if ((script != null || hashing == null) && !HashesHold() || Failed()) return null;
			phase = LaunchDiagnostics.Start();
			var graph = CompiledUnitFormat.Decode(stream, skipInterfaces: true);
			if (stream.Position != stream.Length || (uint)sealedInstances > (uint)graph.Instances.Length || graph.Merged == null || Failed()) return null;
			graph = ReadImages(graph, sealedInstances, script != null, renewed, out var held);
			if (graph == null) return null;
			LaunchDiagnostics.End("launch-record-images", phase);
			// Nothing of the program is loaded before every hashed input has held.
			phase = LaunchDiagnostics.Start();
			if (!HashesHold())
				return null;
			LaunchDiagnostics.End("launch-record-join", phase);
			phase = LaunchDiagnostics.Start();
			// The texts stay the bytes checked until one is read, as most launches never show their source.
			var texts = new List<(string Path, SourceFile File, int CodePage)>(decoded.Length);
			foreach (var (instance, file, input, codePage) in decoded)
			{
				if ((uint)instance >= (uint)graph.Instances.Length || graph.Instances[instance].Source.Files is not { } files
					|| (uint)file >= (uint)files.Length || files[file] is not { HasText: false, LookupPath: { Length: > 0 } path }
					|| path != inputs[input].Name) return null;
				var fileBytes = bytes[input];
				var encoding = codePage == 0 ? Encoding.UTF8 : Encoding.GetEncoding(codePage);
				files[file] = files[file].WithDeferredText(() =>
				{
					using var text = new StreamReader(new MemoryStream(fileBytes, writable: false), encoding, true);
					return text.ReadToEnd();
				});
				texts.Add((path, files[file], codePage));
			}
			_ = CompiledUnitFormat.Validate(graph);
			LaunchDiagnostics.End("launch-record-texts", phase);
			if (held != null) CompiledStore.MarkUsed(held);
			return new Hit(key, graph, sealedInstances, warnings, inputs, new(() =>
			{
				var byPath = new Dictionary<string, (string Text, int CodePage)>(StringComparer.Ordinal);
				foreach (var (path, file, codePage) in texts)
					byPath[path] = (file.Text, codePage);
				return byPath;
			}));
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

	/// <summary>Reads canonical images into request-owned arrays. A compiler also needs units held in merged images.</summary>
	internal static CompiledUnitGraph ReadImages(CompiledUnitGraph graph, int sealedInstances, bool compiling, bool renewed, out List<string> held)
	{
		held = null;
		graph = graph with { Units = [.. graph.Units], Merged = [.. graph.Merged] };
		var stored = graph.Instances.Skip(sealedInstances).Select(instance => instance.CodeId).ToHashSet(StringComparer.Ordinal);
		var keys = new List<string>();
		var read = new List<int>();
		for (var i = 0; i < graph.Units.Length; i++)
		{
			var unit = graph.Units[i];
			if (unit.Descriptor == null) return null;
			if (unit.InMergedImage ? !compiling : !stored.Contains(unit.Descriptor.CodeId))
			{
				if (renewed) (held ??= []).Add(unit.Descriptor.Key);
			}
			else
			{
				keys.Add(unit.Descriptor.Key);
				read.Add(i);
			}
		}
		foreach (var merged in graph.Merged)
			keys.Add(merged.CodeId);
		// One opening of the store's folder reads them all.
		if (CompiledStore.ReadAll(keys, remember: compiling) is not { } contents) return null;
		for (var k = 0; k < keys.Count; k++)
		{
			var image = k < read.Count ? CompiledStore.UnitImage(contents[k]) : contents[k];
			if (image is not { Length: > 0 } || image.Length > CompiledUnitFormat.MaximumImageBytes) return null;
			if (k < read.Count)
				graph.Units[read[k]] = graph.Units[read[k]] with { CodeImage = image, InMergedImage = false };
			else
				graph.Merged[k - read.Count] = graph.Merged[k - read.Count] with { CodeImage = image };
		}
		return graph;
	}

	/// <summary>
	/// The source of each instance of the program the record under <paramref name="key"/> describes that loaded from no
	/// merged image, as <see cref="SourceOf"/> names it, or null without a readable record. Its inputs need not hold: a
	/// compile takes this as a hint for the layout of its merged images only, and finds each image by its own key.
	/// </summary>
	internal static HashSet<string> Unmerged(string key)
	{
		if (CompiledStore.Read(key) is not { } content) return null;
		try
		{
			using var reader = CompiledUnitFormat.BlockReader(content);
			if (!ReadHeader(reader, out _, out _, out _, out _, out _)) return null;
			var graph = CompiledUnitFormat.Decode(reader.BaseStream, skipInterfaces: true);
			if (reader.BaseStream.Position != reader.BaseStream.Length || graph.Merged == null
				|| graph.Merged.Any(image => image.Instances == null)
				|| graph.Instances.Any(instance => instance.Source.Files == null || instance.Source.GroupFiles == null
					|| instance.Source.GroupFiles.Any(file => (uint)file >= (uint)instance.Source.Files.Length
						|| instance.Source.Files[file]?.LookupPath == null))) return null;
			var merged = graph.Merged.SelectMany(image => image.Instances).ToHashSet();
			return graph.Instances.Where((_, index) => !merged.Contains(index)).Select(SourceOf).ToHashSet(StringComparer.Ordinal);
		}
		catch (Exception e) when (e is EndOfStreamException or IOException or InvalidDataException or ArgumentException or OverflowException
			or FormatException or IndexOutOfRangeException)
		{
			return null;
		}
	}

	/// <summary>The files of an instance's source groups, which name it from one compile of a program to the next.</summary>
	internal static string SourceOf(UnitInstance instance) =>
		string.Join('\n', instance.Source.GroupFiles.Select(file => instance.Source.Files[file].LookupPath));

	// What a record holds before its graph, as Capture writes it, or false for a record of another version.
	private static bool ReadHeader(BinaryReader reader, out int sealedInstances, out string warnings, out string settings,
		out (CompileInputs.Kind Kind, string Name, string Value)[] inputs, out (int Instance, int File, int Input, int CodePage)[] decoded)
	{
		(sealedInstances, warnings, settings, inputs, decoded) = (0, null, null, null, null);
		if (reader.ReadInt32() != Version) return false;
		sealedInstances = reader.ReadInt32();
		warnings = CompiledUnitFormat.ReadText(reader);
		settings = CompiledUnitFormat.ReadText(reader);
		inputs = ReadRecords(reader, 9,
			static entry => ((CompileInputs.Kind)entry.ReadByte(), CompiledUnitFormat.ReadText(entry), CompiledUnitFormat.ReadText(entry)));
		decoded = ReadRecords(reader, 4 * sizeof(int), static entry => (entry.ReadInt32(), entry.ReadInt32(), entry.ReadInt32(), entry.ReadInt32()));
		return true;
	}

	private static T[] ReadRecords<T>(BinaryReader reader, int minimumSize, Func<BinaryReader, T> read)
	{
		// ReadList allocates its array before decoding the entries, so their serialized widths bound its count.
		var remaining = Math.Max(0L, reader.BaseStream.Length - reader.BaseStream.Position - sizeof(int));
		return CompiledUnitFormat.ReadList(reader, read, (int)(remaining / minimumSize));
	}

	// Checks the hashed inputs on this thread, the cheapest first, and stops at the first that no longer holds.
	private static bool CheckHashed((CompileInputs.Kind Kind, string Name, string Value)[] inputs, byte[][] bytes)
	{
		foreach (var kind in hashed)
			for (var i = 0; i < inputs.Length; i++)
				if (inputs[i].Kind == kind && !Holds(inputs, i, bytes))
					return false;
		return true;
	}

	// Checks the hashed inputs in parallel, the cheapest first, and stops at the first that no longer holds, which abandons the
	// launch, or once the launch has stopped waiting.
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
					Volatile.Write(ref abandoned.Value, true);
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
}
