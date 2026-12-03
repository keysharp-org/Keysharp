namespace Keysharp.Tests;

public partial class OperatorTests : TestRunner
{
	[Test, Category("Operator"), Category("Internal")]
	public void CatalogConsistency()
	{
		var all = OperatorCatalog.All;
		Assert.That(all.Count, Is.EqualTo((int)OperatorKind.Count));
		_ = Assert.Throws<ArgumentOutOfRangeException>(() => OperatorCatalog.Get((OperatorKind)(-1)));
		_ = Assert.Throws<ArgumentOutOfRangeException>(() => OperatorCatalog.Get(OperatorKind.Count));

		for (var i = 0; i < all.Count; i++)
			Assert.That((int)all[i].Kind, Is.EqualTo(i), $"Catalog entry {i} is {all[i].Kind}.");

		var signatures = all.Select(op => (op.Symbol, op.Arity)).ToList();
		Assert.That(signatures, Is.Unique);

		foreach (var op in all)
			if (op.RequiredPartner is { } partner)
				Assert.That(signatures, Does.Contain((partner, op.Arity)), $"Operator '{op.Symbol}' requires missing partner '{partner}'.");
	}

	//[Test, Category("Operator")]
	//public void Dereference() => Assert.IsTrue(TestScript("op-dereference", true));//Probably will never implement this.

	[Test, Category("Operator")]
	public void Add() => Assert.IsTrue(TestScript("op-add", false));

	[Test, Category("Operator")]
	public void BetweenNumeric() => Assert.IsTrue(TestScript("op-between-numeric", true));

	[Test, Category("Operator")]
	public void BetweenNumericNot() => Assert.IsTrue(TestScript("op-between-numeric-not", true));

	[Test, Category("Operator")]
	public void BetweenNumericVar() => Assert.IsTrue(TestScript("op-between-numeric-var", true));

	[Test, Category("Operator")]
	public void BetweenNumericVarNot() => Assert.IsTrue(TestScript("op-between-numeric-var-not", true));

	[Test, Category("Operator")]
	public void BetweenString() => Assert.IsTrue(TestScript("op-between-string", true));

	[Test, Category("Operator")]
	public void BetweenStringNot() => Assert.IsTrue(TestScript("op-between-string-not", true));

	[Test, Category("Operator")]
	public void BetweenStringVar() => Assert.IsTrue(TestScript("op-between-string-var", true));

	[Test, Category("Operator")]
	public void BetweenStringVarNot() => Assert.IsTrue(TestScript("op-between-string-var-not", true));

	[Test, Category("Operator")]
	public void BitwiseAndOrXor() => Assert.IsTrue(TestScript("op-bitwise-and-or-xor", true));

	[Test, Category("Operator")]
	public void BitwiseNot() => Assert.IsTrue(TestScript("op-bitwise-not", true));

	[Test, Category("Operator")]
	public void CombinedAssign() => Assert.IsTrue(TestScript("op-combined-assign", false));

	[Test, Category("Operator")]
	public void Divide() => Assert.IsTrue(TestScript("op-divide", true));

	[Test, Category("Operator")]
	public void Equality() => Assert.IsTrue(TestScript("op-equality", true));

	[Test, Category("Operator"), Category("Internal"), Category("Curated")]
	public void FailedClrCoercionDoesNotEqualScalarDefaults()
	{
		var value = new ClrValueWithoutText();
		Assert.That(Script.ValueEquality(0L, value), Is.False);
		Assert.That(Script.ValueEquality(value, 0.0), Is.False);
		Assert.That(Script.ValueEquality("", value), Is.False);
		Assert.That(Script.ValueEquality(true, "1.0"), Is.True);
		Assert.That(Script.ValueEquality(false, "0.5"), Is.False);
	}

	[Test, Category("Operator"), Category("Internal")]
	public void FunctionSubclassConcatOverload()
	{
		var manifest = new OperatorManifest(new OperatorDeclaration(typeof(ConcatFunction),
			[new OperatorDefinition(OperatorKind.Concat, (_, right) => "func:" + right)]));
		s.Operators.Register(manifest);
		Assert.That(Script.Concat(new ConcatFunction(), 2L), Is.EqualTo("func:2"));
	}

	[TestCase("CompiledOperators"), TestCase("Main"), TestCase("AutoExecSection"), TestCase("SourceBase")]
	[Category("Operator"), Category("Internal")]
	public void GeneratedProgramMemberDoesNotCollideWithModule(string moduleName)
	{
		var source = $"#Module {moduleName}\nclass ManifestValue {{ +(Right) => Right }}\n"
			+ $"#Module {moduleName}_KS\nclass LiteralSuffixValue {{ }}";
		var (bytes, error, _) = new CompilerHelper().CompileCodeToByteArray(source, "generated-member-module");
		Assert.That(bytes, Is.Not.Null, error);
	}

	[Test, Category("Operator")]
	public void GreaterLess() => Assert.IsTrue(TestScript("op-greater-less", true));

	[Test, Category("Operator")]
	public void GreaterLessEqual() => Assert.IsTrue(TestScript("op-greater-less-equal", true));

	[Test, Category("Operator")]
	public void IncDec() => Assert.IsTrue(TestScript("op-inc-dec", false));

	[Test, Category("Operator"), NonParallelizable]
	public void Is_() => Assert.IsTrue(TestScript("op-is", false));

	[Test, Category("Operator")]
	public void LeftShift() => Assert.IsTrue(TestScript("op-lsh", true));

	[Test, Category("Operator")]
	public void LogicalAnd() => Assert.IsTrue(TestScript("op-logical-and", true));

	[Test, Category("Operator")]
	public void LogicalNot() => Assert.IsTrue(TestScript("op-logical-not", true));

	[Test, Category("Operator")]
	public void LogicalOr() => Assert.IsTrue(TestScript("op-logical-or", true));

	[Test, Category("Operator"), Category("Internal")]
	public void LoweringUsesOperatorManifest()
	{
		var helper = new CompilerHelper();
		(string Code, UnitDescriptor Descriptor) Compile(string source, string name)
		{
			var (bytes, code, compilation) = helper.CompileCodeToByteArray(source, name, null, true);
			Assert.That(bytes, Is.Not.Null, code);
			return (code, compilation.CompiledGraph.EntryUnit.Descriptor);
		}

		// The unit holding the classes carries their manifest and says so in its descriptor.
		var (generated, descriptor) = Compile("class Child extends Parent { }\nclass Parent { +(Right) => Right\n -() => 1\n static +(Right) => Right }", "Test");
		Assert.IsTrue(descriptor.HasOperators);
		Assert.IsTrue(generated.Contains("OperatorManifest"));
		// The module's KS_Operators class holds the declarations; no class keeps a table of its own.
		Assert.That(generated, Does.Not.Match(@"\bKS_(Static)?Operators\s*="));
		Assert.That(generated.Contains("Keysharp.Runtime.OperatorTable"), Is.False);
		Assert.That(generated.Contains("Operators.Register"), Is.False, "the runtime's schedule registers each unit's manifest");
		Assert.IsTrue(generated.Contains("KS_operatorRight"));

		(generated, descriptor) = Compile("class Plain { }", "Plain");
		Assert.That(descriptor.HasOperators, Is.False);
		Assert.That(generated.Contains("OperatorManifest"), Is.False);
	}

	[Test, Category("Operator")]
	public void Multiply() => Assert.IsTrue(TestScript("op-multiply", true));

	[Test, Category("Operator")]
	public void MultiStatement() => Assert.IsTrue(TestScript("op-multi-statement", true));

	[Test, Category("Operator"), NonParallelizable]
	public void NullAssign() => Assert.IsTrue(TestScript("op-null-assign", false));

	[Test, Category("Operator")]
	public void Overloads() => Assert.IsTrue(TestScript("op-overloads", false));

	[Test, Category("Operator")]
	public void Power() => Assert.IsTrue(TestScript("op-power", true));

	[Test, Category("Operator")]
	public void RightShift() => Assert.IsTrue(TestScript("op-rsh", false));

	[Test, Category("Operator")]
	public void StaticOverloads() => Assert.IsTrue(TestScript("op-static-overloads", false));

	[Test, Category("Operator")]
	public void Subtract() => Assert.IsTrue(TestScript("op-subtract", false));

	[Test, Category("Operator")]
	public void Ternary() => Assert.IsTrue(TestScript("op-ternary", true));

	[Test, Category("Operator")]
	public void UnaryMinus() => Assert.IsTrue(TestScript("op-unary-minus", true));

	private sealed class ClrValueWithoutText
	{
		public override string ToString() => null;
	}

	private sealed class ConcatFunction : KeysharpFunc
	{ }
}