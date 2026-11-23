using System.Globalization;
using System.Text;
using Keysharp.Compilation.Syntax;
using Keysharp.Components.Scripting;
using Microsoft.CodeAnalysis;
using Assert = NUnit.Framework.Assert;

namespace Keysharp.Tests;

// Lowering a unit is a function of its modules' token streams and its surface. These compile programs and compare those
// bytes and the lowered trees, and run only the one script that checks positions.
public class LoweringSurfaceTests : TestRunner
{
	private const string Header = "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n";

	private static string NewRoot() => Path.Combine(Path.GetTempPath(), "ks-lowering-surface-" + Guid.NewGuid().ToString("N"));

	private static void Delete(string root)
	{
		try { Directory.Delete(root, true); }
		catch { }
	}

	private sealed record Built(string File, string Tokens, string Surface, string Code, LoweringInput Input);

	private static Dictionary<string, Built> Build(string root, (string Name, string Text)[] files,
		ScriptCompilationOutput output = ScriptCompilationOutput.InMemory, string[] defines = null, Encoding encoding = null,
		IReadOnlyList<MetadataReference> references = null)
	{
		foreach (var (name, text) in files)
		{
			var file = Path.Combine(root, name);
			_ = Directory.CreateDirectory(Path.GetDirectoryName(file));
			File.WriteAllText(file, text, encoding ?? new UTF8Encoding(false));
		}

		var main = Path.Combine(root, files[0].Name);
		var source = File.ReadAllText(main);
		var directory = Path.GetDirectoryName(main);
		var (program, errors) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source, directory, main, defines, main);
		Assert.That(errors, Is.Empty);
		var lowerer = new Lowerer { InlineReferenceProvider = references == null ? null : _ => references };
		var classes = lowerer.Build(program, "surface", main, includeDir: directory, source: source, output: output, defines: defines,
			outputDirectory: output == ScriptCompilationOutput.InMemory ? null : Path.Combine(root, "out"));
		Assert.That(lowerer.Diagnostics, Is.Empty);
		Assert.That(classes, Is.Not.Null);
		return lowerer.LoweringInputs.ToDictionary(input => Path.GetFileName(input.File), input => new Built(input.File,
			string.Join("|", input.Streams.Select(UnitLowering.TokenHash)),
			Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input.Surface)),
			Code(input.Code), input), StringComparer.OrdinalIgnoreCase);
	}

	private static Dictionary<string, Built> BuildNew(params (string Name, string Text)[] files)
	{
		var root = NewRoot();
		try { return Build(root, files); }
		finally { Delete(root); }
	}

	// Everything a lowered unit holds: code, addressed sites and aliases, effects and what is linked.
	private static string Code(LoweredUnit unit)
	{
		var text = new StringBuilder();
		foreach (var module in unit.Modules)
		{
			_ = text.AppendLine(module.Class?.NormalizeWhitespace("\t", "\n").ToFullString())
				.AppendLine(module.Inline?.Unit.ToFullString())
				.AppendLine(string.Join(',', module.Inline?.Symbols ?? []))
				.AppendLine(string.Join(';', module.Warnings))
				.AppendLine(string.Join(';', module.DirectiveWarnings))
				.AppendLine(string.Join(';', module.DllLoads))
				.AppendLine(string.Join(';', module.Operators.Select(entry => entry.Class + entry.Declaration.ToFullString())))
				.AppendLine(string.Join(',', module.Components) + "|" + string.Join(',', module.Providers) + "|" + string.Join(',', module.Experimental.Select(type => type.FullName)))
				.AppendLine($"{module.HasStartup}{module.IsPersistent}{module.SetsErrorStdOut}");
		}

		foreach (var (top, scope) in unit.Scopes.OrderBy(entry => entry.Key))
			_ = text.AppendLine($"{top}: {string.Join(',', scope.Sites)} | {string.Join(',', scope.Aliases)}");

		return text.ToString();
	}

	private const string Library = "#Import \"dep.ahk\" { Dep, Shared }\n#Include lib.inc.ahk\n"
		+ "Value(Amount) {\n\tlocal at := A_LineNumber\n\treturn Dep(Amount) + Shared + at\n}\n"
		+ "class Holder {\n\tM() => Included()\n}\n#DllLoad \"*i not-there\"\n";
	private const string Included = "Included() => A_LineFile\n";
	private const string Dependency = "Dep(X, Y := 1) {\n\treturn X + Y\n}\nShared := 5\n";

	// Equal bytes give equal code, and what is not in the bytes can be anything.
	[Test, Category("Module"), Category("Internal")]
	public void EqualInputsGiveEqualCode()
	{
		var root = NewRoot();
		try
		{
			var main = Header + "#Import \"lib.ahk\" as Lib\nx := Lib.Value(1)\n";
			(string, string)[] Files(string script, string body, string entry = "main.ahk", string folder = "") =>
			[
				(folder + entry, script), (folder + "lib.ahk", Library), (folder + "lib.inc.ahk", Included), (folder + "dep.ahk", body),
				(folder + "other.ahk", "Other() => 1\n"),
			];

			var first = Build(Path.Combine(root, "first"), Files(main, Dependency));
			var variants = new Dictionary<string, Dictionary<string, Built>>
			{
				["another main"] = Build(Path.Combine(root, "main"),
					Files(Header + "#Import \"lib.ahk\" as L\nclass Mine {\n}\ny := [L.Value(2), 3]\n", Dependency, "second.ahk")),
				["directory"] = Build(Path.Combine(root, "moved"), Files(main, Dependency, folder: "deeper/still/")),
				["an importer of its imports"] = Build(Path.Combine(root, "importer"),
					Files(Header + "#Import \"lib.ahk\" { Value, Shared, Dep }\nx := Value(1)\n", Dependency)),
				["load order"] = Build(Path.Combine(root, "order"),
					Files(Header + "#Import \"other.ahk\" as O\n#Import \"dep.ahk\" as D\n#Import \"lib.ahk\" as Lib\nx := Lib.Value(1)\n", Dependency)),
				["output kind"] = Build(Path.Combine(root, "output"), Files(main, Dependency), ScriptCompilationOutput.Assembly),
				["define"] = Build(Path.Combine(root, "define"), Files(main, Dependency), defines: ["UNRELATED"]),
				["dependency body"] = Build(Path.Combine(root, "body"), Files(main, Dependency.Replace("return X + Y", "return X * Y - 4").Replace("Y := 1", "Y := 9"))),
				["dependency lines"] = Build(Path.Combine(root, "lines"), Files(main, "; moved\n\n\n" + Dependency.Replace("Shared", "; more\n\nShared"))),
			};

			foreach (var (name, built) in variants)
			{
				Assert.That(built["lib.ahk"].Tokens, Is.EqualTo(first["lib.ahk"].Tokens), name + " changed the token hash");
				Assert.That(built["lib.ahk"].Surface, Is.EqualTo(first["lib.ahk"].Surface), name + " changed the surface");
				Assert.That(built["lib.ahk"].Code, Is.EqualTo(first["lib.ahk"].Code), name + " changed the code");
			}

			foreach (var built in first.Values)
				Assert.That(Code(UnitLowering.Lower(built.Input.Streams, built.Input.Surface)), Is.EqualTo(built.Code),
					"lowering the same bytes again gave other code for " + built.File);
		}
		finally { Delete(root); }
	}

	private static IEnumerable<TestCaseData> SurfaceFacts()
	{
		const string use = "#Import \"dep.ahk\" { * }\n";
		yield return new TestCaseData(use + "G() => Wanted\n", "Wanted := 1\n", "Other := 1\n").SetArgDisplayNames("binding");
		yield return new TestCaseData(use + "G() => F(A: 1)\n", "F(A, B := 0) => 1\n", "F(C, B := 0) => 1\n").SetArgDisplayNames("parameter name");
		yield return new TestCaseData(use + "G() => F(1)\n", "F(A, B := 0) => 1\n", "F(A, B := 0, C := 0) => 1\n").SetArgDisplayNames("parameter count");
		yield return new TestCaseData(use + "G() => F(1)\n", "F(A) => 1\n", "F(A*) => 1\n").SetArgDisplayNames("variadic");
		yield return new TestCaseData(use + "G() => F\n", "F() => 1\n", "F := 1\n").SetArgDisplayNames("constant");
		yield return new TestCaseData(use + "G() => K\n", "class K {\n}\n", "struct K {\n}\n").SetArgDisplayNames("struct");
		yield return new TestCaseData(use + "G() => K(1)\n", "class K {\n__New(A) {\n}\n}\n", "class K {\n__New(B) {\n}\n}\n").SetArgDisplayNames("constructor");
		yield return new TestCaseData(use + "G() => K\n", "class K {\n}\n", "class K extends Map {\n}\n").SetArgDisplayNames("built-in root");
		yield return new TestCaseData(use + "G() => K\n", "class K {\n}\n", "class P {\n+(other) => 1\n}\nclass K extends P {\n}\n").SetArgDisplayNames("inherited operator");
		yield return new TestCaseData(use + "class Mine extends K.Inner {\n}\n", "class K {\nclass Inner {\n}\n}\n", "class K {\nclass Inner extends Map {\n}\n}\n").SetArgDisplayNames("nested class");
		yield return new TestCaseData(use + "n := \"x\"\nG() => %n%\n", "Shown := 1\n", "Shown := 1\nUnmentioned := 2\n").SetArgDisplayNames("dereference with a wildcard");
		yield return new TestCaseData(use + "#CSharp\npublic static object Here() => 1L;\n#EndCSharp\n", "Shown := 1\n", "Shown := 1\nUnmentioned := 2\n").SetArgDisplayNames("inline C# bridges");
		yield return new TestCaseData(use + "G() => F(1)\n", "#CSharp\npublic static object F(object a) => a;\n#EndCSharp\n",
			"#CSharp\npublic static object F(object b) => b;\n#EndCSharp\n").SetArgDisplayNames("inline C# parameter");
		yield return new TestCaseData(use + "class Mine extends K {\n}\n", "class K {\n#CSharp\nprotected static long One() => 1;\n#EndCSharp\n}\n",
			"class K {\n#CSharp\nprotected static long Two() => 1;\n#EndCSharp\n}\n").SetArgDisplayNames("inherited inline C#");
		yield return new TestCaseData("#Import \"dep.ahk\" { K }\nclass Mine extends K {\n}\n", "#CSharp\npublic class K : Keysharp.Builtins.Array { }\n#EndCSharp\n",
			"#CSharp\npublic class K : Keysharp.Builtins.Map { }\n#EndCSharp\n").SetArgDisplayNames("inline C# class's root");
		yield return new TestCaseData(use + "class Mine extends K {\n#CSharp\npublic static object staticV(object @this) => (long)C;\n#EndCSharp\n}\n",
			"class K {\n#CSharp\nprivate const int S = 5;\nprotected const int C = S;\n#EndCSharp\n}\n",
			"class K {\n#CSharp\nprivate const int S = 7;\nprotected const int C = S;\n#EndCSharp\n}\n").SetArgDisplayNames("inherited constant's value");
		yield return new TestCaseData(use + "class Mine extends K {\n#CSharp\npublic object V() => Marker(this);\n#EndCSharp\n}\n",
			"class K {\nMarker() => 1\n}\n", "class K {\nOther() => 1\n}\n").SetArgDisplayNames("inherited script method");
	}

	[TestCaseSource(nameof(SurfaceFacts)), Category("Module"), Category("Internal")]
	public void EachFactChangesTheSurface(string importer, string before, string after)
	{
		var main = ("main.ahk", Header + "#Import \"lib.ahk\" as L\n");
		var first = BuildNew(main, ("lib.ahk", importer), ("dep.ahk", before))["lib.ahk"];
		var second = BuildNew(main, ("lib.ahk", importer), ("dep.ahk", after))["lib.ahk"];
		Assert.That(second.Tokens, Is.EqualTo(first.Tokens));
		Assert.That(second.Surface, Is.Not.EqualTo(first.Surface));
	}

	// What an importer cannot observe is not in its surface (R5 in D16).
	[TestCase("F(A, B := 1) {\n\treturn A\n}\n", "F(A, B := 2) {\n\treturn A + B\n}\n")]
	[TestCase("F(A, B := 1) => A\n", "F(A, B := 1) => A\nUnmentioned := 1\n")]
	[Category("Module"), Category("Internal")]
	public void WhatIsNotObservedKeepsTheSurface(string before, string after)
	{
		var main = ("main.ahk", Header + "#Import \"lib.ahk\" as L\n");
		const string importer = "#Import \"dep.ahk\" { * }\nG() => F(1)\n";
		var first = BuildNew(main, ("lib.ahk", importer), ("dep.ahk", before))["lib.ahk"];
		var second = BuildNew(main, ("lib.ahk", importer), ("dep.ahk", after))["lib.ahk"];
		Assert.That(second.Surface, Is.EqualTo(first.Surface));
		Assert.That(second.Code, Is.EqualTo(first.Code));
	}

	[Test, Category("Module"), Category("Internal")]
	public void ImporterCreatedNameChangesTheOwnersSurface()
	{
		var lib = ("lib.ahk", "Known := 1\n");
		var first = BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" { Known }\n"), lib)["lib.ahk"];
		var second = BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" { Known, Created }\n"), lib)["lib.ahk"];
		Assert.That(second.Tokens, Is.EqualTo(first.Tokens));
		Assert.That(second.Surface, Is.Not.EqualTo(first.Surface));
	}

	[Test, Category("Module"), Category("Internal")]
	public void CustomAhkReachesOnlyWhoCanSeeIt()
	{
		var files = new[] { ("lib.ahk", "G() => Supplied()\n"), ("aside.ahk", "H() => 1\n") };
		var imports = Header + "#Import \"lib.ahk\" as L\n#Import \"aside.ahk\" as A\n";
		var first = BuildNew([("main.ahk", imports), .. files]);
		var second = BuildNew([("main.ahk", imports + "#Module AHK\nSupplied() => 1\n"), .. files]);
		Assert.That(second["lib.ahk"].Surface, Is.Not.EqualTo(first["lib.ahk"].Surface));
		Assert.That(second["aside.ahk"].Surface, Is.EqualTo(first["aside.ahk"].Surface));
	}

	// D16: the written spelling is in a surface only where the importer's code holds it.
	[TestCase("G() => Value() + Count\nH() => &Count\n", false)]
	[TestCase("G() => Value(amount: 1)\n", false)]
	[TestCase("class Mine extends Thing {\n}\nG() => Value()\n", false)]
	[TestCase("n := \"x\"\nG() => %n%\n", true)]
	[TestCase("#CSharp\npublic static object Here() => 1L;\n#EndCSharp\n", true)]
	[Category("Module"), Category("Internal")]
	public void CaseOfANameReachesOnlyImportersThatSpellIt(string body, bool changes)
	{
		var main = ("main.ahk", Header + "#Import \"lib.ahk\" as L\n");
		var lib = ("lib.ahk", "#Import \"dep.ahk\" { * }\n" + body);
		var first = BuildNew(main, lib, ("dep.ahk", "Value(Amount := 0) => 1\nCount := 1\nclass Thing {\n}\n"))["lib.ahk"];
		var second = BuildNew(main, lib, ("dep.ahk", "VALUE(AMOUNT := 0) => 1\ncounT := 1\nclass tHING {\n}\n"))["lib.ahk"];

		if (changes)
			Assert.That(second.Surface, Is.Not.EqualTo(first.Surface));
		else
		{
			Assert.That(second.Surface, Is.EqualTo(first.Surface));
			Assert.That(second.Code, Is.EqualTo(first.Code));
		}
	}

	private const string Formatted = "F(a, b) {\n\tif a > b\n\t\treturn a\n\treturn [b,\n\t\ta]\n}\nclass K {\n\tM() => F(1, 2)\n}\n"
		+ "text := \"\n(\none\ntwo\n)\"\n#CSharp\npublic static object One() => 1L;\n\npublic static object Two() => 2L;\n#EndCSharp\nF -1, 2\n";

	private static IEnumerable<TestCaseData> Formattings()
	{
		yield return new TestCaseData(Formatted.Replace("F(a, b) {", "; a comment\n/*\nanother\n*/\nF(a, b) { ; a third"), null).SetArgDisplayNames("comments");
		yield return new TestCaseData("\n\n" + Formatted.Replace("return a\n", "return a\n\n\n").Replace("}\nclass", "}\n\nclass"), null).SetArgDisplayNames("blank lines");
		yield return new TestCaseData(Formatted.Replace("\t", "      "), null).SetArgDisplayNames("indentation");
		yield return new TestCaseData(Formatted.Replace("F -1, 2\n", "   F -1, 2"), null).SetArgDisplayNames("the first and last line");
		yield return new TestCaseData(Formatted.Replace("\n", "\r\n"), null).SetArgDisplayNames("line endings");
		yield return new TestCaseData(Formatted, "utf-8").SetArgDisplayNames("byte order mark");
		yield return new TestCaseData(Formatted, "utf-16").SetArgDisplayNames("encoding");
	}

	[TestCaseSource(nameof(Formattings)), Category("Module"), Category("Internal")]
	public void FormattingKeepsTheTokenHash(string text, string encoding)
	{
		var root = NewRoot();
		try
		{
			var main = ("main.ahk", Header + "#Import \"lib.ahk\" as L\n");
			var first = Build(Path.Combine(root, "first"), [main, ("lib.ahk", Formatted)])["lib.ahk"];
			var second = Build(Path.Combine(root, "second"), [main, ("lib.ahk", text)],
				encoding: encoding == null ? null : Encoding.GetEncoding(encoding))["lib.ahk"];
			Assert.That(second.Tokens, Is.EqualTo(first.Tokens));
			Assert.That(second.Surface, Is.EqualTo(first.Surface));
			Assert.That(second.Code, Is.EqualTo(first.Code));
		}
		finally { Delete(root); }
	}

	// D16 drops no insignificant whitespace: a space between tokens is another key.
	[Test, Category("Module"), Category("Internal")]
	public void ASpaceBetweenTokensChangesTheTokenHash()
	{
		var main = ("main.ahk", Header + "#Import \"lib.ahk\" as L\n");
		var first = BuildNew(main, ("lib.ahk", "x := F(1,2)\nF(a, b) => a\n"))["lib.ahk"];
		var second = BuildNew(main, ("lib.ahk", "x := F(1, 2)\nF(a, b) => a\n"))["lib.ahk"];
		Assert.That(second.Tokens, Is.Not.EqualTo(first.Tokens));
	}

	// A statement's parse depends on what follows it on its line, which the token stream holds. A parse of the stream that
	// differed from that of the file would throw.
	[TestCase("F(a?) => 1\nn := 4\nF ++n\n")]
	[TestCase("F(a?) => 1\nn := 4\nF --n\nx := n\n")]
	[TestCase("F(a?) => 1\nn := 4\nF ++ n\n")]
	[TestCase("G() {\n} x := 1\n")]
	[TestCase("class K {\n} x := 1\n")]
	[TestCase("loop 1 {\n} x := 2\n")]
	[TestCase("x := 1\ny := (x?)\nz := y*2\n")]
	[Category("Parser"), Category("Internal")]
	public void TokenStreamParsesAsItsFile(string source)
	{
		var main = BuildNew(("main.ahk", Header + source))["main.ahk"];
		Assert.That(Code(UnitLowering.Lower(main.Input.Streams, main.Input.Surface)), Is.EqualTo(main.Code));
	}

	// The program's culture reaches neither the keys nor the code.
	[Test, Category("Parser"), Category("Internal")]
	public void CultureReachesNoCompile()
	{
		var root = NewRoot();
		var culture = CultureInfo.CurrentCulture;
		try
		{
			(string, string)[] files =
			[
				("main.ahk", Header + "#MaxThreadsPerHotkey 2\n#MaxThreads 12\nF24::SHIFTALTTAB\n#Import \"lib.ahk\" { IIndex }\nx := IIndex\n"),
				("lib.ahk", "IIndex := 0x1F\nF(a := -2, b := -1.5) => a + b + (3 - 7) + 1.25\nstruct S {\n#StructPack 2\na : Int32\n}\n"),
			];
			CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
			var invariant = Build(Path.Combine(root, "invariant"), files);

			// Casing in Turkish, and other signs and separators in Swedish and Persian.
			foreach (var tag in new[] { "tr-TR", "sv-SE", "fa-IR" })
			{
				CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(tag);
				Assert.That(Keysharp.Internals.Input.Keyboard.HotkeyDefinition.ConvertAltTab("SHIFTALTTAB", false), Is.Not.Zero, tag);
				var localized = Build(Path.Combine(root, tag), files);

				foreach (var (name, built) in invariant)
				{
					Assert.That(localized[name].Tokens, Is.EqualTo(built.Tokens), tag + name);
					Assert.That(localized[name].Surface, Is.EqualTo(built.Surface), tag + name);
					Assert.That(localized[name].Code, Is.EqualTo(built.Code), tag + name);
				}
			}
		}
		finally
		{
			CultureInfo.CurrentCulture = culture;
			Delete(root);
		}
	}

	// Code holds no position, so what reports positions follows the fresh parse.
	[Test, Category("Module"), Category("Internal")]
	public void PositionsFollowMovedLines()
	{
		var root = NewRoot();
		try
		{
			const string library = "Line() => A_LineNumber\nName() => A_LineFile\nFail() {\n\tthrow Error(\"failed\")\n}\n";
			var main = Header + "#Import \"lib.ahk\" as Lib\n"
				+ "try\n\tLib.Fail()\ncatch Error as e\n\tFileAppend(Lib.Line() \"|\" Lib.Name() \"|\" e.Line \"|\" e.File \"|\" e.Stack, \"*\")\n";
			var file = Path.Combine(root, "lib.ahk");

			string[] Run(string text)
			{
				_ = Directory.CreateDirectory(root);
				File.WriteAllText(file, text);
				File.WriteAllText(Path.Combine(root, "main.ahk"), main);
				return RunScript(Path.Combine(root, "main.ahk"), "surface_positions", true, false).Trim().Split('|', 5);
			}

			var before = Run(library);
			var after = Run("; a comment\n\n" + library.Replace("Fail()", "; another\nFail()"));
			Assert.That(before[0], Is.EqualTo("1"), string.Join('|', before));
			Assert.That(before[1], Is.EqualTo(file));
			Assert.That(before[2], Is.EqualTo("4"));
			Assert.That(before[3], Is.EqualTo(file));
			Assert.That(before[4], Does.Contain("(4)"));
			Assert.That(after[0], Is.EqualTo("3"), string.Join('|', after));
			Assert.That(after[1], Is.EqualTo(file));
			Assert.That(after[2], Is.EqualTo("7"));
			Assert.That(after[3], Is.EqualTo(file));
			Assert.That(after[4], Does.Contain("(7)"));
		}
		finally { Delete(root); }
	}

	private static IEnumerable<TestCaseData> InheritedMembers()
	{
		static TestCaseData Member(string name, string before, string after, bool changes) =>
			new TestCaseData(before, after, changes).SetArgDisplayNames(name);

		// What C# deriving in another assembly can observe, including through what it names.
		yield return Member("private constant behind a constant", "private const int S = 5;\nprotected const int C = S;", "private const int S = 7;\nprotected const int C = S;", true);
		yield return Member("private enum behind a constant", "private enum E { A = 5 }\nprotected const int C = (int)E.A;", "private enum E { A = 7 }\nprotected const int C = (int)E.A;", true);
		yield return Member("using alias", "using N = System.Int32;\nprotected static N One() => 1;", "using N = System.Int64;\nprotected static N One() => 1;", true);
		yield return Member("using of a namespace", "using System.Timers;\nprotected static Timer One() => null;", "using System.Threading;\nprotected static Timer One() => null;", true);
		yield return Member("using behind an attribute", "using A = System.ObsoleteAttribute;\n[A] protected static void M() { }", "using A = System.CLSCompliantAttribute;\n[A(true)] protected static void M() { }", true);
		yield return Member("constant in an attribute", "private const string S = \"a\";\n[Obsolete(S)] protected static void M() { }", "private const string S = \"b\";\n[Obsolete(S)] protected static void M() { }", true);
		yield return Member("constant in a default", "private const int S = 1;\nprotected static int M(int a = S) => a;", "private const int S = 2;\nprotected static int M(int a = S) => a;", true);
		yield return Member("negative constant", "protected const double C = -1.5;", "protected const double C = 1.5;", true);
		yield return Member("decimal constant", "protected const decimal C = 1.10m;", "protected const decimal C = 1.20m;", true);
		yield return Member("string constant", "protected const string C = \"a\";", "protected const string C = \"A\";", true);
		yield return Member("nameof", "private static int A, B;\nprotected const string C = nameof(A);", "private static int A, B;\nprotected const string C = nameof(B);", true);
		yield return Member("name that doesn't bind", "protected const int C = Missing.One;", "protected const int C = Missing.Two;", true);
		yield return Member("member added", "protected static int A;", "protected static int A, B;", true);
		yield return Member("made protected", "private static int A;", "protected static int A;", true);
		yield return Member("made public", "protected static int A;", "public static int A;", true);
		yield return Member("made static", "protected int A;", "protected static int A;", true);
		yield return Member("made readonly", "protected static int A;", "protected static readonly int A;", true);
		yield return Member("made volatile", "protected static int A;", "protected static volatile int A;", true);
		yield return Member("made virtual", "protected int M() => 1;", "protected virtual int M() => 1;", true);
		yield return Member("return type", "protected static int M() => 1;", "protected static long M() => 1;", true);
		yield return Member("returns by reference", "static int s;\nprotected static ref int M() => ref s;", "static int s;\nprotected static int M() => s;", true);
		yield return Member("parameter name", "protected static int M(int a) => a;", "protected static int M(int b) => b;", true);
		yield return Member("parameter reference kind", "protected static void M(in int a) { }", "protected static void M(ref int a) { }", true);
		yield return Member("params", "protected static void M(int[] a) { }", "protected static void M(params int[] a) { }", true);
		yield return Member("parameter attribute", "protected static string M(string a = \"\") => a;", "protected static string M([CallerMemberName] string a = \"\") => a;", true);
		yield return Member("optional by attribute", "protected static void M(object a) { }", "protected static void M([Optional] object a) { }", true);
		yield return Member("generic constraint", "protected static void M<T>() { }", "protected static void M<T>() where T : struct { }", true);
		yield return Member("tuple names", "protected static (int A, int B) M() => default;", "protected static (int C, int B) M() => default;", true);
		yield return Member("conditional", "protected static void M() { }", "[System.Diagnostics.Conditional(\"TRACE\")] protected static void M() { }", true);
		yield return Member("setter's accessibility", "protected static int P { get; private set; }", "protected static int P { get; set; }", true);
		yield return Member("init", "protected int P { get; set; }", "protected int P { get; init; }", true);
		yield return Member("indexer", "protected int this[int i] => i;", "protected long this[int i] => i;", true);
		yield return Member("event", "protected static event Action E;", "protected static event Action<int> E;", true);
		yield return Member("constructor", "public K() { }", "private K() { }", true);
		yield return Member("nested type", "", "protected class N { }", true);
		yield return Member("member of a nested type", "protected class N { public const int C = 1; }", "protected class N { public const int C = 2; }", true);
		yield return Member("enum member", "protected enum E { A, B }", "protected enum E { B, A }", true);
		yield return Member("delegate", "protected delegate void D(int a);", "protected delegate void D(long a);", true);
		yield return Member("interface member", "protected interface I { void M(); }", "protected interface I { void N(); }", true);
		yield return Member("struct's private field", "protected struct S { private int a; }", "protected struct S { private long a; }", true);
		yield return Member("readonly struct", "protected struct S { }", "protected readonly struct S { }", true);
		yield return Member("base of a signature's type", "public class P { public const int C = 1; }\npublic class Q : P { }\nprotected static Q Make() => null;", "public class P { public const int C = 2; }\npublic class Q : P { }\nprotected static Q Make() => null;", true);

		// What it can't, so that an edit of it compiles its file alone (R12).
		yield return Member("body", "protected static int M() { return 1; }", "protected static int M() { var x = 2; return x; }", false);
		yield return Member("expression body", "protected static int P => 1;", "protected static int P => 2;", false);
		yield return Member("accessor body", "protected static int P { get { return 1; } }", "protected static int P { get { return 2; } }", false);
		yield return Member("initializer", "protected static int A = 1;", "protected static int A = 2;", false);
		yield return Member("auto-property initializer", "protected static int P { get; } = 1;", "protected static int P { get; } = 2;", false);
		yield return Member("readonly initializer", "protected static readonly string S = \"a\";", "protected static readonly string S = \"b\";", false);
		yield return Member("private member added", "protected static int A;", "protected static int A;\nprivate static int B() => 1;", false);
		yield return Member("internal member added", "protected static int A;", "protected static int A;\ninternal static int B;", false);
		yield return Member("private constant alone", "private const int S = 1;", "private const int S = 2;", false);
		yield return Member("private type's member", "private class P { public int A; }", "private class P { public long A; }", false);
		yield return Member("unused using", "protected static int A;", "using System.Text;\nprotected static int A;", false);
		yield return Member("comment", "protected static int A;", "// about A\nprotected static int A;", false);
		yield return Member("lambda", "protected static Func<int> F() => () => 1;", "protected static Func<int> F() { int L() => 2; return L; }", false);
		yield return Member("nested type's body", "protected class N { public int M() => 1; }", "protected class N { public int M() => 2; }", false);
	}

	private static string WithCSharp(string members) => $"class K {{\n#CSharp\n{members}\n#EndCSharp\n}}\n";
	private const string Inheritor = "#Import \"dep.ahk\" { * }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => 1L;\n#EndCSharp\n}\n";

	// The surface holds what C# deriving from another file's class can observe of it, as bound (design 3.2, R12).
	[TestCaseSource(nameof(InheritedMembers)), Category("Module"), Category("Internal")]
	public void InheritedCSharpIsInTheSurfaceAsBound(string before, string after, bool changes) =>
		AssertImporter(Inheritor, WithCSharp(before), WithCSharp(after), changes);

	private static IEnumerable<TestCaseData> InheritedClasses()
	{
		const string plain = "#Import \"dep.ahk\" { * }\nclass Mine extends K {\n}\n";
		const string elsewhere = "#Import \"dep.ahk\" { * }\n#CSharp\npublic static object Here() => 1L;\n#EndCSharp\nclass Outer {\nclass Mine extends K {\n}\n}\n";
		static TestCaseData Class(string name, string importer, string before, string after, bool changes) =>
			new TestCaseData(importer, before, after, changes).SetArgDisplayNames(name);

		yield return Class("script method", Inheritor, "class K {\nMarker() => 1\n}\n", "class K {\nOther() => 1\n}\n", true);
		yield return Class("static script method", Inheritor, "class K {\n}\n", "class K {\nstatic Marker() => 1\n}\n", true);
		yield return Class("script method's parameter", Inheritor, "class K {\nM(a) => 1\n}\n", "class K {\nM(b) => 1\n}\n", true);
		yield return Class("script method's optional parameter", Inheritor, "class K {\nM(a) => 1\n}\n", "class K {\nM(a?) => 1\n}\n", true);
		yield return Class("script property's setter", Inheritor, "class K {\nP => 1\n}\n", "class K {\nP {\nget => 1\nset => 1\n}\n}\n", true);
		yield return Class("indexed script property", Inheritor, "class K {\nP => 1\n}\n", "class K {\nP[i] => 1\n}\n", true);
		yield return Class("script operator", Inheritor, "class K {\n}\n", "class K {\n+(other) => 1\n}\n", true);
		yield return Class("first instance initializer", Inheritor, "class K {\n}\n", "class K {\nX := 1\n}\n", true);
		yield return Class("first static initializer", Inheritor, "class K {\n}\n", "class K {\nstatic X := 1\n}\n", true);
		yield return Class("nested class named only in C#", Inheritor, "class K {\n}\n", "class K {\nclass Version {\n}\n}\n", true);
		yield return Class("member of a nested class", Inheritor, "class K {\nclass N {\n}\n}\n", "class K {\nclass N {\nM() => 1\n}\n}\n", true);
		yield return Class("inherited script method", Inheritor, "class P {\n}\nclass K extends P {\n}\n", "class P {\nM() => 1\n}\nclass K extends P {\n}\n", true);
		yield return Class("inheritor outside the C#'s class", elsewhere, "class K {\n}\n", "class K {\nM() => 1\n}\n", true);
		yield return Class("inline C# base chain", Inheritor.Replace("{ * }", "{ K }"),
			"#CSharp\npublic class P : Keysharp.Builtins.KeysharpObject { protected const int C = 5; }\npublic class K : P { }\n#EndCSharp\n",
			"#CSharp\npublic class P : Keysharp.Builtins.KeysharpObject { protected const int C = 7; }\npublic class K : P { }\n#EndCSharp\n", true);
		yield return Class("inline C# under an inheritor without C#", plain, WithCSharp("protected static int A;"), WithCSharp("protected static long A;"), true);
		yield return Class("inline C# constructor", plain.Replace("{ * }", "{ K }"),
			"#CSharp\npublic class K : Keysharp.Builtins.KeysharpObject { public K() { } }\n#EndCSharp\n",
			"#CSharp\npublic class K : Keysharp.Builtins.KeysharpObject { private K() { } }\n#EndCSharp\n", true);
		yield return Class("abstract member", plain.Replace("{ * }", "{ K }"),
			"#CSharp\npublic abstract class K : Keysharp.Builtins.KeysharpObject { }\n#EndCSharp\n",
			"#CSharp\npublic abstract class K : Keysharp.Builtins.KeysharpObject { internal abstract void M(); }\n#EndCSharp\n", true);

		yield return Class("script method's default", Inheritor, "class K {\nM(a := 5) => a\n}\n", "class K {\nM(a := 7) => a\n}\n", true);
		yield return Class("script method's default under an inheritor without C#", plain, "class K {\nM(a := 5) => a\n}\n", "class K {\nM(a := 7) => a\n}\n", false);
		yield return Class("script method's computed default", Inheritor, "class K {\nM(a := Now()) => a\n}\n", "class K {\nM(a := Then()) => a\n}\n", false);
		yield return Class("script method's body", Inheritor, "class K {\nM() => 1\n}\n", "class K {\nM() {\nx := 2\nreturn x\n}\n}\n", false);
		yield return Class("static local of a method", Inheritor, "class K {\nM() {\nreturn 1\n}\n}\n", "class K {\nM() {\nstatic n := 1\nreturn n\n}\n}\n", false);
		yield return Class("initializer's value", Inheritor, "class K {\nX := 1\n}\n", "class K {\nX := 2\n}\n", false);
		yield return Class("class that isn't inherited", Inheritor, "class K {\n}\nclass Other {\n}\n", "class K {\n}\nclass Other {\nM() => 1\n}\n", false);
		yield return Class("script member under an inheritor without C#", plain, "class K {\n}\n", "class K {\nM() => 1\n}\n", false);
		yield return Class("script member beside inline C#", plain, WithCSharp("protected static int A;"),
			WithCSharp("protected static int A;").Replace("class K {\n", "class K {\nM() => 1\n"), false);
		yield return Class("inline C# body under an inheritor without C#", plain, WithCSharp("protected static int A() => 1;"), WithCSharp("protected static int A() => 2;"), false);
		yield return Class("inherited C# that is only bound", "#Import \"dep.ahk\" { * }\nG() => K\n", WithCSharp("protected static int A;"), WithCSharp("protected static long A;"), false);
	}

	[TestCaseSource(nameof(InheritedClasses)), Category("Module"), Category("Internal")]
	public void InheritedClassesAreInTheSurfaceAsBound(string importer, string before, string after, bool changes) =>
		AssertImporter(importer, before, after, changes);

	private static void AssertImporter(string importer, string before, string after, bool changes)
	{
		var main = ("main.ahk", Header + "#Import \"lib.ahk\" as L\n");
		var first = BuildNew(main, ("lib.ahk", importer), ("dep.ahk", before))["lib.ahk"];
		var second = BuildNew(main, ("lib.ahk", importer), ("dep.ahk", after))["lib.ahk"];
		Assert.That(second.Tokens, Is.EqualTo(first.Tokens));

		if (changes)
			Assert.That(second.Surface, Is.Not.EqualTo(first.Surface));
		else
		{
			Assert.That(second.Surface, Is.EqualTo(first.Surface));
			Assert.That(second.Code, Is.EqualTo(first.Code));
		}
	}

	// C# that leaves out an inherited script method's argument compiles its default in, so the default is in the
	// inheriting unit's key and the program prints the new one (D16).
	[Test, Category("Module")]
	public void InheritedDefaultIsInTheSurface()
	{
		const string importer = "#Import \"dep.ahk\" { * }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => staticMarker(@this);\n#EndCSharp\n}\n"
			+ "Get() => Mine.V()\n";
		var root = NewRoot();
		try
		{
			(string Surface, string Output) Run(string value)
			{
				var folder = Path.Combine(root, value);
				var built = Build(folder, [("main.ahk", Header + "#Import \"lib.ahk\" as L\nFileAppend(L.Get(), \"*\")\n"), ("lib.ahk", importer),
					("dep.ahk", $"class K {{\n\tstatic Marker(Amount := {value}) => Amount\n}}\n")]);
				return (built["lib.ahk"].Surface, RunScript(Path.Combine(folder, "main.ahk"), "inherited_default", true, false).Trim());
			}

			var first = Run("5");
			var second = Run("7");
			Assert.That(first.Output, Is.EqualTo("5"));
			Assert.That(second.Output, Is.EqualTo("7"));
			Assert.That(second.Surface, Is.Not.EqualTo(first.Surface));
		}
		finally { Delete(root); }
	}

	// A name Keysharp generates into a script class, such as a static variable's field, isn't visible to C# in another file,
	// whether the class has one or not (D16).
	[TestCase(true)]
	[TestCase(false)]
	[Category("Module")]
	public void GeneratedNamesAreNotInheritedByCSharp(bool declared)
	{
		var root = NewRoot();
		try
		{
			var body = declared ? "\t\tstatic count := 5\n\t\treturn count\n" : "\t\treturn 1\n";
			var output = RunFiles(root, "generated_names",
				("main.ahk", Header + "#Import \"lib.ahk\" as L\nFileAppend(L.Get(), \"*\")\n"),
				("lib.ahk", "#Import \"dep.ahk\" { * }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => SL_12_staticMarker_count ?? \"unset\";\n#EndCSharp\n}\nGet() => Mine.V()\n"),
				("dep.ahk", "class K {\n\tstatic Marker() {\n" + body + "\t}\n}\n"));
			Assert.That(output, Does.Contain("SL_12_staticMarker_count").And.Contain("does not exist"));
		}
		finally { Delete(root); }
	}

	// A chain through a third file, or back into the importer, leads to the same declarations.
	[TestCase("#Import \"far.ahk\" { P }\nclass K extends P {\n}\n", "class P {\n#CSharp\nprotected const int C = VALUE;\n#EndCSharp\n}\n")]
	[TestCase("#Import \"lib.ahk\" { Middle }\n#Import \"far.ahk\" as Far\nclass K extends Middle {\n}\n", "class P {\n#CSharp\nprotected const int C = VALUE;\n#EndCSharp\n}\n")]
	[Category("Module"), Category("Internal")]
	public void InheritanceAcrossFilesIsInTheSurface(string dependency, string far)
	{
		var importer = Inheritor.Replace("class Mine", "#Import \"far.ahk\" { P }\nclass Middle extends P {\n}\nclass Mine");
		string Surface(string value) => BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", importer),
			("dep.ahk", dependency), ("far.ahk", far.Replace("VALUE", value)))["lib.ahk"].Surface;
		Assert.That(Surface("7"), Is.Not.EqualTo(Surface("5")));
	}

	// Inherited declarations are named by the surface's module numbers, so the importer's bytes are free of the request.
	[Test, Category("Module"), Category("Internal")]
	public void InheritedDeclarationsAreFreeOfTheRequest()
	{
		var dependency = WithCSharp("protected class N { }\nprotected static N Make() => null;\nprotected const double C = -1.5;\nprotected static void M(double a = -2.5) { }");
		var root = NewRoot();
		var culture = CultureInfo.CurrentCulture;
		try
		{
			var first = Build(Path.Combine(root, "first"),
				[("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", Inheritor), ("dep.ahk", dependency)]);
			CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fa-IR");
			var second = Build(Path.Combine(root, "second"),
				[("other.ahk", Header + "#Import \"before.ahk\" as B\n#Import \"LIB.ahk\" as L\n"), ("before.ahk", "#Import \"dep.ahk\" as D\nX := 1\n"),
					("lib.ahk", Inheritor), ("dep.ahk", dependency)]);
			Assert.That(second["lib.ahk"].Surface, Is.EqualTo(first["lib.ahk"].Surface));
			Assert.That(second["lib.ahk"].Code, Is.EqualTo(first["lib.ahk"].Code));
			var surface = UnitSurface.Decode(first["lib.ahk"].Input.Surface);
			var lines = surface.Inherited.SelectMany(declaration => declaration.Lines).ToArray();
			Assert.That(lines, Is.Not.Empty);
			Assert.That(lines, Has.None.Contains("__KSGroup"));
		}
		finally
		{
			CultureInfo.CurrentCulture = culture;
			Delete(root);
		}
	}

	// The declarations that stand in for lowering's agree with it.
	[Test, Category("Module"), Category("Internal")]
	public void InheritedScriptMembersAreThoseLoweringGenerates()
	{
		const string dependency = "class K {\nX := 1\nstatic Y := 1\nM(a, b := 2, c?, rest*) => a\nstatic N(&r, class) => r\n"
			+ "P[i] {\nget => i\nset => i\n}\nstatic Q => 1\n+(other) => 1\nK() => 1\nclass Inner {\nInner() => 1\nT : Int32\n}\n}\n";
		var built = BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", Inheritor), ("dep.ahk", dependency));
		var generated = built["dep.ahk"].Input.Code.Modules[0].Class.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>();
		var inherited = UnitSurface.Decode(built["lib.ahk"].Input.Surface).Inherited;
		var checkedClasses = 0;

		void Check(Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax type)
		{
			var declaration = inherited.Single(entry => entry.Type.EndsWith("." + type.Identifier.ValueText, StringComparison.Ordinal));
			var methods = type.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
				.Select(method => (method.Identifier.ValueText, Names: string.Join(",", method.ParameterList.Parameters.Select(parameter => parameter.Identifier.ValueText)),
					Optional: method.ParameterList.Parameters.Count(parameter => parameter.AttributeLists.ToString().Contains("Optional"))))
				.Order().ToArray();
			var declared = declaration.Lines.Where(line => line.StartsWith("public static object ", StringComparison.Ordinal)).Select(line =>
			{
				var signature = line["public static object ".Length..];
				var open = signature.IndexOf('(');
				var parameters = signature[(open + 1)..signature.IndexOf(')')].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Select(parameter => parameter.Split(" = ")[0].Split(' ')[^1].TrimStart('@'));
				return (ValueText: signature[..open].TrimStart('@'), Names: string.Join(",", parameters), Optional: signature.Split(" optional").Length - 1);
			}).Order().ToArray();
			Assert.That(declared, Is.EqualTo(methods), type.Identifier.ValueText);
			checkedClasses++;

			foreach (var nested in type.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>())
				Check(nested);
		}

		foreach (var type in generated.Where(type => type.Identifier.ValueText == "K"))
			Check(type);

		Assert.That(checkedClasses, Is.EqualTo(2));
	}

	// A compiled base is held by its unit's interface.
	[TestCase("protected const int C = 5;", "protected const int C = 7;", true)]
	[TestCase("protected static int C() => 5;", "protected static int C() => 7;", false)]
	[Category("Module"), Category("Internal")]
	public void CompiledBaseIsInTheSurfaceByItsInterface(string before, string after, bool changes)
	{
		string Surface(string members)
		{
			var root = NewRoot();
			try
			{
				_ = Directory.CreateDirectory(root);
				var source = Path.Combine(root, "dep.ahk");
				File.WriteAllText(source, Header + WithCSharp(members));
				var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
				{
					ScriptPath = source, CompilationName = "dep", Output = ScriptCompilationOutput.Assembly, OutputDirectory = root,
				});
				Assert.That(compiled.Success, Is.True, compiled.ErrorText);
				File.WriteAllBytes(Path.Combine(root, "dep.cks"), compiled.AssemblyBytes);
				File.Delete(source);
				return Build(root, [("main.ahk", Header + "#Import \"lib.ahk\" as L\n"),
					("lib.ahk", Inheritor.Replace("dep.ahk", "dep.cks"))])["lib.ahk"].Surface;
			}
			finally { Delete(root); }
		}

		Assert.That(Surface(after), changes ? Is.Not.EqualTo(Surface(before)) : Is.EqualTo(Surface(before)));
	}

	// What emission of inline C# reads besides: the file's name (D12) and the references by content.
	[Test, Category("Module"), Category("Internal")]
	public void InlineEmissionInputsAreInTheSurface()
	{
		const string inline = "#CSharp\npublic static object Here([CallerFilePath] string file = \"\") => file;\n#EndCSharp\n";
		var lib = BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", inline))["lib.ahk"];
		var renamed = BuildNew(("main.ahk", Header + "#Import \"lib2.ahk\" as L\n"), ("lib2.ahk", inline))["lib2.ahk"];
		Assert.That(renamed.Tokens, Is.EqualTo(lib.Tokens));
		Assert.That(renamed.Surface, Is.Not.EqualTo(lib.Surface));
		Assert.That(UnitSurface.Decode(renamed.Input.Surface).Own[0].FileName, Is.EqualTo("lib2.ahk"));

		var plain = BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", "Here() => 1\n"))["lib.ahk"];
		var plainRenamed = BuildNew(("main.ahk", Header + "#Import \"lib2.ahk\" as L\n"), ("lib2.ahk", "Here() => 1\n"))["lib2.ahk"];
		Assert.That(plainRenamed.Surface, Is.EqualTo(plain.Surface));

		var root = NewRoot();
		try
		{
			var all = Keysharp.Compilation.CompilerHelper.CompilationReferences(root, true);
			(string, string)[] files = [("main.ahk", Header + "#Import \"lib.ahk\" as L\n#Import \"plain.ahk\" as P\n"), ("lib.ahk", inline), ("plain.ahk", "F() => 1\n")];
			var package = MetadataReference.CreateFromFile(typeof(NUnit.Framework.TestAttribute).Assembly.Location);
			var without = Build(Path.Combine(root, "without"), files, references: all);
			var with = Build(Path.Combine(root, "with"), files, references: [.. all, package]);
			Assert.That(with["lib.ahk"].Surface, Is.Not.EqualTo(without["lib.ahk"].Surface));
			Assert.That(with["plain.ahk"].Surface, Is.EqualTo(without["plain.ahk"].Surface));
		}
		finally { Delete(root); }
	}

	private string RunFiles(string root, string name, params (string Name, string Text)[] files)
	{
		foreach (var (file, text) in files)
		{
			var path = Path.Combine(root, file);
			_ = Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllText(path, text);
		}
		return RunScript(Path.Combine(root, files[0].Name), name, true, false).Trim();
	}

	private const string ModeProbe = "Mode(f) => (f() ?? \"none\") == \"none\" ? \"2.1\" : \"2.0\"\n";

	// A statement can start in an #Include and go on in the file including it, as AutoHotkey allows for a try, if or loop.
	// Its tail is in the includer's mode, and a #Requires there sets the mode after it (D22).
	[TestCase("try {\nthrow Error()\n}\n", "#Include inner.ahk\ncatch {\nf := () {\n}\n}\nAfter() {\n}\n", "f=2.0 after=2.0")]
	[TestCase("#Requires AutoHotkey v2.1-alpha\ntry {\nthrow Error()\n}\n", "#Include inner.ahk\ncatch {\nf := () {\n}\n}\nAfter() {\n}\n", "f=2.0 after=2.0")]
	[TestCase("try {\nthrow Error()\n}\n", "#Include inner.ahk\ncatch {\n#Requires AutoHotkey v2.1-alpha\nf := () {\n}\n}\nAfter() {\n}\n", "f=2.1 after=2.1")]
	[TestCase("if false {\n}\n", "#Include inner.ahk\nelse {\nf := () {\n}\n}\nAfter() {\n}\n", "f=2.0 after=2.0")]
	[Category("Parser")]
	public void StatementAcrossAnInclude(string inner, string outer, string expected)
	{
		var root = NewRoot();
		try
		{
			var output = RunFiles(root, "statement_across_include",
				("main.ahk", Header + ModeProbe + "f := 0\n#Include outer.ahk\nFileAppend(\"f=\" Mode(f) \" after=\" Mode(After), \"*\")\n"),
				("outer.ahk", outer), ("inner.ahk", inner));
			Assert.That(output, Is.EqualTo(expected));
		}
		finally { Delete(root); }
	}

	// The file a statement goes on in can be the one the #Include is in, the main script's own.
	[TestCase("try {\nthrow Error()\n}\n", "catch {\nf := () {\n}\n}\n")]
	[TestCase("if false {\n}\n", "else {\nf := () {\n}\n}\n")]
	[Category("Parser")]
	public void StatementAcrossAnIncludeIntoTheMainFile(string inner, string tail)
	{
		var root = NewRoot();
		try
		{
			var output = RunFiles(root, "statement_into_main",
				("main.ahk", Header + ModeProbe + "f := 0\n#Include inner.ahk\n" + tail + "FileAppend(\"f=\" Mode(f), \"*\")\n"), ("inner.ahk", inner));
			Assert.That(output, Is.EqualTo("f=2.0"));
		}
		finally { Delete(root); }
	}

	// The same statement split at another file gives another token stream, as its parts are in other splices.
	[Test, Category("Parser"), Category("Internal")]
	public void StatementSplicesAreInTheTokenStream()
	{
		const string tail = "catch {\nf := () {\n}\n}\n";
		var first = BuildNew(("main.ahk", Header + "f := 0\n#Include outer.ahk\n"), ("outer.ahk", "#Include inner.ahk\n" + tail),
			("inner.ahk", "try {\n#Requires AutoHotkey v2.1-alpha\nthrow Error()\n}\n"))["main.ahk"];
		var second = BuildNew(("main.ahk", Header + "f := 0\n#Include inner.ahk\n"), ("inner.ahk", "try {\n#Requires AutoHotkey v2.1-alpha\nthrow Error()\n}\n#Include tail.ahk\n"),
			("tail.ahk", tail))["main.ahk"];
		Assert.That(second.Tokens, Is.Not.EqualTo(first.Tokens));
		Assert.That(second.Code, Is.Not.EqualTo(first.Code));
	}

	// A statement whose #Include switched modules goes on in the includer's module, each part in its own module.
	[Test, Category("Parser")]
	public void StatementAcrossAnIncludeAndAModule()
	{
		var root = NewRoot();
		try
		{
			var output = RunFiles(root, "statement_across_module",
				("main.ahk", Header + "#Include outer.ahk\n"),
				("outer.ahk", "#Include inner.ahk\ncatch {\nDee() {\n}\nFileAppend(\"span\", \"*\")\n}\n"),
				("inner.ahk", "#Module M\ntry {\nthrow Error(\"x\")\n}\n"));
			Assert.That(output, Is.EqualTo("span"));
		}
		finally { Delete(root); }
	}

	// What a library binds is in its surface in an order that its own text decides, whatever imports it and in what order,
	// but for whole modules, whose fields initialize in the order they are bound (answer 6, D19).
	[Test, Category("Module"), Category("Internal")]
	public void ImportersLeaveALibrarysSurface()
	{
		const string lib = "#Import \"dep.ahk\" { One, Two, Three }\n#Import \"dep.ahk\" { * }\nGet() => One + Two + Three + Four\n";
		const string dep = "One := 1\nTwo := 2\nThree := 3\nFour := 4\n";
		string Surface(params (string, string)[] files) => BuildNew([.. files, ("lib.ahk", lib), ("dep.ahk", dep)])["lib.ahk"].Surface;

		var alone = Surface(("main.ahk", Header + "#Import \"lib.ahk\" { Get }\n"));
		Assert.That(Surface(("main.ahk", Header + "#Import \"lib.ahk\" { Get, Three, Four }\n")), Is.EqualTo(alone));
		Assert.That(Surface(("main.ahk", Header + "#Import \"u1.ahk\" as U1\n#Import \"u2.ahk\" as U2\n"),
			("u1.ahk", "#Import \"lib.ahk\" { Two }\nA() => Two\n"), ("u2.ahk", "#Import \"lib.ahk\" { Three, Four }\nB() => Three\n")),
			Is.EqualTo(Surface(("main.ahk", Header + "#Import \"u2.ahk\" as U2\n#Import \"u1.ahk\" as U1\n"),
			("u1.ahk", "#Import \"lib.ahk\" { Two }\nA() => Two\n"), ("u2.ahk", "#Import \"lib.ahk\" { Three, Four }\nB() => Three\n"))));
	}

	// A parameter's spelling is the declaration's, which a named argument's warning quotes as the link step spells it.
	[Test, Category("Module")]
	public void ParameterSpellingIsTheDeclarations()
	{
		var root = NewRoot();
		try
		{
			var output = RunFiles(root, "parameter_spelling",
				("main.ahk", "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"dep.ahk\" { F }\ntry F(nosuch: 1)\nFileAppend(\"done\", \"*\")\n"),
				("dep.ahk", "F(AmountDue) => 1\n"));
			Assert.That(output, Does.Contain("Its named parameters are: AmountDue."));
		}
		finally { Delete(root); }
	}

	// The root of a class another file's C# declares, which code deriving from it is compiled against.
	[TestCase("Array", typeof(Keysharp.Builtins.Array))]
	[TestCase("Map", typeof(Keysharp.Builtins.Map))]
	[Category("Module"), Category("Internal")]
	public void InlineClassRootIsInTheSurface(string builtin, Type root)
	{
		var built = BuildNew(("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", "#Import \"dep.ahk\" { K }\nclass Mine extends K {\n}\n"),
			("dep.ahk", $"#CSharp\npublic class K : Keysharp.Builtins.{builtin} {{ }}\n#EndCSharp\n"));
		var surface = UnitSurface.Decode(built["lib.ahk"].Input.Surface);
		var shape = surface.Own[0].Bindings.Single(binding => binding.Name == "K").Target.Class;
		Assert.That(shape.Root, Is.EqualTo(root));
	}

	[TestCase("Array", typeof(Keysharp.Builtins.Array))]
	[TestCase("Map", typeof(Keysharp.Builtins.Map))]
	[Category("Module"), Category("Internal")]
	public void CompiledClassRootIsInTheSurface(string builtin, Type root)
	{
		var directory = NewRoot();
		try
		{
			_ = Directory.CreateDirectory(directory);
			var source = Path.Combine(directory, "dep.ahk");
			File.WriteAllText(source, Header + $"class K extends {builtin} {{\n}}\n");
			var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				ScriptPath = source, CompilationName = "dep", Output = ScriptCompilationOutput.Assembly, OutputDirectory = directory,
			});
			Assert.That(compiled.Success, Is.True, compiled.ErrorText);
			File.WriteAllBytes(Path.Combine(directory, "dep.cks"), compiled.AssemblyBytes);
			File.Delete(source);
			var built = Build(directory, [("main.ahk", Header + "#Import \"lib.ahk\" as L\n"), ("lib.ahk", "#Import \"dep.cks\" { K }\nclass Mine extends K {\n}\n")]);
			var shape = UnitSurface.Decode(built["lib.ahk"].Input.Surface).Own[0].Bindings.Single(binding => binding.Name == "K").Target.Class;
			Assert.That(shape.Root, Is.EqualTo(root));
		}
		finally { Delete(directory); }
	}
}
