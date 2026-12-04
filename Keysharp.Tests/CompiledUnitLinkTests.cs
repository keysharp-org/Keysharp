using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Tests;

/// <summary>
/// Units as the planner groups them, linked under names of their own at load into one context per program: a run's
/// units are its files, a .cks is one unit of all of them, and both give one output.
/// </summary>
[TestFixture, Category("Module"), Category("Internal")]
public class CompiledUnitLinkTests : TestRunner
{
	private const string Directives = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n";
	private string root;

	[SetUp]
	public void CreateRoot() => root = Path.Combine(Path.GetTempPath(), "ks-unit-link-" + Guid.NewGuid().ToString("N"));

	[TearDown]
	public void DeleteRoot()
	{
		try { Directory.Delete(root, true); } catch { }
	}

	// The test host loads a program for every script test, so each has to leave memory once its script is disposed, as
	// the next run disposes it.
	[Test]
	public void ProgramsUnloadWithTheirScript()
	{
		const string script = Directives + "class Greeter {\n  Greet(name) => \"hello \" name\n}\nFileAppend(Greeter().Greet(\"x\"), \"*\")\n";
		var first = RunTracked(script);
		// The runs after the first pump what it left queued.
		for (var run = 0; run < 3; run++)
			_ = RunTracked(script);
		ForgetInterpretedCalls();
		for (var attempt = 0; first.IsAlive && attempt < 10; attempt++)
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}
		Assert.That(first.IsAlive, Is.False, "nothing in the runtime still refers to the first program");
	}

	// Its own frame, so no local of the run outlives it.
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private WeakReference RunTracked(string script)
	{
		Assert.That(RunScript(script, "unload", true, false), Is.EqualTo("hello x"));
		return new WeakReference(AssemblyLoadContext.GetLoadContext(ScriptExecutionState.Assembly));
	}

	[TestCase("a+b[c]d&e*f"), TestCase("a,b=c'd\"e\\f")]
	public void SerializedAssemblyNamesUseSupportedEscapes(string name)
	{
		var display = UnitLinker.EscapeAssemblyName(name) + ", Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
		Assert.That(new AssemblyName(display).Name, Is.EqualTo(name));
	}

	[TestCase("plain")]
	[TestCase("a+b[c]d&e*f")]
	[TestCase("a,b=c'd\"e\\f")]
	public void TypeAttributesResolveAfterLinking(string name)
	{
		const ulong vocabulary = 11;
		var ownNamespace = UnitNames.NamespacePlaceholder(vocabulary, 0);
		var canonical = EmitLinkImage(UnitNames.AssemblyPlaceholder(vocabulary, 0, 128),
			$"[assembly: {ownNamespace}.Mark(typeof({ownNamespace}.Program))] "
			+ $"[assembly: {ownNamespace}.Mark(typeof(System.Collections.Generic.List<{ownNamespace}.Program>))] "
			+ $"namespace {ownNamespace} {{ [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)] "
			+ "public sealed class MarkAttribute : System.Attribute { public MarkAttribute(System.Type value) { } } public class Program { } }");
		var linkedNamespace = UnitNames.NewInstanceName("attribute names");
		name += Guid.NewGuid().ToString("N");
		var linked = UnitLinker.Link(canonical, vocabulary, new(name, linkedNamespace), []);
		var assembly = Assembly.Load(linked);
		Assert.That(assembly.GetName().Name, Is.EqualTo(name));
		var program = assembly.GetType(linkedNamespace + ".Program", throwOnError: true);
		var values = assembly.GetCustomAttributesData().Where(attribute => attribute.AttributeType.Name == "MarkAttribute")
			.Select(attribute => (Type)attribute.ConstructorArguments.Single().Value);
		Assert.That(values, Is.EquivalentTo(new[] { program, typeof(List<>).MakeGenericType(program) }));
	}

	[TestCase(false), TestCase(true)]
	public void CompiledTypeAttributesResolveAfterProgramNaming(bool generic)
	{
		var attributeType = generic ? "System.Collections.Generic.List<Marked>" : "Marked";
		var main = Write(("main.ahk", Directives + "#SingleInstance Off\n" + $$"""
			#CSharp
			[System.AttributeUsage(System.AttributeTargets.Class)]
			private sealed class HasTypeAttribute : System.Attribute
			{
			    public HasTypeAttribute(System.Type value) { }
			}
			[HasType(typeof({{attributeType}}))]
			private sealed class Marked { }
			public static object Check()
			{
			    var value = typeof(Marked).GetCustomAttributesData()[0].ConstructorArguments[0].Value;
			    return value is System.Type actual && actual == typeof({{attributeType}});
			}
			#EndCSharp
			FileAppend(Check() ? "pass" : "fail", "*")
			"""));
		Assert.That(Run(main), Is.EqualTo("pass"));
		Assert.That(RunCompiled(main), Is.EqualTo("pass"));
	}

	[TestCase(false, false), TestCase(true, false), TestCase(false, true), TestCase(true, true)]
	public void SharedMetadataStringsSurviveNaming(bool writeName, bool widen)
	{
		const ulong vocabulary = 11;
		var own = UnitNames.AssemblyPlaceholder(vocabulary, 0);
		var ownNamespace = writeName ? "UnchangedNamespace" : UnitNames.NamespacePlaceholder(vocabulary, 0);
		var dependency = UnitNames.AssemblyPlaceholder(vocabulary, 1);
		var dependencyNamespace = UnitNames.NamespacePlaceholder(vocabulary, 1);
		var numericName = writeName ? "00000" : "00001";
		var numeric = EmitLinkImage(numericName, "namespace Numeric { public static class Marker { public static int Value => 42; } }");
		var stub = EmitLinkImage(dependency, $"namespace {dependencyNamespace} {{ public static class Stub {{ public static int Value => 5; }} }}");
		var code = $"namespace {ownNamespace} {{ public static class {own} {{ public static int Stored = 3; public static int Exposed => 1; "
			+ $"public static int Read(int OriginalParameter) => Numeric.Marker.Value + {dependencyNamespace}.Stub.Value; public static int Spare() => 0; }} }}";
		var references = new[] { MetadataReference.CreateFromImage(numeric), MetadataReference.CreateFromImage(stub) };
		byte[] Emit(int padding) => EmitLinkImage(own, code, references, padding);
		var padding = widen ? 64000 : 0;
		var canonical = Emit(padding);
		if (widen)
			for (var attempt = 0; attempt < 3; attempt++)
			{
				using var pe = new PEReader(new MemoryStream(canonical));
				var difference = 65532 - pe.GetMetadataReader().GetHeapSize(HeapIndex.String);
				if (difference == 0) break;
				canonical = Emit(padding += difference);
			}

		// Exercise exact-handle aliases in columns the linker does not rename, as well as a shared numeric suffix.
		using (var pe = new PEReader(new MemoryStream(canonical)))
		{
			var reader = pe.GetMetadataReader();
			var width = reader.GetTableRowSize(TableIndex.Param) - 4;
			var assemblyName = reader.GetAssemblyDefinition().Name;
			var numericHandle = reader.AssemblyReferences.Select(reader.GetAssemblyReference).Single(reference => reader.GetString(reference.Name) == numericName).Name;
			var type = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(definition => reader.GetString(definition.Name) == own);
			void Set(TableIndex table, int row, int column, StringHandle value)
			{
				var at = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(table) + (row - 1) * reader.GetTableRowSize(table) + column;
				if (width == 2) BinaryPrimitives.WriteUInt16LittleEndian(canonical.AsSpan(at, 2), checked((ushort)MetadataTokens.GetHeapOffset(value)));
				else BinaryPrimitives.WriteInt32LittleEndian(canonical.AsSpan(at, 4), MetadataTokens.GetHeapOffset(value));
			}
			Set(TableIndex.Module, 1, 2, writeName ? assemblyName : type.Namespace);
			Set(TableIndex.Field, MetadataTokens.GetRowNumber(reader.FieldDefinitions.Single()), 2, assemblyName);
			Set(TableIndex.Property, MetadataTokens.GetRowNumber(reader.PropertyDefinitions.Single()), 2, numericHandle);
			Set(TableIndex.Param, 1, 4, numericHandle);
			var spare = reader.MethodDefinitions.Single(method => reader.GetString(reader.GetMethodDefinition(method).Name) == "Spare");
			Set(TableIndex.MethodDef, MetadataTokens.GetRowNumber(spare), 8, assemblyName);
		}

		using var originalPe = new PEReader(new MemoryStream(canonical));
		var original = originalPe.GetMetadataReader();
		Assert.That(original.GetTableRowSize(TableIndex.Param) - 4, Is.EqualTo(2), "The input must use narrow string indices.");
		var originalNumeric = original.AssemblyReferences.Select(original.GetAssemblyReference).Single(reference => original.GetString(reference.Name) == numericName).Name;
		var suffix = MetadataTokens.GetHeapOffset(originalNumeric);
		var targets = writeName ? new[] { original.GetAssemblyDefinition().Name }
			: original.AssemblyReferences.Select(handle => original.GetAssemblyReference(handle).Name)
				.Concat(original.TypeDefinitions.Select(handle => original.GetTypeDefinition(handle).Namespace))
				.Concat(original.TypeReferences.Select(handle => original.GetTypeReference(handle).Namespace)).ToArray();
		Assert.That(targets.Any(handle => original.GetString(handle) is var text && text.Length > numericName.Length
			&& (text == own || text == dependency || text == ownNamespace || text == dependencyNamespace)
			&& MetadataTokens.GetHeapOffset(handle) + text.Length - numericName.Length == suffix),
			Is.True, "The external assembly must share a suffix of a name this operation rewrites.");
		Assert.That(original.TypeDefinitions.Select(original.GetTypeDefinition).Single(type => original.GetString(type.Name) == own).Name,
			Is.EqualTo(original.GetAssemblyDefinition().Name), "The type and assembly must share exactly one handle.");
		var expected = UnchangedNames(original);
		var self = "K" + new string('7', 20) + "00001";
		var bound = "K" + new string('8', 20) + "00000";
		var linked = writeName ? UnitLinker.WriteName(canonical, self)
			: UnitLinker.Link(canonical, vocabulary, new(self, self), [new(bound, bound)]);
		using var linkedPe = new PEReader(new MemoryStream(linked));
		var actual = linkedPe.GetMetadataReader();
		Assert.That(UnchangedNames(actual), Is.EqualTo(expected));
		Assert.That(actual.GetString(actual.GetAssemblyDefinition().Name), Is.EqualTo(self));
		Assert.That(actual.AssemblyReferences.Select(handle => actual.GetString(actual.GetAssemblyReference(handle).Name)), Does.Contain(numericName));
		if (widen)
		{
			Assert.That(original.GetHeapSize(HeapIndex.String), Is.LessThan(65536));
			Assert.That(actual.GetHeapSize(HeapIndex.String), Is.GreaterThanOrEqualTo(65536));
			Assert.That(actual.GetTableRowSize(TableIndex.Param) - 4, Is.EqualTo(4));
		}
		var metadataSection = linkedPe.PEHeaders.SectionHeaders[linkedPe.PEHeaders.GetContainingSectionIndex(linkedPe.PEHeaders.CorHeader.MetadataDirectory.RelativeVirtualAddress)];
		Assert.That(metadataSection.SectionCharacteristics.HasFlag(SectionCharacteristics.MemRead), Is.True);
		Assert.That(metadataSection.SectionCharacteristics.HasFlag(SectionCharacteristics.MemDiscardable), Is.False);
		var context = new AssemblyLoadContext("numeric linked names", isCollectible: true);
		try
		{
			context.LoadFromStream(new MemoryStream(numeric));
			context.LoadFromStream(new MemoryStream(writeName ? stub : UnitLinker.Link(stub, vocabulary, new(bound, bound), [new(bound, bound)])));
			var assembly = context.LoadFromStream(new MemoryStream(linked));
			Assert.That(assembly.GetType((writeName ? ownNamespace : self) + "." + own, throwOnError: true).GetMethod("Read").Invoke(null, [0]), Is.EqualTo(47));
		}
		finally { context.Unload(); }
	}

	private static string[] UnchangedNames(MetadataReader reader) =>
	[
		reader.GetString(reader.GetModuleDefinition().Name),
		.. reader.TypeDefinitions.Select(handle => reader.GetString(reader.GetTypeDefinition(handle).Name)),
		.. reader.FieldDefinitions.Select(handle => reader.GetString(reader.GetFieldDefinition(handle).Name)),
		.. reader.MethodDefinitions.Select(handle => reader.GetString(reader.GetMethodDefinition(handle).Name)),
		.. Enumerable.Range(1, reader.GetTableRowCount(TableIndex.Param)).Select(row => reader.GetString(reader.GetParameter(MetadataTokens.ParameterHandle(row)).Name)),
		.. reader.PropertyDefinitions.Select(handle => reader.GetString(reader.GetPropertyDefinition(handle).Name)),
		.. reader.MemberReferences.Select(handle => reader.GetString(reader.GetMemberReference(handle).Name)),
	];

	private static byte[] EmitLinkImage(string name, string code, IEnumerable<MetadataReference> extra = null, int padding = 0)
	{
		var references = PlatformReferences("System.Private.CoreLib", "System.Runtime");
		var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(code)], references.Concat(extra ?? []),
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, optimizationLevel: OptimizationLevel.Release));
		using var stream = new MemoryStream();
		var result = compilation.Emit(stream, manifestResources: padding == 0 ? null
			: Enumerable.Range(0, 128).Select(index => new ResourceDescription(
				new string('x', padding / 128 + (index < padding % 128 ? 1 : 0)) + $".padding{index:D3}x",
				() => new MemoryStream([1]), isPublic: true)));
		Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
		return stream.ToArray();
	}

	// Copies of one template importing each other bound a unit to itself under slot versions (S0/selfbind).
	[Test]
	public void ChainOfEqualFilesBindsEachFile()
	{
		const string step = "#Import \"next\\Step.ahk\" {Get as GetNext}\nGet(n) {\n  return n > 4 ? \"...\" : \"LETTER>\" GetNext(n + 1)\n}\n";
		var main = Write(("a/Step.ahk", step.Replace("LETTER", "D")), ("a/next/Step.ahk", step.Replace("LETTER", "E")),
			("a/next/next/Step.ahk", "Get(n) {\n  return \"F\"\n}\n"), ("main.ahk", Directives + "#Import \"a/Step.ahk\" {Get}\nFileAppend(\"chain=\" Get(0), \"*\")\n"));
		Assert.That(Run(main), Is.EqualTo("chain=D>E>F"));
		Assert.That(RunCompiled(main), Is.EqualTo("chain=D>E>F"));
		var imported = Write(("imported.ahk", Directives + "m := Module.Import(\"a/Step.ahk\")\nFileAppend(\"chain=\" m.Get(0), \"*\")\n"));
		Assert.That(Run(imported), Is.EqualTo("chain=D>E>F"));
		Assert.That(RunCompiled(imported), Is.EqualTo("chain=D>E>F"));
	}

	[Test]
	public void CycleWithBasesBothWaysTypedFieldsOperatorsAndStatics()
	{
		var main = Write(
			("a.ahk", "#Requires AutoHotkey v2.1-alpha\n#Import \"b.ahk\" {BB, Pt}\nclass AA {\n  static Init := \"a-static\"\n  Who() => \"AA\"\n  static Call2() => BB.Name\n}\n"
				+ "class AFromB extends BB {\n  Who() => \"AFromB>\" super.Who()\n}\nstruct Line {\n  p : Pt\n  q : Pt\n}\n"
				+ "class Num {\n  static Of(v) {\n    n := Num(), n.v := v\n    return n\n  }\n  +(other) => Num.Of(this.v + other.v)\n}\n"),
			("b.ahk", "#Requires AutoHotkey v2.1-alpha\n#Import \"a.ahk\" {AA, Num}\nclass BB {\n  static Name := \"bb-static\"\n  Who() => \"BB\"\n}\n"
				+ "class BFromA extends AA {\n  Who() => \"BFromA>\" super.Who()\n}\nclass Num2 extends Num {\n}\nstruct Pt {\n  x : Int32\n  y : Int32\n}\n"),
			("main.ahk", Directives + "#Requires AutoHotkey v2.1-alpha\n#Import \"a.ahk\" {AA, AFromB, Line, Num}\n#Import \"b.ahk\" {BFromA, Num2}\n"
				+ "t := Num2.Of(2) + Num2.Of(3)\nFileAppend(AFromB().Who() \" \" BFromA().Who() \" \" AA.Init \" \" AA.Call2() \" \" Line().Size \" \" t.v \" \" Type(t), \"*\")\n"));
		const string expected = "AFromB>BB BFromA>AA a-static bb-static 16 5 Num";
		var graph = Compile(main).CompiledGraph;
		Assert.That(graph.Instances, Has.Length.EqualTo(3), "a run's unit is a file, also in a cycle");
		Assert.That(Run(main), Is.EqualTo(expected));
		Assert.That(RunCompiled(main), Is.EqualTo(expected));
	}

	[Test]
	public void CopiesDiamondsAndTwoVersionsOfOneProgram()
	{
		const string counter = "Count := 0\nNext() {\nglobal Count\nreturn ++Count\n}\n";
		var main = Write(("L/Counter.ahk", counter), ("R/Counter.ahk", counter), ("Shared.ahk", counter),
			("A.ahk", "#Import \"Shared.ahk\" as S\nNextA() => S.Next()\n"), ("B.ahk", "#Import \"Shared.ahk\" as S\nNextB() => S.Next()\n"),
			("main.ahk", Directives + "#Import \"L/Counter.ahk\" as L\n#Import \"R/Counter.ahk\" as R\n#Import \"A.ahk\" { NextA }\n#Import \"B.ahk\" { NextB }\n"
				+ "FileAppend(L.Next() L.Next() R.Next() \"|\" NextA() NextB() NextA(), \"*\")\n"));
		// Identical copies keep their own state; a diamond reaches one instance.
		Assert.That(Run(main), Is.EqualTo("121|123"));
		Assert.That(RunCompiled(main), Is.EqualTo("121|123"));
		var graph = Compile(main).CompiledGraph;
		Assert.That(graph.Units.Length, Is.LessThan(graph.Instances.Length), "copies share their canonical unit");

		// Two source versions imported side by side keep their own code and state.
		Write(("v1/lib.ahk", "Version() => 1\n" + counter), ("v2/lib.ahk", "Version() => 2\n" + counter));
		var both = Write(("both.ahk", Directives + "#Import \"v1/lib.ahk\" as One\n#Import \"v2/lib.ahk\" as Two\n"
			+ "FileAppend(One.Version() Two.Version() One.Next() One.Next() Two.Next(), \"*\")\n"));
		Assert.That(Run(both), Is.EqualTo("12121"));
		Assert.That(RunCompiled(both), Is.EqualTo("12121"));
	}

	// The inline C# shapes of S0/limits-inline.txt, which inheritance through C# keeps in one unit (D16, B2).
	[TestCase("Base.ahk", "class Base {\n#CSharp\n  protected static long Secret() => 41;\n#EndCSharp\n}\n",
		"#Import \"Base.ahk\" {Base}\nclass D extends Base {\n#CSharp\n  public static object Get(object @this) => Secret() + 1;\n#EndCSharp\n}\nFileAppend(D().Get(), \"*\")\n", TestName = nameof(InlineCSharpShapes) + "(ProtectedMethod)")]
	[TestCase("Base.ahk", "class Base {\n#CSharp\n  protected const long K = 40;\n  protected sealed class Box { public long V = 2; }\n  protected static Box Make() => new Box();\n#EndCSharp\n}\n",
		"#Import \"Base.ahk\" {Base}\nclass D extends Base {\n#CSharp\n  public static object Get(object @this) => K + Make().V;\n#EndCSharp\n}\nFileAppend(D().Get(), \"*\")\n", TestName = nameof(InlineCSharpShapes) + "(ProtectedMembers)")]
	[TestCase("Base.ahk", "#CSharp\npublic class CsBase : Keysharp.Builtins.KeysharpObject {\n  protected readonly int given;\n  public CsBase(int x = 3) { given = x; }\n  public static object Get(object @this) => 42L;\n}\n#EndCSharp\n",
		"#Import \"Base.ahk\" {CsBase}\nclass D extends CsBase {\n}\nFileAppend(D().Get(), \"*\")\n", TestName = nameof(InlineCSharpShapes) + "(InlineBase)")]
	[TestCase("Base.ahk", "#CSharp\npublic static object Answer() => 42L;\n#EndCSharp\n",
		"#Import \"Base.ahk\" {Answer}\nFileAppend(Answer(), \"*\")\n", TestName = nameof(InlineCSharpShapes) + "(ModuleFunction)")]
	public void InlineCSharpShapes(string file, string library, string main)
	{
		var script = Write((file, library), ("Main.ahk", Directives + main));
		Assert.That(Run(script), Is.EqualTo("42"));
		Assert.That(RunCompiled(script), Is.EqualTo("42"));
	}

	// The Module category's scripts give one output from source and from a .cks. Copies keep compiled output out of the fixtures.
	[TestCase("module-basic"), TestCase("module-body-thread"), TestCase("module-compatibility-mode"), TestCase("module-dynamic-names"),
		TestCase("module-export"), TestCase("module-extends"), TestCase("module-import-file"), TestCase("module-import"),
		TestCase("module-object-members"), TestCase("module-order"), TestCase("module-scoped-import"), TestCase("module-startup-state"),
		TestCase("module-wildcard-own-vars")]
	public void ModuleScriptGivesOneOutputFromSourceAndCompiled(string name)
	{
		var script = CopyModuleFixture(name, root);
		var source = Run(script);
		Assert.That(HasPassed(source), Is.True, source);
		Assert.That(RunCompiled(script), Is.EqualTo(source));
	}

	// A run-time import that binds the running program's __Main gives one output in each Module script that has
	// none of its own, run from source and from a .cks. The copy calls it first, so a script that exits early calls it too.
	[TestCase("module-basic"), TestCase("module-body-thread"), TestCase("module-compatibility-mode"), TestCase("module-dynamic-names"),
		TestCase("module-export"), TestCase("module-extends"), TestCase("module-import-file"), TestCase("module-object-members"),
		TestCase("module-order"), TestCase("module-scoped-import"), TestCase("module-wildcard-own-vars")]
	public void ModuleImportIntoModuleScriptGivesOneOutput(string name)
	{
		var script = CopyModuleFixture(name, root);
		Assert.That(File.ReadAllText(script), Does.Not.Contain("Module.Import"));
		File.WriteAllText(script, "FileAppend(Module.Import(\"late-import.ahk\").Probe() \"|\", \"*\")\n" + File.ReadAllText(script));
		Write(("late-import.ahk", "#Import __Main as Main\nProbe() => \"late:\" Type(Main)\n"));
		var source = Run(script);
		Assert.That(source, Does.StartWith("late:Module|"));
		Assert.That(HasPassed(source["late:Module|".Length..]), Is.True, source);
		Assert.That(RunCompiled(script), Is.EqualTo(source));
	}

	// The access cases of layout-bench/access-check.ps1, whose results differ between one assembly and two: across an
	// inheritance edge between files a run and a .cks accept or reject alike, as one assembly does (D16, B2).
	[TestCase("internal static long M() => 41;", "public static object Get(object @this) => M() + 1;", "42")]
	[TestCase("protected internal static long M() => 41;", "public static object Get(object @this) => M() + 1;", "42")]
	[TestCase("protected internal virtual long M() => 0;", "protected internal override long M() => 41;", "42")]
	[TestCase("protected internal virtual long M() => 0;", "protected override long M() => 41;", "cannot change access modifiers")]
	[TestCase("public virtual long M() => 0;", "public override long M() => 41;", "42")]
	public void AccessAcrossFilesIsOneAssemblys(string baseMember, string derivedMember, string expected)
	{
		var script = Write(("Bk.ahk", "class Bk {\n#CSharp\n  " + baseMember
				+ (baseMember.Contains("static") ? "" : "\n  public static object Call(object @this) => ((Bk)@this).M() + 1;") + "\n#EndCSharp\n}\n"),
			("Main.ahk", Directives + "#Import \"Bk.ahk\" {Bk}\nclass Dk extends Bk {\n#CSharp\n  " + derivedMember + "\n#EndCSharp\n}\n"
				+ "FileAppend(" + (derivedMember.Contains("Get(") ? "Dk().Get()" : "Dk().Call()") + ", \"*\")\n"));
		foreach (var output in new[] { ScriptCompilationOutput.InMemory, ScriptCompilationOutput.Assembly })
		{
			var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = script, CompilationName = "Main", Output = output });
			if (!expected.All(char.IsDigit))
				Assert.That(result.ErrorText, Does.Contain(expected), output.ToString());
			else
				Assert.That(result.Success, Is.True, output + ": " + result.ErrorText);
		}
		if (expected.All(char.IsDigit))
		{
			Assert.That(Run(script), Is.EqualTo(expected));
			Assert.That(RunCompiled(script), Is.EqualTo(expected));
		}
	}

	[Test]
	public void InlineCSharpChains()
	{
		var through = Write(("Base.ahk", "class Base {\n#CSharp\n  protected static long Secret() => 41;\n#EndCSharp\n}\n"),
			("Mid.ahk", "#Import \"Base.ahk\" {Base}\nclass Mid extends Base {\n}\n"),
			("Main.ahk", Directives + "#Import \"Mid.ahk\" {Mid}\nclass D extends Mid {\n#CSharp\n  public static object Get(object @this) => Secret() + 1;\n#EndCSharp\n}\nFileAppend(D().Get(), \"*\")\n"));
		Assert.That(Run(through), Is.EqualTo("42"));
		Assert.That(RunCompiled(through), Is.EqualTo("42"));
		var cycle = Write(("C/Base.ahk", "#Import \"Other.ahk\" {Middle}\nclass Base {\n#CSharp\n  protected static long Secret() => 41;\n#EndCSharp\n}\n"
				+ "class Last extends Middle {\n#CSharp\n  public static object Get(object @this) => Secret() + 1;\n#EndCSharp\n}\n"),
			("C/Other.ahk", "#Import \"Base.ahk\" {Base}\nclass Middle extends Base {\n}\n"),
			("C/Main.ahk", Directives + "#Import \"Base.ahk\" {Last}\nFileAppend(Last().Get(), \"*\")\n"));
		Assert.That(Run(cycle), Is.EqualTo("42"));
		Assert.That(RunCompiled(cycle), Is.EqualTo("42"));
	}

	// An edit of a default in the base reaches the C# that the base's unit compiles with it (D16, B2).
	[Test]
	public void GroupedUnitSeesTheBaseDefault()
	{
		foreach (var value in new[] { 5, 7 })
		{
			var main = Write(($"{value}/dep.ahk", $"class K {{\n\tM(a := {value}) => a\n}}\n"),
				($"{value}/lib.ahk", "#Import \"dep.ahk\" { K }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => M(@this);\n#EndCSharp\n}\nGet() => Mine.V()\n"),
				($"{value}/main.ahk", Directives + "#Import \"lib.ahk\" as L\nFileAppend(\"got=\" L.Get(), \"*\")\n"));
			Assert.That(Run(main), Is.EqualTo("got=" + value));
			Assert.That(RunCompiled(main), Is.EqualTo("got=" + value));
		}
	}

	// A struct whose imported base has a nested class of the struct's name declares its own fields (RESUME, from D).
	[Test]
	public void StructExtendingBaseWithSameNamedNestedClass()
	{
		var main = Write(("B.ahk", "#Requires AutoHotkey v2.1-alpha\nstruct Base {\nstruct Point {\n}\n}\n"),
			("main.ahk", Directives + "#Requires AutoHotkey v2.1-alpha\n#Import \"B.ahk\" { Base }\nstruct Point extends Base {\nX : Int32\n}\np := Point()\nFileAppend(\"size=\" p.Size \" hasX=\" p.HasProp(\"X\"), \"*\")\n"));
		Assert.That(Run(main), Is.EqualTo("size=4 hasX=1"));
		Assert.That(RunCompiled(main), Is.EqualTo("size=4 hasX=1"));
	}

	// D12: C# reads its module's file name, in a run and in a .cks, from a module's block, an #Include and a "File.cs".
	[Test]
	public void CallerFilePathIsTheModuleFileName()
	{
		// Caller information is filled in where C# calls, so the module's own C# calls the method that reads it.
		const string where = "static string Where([System.Runtime.CompilerServices.CallerFilePath] string file = \"\") => file;\n";
		var main = Write(("lib.ahk", "#Include \"part.ahk\"\n#CSharp\n" + where + "public static object Block() => Where();\n#EndCSharp\n#CSharp \"Extra.cs\"\n"),
			("part.ahk", "#CSharp\npublic static object Included() => Where();\n#EndCSharp\n"),
			("Extra.cs", "public static object FromFile() => Where();\n"),
			("main.ahk", Directives + "#Import \"lib.ahk\" as L\nFileAppend(L.Block() \"|\" L.Included() \"|\" L.FromFile(), \"*\")\n"));
		Assert.That(Run(main), Is.EqualTo("lib.ahk|lib.ahk|lib.ahk"));
		Assert.That(RunCompiled(main), Is.EqualTo("lib.ahk|lib.ahk|lib.ahk"));
	}

	// D12 and D17: a C# error or warning gives a line of the generated C#, which it names after the module's file and,
	// for a module other than the file's first, the module, never as a line of the file itself.
	[Test]
	public void InlineDiagnosticsNameTheGeneratedCSharp()
	{
		var broken = Write(("lib.ahk", "#CSharp\npublic static object W() => 1L;\n#EndCSharp\n#Module Second\n#CSharp\npublic static object V() => undefinedThing;\n#EndCSharp\n"),
			("main.ahk", Directives + "#Import \"lib.ahk\" as L\nx := L.W()\n"));
		foreach (var output in new[] { ScriptCompilationOutput.InMemory, ScriptCompilationOutput.Assembly })
		{
			var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = broken, CompilationName = "main", Output = output });
			Assert.That(result.Success, Is.False, output.ToString());
			Assert.That(result.ErrorText, Does.Contain("lib.ahk.inline.Second.cs(").And.Contain("undefinedThing").And.Not.Contain("lib.ahk("), output.ToString());
		}
		var warned = Write(("w/lib.ahk", "#CSharp\npublic static object W() { int unused; return 1L; }\n#EndCSharp\n"),
			("w/main.ahk", Directives + "#Import \"lib.ahk\" as L\nx := L.W()\n"));
		var compiled = Compile(warned);
		Assert.That(compiled.WarningText, Does.Contain("lib.ahk.inline.cs(").And.Contain("unused").And.Not.Contain("lib.ahk("));
	}

	// B2's edge from a class declared in C# to another file's script class is not supported: C# cannot name the base, and
	// the error says so rather than that a name the importer creates collides with the class.
	[TestCase("#Import \"b.ahk\" {Bar}\n#CSharp\npublic class Kid : Bar {\n}\n#EndCSharp\n", "#Import \"a.ahk\" {Kid}\nx := Kid\n", "'Bar'")]
	[TestCase("#Import \"b.ahk\" {Bar}\n#CSharp\npublic class Kid : Bar {\n}\n#EndCSharp\n", "#Import \"a.ahk\" as A\nx := A\n", "'Bar'")]
	[TestCase("#Import \"b.ahk\" as B\n#CSharp\npublic class Kid : B.Bar {\n}\n#EndCSharp\n", "#Import \"a.ahk\" as A\nx := A\n", "'B.Bar'")]
	[TestCase("#Import \"b.ahk\" {Bar}\nclass Holder {\n#CSharp\npublic class Kid : Bar {\n}\n#EndCSharp\n}\n", "#Import \"a.ahk\" as A\nx := A\n", "'Bar'")]
	public void CSharpClassExtendingAnotherFilesClassIsAClearError(string library, string main, string written)
	{
		var script = Write(("b.ahk", "class Bar {\n}\n"), ("a.ahk", library), ("main.ahk", Directives + main));
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = script, CompilationName = "main", Output = ScriptCompilationOutput.InMemory });
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain($"class 'Kid' extends {written}, a class of another module, which C# cannot name").And.Not.Contain("collides"));
	}

	// D18: an assembly's code reaches 16 MB of string literals; a .cks with a literal past that is a compile error that names the limit.
	[Test]
	public void ProgramOverOneAssemblysStringLimitIsAClearError()
	{
		var literal = new string('a', 2_000_000);
		var main = Write(("main.ahk", Directives + "a := [" + string.Join(", ", Enumerable.Range(0, 6).Select(index => $"\"{literal}{index}\"")) + "]\n"));
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main, CompilationName = "big", Output = ScriptCompilationOutput.Assembly });
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain("16 MB").And.Contain("#US heap").And.Contain("main.ahk"));
		Assert.That(result.ErrorText, Does.Not.Contain("CS8103"));
	}

	// D24: a compiled program runs under its exact #App Name, also one an assembly name escapes or one wider than a
	// unit's name, also into which a run-time import binds, and an importer gives it a name of its own.
	[TestCase("Mon Outil é")]
	[TestCase("a")]
	[TestCase("with,comma=equals+plus[brackets]")]
	[TestCase("AVeryLongApplicationNameThatIsWiderThanAnyNameAUnitIsGivenWhenItIsLinkedIntoAProgram")]
	public void ProgramRunsUnderItsNameAndImportsSourceAtRuntime(string name)
	{
		var library = Write(("app/inline.ahk", "#CSharp\npublic static object Native() => \"native\";\n#EndCSharp\n"),
			("app/shared.ahk", "class Shared {\n  Name() => \"shared\"\n}\n"),
			("app/late.ahk", "#Import \"shared.ahk\" { Shared }\nclass Late extends Shared {\n}\nGet() => Late().Name() \"-late\"\n"),
			("app/app.ahk", Directives + $"#App {{ Name: \"{name.Replace("\\", "\\\\")}\" }}\n#Import \"inline.ahk\" {{ Native }}\n#Import \"shared.ahk\" {{ Shared }}\n"
				+ "Who() => Native()\nif A_LineFile = A_ScriptFullPath\n  FileAppend(Who() \"|\" Module.Import(\"late.ahk\").Get(), \"*\")\n"));
		var compiled = Compile(library, ScriptCompilationOutput.Assembly);
		var artifact = Path.ChangeExtension(library, ".cks");
		File.WriteAllBytes(artifact, compiled.AssemblyBytes);
		using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(compiled.AssemblyBytes)))
		{
			var metadata = pe.GetMetadataReader();
			Assert.That(metadata.GetString(metadata.GetAssemblyDefinition().Name), Is.EqualTo(name));
		}
		Assert.That(Launch(artifact), Is.EqualTo("native|shared-late"));
	}

	// D24: a run-time import binds a program of one unit, named after its file, under that name.
	[Test]
	public void RunTimeImportBindsAProgramOfOneUnitUnderItsName()
	{
		var main = Write(("shared.ahk", "class Shared {\n  Name() => \"shared\"\n}\n"),
			("late.ahk", "#Import \"shared.ahk\" { Shared }\nclass Late extends Shared {\n}\nGet() => Late().Name() \"-late\"\n"),
			("a program whose file name is wider than a unit's.ahk", Directives + "#Import \"shared.ahk\" { Shared }\n"
				+ "FileAppend(Shared().Name() \"|\" Module.Import(\"late.ahk\").Get(), \"*\")\n"));
		Assert.That(Run(main), Is.EqualTo("shared|shared-late"));
		Assert.That(RunCompiled(main), Is.EqualTo("shared|shared-late"));
	}

	[Test]
	public void NameNoAssemblyCanHaveIsAnError()
	{
		var main = Write(("main.ahk", Directives + "#App { Name: \"with/slash\" }\nx := 1\n"));
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", Output = ScriptCompilationOutput.Assembly });
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain("#App Name 'with/slash' cannot name a compiled program"));
		// Without #App Name the program takes the file's name, which the error names.
		var unnamed = Write(("lead/ lead.ahk", Directives + "x := 1\n"));
		result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = unnamed, CompilationName = Path.GetFileNameWithoutExtension(unnamed), Output = ScriptCompilationOutput.Assembly });
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain("The script file name ' lead.ahk' cannot name a compiled program").And.Contain("#App Name.")
			.And.Not.Contain("#App Name ' lead'"));
	}

	[Test]
	public void ProgramNamedLikeAnAssemblyItReferencesIsAnError()
	{
		var main = Write(("main.ahk", Directives + "#App { Name: \"Keysharp.Core\" }\nx := 1\n"));
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main, CompilationName = "main", Output = ScriptCompilationOutput.Assembly });
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorText, Does.Contain("is the name of an assembly the program references"));
	}

	[TestCase(false), TestCase(true)]
	public void ProgramNameUsesTheReferencedAssemblyIdentity(bool collision)
	{
		var feed = Path.Combine(root, "feed");
		OwnedPackageFeed.WritePackage(feed, "owned");
		using (var package = System.IO.Compression.ZipFile.Open(Path.Combine(feed, "owned.fixture.1.0.0.nupkg"), System.IO.Compression.ZipArchiveMode.Update))
		{
			var original = package.GetEntry("lib/netstandard2.0/Owned.Fixture.dll");
			using var content = new MemoryStream();
			using (var input = original.Open()) input.CopyTo(content);
			original.Delete();
			using var renamed = package.CreateEntry("lib/netstandard2.0/OtherName.dll").Open();
			content.Position = 0;
			content.CopyTo(renamed);
		}
		var name = collision ? "Owned.Fixture" : "OtherName";
		var main = Write(("main.ahk", Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue
			+ $"#App {{ Name: \"{name}\" }}\nFileAppend(PackageValue(), \"*\")\n"));
		OwnedPackageFeed.Configure(root, feed, Path.Combine(root, "cache"));
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = main, CompilationName = "main", Output = ScriptCompilationOutput.Assembly,
		});
		Assert.That(result.Success, Is.EqualTo(!collision), result.ErrorText);
		if (collision) Assert.That(result.ErrorText, Does.Contain("is the name of an assembly the program references"));
	}

	// D12: the same program compiled in two folders gives the same bytes, and its metadata names no absolute path.
	[Test]
	public void ProgramsFromTwoFoldersAreTheSame()
	{
		var feed = Path.Combine(root, "feed");
		OwnedPackageFeed.WritePackage(feed, "one");
		byte[] Build(string folder)
		{
			var main = Write(($"{folder}/payload.txt", "payload"), ($"{folder}/lib.ahk", "#CSharp\npublic static object Here([System.Runtime.CompilerServices.CallerFilePath] string file = \"\") => file;\n#EndCSharp\n#DllLoad \"*i missing-library.dll\"\n"),
				($"{folder}/main.ahk", Directives + OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue
					+ "#App { Files: [\"payload.txt\"] }\n#DllLoad \"*i %A_ScriptDir%\\other-missing.dll\"\n#Import \"lib.ahk\" as L\nFileInstall(\"payload.txt\", A_Temp \"\\ks-two-folders.txt\", 1)\nx := L.Here()\n"));
			OwnedPackageFeed.Configure(Path.GetDirectoryName(main), feed, Path.Combine(root, "cache"));
			return Compile(main, ScriptCompilationOutput.Assembly).AssemblyBytes;
		}
		var first = Build("one");
		var second = Build(Path.Combine("deeper", "two"));
		Assert.That(second, Is.EqualTo(first));
		var artifact = CompiledArtifactReader.Read(first, "two folders", name => name == Keysharp.Internals.Os.PackageManifest.ResourceName);
		var graph = CompiledUnitFormat.Unpack(artifact.Payload);
		Assert.That(Encoding.UTF8.GetString(artifact.Resources[Keysharp.Internals.Os.PackageManifest.ResourceName]), Does.Not.Contain(root.Replace("\\", "\\\\")),
			"the package manifest names its assets by where they are deployed");
		var texts = graph.Instances.SelectMany(instance => instance.Source.Files.SelectMany(file => new[] { file.Name, file.LineFile })
			.Concat(instance.Source.DllLoads.Select(load => load.Path)).Concat(instance.Source.Warnings.Select(warning => warning.Message)))
			.Append(graph.Application.ScriptPath).Where(text => text != null).ToArray();
		Assert.That(texts, Is.Not.Empty);
		Assert.That(texts.Where(text => Path.IsPathRooted(text) && !text.StartsWith('%')), Is.Empty);
		Assert.That(texts.Where(text => text.Contains(root, StringComparison.OrdinalIgnoreCase)), Is.Empty);
	}

	// Every type and member reference of every loaded unit resolves, a unit's to the instance its slot binds, also where
	// identical copies share one unit and the classes of each are extended (D24 2b).
	[Test]
	public void EveryReferenceResolvesToItsBoundInstance()
	{
		// Each copy has C#, which in a run keeps it out of a merged image.
		const string copy = "#CSharp\npublic static object Native() => 1L;\n#EndCSharp\nclass Counter {\n  Who() => \"counter\"\n}\n";
		var main = Write(("a.ahk", "#Import \"b.ahk\" {BB}\nclass AFromB extends BB {\n}\nNextA() => BB.Name\n"),
			("b.ahk", "#Import \"a.ahk\" {AFromB}\nclass BB {\n  static Name := \"bb\"\n}\nMakeA() => AFromB()\n"),
			("i.ahk", "#CSharp\npublic static object Native() => 1L;\n#EndCSharp\n"),
			("L/Counter.ahk", copy), ("R/Counter.ahk", copy),
			("main.ahk", Directives + "#Import \"a.ahk\" {NextA}\n#Import \"b.ahk\" {MakeA}\n#Import \"i.ahk\" {Native}\n"
				+ "#Import \"L/Counter.ahk\" as L\n#Import \"R/Counter.ahk\" as R\nclass FromL extends L.Counter {\n}\nclass FromR extends R.Counter {\n}\n"
				+ "x := NextA() MakeA().base.__Class Native() FromL().Who() FromR().Who()\n"));
		foreach (var output in new[] { ScriptCompilationOutput.InMemory, ScriptCompilationOutput.Assembly })
		{
			var graph = Compile(main, output).CompiledGraph;
			if (output == ScriptCompilationOutput.InMemory)
				Assert.That(graph.Units.Length, Is.LessThan(graph.Instances.Length), "the copies share their canonical unit");
			else
				Assert.That(graph.Instances, Has.Length.EqualTo(1), "a .cks is one unit");
			System.Reflection.Assembly entry;
			if (output == ScriptCompilationOutput.InMemory)
				entry = CompiledUnitLoader.Load(Compile(main).CompiledGraph, isCompiled: false);
			else
			{
				var file = Path.ChangeExtension(main, ".cks");
				File.WriteAllBytes(file, Compile(main, output).AssemblyBytes);
				entry = CompiledUnitLoader.LoadCompiled(new ProgramLoadContext().LoadFromAssemblyPath(file), isCompiled: false);
			}
			Assert.That(CheckReferences(entry), Is.GreaterThan(10), output.ToString());
		}
	}

	// The same check over a large library, such as a private copy of win32.ahk, named by KEYSHARP_UNIT_LIBRARY_SCRIPT:
	// a script that imports it, which is loaded from source and from a .cks beside it and never run.
	[Test, Explicit("Needs a library copy named by KEYSHARP_UNIT_LIBRARY_SCRIPT.")]
	public void EveryReferenceResolvesInALibrary()
	{
		var main = Environment.GetEnvironmentVariable("KEYSHARP_UNIT_LIBRARY_SCRIPT");
		if (string.IsNullOrEmpty(main) || !File.Exists(main))
			Assert.Ignore("KEYSHARP_UNIT_LIBRARY_SCRIPT names no script.");
		var source = CompiledUnitLoader.Load(Compile(main).CompiledGraph, isCompiled: false);
		TestContext.Out.WriteLine($"source: {CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(source)).LoadedInstances.Length} instances, {CheckReferences(source)} references");
		var file = Path.ChangeExtension(main, ".cks");
		File.WriteAllBytes(file, Compile(main, ScriptCompilationOutput.Assembly).AssemblyBytes);
		var compiled = CompiledUnitLoader.LoadCompiled(new ProgramLoadContext().LoadFromAssemblyPath(file), isCompiled: false);
		TestContext.Out.WriteLine($".cks: {CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(compiled)).LoadedInstances.Length} instances, {CheckReferences(compiled)} references");
	}

	/// <summary>Resolves every type and member reference of each instance of the program <paramref name="entry"/> was
	/// loaded as, checks that a type a unit references in another unit is in the instance its slot binds, and reads every
	/// attribute's arguments, which resolves type names serialized in them. Runs no script code. Returns the references
	/// checked.</summary>
	internal static int CheckReferences(System.Reflection.Assembly entry)
	{
		var units = CompiledUnitLoader.ForProgram(CompiledUnitLoader.EntryProgram(entry));
		var count = 0;
		foreach (var instance in units.LoadedInstances)
		{
			unsafe
			{
				Assert.That(instance.Assembly.TryGetRawMetadata(out var blob, out var length), Is.True);
				var reader = new MetadataReader(blob, length);
				var module = instance.Assembly.ManifestModule;
				foreach (var handle in reader.TypeReferences)
				{
					var type = module.ResolveType(MetadataTokens.GetToken(handle));
					count++;
					EntityHandle scope = handle;
					while (scope.Kind == HandleKind.TypeReference) scope = reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
					if (scope.Kind != HandleKind.AssemblyReference) continue;
					var name = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
					var bound = System.Array.FindIndex(instance.Bindings, binding => units.LoadedInstances[binding].Identity.AssemblyName == name);
					if (bound >= 0)
						Assert.That(type.Assembly, Is.SameAs(units.LoadedInstances[instance.Bindings[bound]].Assembly), $"{type} of {instance.Identity.AssemblyName}");
				}
				foreach (var handle in reader.MemberReferences)
				{
					// A member of a generic instance resolves only in its instantiation.
					if (reader.GetMemberReference(handle).Parent.Kind == HandleKind.TypeSpecification) continue;
					_ = module.ResolveMember(MetadataTokens.GetToken(handle));
					count++;
				}
			}
			foreach (var type in instance.Assembly.GetTypes())
				foreach (var attribute in type.GetCustomAttributesData())
					_ = attribute.ConstructorArguments.Concat(attribute.NamedArguments.Select(argument => argument.TypedValue)).Select(argument => argument.Value).ToArray();
		}
		return count;
	}

	private string Write(params (string File, string Text)[] files)
	{
		foreach (var (file, text) in files)
		{
			var full = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(full));
			File.WriteAllText(full, text);
		}
		return Path.Combine(root, files[^1].File.Replace('/', Path.DirectorySeparatorChar));
	}

	private static IScriptCompilationResult Compile(string script, ScriptCompilationOutput output = ScriptCompilationOutput.InMemory)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = script,
			CompilationName = Path.GetFileNameWithoutExtension(script),
			Output = output,
			OutputDirectory = Path.GetDirectoryName(script),
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result;
	}

	// A run from source, as the launcher runs one.
	private string Run(string script)
	{
		var request = new ScriptCompileRequest { ScriptPath = script, CompilationName = Path.GetFileNameWithoutExtension(script), Output = ScriptCompilationOutput.InMemory };
		var result = new CompilerComponent().Compile(request);
		Assert.That(result.Success, Is.True, result.ErrorText);
		var previous = (ScriptExecutionState.SourcePath, ScriptExecutionState.CompileRequest);
		try
		{
			ScriptExecutionState.SourcePath = script;
			ScriptExecutionState.CompileRequest = request;
			return RunAssembly(CompiledUnitLoader.Load(result.CompiledGraph, isCompiled: false));
		}
		finally { (ScriptExecutionState.SourcePath, ScriptExecutionState.CompileRequest) = previous; }
	}

	// The script compiled to a .cks beside it and run from that file, as the launcher runs one. The .cks is one unit, the
	// assembly carrying the graph, whatever inline C# its files hold (D18).
	private string RunCompiled(string script)
	{
		var artifact = Path.ChangeExtension(script, ".cks");
		var bytes = Compile(script, ScriptCompilationOutput.Assembly).AssemblyBytes;
		var graph = CompiledUnitFormat.Unpack(CompiledArtifactReader.Read(bytes, script).Payload);
		Assert.That(graph.Units.Select(unit => unit.IsCarrier), Is.EqualTo(new[] { true }), script);
		Assert.That(graph.Instances, Has.Length.EqualTo(1), script);
		File.WriteAllBytes(artifact, bytes);
		// A program loaded from its file stays mapped, so the file stays until the folder goes.
		return Launch(artifact);
	}

	private string Launch(string artifact)
	{
		var previous = ScriptExecutionState.SourcePath;
		try
		{
			ScriptExecutionState.SourcePath = artifact;
			return RunAssembly(CompiledUnitLoader.LoadCompiled(new ProgramLoadContext().LoadFromAssemblyPath(artifact), isCompiled: false));
		}
		finally { ScriptExecutionState.SourcePath = previous; }
	}

}
