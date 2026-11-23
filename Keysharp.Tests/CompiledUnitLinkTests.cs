using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;

namespace Keysharp.Tests;

/// <summary>
/// Units as the planner groups them, linked under names of their own at load into one context per program: a run's
/// units are its files, a .cks is its program's own unit with the others inside it, and both give one output.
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

		// Two versions of one program, imported side by side, each with its code and state.
		Write(("v1/lib.ahk", "Version() => 1\n" + counter), ("v2/lib.ahk", "Version() => 2\n" + counter));
		foreach (var version in new[] { "v1", "v2" })
			File.WriteAllBytes(Path.Combine(root, version, "lib.cks"), Compile(Path.Combine(root, version, "lib.ahk"), ScriptCompilationOutput.Assembly).AssemblyBytes);
		foreach (var version in new[] { "v1", "v2" })
			File.Delete(Path.Combine(root, version, "lib.ahk"));
		var both = Write(("both.ahk", Directives + "#Import \"v1/lib.cks\" as One\n#Import \"v2/lib.cks\" as Two\n"
			+ "FileAppend(One.Version() Two.Version() One.Next() One.Next() Two.Next(), \"*\")\n"));
		Assert.That(Run(both), Is.EqualTo("12121"));
		Assert.That(RunCompiled(both), Is.EqualTo("12121"));
	}

	// The inline C# shapes of S0/limits-inline.txt, which inheritance through C# keeps in one unit (D16, B2).
	[TestCase("Base.ahk", "class Base {\n#CSharp\n  protected static long Secret() => 41;\n#EndCSharp\n}\n",
		"#Import \"Base.ahk\" {Base}\nclass D extends Base {\n#CSharp\n  public static object Get(object @this) => Secret() + 1;\n#EndCSharp\n}\nFileAppend(D().Get(), \"*\")\n")]
	[TestCase("Base.ahk", "class Base {\n#CSharp\n  protected const long K = 40;\n  protected sealed class Box { public long V = 2; }\n  protected static Box Make() => new Box();\n#EndCSharp\n}\n",
		"#Import \"Base.ahk\" {Base}\nclass D extends Base {\n#CSharp\n  public static object Get(object @this) => K + Make().V;\n#EndCSharp\n}\nFileAppend(D().Get(), \"*\")\n")]
	[TestCase("Base.ahk", "#CSharp\npublic class CsBase : Keysharp.Builtins.KeysharpObject {\n  protected readonly int given;\n  public CsBase(int x = 3) { given = x; }\n  public static object Get(object @this) => 42L;\n}\n#EndCSharp\n",
		"#Import \"Base.ahk\" {CsBase}\nclass D extends CsBase {\n}\nFileAppend(D().Get(), \"*\")\n")]
	[TestCase("Base.ahk", "#CSharp\npublic static object Answer() => 42L;\n#EndCSharp\n",
		"#Import \"Base.ahk\" {Answer}\nFileAppend(Answer(), \"*\")\n")]
	public void InlineCSharpShapes(string file, string library, string main)
	{
		var script = Write((file, library), ("Main.ahk", Directives + main));
		Assert.That(Run(script), Is.EqualTo("42"));
		Assert.That(RunCompiled(script), Is.EqualTo("42"));
	}

	// D18: the Module category's scripts give one output from source, where each file is its unit, and from a .cks, whose
	// program unit holds them. A copy of Code keeps the .cks out of the fixtures, where imports would find it.
	[TestCase("module-basic"), TestCase("module-body-thread"), TestCase("module-compatibility-mode"), TestCase("module-dynamic-names"),
		TestCase("module-export"), TestCase("module-extends"), TestCase("module-import-file"), TestCase("module-import"),
		TestCase("module-object-members"), TestCase("module-order"), TestCase("module-scoped-import"), TestCase("module-startup-state"),
		TestCase("module-wildcard-own-vars")]
	public void ModuleScriptGivesOneOutputFromSourceAndCompiled(string name)
	{
		CopyCode();
		var script = Path.Combine(root, name + ".ahk");
		var source = Run(script);
		Assert.That(HasPassed(source), Is.True, source);
		Assert.That(RunCompiled(script), Is.EqualTo(source));
	}

	// D18: a run-time import that binds the running program's __Main gives one output in each Module script that has
	// none of its own, run from source and from a .cks. The copy calls it first, so a script that exits early calls it too.
	[TestCase("module-basic"), TestCase("module-body-thread"), TestCase("module-compatibility-mode"), TestCase("module-dynamic-names"),
		TestCase("module-export"), TestCase("module-extends"), TestCase("module-import-file"), TestCase("module-object-members"),
		TestCase("module-order"), TestCase("module-scoped-import"), TestCase("module-wildcard-own-vars")]
	public void ModuleImportIntoModuleScriptGivesOneOutput(string name)
	{
		CopyCode();
		var script = Path.Combine(root, name + ".ahk");
		Assert.That(File.ReadAllText(script), Does.Not.Contain("Module.Import"));
		File.WriteAllText(script, "FileAppend(Module.Import(\"late-import.ahk\").Probe() \"|\", \"*\")\n" + File.ReadAllText(script));
		Write(("late-import.ahk", "#Import __Main as Main\nProbe() => \"late:\" Type(Main)\n"));
		var source = Run(script);
		Assert.That(source, Does.StartWith("late:Module|"));
		Assert.That(HasPassed(source["late:Module|".Length..]), Is.True, source);
		Assert.That(RunCompiled(script), Is.EqualTo(source));
	}

	private void CopyCode()
	{
		var code = Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code");
		foreach (var file in Directory.EnumerateFiles(code, "*", SearchOption.AllDirectories))
		{
			var copy = Path.Combine(root, Path.GetRelativePath(code, file));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(copy));
			File.Copy(file, copy);
		}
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
	public void ProgramRunsUnderItsNameAndImportsUnderAToken(string name)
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
		File.Delete(library);
		var host = Write(("host.ahk", Directives + "#Import \"app/app.cks\" { Who }\nFileAppend(Who(), \"*\")\n"));
		Assert.That(Run(host), Is.EqualTo("native"));
		Assert.That(RunCompiled(host), Is.EqualTo("native"));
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
		using var stream = new MemoryStream(first, writable: false);
		var artifact = CompiledArtifactReader.Read(stream, "two folders", first.Length, first.Length, name => name == Keysharp.Internals.Os.PackageManifest.ResourceName);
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
		// Each copy has C# so that it is a unit of its own in a .cks too.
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
			Assert.That(graph.Units.Length, Is.LessThan(graph.Instances.Length), output + ": the copies share their canonical unit");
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
			return Execute(CompiledUnitLoader.Load(result.CompiledGraph, isCompiled: false));
		}
		finally { (ScriptExecutionState.SourcePath, ScriptExecutionState.CompileRequest) = previous; }
	}

	// The script compiled to a .cks beside it and run from that file, as the launcher runs one.
	private string RunCompiled(string script)
	{
		var artifact = Path.ChangeExtension(script, ".cks");
		File.WriteAllBytes(artifact, Compile(script, ScriptCompilationOutput.Assembly).AssemblyBytes);
		// A program loaded from its file stays mapped, so the file stays until the folder goes.
		return Launch(artifact);
	}

	private string Launch(string artifact)
	{
		var previous = ScriptExecutionState.SourcePath;
		try
		{
			ScriptExecutionState.SourcePath = artifact;
			return Execute(CompiledUnitLoader.LoadCompiled(new ProgramLoadContext().LoadFromAssemblyPath(artifact), isCompiled: false));
		}
		finally { ScriptExecutionState.SourcePath = previous; }
	}

	private string Execute(System.Reflection.Assembly entry)
	{
		using var output = new StringWriter();
		var previous = Console.Out;
		try
		{
			Console.SetOut(output);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				var status = StaTask.RunSync(() => CompiledUnitLoader.Execute(entry, System.Array.Empty<string>()));
#else
				var status = CompiledUnitLoader.Execute(entry, System.Array.Empty<string>());
#endif
				Assert.That(status, Is.EqualTo(0), output.ToString());
			});
			return output.ToString();
		}
		finally { Console.SetOut(previous); }
	}
}
