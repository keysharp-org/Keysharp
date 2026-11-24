using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Keysharp.Compilation.Syntax;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	private static readonly TableIndex[] limitedTables = Enum.GetValues<TableIndex>();

	/// <summary>
	/// Adds to the compiled graph the merged images of the units the planner merges (D18), in the assemblies it groups them
	/// into, each the kept image of the same input when there is one. Nothing is lowered or emitted: an image is merged
	/// from the units' images. The graph keeps every unit's own image, which a run-time import compiles against.
	/// </summary>
	private static List<MergedImageReport> MergeUnits(ScriptCompilationResult compilation)
	{
		var plan = compilation.UnitPlan;
		var reports = new List<MergedImageReport>();
		if (plan.Merging.Length == 0) return reports;
		var graph = compilation.CompiledGraph;
		var sealedCount = plan.Sealed.Length;
		CompiledUnit UnitAt(int position) => graph.GetUnit(graph.Instances[sealedCount + position].CodeId);
		(int, int[]) Sizes(int position)
		{
			using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(UnitAt(position).CodeImage));
			var reader = pe.GetMetadataReader();
			return (reader.GetHeapSize(HeapIndex.UserString), [.. limitedTables.Select(reader.GetTableRowCount)]);
		}
		var merged = new List<MergedImage>();
		var merges = new List<(string CodeId, byte[] Image, bool Persist)>();
		foreach (var assembly in Lowerer.MergedAssemblies(plan.Merging, Sizes))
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
				key.Add(typeof(UnitMerger).Module.ModuleVersionId.ToString());
				key.Add(dependencies.Count.ToString(CultureInfo.InvariantCulture));
				foreach (var instance in instances)
				{
					key.Add(graph.Instances[instance].CodeId);
					key.Add(string.Join(',', graph.Instances[instance].Bindings.Select(target => Slot(target).ToString(CultureInfo.InvariantCulture))));
				}
				codeId = key.Finish();
			}
			var started = Stopwatch.GetTimestamp();
			var image = CompiledStore.Read(codeId);
			var kept = image != null;
			if (!kept)
			{
				try
				{
					image = UnitMerger.Merge([.. instances.Select(instance =>
					{
						var unit = graph.GetUnit(graph.Instances[instance].CodeId);
						return new UnitMerger.Part(unit.CodeImage, unit.Descriptor.Vocabulary, Slot(instance), [.. graph.Instances[instance].Bindings.Select(Slot)]);
					})], UnitNames.Vocabulary(codeId));
				}
				catch (UnitMergeException e)
				{
					throw new UnitMergeException($"Merging the code of {string.Join(", ", instances.Select(instance => Path.GetFileName(InstanceFile(graph, instance))))} failed: {e.Message}");
				}
				// Code of source without a file is kept in memory only, as a unit of it is.
				merges.Add((codeId, image, assembly.All(position => plan.Units[position].All(group => IsFile(plan.Groups[group].Path)))));
			}
			merged.Add(new MergedImage { CodeId = codeId, CodeImage = image, Instances = instances, Dependencies = [.. dependencies] });
			reports.Add(new MergedImageReport
			{
				CodeId = codeId, Instances = instances, CodeImageSize = image.LongLength, Status = kept ? "kept" : "merge",
				MergeMilliseconds = kept ? 0 : Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
			});
		}
		// Kept once every merge of the compile has succeeded: a failed compile keeps nothing (D16).
		foreach (var (codeId, image, persist) in merges)
			CompiledStore.Write(codeId, image, persist);
		compilation.CompiledGraph = graph with { Merged = [.. merged] };
		return reports;
	}

	private static string InstanceFile(CompiledUnitGraph graph, int instance)
	{
		var source = graph.Instances[instance].Source;
		return source.GroupFiles.Length != 0 ? source.Files[source.GroupFiles[0]].Name : "*";
	}
}
