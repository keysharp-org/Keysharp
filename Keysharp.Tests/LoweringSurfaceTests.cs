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
		yield return new TestCaseData(use + "G() => F(1)\n", "#CSharp\n[Export] public static object F(object a) => a;\n#EndCSharp\n",
			"#CSharp\n[Export] public static object F(object b) => b;\n#EndCSharp\n").SetArgDisplayNames("inline C# parameter");
		yield return new TestCaseData("#Import \"dep.ahk\" { K }\nclass Mine extends K {\n}\n", "#CSharp\npublic class K : Keysharp.Builtins.Array { }\n#EndCSharp\n",
			"#CSharp\npublic class K : Keysharp.Builtins.Map { }\n#EndCSharp\n").SetArgDisplayNames("inline C# class's root");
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

	private static string WithCSharp(string members) => $"class K {{\n#CSharp\n{members}\n#EndCSharp\n}}\n";
	private const string Inheritor = "#Import \"dep.ahk\" { * }\nclass Mine extends K {\n#CSharp\npublic static object staticV(object @this) => 1L;\n#EndCSharp\n}\n";

	// A compiled base is held by the hash of its image, which a file states no claim of: a body edit changes it too.
	[TestCase("protected const int C = 5;", "protected const int C = 7;")]
	[TestCase("protected static int C() => 5;", "protected static int C() => 7;")]
	[Category("Module"), Category("Internal")]
	public void CompiledBaseIsInTheSurfaceByItsImage(string before, string after)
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

		var first = Surface(before);
		Assert.That(Surface(after), Is.Not.EqualTo(first));
		Assert.That(Surface(before), Is.EqualTo(first), "the same image is the same base");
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
