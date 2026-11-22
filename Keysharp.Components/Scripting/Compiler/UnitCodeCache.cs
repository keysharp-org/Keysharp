using System.Text.Json;
using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;

namespace Keysharp.Compilation;

/// <summary>
/// Canonical units and their source-reuse summaries share one least-recently-used budget. The content store is keyed
/// by CodeId; source lookups index summaries owned by those entries. Source presentation, loaded types and script
/// state belong to each request. Returned arrays are immutable and remain valid after eviction.
/// </summary>
internal static class UnitCodeCache
{
	internal const long Capacity = 64L << 20;
	private const int MaximumArtifactViews = 256;
	private static readonly JsonSerializerOptions descriptorJsonOptions = new() { MaxDepth = 256 };
	private static readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
	private static readonly Dictionary<(string Fingerprint, string Key), SourceUnitRecord> sources = [];
	// The CodeIds each artifact snapshot supplied, by the SHA-256 of the file bytes they were read from.
	private static readonly Dictionary<string, ArtifactView> artifactViews = new(StringComparer.Ordinal);
	private static readonly Lock gate = new();
	private static long retainedBytes, accessSequence;

	private sealed class Entry(CompiledUnit unit, long size, UnitImageOrigin origin)
	{
		public readonly CompiledUnit Unit = unit;
		public long Size = size;
		public readonly List<SourceUnitRecord> Sources = [];
		public UnitImageOrigin Origin = origin;
		public long LastAccessSequence;
	}

	private sealed class ArtifactView(HashSet<string> codeIds)
	{
		public readonly HashSet<string> CodeIds = codeIds;
		public long LastAccessSequence;
	}

	internal static long RetainedBytes { get { lock (gate) return retainedBytes; } }
	internal static int Count { get { lock (gate) return entries.Count; } }

	internal static void Clear()
	{
		lock (gate)
		{
			entries.Clear();
			sources.Clear();
			artifactViews.Clear();
			retainedBytes = 0;
		}
	}

	/// <summary>A source lookup is an index into a retained canonical unit, with the same recency and lifetime.</summary>
	internal static SourceUnitRecord FindSource(string fingerprint, string key)
	{
		lock (gate)
		{
			if (!sources.TryGetValue((fingerprint, key), out var record)) return null;
			entries[record.CodeId].LastAccessSequence = ++accessSequence;
			return record;
		}
	}

	internal static void StoreSource(SourceUnitRecord record)
	{
		var size = SourceSize(record);
		if (size > Capacity) return;
		lock (gate)
		{
			if (!entries.TryGetValue(record.CodeId, out var entry)) return;
			var key = (record.Fingerprint, record.Key);
			if (sources.Remove(key, out var old))
			{
				var previous = entries[old.CodeId];
				previous.Sources.Remove(old);
				var oldSize = SourceSize(old);
				previous.Size -= oldSize;
				retainedBytes -= oldSize;
			}
			sources[key] = record;
			entry.Sources.Add(record);
			entry.Size += size;
			retainedBytes += size;
			entry.LastAccessSequence = ++accessSequence;
			Trim();
		}
	}

	internal static CompiledUnit Find(string codeId, out UnitImageOrigin origin)
	{
		lock (gate)
		{
			origin = UnitImageOrigin.Memory;
			if (!entries.TryGetValue(codeId, out var entry)) return null;
			entry.LastAccessSequence = ++accessSequence;
			origin = entry.Origin;
			// Only the first use is credited to the artifact that supplied it; later ones come from memory.
			entry.Origin = UnitImageOrigin.Memory;
			return entry.Unit;
		}
	}

	internal static void Store(CompiledUnit unit, UnitImageOrigin origin)
	{
		var size = RetainedSize(unit);
		// Too large to keep: the request that produced it still uses it, the next one emits it again.
		if (size > Capacity) return;
		lock (gate)
		{
			if (entries.TryGetValue(unit.Descriptor.CodeId, out var existing))
			{
				existing.LastAccessSequence = ++accessSequence;
				return;
			}
			entries[unit.Descriptor.CodeId] = new Entry(unit, size, origin) { LastAccessSequence = ++accessSequence };
			retainedBytes += size;
			Trim();
		}
	}

	private static void Trim()
	{
		while (retainedBytes > Capacity)
		{
			var oldest = entries.MinBy(pair => pair.Value.LastAccessSequence);
			entries.Remove(oldest.Key);
			foreach (var source in oldest.Value.Sources)
				sources.Remove((source.Fingerprint, source.Key));
			retainedBytes -= oldest.Value.Size;
		}
	}

	/// <summary>The image plus the descriptor's serialized size, which tracks the interfaces it holds.</summary>
	internal static long RetainedSize(CompiledUnit unit) =>
		unit.CodeImage.LongLength + JsonSerializer.SerializeToUtf8Bytes(unit.Descriptor, descriptorJsonOptions).LongLength;

	// Sites dominate a large unit. Text is counted by length, since directive text such as a #Warning message or a #DllLoad
	// path, and the paths that imports and unit keys name, can be any length; sites share their group's path.
	private static long SourceSize(SourceUnitRecord record)
	{
		static long Text(IEnumerable<string> values) => values.Sum(value => (value?.Length ?? 0) * 2L);
		return 1024L + record.Sites.Length * 16L + Text(record.Dependencies.Select(dependency => dependency.Unit))
			+ record.Groups.Sum(group => Text([group.Path, .. group.Modules, .. group.Imports]))
			+ record.Effects.Sum(module => module.Sum(effects => Text([.. effects.CompileWarnings, .. effects.Components,
				.. effects.Providers, .. effects.Warnings.Select(warning => warning.Warning.Message),
				.. effects.DllLoads.Select(load => load.Load.Path), .. effects.DllLoads.Select(load => load.Load.Directory)])));
	}

	/// <summary>
	/// Admits every unit of one artifact snapshot, the one holding its own entry module included, and returns their
	/// CodeIds. A unit is the same code whichever role it has, so a source import of the artifact's file finds it here
	/// when its CodeId matches. A missing, unreadable, corrupt or incompatible file supplies none: an optional candidate
	/// is only ever a miss.
	/// </summary>
	internal static HashSet<string> Admit(string path)
	{
		CompiledArtifactPayload payload;
		try
		{
			payload = CompiledArtifactReader.Read(path, CompiledUnitFormat.MaximumArtifactBytes, CompiledUnitFormat.MaximumArtifactBytes);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
		{
			return [];
		}
		if (payload == null) return [];
		lock (gate)
		{
			if (artifactViews.TryGetValue(payload.FileHash, out var view) && view.CodeIds.All(entries.ContainsKey))
			{
				view.LastAccessSequence = ++accessSequence;
				return view.CodeIds;
			}
		}
		var supplied = new HashSet<string>(StringComparer.Ordinal);
		try
		{
			var graph = CompiledUnitFormat.Unpack(payload.Payload);
			foreach (var unit in graph.Units)
				_ = supplied.Add(unit.Descriptor.CodeId);
			foreach (var unit in graph.Units)
				Store(unit, UnitImageOrigin.Artifact);
		}
		catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
			or BadImageFormatException or ArgumentException or OverflowException)
		{
			supplied.Clear();
		}
		lock (gate)
		{
			artifactViews[payload.FileHash] = new ArtifactView(supplied) { LastAccessSequence = ++accessSequence };
			if (artifactViews.Count > MaximumArtifactViews)
				_ = artifactViews.Remove(artifactViews.MinBy(pair => pair.Value.LastAccessSequence).Key);
		}
		return supplied;
	}
}

internal enum UnitImageOrigin { Emitted, Request, Memory, Artifact, Sealed }

/// <summary>
/// One request's view of <see cref="UnitCodeCache"/>. Equal CodeIds are emitted once per request even when reuse is
/// disabled; with reuse, a CodeId found in memory or in an offered artifact is not emitted at all. A unit that is
/// not reusable is always emitted and never stored.
/// </summary>
internal sealed class UnitEmissionScope(bool reuseAcrossRequests, bool report = false)
{
	private readonly Dictionary<string, CompiledUnit> local = new(StringComparer.Ordinal);
	private readonly List<UnitImageReport> images = report ? [] : null;
	private readonly List<string> candidates = [];
	private int candidatesRead;

	/// <summary>
	/// Emits each unit found in memory or an artifact again and requires the same image and interface: a check that
	/// an importer reused across a dependency's implementation edit is the code a fresh build gives. Tests set it;
	/// <c>KEYSHARP_VERIFY_UNIT_REUSE=1</c> enables it in a daemon.
	/// </summary>
	internal static bool VerifyReuse { get; set; } = Environment.GetEnvironmentVariable("KEYSHARP_VERIFY_UNIT_REUSE") == "1";

	/// <summary>This request's emit and reuse records in lookup order, or null when none were requested.</summary>
	internal IReadOnlyList<UnitImageReport> Images => images;

	/// <summary>
	/// Records a compiled artifact that may hold units of the selected source. It is read only if a later lookup
	/// misses, and then at most once per request. Two spellings of one file are one candidate, compared as source
	/// paths are on this platform, so distinct files that differ only in case on Linux are both offered.
	/// </summary>
	internal void OfferArtifact(string path)
	{
		if (!reuseAcrossRequests || string.IsNullOrEmpty(path)) return;
		path = Path.GetFullPath(path);
		if (!candidates.Contains(path, Keysharp.Parsing.Syntax.Parser.SourcePathComparer))
			candidates.Add(path);
	}

	/// <summary>The artifacts offered so far, for tests.</summary>
	internal IReadOnlyList<string> Candidates => candidates;

	/// <summary>Records the unchanged image of an instance an imported artifact pins; it is neither emitted nor cached.</summary>
	internal void UsePinned(CompiledUnit unit)
	{
		local.TryAdd(unit.Descriptor.CodeId, unit);
		Record(unit, UnitImageOrigin.Sealed);
	}

	/// <summary>The unit <paramref name="codeId"/> names, emitted by <paramref name="emit"/> unless this request, or with
	/// reuse the cache, already has it.</summary>
	internal CompiledUnit GetOrEmit(string codeId, Func<CompiledUnit> emit, bool reusable = true)
	{
		if (local.TryGetValue(codeId, out var unit))
			return Record(unit, UnitImageOrigin.Request);
		var reuse = reuseAcrossRequests && reusable;
		if (reuse && (UnitCodeCache.Find(codeId, out var origin) ?? FindInArtifacts(codeId, out origin)) is { } found)
		{
			if (VerifyReuse && emit() is var fresh && (fresh.Descriptor.CodeImageHash != found.Descriptor.CodeImageHash
				|| fresh.Descriptor.InterfaceId != found.Descriptor.InterfaceId))
				throw new InvalidOperationException($"Reused unit {codeId} differs from the unit a fresh build emits.");
			return Record(local[codeId] = found, origin);
		}
		var started = Stopwatch.GetTimestamp();
		unit = emit() ?? throw new InvalidOperationException($"Unit {codeId} emitted nothing.");
		var elapsed = Stopwatch.GetElapsedTime(started);
		if (!string.Equals(unit.Descriptor.CodeId, codeId, StringComparison.Ordinal))
			throw new InvalidOperationException($"Unit {codeId} emitted a record for {unit.Descriptor.CodeId}.");
		local[codeId] = unit;
		if (reuse) UnitCodeCache.Store(unit, UnitImageOrigin.Memory);
		return Record(unit, UnitImageOrigin.Emitted, elapsed.TotalMilliseconds);
	}

	/// <summary>
	/// The unit a source record names, from this request, memory or an offered artifact, or null. It is never emitted
	/// here: the request did not lower the unit's code.
	/// </summary>
	internal CompiledUnit Reuse(string codeId)
	{
		if (local.TryGetValue(codeId, out var unit))
			return Record(unit, UnitImageOrigin.Request);
		if (!reuseAcrossRequests || (UnitCodeCache.Find(codeId, out var origin) ?? FindInArtifacts(codeId, out origin)) is not { } found)
			return null;
		return Record(local[codeId] = found, origin);
	}

	private CompiledUnit FindInArtifacts(string codeId, out UnitImageOrigin origin)
	{
		origin = UnitImageOrigin.Artifact;
		while (candidatesRead < candidates.Count)
		{
			_ = UnitCodeCache.Admit(candidates[candidatesRead++]);
			if (UnitCodeCache.Find(codeId, out _) is { } unit) return unit;
		}
		return null;
	}

	private CompiledUnit Record(CompiledUnit unit, UnitImageOrigin origin, double emitMilliseconds = 0)
	{
		images?.Add(new UnitImageReport
		{
			CodeId = unit.Descriptor.CodeId,
			CodeImageHash = unit.Descriptor.CodeImageHash,
			CodeImageSize = unit.CodeImage.LongLength,
			EmitMilliseconds = Math.Round(emitMilliseconds, 1),
			Status = origin == UnitImageOrigin.Emitted ? "emit" : "hit",
			Origin = origin switch
			{
				UnitImageOrigin.Emitted => "emitted",
				UnitImageOrigin.Request => "request",
				UnitImageOrigin.Artifact => "artifact",
				UnitImageOrigin.Sealed => "sealed",
				_ => "memory",
			},
		});
		return unit;
	}
}

/// <summary>A site as the parse of a group's file numbered it: the group's root file and the site's place in that parse.</summary>
internal readonly record struct ParsedSite(string Group, int Offset);

/// <summary>The <c>#Warn</c> settings in effect, and the experimental types already reported, which carry from one module's
/// lowering to the next.</summary>
internal sealed record WarnState(string VarUnset, string Unreachable, string LocalSameAsGlobal, string NamedArg, string Experimental,
	string Default, Type[] ExperimentalWarned)
{
	public bool Equals(WarnState other) => other is not null && VarUnset == other.VarUnset && Unreachable == other.Unreachable
		&& LocalSameAsGlobal == other.LocalSameAsGlobal && NamedArg == other.NamedArg && Experimental == other.Experimental
		&& Default == other.Default && ExperimentalWarned.SequenceEqual(other.ExperimentalWarned);

	public override int GetHashCode() => HashCode.Combine(VarUnset, Unreachable, NamedArg, ExperimentalWarned.Length);
}

/// <summary>
/// What lowering one module adds to the request besides its class: its warnings and DLL loads, the compile warnings
/// it reports, its schedule effects and the warning state it leaves for the next module.
/// </summary>
internal sealed record ModuleEffects(WarnState Entry, WarnState Exit, string[] CompileWarnings,
	(SourceWarning Warning, ParsedSite Site)[] Warnings, (SourceDllLoad Load, ParsedSite Site)[] DllLoads,
	bool Startup, bool Persistent, string[] Components, string[] Providers);

/// <summary>
/// The consumed parser inputs, resolved imports and ordered final bindings of one source group.
/// </summary>
internal sealed record SourceGroupState(string Path, string ParseWitness, string[] Modules, string[] Imports, string BindingWitness)
{
	public bool Equals(SourceGroupState other) => other is not null && Path == other.Path && ParseWitness == other.ParseWitness
		&& BindingWitness == other.BindingWitness && Modules.SequenceEqual(other.Modules) && Imports.SequenceEqual(other.Imports);

	public override int GetHashCode() => HashCode.Combine(Path, ParseWitness, BindingWitness);
}

/// <summary>
/// A source unit's CodeId as a request derived it, with everything its lowering read or added. A request whose unit has
/// equal groups, inputs and dependencies uses the CodeId without lowering the unit, and replays the effects.
/// <see cref="Groups"/> is in the unit's canonical order; <see cref="Effects"/> and <see cref="Sites"/> follow it.
/// </summary>
internal sealed record SourceUnitRecord(string Fingerprint, string ReferenceKey, SourceGroupState[] Groups,
	ModuleEffects[][] Effects, ParsedSite[] Sites, string CodeId, (string Unit, string CodeId)[] Dependencies)
{
	/// <summary>The unit's identity in the cache: its group files, in a fixed order.</summary>
	public string Key => UnitKey(Groups.Select(group => group.Path));

	internal static string UnitKey(IEnumerable<string> groupPaths) => string.Join('\n', groupPaths.Order(StringComparer.Ordinal));
}

/// <summary>
/// Changes the input epoch when what lowering reads besides its inputs changes: the cultures, whose number formats are
/// mutable and parse directive numbers, the compatibility default and the script's type catalog. Each script has its own
/// catalog, so it is compared by content; the built-in method and property catalogs are fixed for the process.
/// </summary>
internal static class LoweringContextStamp
{
	private static readonly Lock gate = new();
	private static Snapshot context;
	private static long stamp;
	private sealed record Snapshot(string[] Culture, string[] UICulture, object DefaultObject, KeyValuePair<string, Type>[] Types);

	internal static string Current()
	{
		if (Script.TheScript is not { } script) return null;
		var culture = SnapshotCulture(CultureInfo.CurrentCulture);
		var uiCulture = SnapshotCulture(CultureInfo.CurrentUICulture);
		if (culture == null || uiCulture == null) return null;
		var current = new Snapshot(culture, uiCulture, Script.DefaultObject, script.ReflectionsData.stringToTypes.ToArray());
		lock (gate)
		{
			if (context == null || !Same(context, current))
			{
				context = current;
				stamp++;
			}
			return stamp.ToString(CultureInfo.InvariantCulture);
		}
	}

	private static bool Same(Snapshot old, Snapshot current) => old.Culture.SequenceEqual(current.Culture, StringComparer.Ordinal)
		&& old.UICulture.SequenceEqual(current.UICulture, StringComparer.Ordinal) && Equals(old.DefaultObject, current.DefaultObject)
		&& old.Types.Length == current.Types.Length
		&& old.Types.Zip(current.Types).All(pair => pair.First.Key == pair.Second.Key && pair.First.Value == pair.Second.Value);

	private static readonly PropertyInfo[] numberProperties = typeof(NumberFormatInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance)
		.Where(property => property.CanRead && property.GetIndexParameters().Length == 0).OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();

	private static string[] SnapshotCulture(CultureInfo culture)
	{
		if (culture.GetType() != typeof(CultureInfo)) return null;
		var values = new List<string> { culture.Name, culture.TextInfo.CultureName, culture.TextInfo.ListSeparator, culture.CompareInfo.Name };
		foreach (var property in numberProperties)
		{
			switch (property.GetValue(culture.NumberFormat))
			{
				case string text: values.Add(text); break;
				case int number: values.Add(number.ToString(CultureInfo.InvariantCulture)); break;
				case bool flag: values.Add(flag ? "1" : "0"); break;
				case Enum choice: values.Add(Convert.ToInt64(choice, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); break;
				case string[] strings:
					values.Add(strings.Length.ToString(CultureInfo.InvariantCulture)); values.AddRange(strings); break;
				case int[] numbers:
					values.Add(numbers.Length.ToString(CultureInfo.InvariantCulture));
					foreach (var value in numbers) values.Add(value.ToString(CultureInfo.InvariantCulture));
					break;
				default: return null;
			}
		}
		return values.ToArray();
	}

}
