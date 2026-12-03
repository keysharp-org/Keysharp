using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Keysharp.Compilation.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	private static readonly TableIndex[] limitedTables = Enum.GetValues<TableIndex>();

	/// <summary>
	/// Adds to the compiled graph the merged images of the units the planner merges, in the assemblies it groups them
	/// into, each the kept image of the same input when there is one. Nothing is lowered or emitted: an image is merged
	/// from the units' images. The graph in memory keeps every unit's own image; a written graph leaves out those a
	/// merged image holds. <paramref name="record"/> is the key of the program's launch record, which gives the layout of its
	/// last compile to <see cref="KeptApart"/>.
	/// </summary>
	internal static List<MergedImageReport> MergeUnits(ScriptCompilationResult compilation, bool separateProjectEntry = false, string record = null)
	{
		var plan = compilation.UnitPlan;
		var graph = compilation.RuntimeGraph;
		var reports = graph.Merged.Select(image => new MergedImageReport
		{
			CodeId = image.CodeId, Instances = image.Instances, CodeImageSize = image.CodeImage.LongLength, Status = "kept",
		}).ToList();
		var sealedCount = plan.Sealed.Length;
		var merging = separateProjectEntry && ProjectCompilationCache.EligibilityReason(compilation) == null
			? plan.Merging.Where(position => sealedCount + position != graph.Schedule.Entry.InstanceIndex).ToArray() : plan.Merging;
		if (merging.Length == 0) return reports;
		if (record != null && KeptApart(compilation, merging, record) is { Count: > 0 } apart)
			merging = [.. merging.Where(position => !apart.Contains(position))];
		var units = graph.Units.ToDictionary(unit => unit.Descriptor.CodeId, StringComparer.Ordinal);
		CompiledUnit UnitAt(int instance)
		{
			var codeId = graph.Instances[instance].CodeId;
			return units.TryGetValue(codeId, out var unit) ? unit
				: throw new InvalidDataException($"The compiled graph has no unit {codeId}.");
		}
		(int, int[]) Sizes(int position)
		{
			using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(UnitAt(sealedCount + position).CodeImage));
			var reader = pe.GetMetadataReader();
			return (reader.GetHeapSize(HeapIndex.UserString), [.. limitedTables.Select(reader.GetTableRowCount)]);
		}
		var groups = new List<(string CodeId, int[] Instances, int[] Dependencies, bool Persist)>();
		foreach (var assembly in Lowerer.MergedAssemblies(merging, Sizes))
		{
			int[] instances = [.. assembly.Select(position => sealedCount + position)];
			var dependencies = new List<int>();
			foreach (var instance in instances)
				foreach (var target in graph.Instances[instance].Bindings)
					if (Array.IndexOf(instances, target) < 0 && !dependencies.Contains(target))
						dependencies.Add(target);
			// Slot 0 is the merged image itself, the instances outside it take the next slots, and its own instances the rest.
			int Slot(int instance) => Array.IndexOf(instances, instance) is var held and >= 0 ? dependencies.Count + 1 + held : dependencies.IndexOf(instance) + 1;
			string codeId;
			using (var key = new UnitKeyWriter())
			{
				key.Add("merged");
				key.Add(dependencies.Count.ToString(CultureInfo.InvariantCulture));
				foreach (var instance in instances)
				{
					key.Add(graph.Instances[instance].CodeId);
					key.Add(string.Join(',', graph.Instances[instance].Bindings.Select(target => Slot(target).ToString(CultureInfo.InvariantCulture))));
				}
				codeId = key.Finish();
			}
			groups.Add((codeId, instances, [.. dependencies], assembly.All(position => plan.Units[position].All(group => IsFile(plan.Groups[group].Path)))));
		}
		var cached = compilation.RefreshesStore ? null : CompiledStore.ReadAll([.. groups.Select(group => group.CodeId)], remember: true, partial: true);
		var merged = graph.Merged.ToList();
		var merges = new List<(string Key, byte[] Content, bool Persist, bool Replace)>();
		for (var index = 0; index < groups.Count; index++)
		{
			var (codeId, instances, dependencies, persist) = groups[index];
			int Slot(int instance) => Array.IndexOf(instances, instance) is var held and >= 0 ? dependencies.Length + 1 + held : Array.IndexOf(dependencies, instance) + 1;
			var started = Stopwatch.GetTimestamp();
			var image = cached?[index];
			var kept = image != null;
			if (!kept)
			{
				try
				{
					image = UnitMerger.Merge([.. instances.Select(instance =>
					{
						var unit = UnitAt(instance);
						return new UnitMerger.Part(unit.CodeImage, unit.Descriptor.Vocabulary, Slot(instance), [.. graph.Instances[instance].Bindings.Select(Slot)]);
					})], UnitNames.Vocabulary(codeId));
				}
				catch (UnsupportedUnitMergeException e)
				{
					// The original images and their bindings are already in the graph.
					_ = Internals.Diagnostics.Debug.WriteLine($"Keeping units in separate assemblies: {e.Message}");
					continue;
				}
				catch (UnitMergeException e)
				{
					throw new UnitMergeException($"Merging the code of {string.Join(", ", instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))))} failed: {e.Message}");
				}
				// Code of source without a file is kept in memory only, as a unit of it is.
				merges.Add((codeId, image, persist, compilation.RefreshesStore));
			}
			merged.Add(new MergedImage { CodeId = codeId, CodeImage = image, Instances = instances, Dependencies = dependencies });
			reports.Add(new MergedImageReport
			{
				CodeId = codeId, Instances = instances, CodeImageSize = image.LongLength, Status = kept ? "kept" : "merge",
				MergeMilliseconds = kept ? 0 : Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
			});
		}
		// Kept once every merge of the compile has succeeded: a failed compile keeps nothing.
		CompiledStore.WriteAll(merges);
		compilation.RuntimeGraph = graph with { Merged = [.. merged] };
		return reports;
	}

	/// <summary>The most merging units a compile keeps out of its merged images. Each loads as an assembly of its own, which
	/// added about 2 ms to an unchanged start of a program of 57 units.</summary>
	internal const int MostApart = 4;

	/// <summary>
	/// The merging units a compile keeps out of its merged images, so that the merged image of the rest is the one an earlier
	/// compile kept: those this compile emitted, whose code no kept image holds, and those the last compile of the program,
	/// as <paramref name="record"/> gives it, left out. None when the compile took no unit from the store, as a first one,
	/// or without a record. Beyond <see cref="MostApart"/> only those it emitted stay out, and none beyond that again.
	/// </summary>
	private static HashSet<int> KeptApart(ScriptCompilationResult compilation, int[] merging, string record)
	{
		var sealedCount = compilation.UnitPlan.Sealed.Length;
		var emitted = merging.Where(position => compilation.Links.Units[sealedCount + position].Entry == null).ToHashSet();
		if (emitted.Count == merging.Length || LaunchRecord.Unmerged(record) is not { } unmerged) return null;
		var graph = compilation.RuntimeGraph;
		var apart = merging.Where(position => emitted.Contains(position) || unmerged.Contains(LaunchRecord.SourceOf(graph.Instances[sealedCount + position])))
			.ToHashSet();
		return apart.Count <= MostApart ? apart : emitted.Count <= MostApart ? emitted : null;
	}

	private static string InstanceFile(CompiledUnitGraph graph, int instance)
	{
		var source = graph.Instances[instance].Source;
		return source.GroupFiles.Length != 0 ? source.Files[source.GroupFiles[0]].Name : "*";
	}
}
