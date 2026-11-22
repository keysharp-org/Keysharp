using Keysharp.Compilation.Syntax;

namespace Keysharp.Compilation;

/// <summary>A unit's source groups and the units it depends on, each of which is emitted before it.</summary>
internal sealed record SourceUnit(int[] Groups, int[] Dependencies);

/// <summary>
/// The units of a request in emission order, dependencies first and the unit holding the application's file last, which
/// nothing depends on, and the unit of each source group.
/// </summary>
internal sealed record SourceUnitPartition(SourceUnit[] Units, int[] GroupUnits)
{
	public int RootUnit => Units.Length - 1;
}

internal static class UnitPartitioner
{
	internal static SourceUnitPartition Partition(IReadOnlyList<SourceUnitGroup> groups, int mainGroup = 0)
	{
		ArgumentNullException.ThrowIfNull(groups);
		// A run-time import of a module already compiled has no source to partition.
		if (groups.Count == 0 && mainGroup < 0) return new([], []);
		if (groups.Count == 0) throw new ArgumentException("At least one source group is required.", nameof(groups));
		if ((uint)mainGroup >= (uint)groups.Count) throw new ArgumentOutOfRangeException(nameof(mainGroup));
		var dependencies = new int[groups.Count][];
		var consumers = new List<int>[groups.Count];
		var main = new bool[groups.Count];
		for (var group = 0; group < groups.Count; group++) consumers[group] = [];
		for (var group = 0; group < groups.Count; group++)
		{
			var input = groups[group];
			if (input?.Dependencies == null)
				throw new ArgumentException($"Source group {group} has no dependency list.", nameof(groups));
			dependencies[group] = input.Dependencies.Distinct().Order().ToArray();
			foreach (var dependency in dependencies[group])
			{
				if ((uint)dependency >= (uint)groups.Count)
					throw new ArgumentException($"Source group {group} has invalid dependency {dependency}.", nameof(groups));
				consumers[dependency].Add(group);
			}
			main[group] = group == mainGroup || input.MustMergeWithMain;
		}

		var components = FindStronglyConnectedComponents(dependencies, consumers);
		var pending = new Queue<int>();
		for (var group = 0; group < main.Length; group++)
			if (main[group]) pending.Enqueue(group);
		while (pending.TryDequeue(out var dependency))
			foreach (var consumer in consumers[dependency])
				if (!main[consumer])
				{
					main[consumer] = true;
					pending.Enqueue(consumer);
				}

		// Reverse closure absorbs every component that could cycle through merged main seeds. The remaining SCCs
		// still form a DAG, so folding the closure reaches the stable partition without another SCC pass.
		var partitions = new List<int[]> { Enumerable.Range(0, main.Length).Where(group => main[group]).ToArray() };
		foreach (var component in components)
			if (!main[component[0]]) partitions.Add(component);
		partitions.Sort((left, right) => left[0].CompareTo(right[0]));
		var groupUnits = new int[groups.Count];
		for (var unit = 0; unit < partitions.Count; unit++)
			foreach (var group in partitions[unit]) groupUnits[group] = unit;
		var unitDependencies = partitions.Select((members, unit) => members.SelectMany(group => dependencies[group])
			.Select(group => groupUnits[group]).Where(dependency => dependency != unit).Distinct().ToArray()).ToArray();

		// Emission order: the least ready unit first, and the application's last, as no reusable unit depends on it.
		var root = groupUnits[mainGroup];
		var order = EmissionOrder(unitDependencies, root);
		var position = new int[order.Length];
		for (var index = 0; index < order.Length; index++) position[order[index]] = index;
		var units = order.Select(unit => new SourceUnit(partitions[unit], [.. unitDependencies[unit].Select(dependency => position[dependency]).Order()])).ToArray();
		return new(units, [.. groupUnits.Select(unit => position[unit])]);
	}

	private static List<int[]> FindStronglyConnectedComponents(int[][] dependencies, List<int>[] consumers)
	{
		var visited = new bool[dependencies.Length];
		var finished = new List<int>(dependencies.Length);
		var walk = new Stack<(int Group, int Next)>();
		for (var root = 0; root < dependencies.Length; root++)
		{
			if (visited[root]) continue;
			visited[root] = true;
			walk.Push((root, 0));
			while (walk.TryPop(out var frame))
			{
				if (frame.Next == dependencies[frame.Group].Length)
				{
					finished.Add(frame.Group);
					continue;
				}
				walk.Push((frame.Group, frame.Next + 1));
				var dependency = dependencies[frame.Group][frame.Next];
				if (!visited[dependency])
				{
					visited[dependency] = true;
					walk.Push((dependency, 0));
				}
			}
		}
		Array.Clear(visited);
		var components = new List<int[]>();
		var members = new List<int>();
		var pending = new Stack<int>();
		for (var index = finished.Count - 1; index >= 0; index--)
		{
			var root = finished[index];
			if (visited[root]) continue;
			members.Clear();
			visited[root] = true;
			pending.Push(root);
			while (pending.TryPop(out var group))
			{
				members.Add(group);
				foreach (var consumer in consumers[group])
					if (!visited[consumer])
					{
						visited[consumer] = true;
						pending.Push(consumer);
					}
			}
			members.Sort();
			components.Add(members.ToArray());
		}
		return components;
	}

	private static int[] EmissionOrder(int[][] dependencies, int root)
	{
		var remaining = dependencies.Select(unit => unit.Length).ToArray();
		var consumers = new List<int>[dependencies.Length];
		for (var unit = 0; unit < dependencies.Length; unit++) consumers[unit] = [];
		for (var unit = 0; unit < dependencies.Length; unit++)
			foreach (var dependency in dependencies[unit]) consumers[dependency].Add(unit);
		var ready = new SortedSet<int>(Enumerable.Range(0, dependencies.Length).Where(unit => remaining[unit] == 0));
		var order = new List<int>(dependencies.Length);
		while (ready.Count > 0)
		{
			var unit = ready.Min;
			ready.Remove(unit);
			if (unit != root) order.Add(unit);
			foreach (var consumer in consumers[unit])
				if (--remaining[consumer] == 0) ready.Add(consumer);
		}
		if (order.Count != dependencies.Length - 1) throw new InvalidOperationException("The source-unit partition contains a cycle.");
		order.Add(root);
		return [.. order];
	}
}
