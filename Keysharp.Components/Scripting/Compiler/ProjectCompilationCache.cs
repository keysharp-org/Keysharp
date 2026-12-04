using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation;

/// <summary>One project's reusable imported syntax and optional compiled-library projection, under one lifetime and budget.</summary>
internal sealed class ProjectCompilationCache
{
	private const long DefaultMemoryBudget = 128L << 20;
	private readonly long memoryBudget;
	private Generation latest;

	internal ProjectCompilationCache(long memoryBudget = DefaultMemoryBudget)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(memoryBudget);
		this.memoryBudget = memoryBudget;
	}

	internal void Clear() => Volatile.Write(ref latest, null);
	internal Session Begin(string key) => new(this, key);
	internal static string WithoutReferences(string settings) => settings?.IndexOf(':') is int separator && separator >= 0 ? settings[..separator] : settings;

	internal static string EligibilityReason(ScriptCompilationResult compilation)
	{
		if (compilation.ProjectSettings == null) return "root-settings";
		if (compilation.Packages != null) return "packages";
		if (!string.IsNullOrEmpty(compilation.Warnings) || compilation.SourceMetadata?.Warnings.Any(warning => warning.GraphDependent) == true) return "warnings";
		if (compilation.RuntimeGraph is not { Instances.Length: > 1 } graph) return "no-libraries";
		if (compilation.UnitPlan.ProgramUnit >= 0) return "output";
		if (compilation.UnitPlan.Sealed.Any(instance => !instance.Artifact.IsCachedSource)) return "compiled-imports";
		return ShapeReason(graph);
	}

	private static string ShapeReason(CompiledUnitGraph graph)
	{
		if (graph.Application.Resources.Count != 0) return "resources";
		var entry = graph.Schedule.Entry;
		if (graph.EntryUnit.Descriptor.Modules.Length != 1 || graph.EntryInstance.Source.GroupFiles.Length != 1
			|| !graph.Schedule.Declarations.Contains(entry)) return "root-group";
		if (graph.Instances.Where((_, index) => index != entry.InstanceIndex).Any(instance => instance.Bindings.Contains(entry.InstanceIndex)))
			return "root-dependency";
		return graph.Merged.Any(image => image.Instances.Contains(entry.InstanceIndex)) ? "root-merged" : null;
	}

	private sealed record ParsedFile(string Path, string Text, ProgramNode Program,
		(CompileInputs.Kind Kind, string Name, string Value)[] Inputs,
		IReadOnlyDictionary<string, (string Text, int CodePage)> Texts, long Charge);
	private sealed record Generation(string Key, string ContextKey, IReadOnlyDictionary<string, ParsedFile> Files,
		Snapshot Projection);

	/// <summary>A request's temporary selection. Disposal severs references even if a lowering delegate outlives the request.</summary>
	internal sealed class Session : IDisposable
	{
		private ProjectCompilationCache owner;
		private readonly string key;
		private string contextKey;
		private string mainScriptPath;
		private string includeDirectory;
		private string[] defines;
		private long contextCharge;
		private Generation saved;
		private Dictionary<string, ParsedFile> used = new(StringComparer.Ordinal);
		private HashSet<string> reused = new(StringComparer.Ordinal);
		private Snapshot view;
		private bool projectionDisabled;

		internal Session(ProjectCompilationCache owner, string key) => (this.owner, this.key) = (owner, key);
		internal int ReusedFiles => reused?.Count ?? 0;
		internal string MissReason { get; private set; }
		internal string StoreReason { get; private set; }

		internal void Configure(string mainScriptPath, string includeDirectory, IEnumerable<string> defines)
		{
			ObjectDisposedException.ThrowIf(owner == null, this);
			var symbols = defines?.ToArray() ?? [];
			using var hash = new CompilerHelper.UnitKeyWriter();
			hash.Add(CompilerHelper.Build);
			hash.Add(mainScriptPath);
			hash.Add(includeDirectory);
			if (!Path.IsPathFullyQualified(includeDirectory ?? "")) hash.Add(CompileInputs.Variable(CompileInputs.CurrentDirectory));
			hash.Add(symbols.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var symbol in symbols) hash.Add(symbol);
			var configuredKey = hash.Finish();
			if (contextKey == configuredKey) return;
			contextKey = configuredKey;
			this.mainScriptPath = mainScriptPath;
			this.includeDirectory = includeDirectory;
			this.defines = symbols;
			contextCharge = 256 + TextCharge(mainScriptPath) + TextCharge(includeDirectory) + symbols.Sum(TextCharge) + 8L * symbols.Length;
			saved = Volatile.Read(ref owner.latest);
			MissReason = saved == null ? "cold" : saved.Key != key ? "project-options"
				: saved.ContextKey != contextKey ? "parse-context" : null;
			if (MissReason != null) saved = null;
			used = new(StringComparer.Ordinal);
			reused = new(StringComparer.Ordinal);
			view = null;
		}

		internal (string Text, ProgramNode Program, List<string> Diagnostics) ParseLibrary(string file)
		{
			ObjectDisposedException.ThrowIf(owner == null, this);
			if (contextKey == null) throw new InvalidOperationException("The project's parse context is not configured.");
			if (used.TryGetValue(file, out var current) && Holds(current))
				return Replay(current);
			used.Remove(file);
			reused.Remove(file);
			if (saved?.Files.TryGetValue(file, out var previous) == true && Holds(previous))
			{
				used[file] = previous;
				reused.Add(file);
				return Replay(previous);
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			var capture = CompileInputs.Start();
			(CompileInputs.Kind Kind, string Name, string Value)[] entries = null;
			IReadOnlyDictionary<string, (string Text, int CodePage)> texts = null;
			var complete = false;
			long charge = 0;
			string text;
			ProgramNode program;
			List<string> diagnostics;
			try
			{
				text = CompileInputs.ReadAllText(file);
				(program, diagnostics) = Parser.ParseWithDiagnostics(text, Path.GetDirectoryName(file), file, defines,
					mainScriptPath, scriptDir: includeDirectory, imported: true);
			}
			finally
			{
				entries = capture.Entries;
				texts = capture.Texts;
				complete = capture.IsComplete;
				charge = GC.GetAllocatedBytesForCurrentThread() - before + 256 + TextCharge(file);
				capture.Dispose();
				CompileInputs.Replay(entries, texts, complete);
			}
			if (diagnostics.Count == 0 && complete) used[file] = new(file, text, program, entries, texts, charge);
			return (text, program, diagnostics);
		}

		private static bool Holds(ParsedFile file) => file.Inputs.All(input => CompileInputs.Holds(input.Kind, input.Name, input.Value));
		private static (string Text, ProgramNode Program, List<string> Diagnostics) Replay(ParsedFile file)
		{
			CompileInputs.Replay(file.Inputs, file.Texts);
			return (file.Text, file.Program, []);
		}

		internal void DisableProjection()
		{
			projectionDisabled = true;
			view = null;
		}

		internal Snapshot Find(string settings, bool generatedCode, string record, string script)
		{
			ObjectDisposedException.ThrowIf(owner == null, this);
			StoreReason = null;
			view = null;
			if (projectionDisabled || generatedCode)
			{
				MissReason = projectionDisabled ? "fallback" : "generated-code";
				return null;
			}
			if (saved?.Projection is { } projection)
			{
				if (projection.Settings != settings && projection.Settings != WithoutReferences(settings)) MissReason = "root-directives";
				else if (projection.Inputs.All(input => CompileInputs.Holds(input.Kind, input.Name, input.Value)))
				{
					try
					{
						if (LaunchRecord.ReadImages(projection.Libraries, 0, true, false, out _) is { } graph)
							view = projection with { Libraries = graph };
					}
					catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { }
				}
			}
			if (view == null && record != null)
			{
				var recordedSettings = settings;
				var recorded = LaunchRecord.Find(record, script, recordedSettings);
				if (recorded == null && WithoutReferences(settings) is { } independent && independent != settings)
					recorded = LaunchRecord.Find(record, script, recordedSettings = independent);
				if (recorded != null)
				{
					view = FromRecord(recordedSettings, recorded, includeDirectory);
					if (view != null) view = view with { IsRecorded = true };
				}
			}
			if (view == null) { MissReason ??= "inputs-or-record"; return null; }
			MissReason = null;
			CompileInputs.Replay(view.Inputs, view.Texts);
			return view;
		}

		internal string ReusableSettings(ScriptCompilationResult compilation, CompileInputs inputs,
			IEnumerable<(CompileInputs.Kind Kind, string Name, string Value)> build)
		{
			StoreReason = build == null ? "build" : inputs?.IsComplete != true ? "incomplete-inputs" : EligibilityReason(compilation);
			return StoreReason == null ? compilation.ProjectSettings : null;
		}

		internal void Keep(ScriptCompilationResult compilation, CompileInputs inputs,
			IEnumerable<(CompileInputs.Kind Kind, string Name, string Value)> build, string settings)
		{
			ObjectDisposedException.ThrowIf(owner == null, this);
			if (contextKey == null || inputs?.IsComplete != true || compilation.RuntimeGraph == null) return;
			var observations = inputs.Entries;
			var observed = observations.ToDictionary(input => (input.Kind, input.Name), input => input.Value);
			var roots = new HashSet<string>(StringComparer.Ordinal);
			var graph = compilation.RuntimeGraph;
			for (var index = 0; index < graph.Instances.Length; index++)
				if (index != graph.Schedule.Entry.InstanceIndex)
					foreach (var file in graph.Instances[index].Source.GroupFiles)
						roots.Add(graph.Instances[index].Source.Files[file].LookupPath);
			var candidates = new Dictionary<string, ParsedFile>(StringComparer.Ordinal);
			foreach (var path in roots)
			{
				var file = used.GetValueOrDefault(path) ?? saved?.Files.GetValueOrDefault(path);
				if (file != null && file.Inputs.All(input => observed.TryGetValue((input.Kind, input.Name), out var value) && value == input.Value))
					candidates[path] = file;
			}

			Snapshot projection = null;
			if (view != null)
				projection = view.IsRecorded ? Retain(view, candidates.Values) : saved.Projection;
			else if (settings != null)
			{
				var records = observations.Where(input => input.Kind != CompileInputs.Kind.Content
					|| !Parser.SourcePathComparer.Equals(input.Name, compilation.ScriptPath)).Concat(build).Distinct().ToArray();
				var texts = inputs.Texts.Where(input => !Parser.SourcePathComparer.Equals(input.Key, compilation.ScriptPath))
					.ToDictionary(input => input.Key, input => input.Value, StringComparer.Ordinal);
				projection = Retain(Cut(settings, graph, compilation.Manifest, includeDirectory, records, texts), candidates.Values);
			}
			var charge = contextCharge + TextCharge(key) + 256;
			if (charge > owner.memoryBudget) { Volatile.Write(ref owner.latest, null); StoreReason = "budget"; return; }
			if (projection != null)
			{
				if (projection.Charge <= owner.memoryBudget - charge) charge += projection.Charge;
				else projection = null;
			}
			var files = new Dictionary<string, ParsedFile>(StringComparer.Ordinal);
			foreach (var (path, file) in candidates)
				if (file.Charge <= owner.memoryBudget - charge) { files.Add(file.Path, file); charge += file.Charge; }
			if (files.Count == 0 && projection == null) { Volatile.Write(ref owner.latest, null); StoreReason ??= "budget"; return; }
			Volatile.Write(ref owner.latest, new Generation(key, contextKey, files, projection));
		}

		public void Dispose()
		{
			owner = null;
			contextKey = null;
			mainScriptPath = null;
			includeDirectory = null;
			defines = null;
			saved = null;
			used = null;
			reused = null;
			view = null;
		}
	}

	private static long TextCharge(string text) => text == null ? 0 : 64 + 2L * text.Length;

	private static Snapshot Retain(Snapshot snapshot, IEnumerable<ParsedFile> parsed)
	{
		var source = snapshot.Libraries;
		var stripped = source with
		{
			Units = [.. source.Units.Select(unit => unit with { CodeImage = [] })],
			Merged = [.. source.Merged.Select(image => image with { CodeImage = [] })],
			Instances = [.. source.Instances.Select(instance => instance with
			{
				Source = instance.Source with { Files = [.. instance.Source.Files.Select(file => file with { Text = null })] },
			})],
		};
		var packed = CompiledUnitFormat.Pack(stripped);
		var before = GC.GetAllocatedBytesForCurrentThread();
		using var stream = new MemoryStream(packed, writable: false);
		var graph = CompiledUnitFormat.Decode(stream);
		var texts = new Dictionary<string, (string Text, int CodePage)>(snapshot.Texts, StringComparer.Ordinal);
		foreach (var file in parsed)
			foreach (var (path, text) in file.Texts)
				if (texts.TryGetValue(path, out var current) && text.Text == current.Text)
					texts[path] = (text.Text, current.CodePage);
		var borrowed = new HashSet<string>(ReferenceEqualityComparer.Instance) { snapshot.Settings };
		foreach (var input in snapshot.Inputs) { borrowed.Add(input.Name); borrowed.Add(input.Value); }
		foreach (var (path, text) in texts) { borrowed.Add(path); borrowed.Add(text.Text); }
		for (var index = 0; index < graph.Instances.Length; index++)
		{
			var files = graph.Instances[index].Source.Files;
			for (var file = 0; file < files.Length; file++)
			{
				var text = source.Instances[index].Source.Files[file].Text;
				if (texts.TryGetValue(files[file].LookupPath, out var current) && current.Text == text) text = current.Text;
				files[file] = files[file] with { Text = text };
				borrowed.Add(text);
			}
		}
		var retained = snapshot with
		{
			Libraries = graph, Inputs = [.. snapshot.Inputs], Texts = texts, IsRecorded = false,
			Manifest = AppManifest.FromBinary(graph.Application.Manifest, _ => null, "The project application manifest"),
		};
		var charge = GC.GetAllocatedBytesForCurrentThread() - before + borrowed.Sum(TextCharge);
		// Only freshly read image bytes change on a hit; the owned metadata is validated before publication.
		_ = CompiledUnitFormat.Validate(graph with
		{
			Units = [.. graph.Units.Select((unit, index) => unit with { CodeImage = source.Units[index].CodeImage })],
			Merged = [.. graph.Merged.Select((image, index) => image with { CodeImage = source.Merged[index].CodeImage })],
		});
		return retained with { Charge = charge };
	}

	private static Snapshot FromRecord(string settings, LaunchRecord.Hit hit, string sourceDirectory)
	{
		try
		{
			var manifest = AppManifest.FromBinary(hit.Graph.Application.Manifest, _ => null, "The recorded application manifest");
			var graph = CompiledUnitFormat.WithInterfaces(hit.Graph);
			if (graph.Instances.Length < 2 || ShapeReason(graph) != null) return null;
			return Cut(settings, graph, manifest, sourceDirectory, hit.Inputs, hit.Texts);
		}
		catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { return null; }
	}

	// The libraries' part of a program's graph: every instance but the main script's, numbered without it.
	private static Snapshot Cut(string settings, CompiledUnitGraph graph, AppManifest manifest, string sourceDirectory,
		(CompileInputs.Kind Kind, string Name, string Value)[] inputs, IReadOnlyDictionary<string, (string Text, int CodePage)> texts)
	{
		var entry = graph.Schedule.Entry;
		var keep = Enumerable.Range(0, graph.Instances.Length).Where(index => index != entry.InstanceIndex).ToArray();
		var map = keep.Select((index, position) => (index, position)).ToDictionary(pair => pair.index, pair => pair.position);
		var units = graph.Units.ToDictionary(unit => unit.Descriptor.CodeId, StringComparer.Ordinal);
		GraphModuleReference Move(GraphModuleReference module) => new(map[module.InstanceIndex], module.ModuleSlot);
		GraphModuleReference[] Phase(IEnumerable<GraphModuleReference> phase) => [.. phase
			.Where(module => module.InstanceIndex != entry.InstanceIndex).Select(Move)];
		var libraries = graph with
		{
			Units = [.. keep.Select(index => units[graph.Instances[index].CodeId]).DistinctBy(unit => unit.Descriptor.CodeId)],
			Instances = [.. keep.Select(index => graph.Instances[index] with
				{ Bindings = [.. graph.Instances[index].Bindings.Select(binding => map[binding])] })],
			Schedule = new GraphSchedule
			{
				Entry = new(0, units[graph.Instances[keep[0]].CodeId].Descriptor.Modules[0].Address.ModuleSlot),
				Ahk = graph.Schedule.Ahk is { } ahk && ahk.InstanceIndex != entry.InstanceIndex ? Move(ahk) : null,
				Startup = Phase(graph.Schedule.Startup), Declarations = Phase(graph.Schedule.Declarations),
				AutoExecute = Phase(graph.Schedule.AutoExecute), ScriptThread = Phase(graph.Schedule.ScriptThread),
			},
			Merged = [.. graph.Merged.Select(image => image with
				{ Instances = [.. image.Instances.Select(index => map[index])], Dependencies = [.. image.Dependencies.Select(index => map[index])] })],
		};
		return new Snapshot(settings, libraries, manifest, sourceDirectory, Array.IndexOf(graph.Schedule.Declarations, entry), inputs, texts);
	}

	internal sealed record Snapshot(string Settings, CompiledUnitGraph Libraries, AppManifest Manifest, string SourceDirectory,
		int DeclarationPosition, (CompileInputs.Kind Kind, string Name, string Value)[] Inputs,
		IReadOnlyDictionary<string, (string Text, int CodePage)> Texts)
	{
		internal int FileCount => Libraries.Instances.Sum(instance => instance.Source.GroupFiles.Length);
		internal long Charge { get; init; }
		/// <summary>Whether the compile read the snapshot from a launch record rather than from memory.</summary>
		internal bool IsRecorded { get; init; }
	}
}

public partial class CompilerHelper
{
	internal ProjectCompilationCache ProjectCache { get; init; }

	private static string ProjectKey(string script, string name, string runtime, ScriptCompilationOutput output,
		IEnumerable<string> defines, IEnumerable<string> included, IEnumerable<string> excluded, string directory,
		int codePage, string includeFile, bool allowRestore, bool debugInstrumentation)
	{
		using var key = new UnitKeyWriter();
		if (!string.IsNullOrEmpty(includeFile)) includeFile = CompileInputs.ResolvePath(includeFile);
		foreach (var value in new[] { script, name, runtime, output.ToString(), directory, codePage.ToString(), includeFile, allowRestore.ToString(), debugInstrumentation.ToString() })
			key.Add(value ?? "");
		foreach (var values in new[] { defines, included, excluded })
		{
			var list = values?.ToArray() ?? [];
			key.Add(list.Length.ToString());
			foreach (var value in list) key.Add(value);
		}
		return key.Finish();
	}
}
