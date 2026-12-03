namespace Keysharp.Internals.Scripting;

/// <summary>
/// The opt-in record of one compile request's unit graph: which canonical images it emitted, which it took from the
/// store and which an imported artifact pins, and which instances bind them. Paths describe instances for a reader; they
/// are never part of a code identity.
/// </summary>
public sealed record UnitReuseReport
{
	private static readonly JsonSerializerOptions jsonOptions = new() { MaxDepth = 64 };

	public UnitInstanceReport[] Instances { get; init; } = Array.Empty<UnitInstanceReport>();
	/// <summary>One record per instance, in instance order.</summary>
	public UnitImageReport[] Images { get; init; } = Array.Empty<UnitImageReport>();
	/// <summary>The images a run loads merged, in graph order.</summary>
	public MergedImageReport[] Merged { get; init; } = Array.Empty<MergedImageReport>();
	/// <summary>The key of the launch record the program was loaded from, which compiled nothing, or null.</summary>
	public string LaunchRecord { get; init; }
	/// <summary>The source module files whose validated frontend results this request reused.</summary>
	public int FrontendFilesReused { get; init; }
	/// <summary>Whether the project frontend was reused, or why its snapshot was not usable.</summary>
	public string FrontendCache { get; init; }

	/// <summary>Creates the report of <paramref name="graph"/>, whose first <paramref name="pinnedInstances"/> instances
	/// were taken as compiled code: closed artifacts are pinned, while cached source images report store hits.</summary>
	public static UnitReuseReport Create(CompiledUnitGraph graph, int pinnedInstances, IEnumerable<UnitImageReport> images,
		IEnumerable<MergedImageReport> merged = null)
	{
		ArgumentNullException.ThrowIfNull(graph);
		var imageList = images?.ToArray() ?? Array.Empty<UnitImageReport>();
		var reused = imageList.Where(image => image.Origin == UnitImageReport.StoreOrigin).Select(image => image.CodeId).ToHashSet(StringComparer.Ordinal);
		var emits = imageList.Where(image => image.Status == "emit").GroupBy(image => image.CodeId)
			.ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
		return new UnitReuseReport
		{
			Instances = graph.Instances.Select((instance, index) =>
			{
				var source = instance.Source;
				var roots = source.GroupFiles.Select(file => source.Files[file]).ToHashSet();
				var compiled = index >= pinnedInstances && !reused.Contains(instance.CodeId);
				// Equal-content instances share the first instance's emission, while each keeps its own lowering.
				var remaining = emits.GetValueOrDefault(instance.CodeId);
				var emitted = compiled && remaining > 0;
				if (emitted) emits[instance.CodeId] = remaining - 1;
				return new UnitInstanceReport
				{
					InstanceIndex = index,
					IsEntryInstance = index == graph.Schedule.Entry.InstanceIndex,
					CodeId = instance.CodeId,
					Bindings = instance.Bindings.ToArray(),
					Files = source.GroupFiles.Select(file => FilePath(source.Files[file])).ToArray(),
					Includes = source.Files.Where(file => !roots.Contains(file)).Select(FilePath).ToArray(),
					Modules = source.ModuleNames.Select(module => module.Name).ToArray(),
					SourceSiteCount = source.Sites.Length,
					Lowered = compiled,
					Emitted = emitted,
					Reused = reused.Contains(instance.CodeId) && (index >= pinnedInstances || instance.InheritsAhk),
				};
			}).ToArray(),
			Images = imageList,
			Merged = merged == null ? [] : [.. merged.Select(image => image with { Instances = [.. image.Instances] })],
		};
	}

	private static string FilePath(SourceFile file) => string.IsNullOrEmpty(file.LineFile) ? file.Name : file.LineFile;

	public string ToJson() => JsonSerializer.Serialize(this, jsonOptions);

	public static UnitReuseReport FromJson(string json) =>
		string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<UnitReuseReport>(json, jsonOptions);
}

/// <summary>One instance: the code it binds, its dependency bindings and its fresh source description.</summary>
public sealed record UnitInstanceReport
{
	public int InstanceIndex { get; init; }
	public bool IsEntryInstance { get; init; }
	public string CodeId { get; init; } = "";
	/// <summary>The instance index bound to each dependency slot, in slot order.</summary>
	public int[] Bindings { get; init; } = Array.Empty<int>();
	/// <summary>The root file of each source group, in canonical group order.</summary>
	public string[] Files { get; init; } = Array.Empty<string>();
	public string[] Includes { get; init; } = Array.Empty<string>();
	public string[] Modules { get; init; } = Array.Empty<string>();
	public int SourceSiteCount { get; init; }
	/// <summary>Whether this request lowered the unit's files: false for a unit taken from the store or pinned by an artifact.</summary>
	public bool Lowered { get; init; } = true;
	/// <summary>Whether this instance emitted its image, rather than sharing another instance's emission.</summary>
	public bool Emitted { get; init; } = true;
	/// <summary>Whether the unit was taken from the store, kept by an earlier compile of its key.</summary>
	public bool Reused { get; init; }
}

/// <summary>The canonical image of one instance.</summary>
public sealed record UnitImageReport
{
	internal const string StoreOrigin = "store";
	public string CodeId { get; init; } = "";
	/// <summary>The unit's key, which names its entry in the store.</summary>
	public string Key { get; init; } = "";
	public long CodeImageSize { get; init; }
	/// <summary><c>emit</c> for an actual image emission, otherwise <c>hit</c>.</summary>
	public string Status { get; init; } = "";
	/// <summary><c>emitted</c> for code produced in this request, including a shared emission; <c>store</c> for a unit an
	/// earlier compile of its key kept; or <c>sealed</c> for a unit an imported artifact pins.</summary>
	public string Origin { get; init; } = "";
	/// <summary>Time spent compiling this image when it was emitted, including its dependency references; 0 for a hit.</summary>
	public double EmitMilliseconds { get; init; }

	internal static UnitImageReport Pinned(CompiledUnit unit) => Of(unit) with { Status = "hit", Origin = "sealed" };

	internal static UnitImageReport Reused(CompiledUnit unit) => Of(unit) with { Status = "hit", Origin = StoreOrigin };

	internal static UnitImageReport Shared(CompiledUnit unit) => Of(unit) with { Status = "hit", Origin = "emitted" };

	internal static UnitImageReport Emitted(CompiledUnit unit, TimeSpan elapsed) =>
		Of(unit) with { Status = "emit", Origin = "emitted", EmitMilliseconds = Math.Round(elapsed.TotalMilliseconds, 1) };

	private static UnitImageReport Of(CompiledUnit unit) => new()
	{
		CodeId = unit.Descriptor.CodeId,
		Key = unit.Descriptor.Key,
		CodeImageSize = unit.CodeImage.LongLength,
	};
}

/// <summary>One merged image: the instances it holds and whether this request merged it or found it kept.</summary>
public sealed record MergedImageReport
{
	public string CodeId { get; init; } = "";
	public int[] Instances { get; init; } = Array.Empty<int>();
	public long CodeImageSize { get; init; }
	/// <summary><c>merge</c> when this request merged the image, otherwise <c>kept</c>.</summary>
	public string Status { get; init; } = "";
	/// <summary>Time spent merging it; 0 when it was kept.</summary>
	public double MergeMilliseconds { get; init; }
}
