using Keysharp.Compilation.Syntax;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Module")]
public class UnitPartitionerTests
{
	[Test]
	public void CyclesAndEmissionOrder()
	{
		SourceUnitGroup[] groups = [Group(1), Group(2), Group(1, 3), Group(), Group(3)];
		var plan = UnitPartitioner.Partition(groups);
		Assert.That(plan.Units.Select(unit => unit.Groups), Is.EqualTo(new[] { new[] { 3 }, new[] { 1, 2 }, new[] { 4 }, new[] { 0 } }));
		Assert.That(plan.Units.Select(unit => unit.Dependencies), Is.EqualTo(new[] { System.Array.Empty<int>(), new[] { 0 }, new[] { 0 }, new[] { 1 } }));
		CheckPlan(groups, plan);
	}

	[Test]
	public void MainMergeDependencies()
	{
		SourceUnitGroup[] groups = [Group(1), Merged(2), Group(), Group(1), Group(3), Group(2)];
		var plan = UnitPartitioner.Partition(groups);
		Assert.That(plan.Units.Select(unit => unit.Groups), Is.EqualTo(new[] { new[] { 2 }, new[] { 5 }, new[] { 0, 1, 3, 4 } }));
		Assert.That(plan.GroupUnits, Is.EqualTo(new[] { 2, 2, 0, 2, 2, 1 }));
		Assert.That(plan.Units[plan.RootUnit].Dependencies, Is.EqualTo(new[] { 0 }));
		Assert.That(plan.Units[1].Dependencies, Is.EqualTo(new[] { 0 }));
		CheckPlan(groups, plan);
	}

	[Test]
	public void MergedMainCycles()
	{
		SourceUnitGroup[] groups = [Group(1), Group(2), Group(3), Merged(), Group(2), Group(6), Group()];
		var plan = UnitPartitioner.Partition(groups);
		Assert.That(plan.Units.Select(unit => unit.Groups), Is.EqualTo(new[] { new[] { 6 }, new[] { 5 }, new[] { 0, 1, 2, 3, 4 } }));
		CheckPlan(groups, plan);
	}

	[Test]
	public void SelectedRootDependencies()
	{
		SourceUnitGroup[] groups = [Group(), Group(2), Group(3), Group(2, 4), Group()];
		var plan = UnitPartitioner.Partition(groups, 2);
		Assert.That(plan.RootUnit, Is.EqualTo(2));
		Assert.That(plan.Units[plan.RootUnit].Groups, Is.EqualTo(new[] { 1, 2, 3 }));
		Assert.That(plan.Units[plan.RootUnit].Dependencies, Is.EqualTo(new[] { 1 }));
		CheckPlan(groups, plan, 2);
	}

	[Test]
	public void AliasesAndSelfDependencies()
	{
		SourceUnitGroup[] groups = [Group(2, 1, 1, 0), Group(1), Group()];
		var plan = UnitPartitioner.Partition(groups);
		Assert.That(plan.GroupUnits, Is.EqualTo(new[] { 2, 0, 1 }));
		Assert.That(plan.Units[plan.RootUnit].Dependencies, Is.EqualTo(new[] { 0, 1 }));
		Assert.That(plan.Units[0].Dependencies, Is.Empty);
		var normalized = UnitPartitioner.Partition([Group(0, 1, 2), Group(), Group()]);
		Assert.That(plan.Units.Select(unit => unit.Dependencies), Is.EqualTo(normalized.Units.Select(unit => unit.Dependencies)));
		Assert.That(groups[0].Dependencies, Is.EqualTo(new[] { 2, 1, 1, 0 }), "input is not reordered");
		CheckPlan(groups, plan);
	}

	[Test]
	public void DeepGraphs()
	{
		const int count = 4096;
		var groups = Enumerable.Range(0, count).Select(group => group == count / 2 ? Merged(group + 1) : Group(group + 1 < count ? [group + 1] : [])).ToArray();
		var plan = UnitPartitioner.Partition(groups);
		Assert.That(plan.Units[plan.RootUnit].Groups, Is.EqualTo(Enumerable.Range(0, count / 2 + 1)));
		Assert.That(plan.Units.Length, Is.EqualTo(count / 2));
		Assert.That(plan.Units[0].Groups, Is.EqualTo(new[] { count - 1 }), "the chain's leaf is emitted first");
	}

	[Test]
	public void ReachabilityPartition()
	{
		const int count = 3;
		var edges = (from source in Enumerable.Range(0, count) from dependency in Enumerable.Range(0, count)
			where source != dependency select (Group: source, Dependency: dependency)).ToArray();
		for (var graph = 0; graph < 1 << edges.Length; graph++)
			for (var seeds = 0; seeds < 1 << count; seeds++)
				for (var main = 0; main < count; main++)
				{
					var groups = Enumerable.Range(0, count).Select(group =>
					{
						int[] dependencies = [.. edges.Where((edge, bit) => edge.Group == group && (graph & 1 << bit) != 0).Select(edge => edge.Dependency)];
						return (seeds & 1 << group) != 0 ? Merged(dependencies) : Group(dependencies);
					}).ToArray();
					var reachable = new bool[count, count];
					for (var group = 0; group < count; group++)
					{
						reachable[group, group] = true;
						foreach (var dependency in groups[group].Dependencies) reachable[group, dependency] = true;
					}
					for (var through = 0; through < count; through++)
						for (var from = 0; from < count; from++)
							for (var to = 0; to < count; to++) reachable[from, to] |= reachable[from, through] && reachable[through, to];
					var inMain = Enumerable.Range(0, count).Select(group => Enumerable.Range(0, count)
						.Any(seed => (seed == main || groups[seed].MustMergeWithMain) && reachable[group, seed])).ToArray();
					var plan = UnitPartitioner.Partition(groups, main);
					for (var left = 0; left < count; left++)
						for (var right = 0; right < count; right++)
							Assert.That(plan.GroupUnits[left] == plan.GroupUnits[right],
								Is.EqualTo(inMain[left] && inMain[right] || reachable[left, right] && reachable[right, left]),
								$"graph {graph}, seeds {seeds}, main {main}, groups {left}/{right}");
					CheckPlan(groups, plan, main);
				}
	}

	[Test]
	public void InvalidInputs()
	{
		Assert.That(() => UnitPartitioner.Partition(null), Throws.InstanceOf<ArgumentNullException>());
		Assert.That(() => UnitPartitioner.Partition([]), Throws.ArgumentException);
		Assert.That(() => UnitPartitioner.Partition([null]), Throws.ArgumentException);
		Assert.That(() => UnitPartitioner.Partition([Group(null)]), Throws.ArgumentException);
		Assert.That(() => UnitPartitioner.Partition([Group(-1)]), Throws.ArgumentException);
		Assert.That(() => UnitPartitioner.Partition([Group(1)]), Throws.ArgumentException);
		Assert.That(() => UnitPartitioner.Partition([Group()], -1), Throws.InstanceOf<ArgumentOutOfRangeException>());
		Assert.That(() => UnitPartitioner.Partition([Group()], 1), Throws.InstanceOf<ArgumentOutOfRangeException>());
	}

	private static SourceUnitGroup Group(params int[] dependencies) => new(0, null, null, [], dependencies, []);

	private static SourceUnitGroup Merged(params int[] dependencies) => new(0, null, null, [], dependencies, ["Test"]);

	private static void CheckPlan(SourceUnitGroup[] groups, SourceUnitPartition plan, int main = 0)
	{
		Assert.That(plan.GroupUnits.Length, Is.EqualTo(groups.Length));
		Assert.That(plan.RootUnit, Is.EqualTo(plan.GroupUnits[main]));
		Assert.That(plan.RootUnit, Is.EqualTo(plan.Units.Length - 1), "the application's unit is emitted last");
		Assert.That(plan.Units.SelectMany(unit => unit.Groups).Order(), Is.EqualTo(Enumerable.Range(0, groups.Length)));
		for (var unit = 0; unit < plan.Units.Length; unit++)
		{
			Assert.That(plan.Units[unit].Groups, Is.Ordered);
			foreach (var group in plan.Units[unit].Groups) Assert.That(plan.GroupUnits[group], Is.EqualTo(unit));
			var dependencies = plan.Units[unit].Groups.SelectMany(group => groups[group].Dependencies)
				.Select(group => plan.GroupUnits[group]).Where(dependency => dependency != unit).Distinct().Order();
			Assert.That(plan.Units[unit].Dependencies, Is.EqualTo(dependencies));
			foreach (var dependency in plan.Units[unit].Dependencies)
				Assert.That(dependency, Is.LessThan(unit), "a dependency is emitted first");
		}
	}
}
