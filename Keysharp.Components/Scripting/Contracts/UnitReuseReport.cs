using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Keysharp.Components.Scripting;

/// <summary>
/// The opt-in record of one compile request's unit graph: which canonical images it emitted or reused, and which
/// instances bind them. Paths describe instances for a reader; they are never part of a code identity.
/// </summary>
public sealed record UnitReuseReport
{
	private static readonly JsonSerializerOptions jsonOptions = new() { MaxDepth = 64 };

	public UnitInstanceReport[] Instances { get; init; } = Array.Empty<UnitInstanceReport>();
	/// <summary>One record per unit lookup in dependency order, so a CodeId bound by two instances has one emit and one hit.</summary>
	public UnitImageReport[] Images { get; init; } = Array.Empty<UnitImageReport>();

	public static UnitReuseReport Create(CompiledUnitGraph graph, IEnumerable<UnitImageReport> images, IReadOnlySet<int> reusedSource = null)
	{
		ArgumentNullException.ThrowIfNull(graph);
		return new UnitReuseReport
		{
			Instances = graph.Instances.Select((instance, index) =>
			{
				var source = instance.Source;
				var roots = source.GroupFiles.Select(file => source.Files[file]).ToHashSet();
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
					Lowered = reusedSource?.Contains(index) != true,
				};
			}).ToArray(),
			Images = images?.ToArray() ?? Array.Empty<UnitImageReport>(),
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
	/// <summary>The root file of each source group, in canonical group order; a cycle has several.</summary>
	public string[] Files { get; init; } = Array.Empty<string>();
	public string[] Includes { get; init; } = Array.Empty<string>();
	public string[] Modules { get; init; } = Array.Empty<string>();
	public int SourceSiteCount { get; init; }
	/// <summary>False for a source unit this request took from an earlier request's lowering instead of lowering it.</summary>
	public bool Lowered { get; init; } = true;
}

/// <summary>One lookup of a canonical image.</summary>
public sealed record UnitImageReport
{
	public string CodeId { get; init; } = "";
	public string CodeImageHash { get; init; } = "";
	public long CodeImageSize { get; init; }
	/// <summary><c>emit</c> when this request compiled the image, otherwise <c>hit</c>.</summary>
	public string Status { get; init; } = "";
	/// <summary><c>emitted</c>, or where a hit came from: <c>request</c>, <c>memory</c> or <c>artifact</c>, or <c>sealed</c> for a unit an imported artifact pins.</summary>
	public string Origin { get; init; } = "";
	/// <summary>Time spent compiling this image when it was emitted, including its dependency references; 0 for a hit.</summary>
	public double EmitMilliseconds { get; init; }
}
