namespace Keysharp.Tests;

public class DirectiveTests : TestRunner
{
	[Test, Category("Directives")]
	public void Startup() => Assert.IsTrue(TestScript("directive-startup", false));

	[TestCase("#Startup\n", "requires an expression")]
	[TestCase("F() {\n#Startup F()\n}\n", "top level")]
	[TestCase("class C {\n#Startup F()\n}\n", "top level")]
	[TestCase("if true {\n#Startup F()\n}\n", "top level")]
	[TestCase("#Startup 1\n#CSharp\npublic static object StartupSection() => \"\";\n#EndCSharp\n", "is a name Keysharp generates")]
	[Category("Directives")]
	public void StartupErrors(string source, string expected)
	{
		var (program, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source);
		var lowerer = new Keysharp.Compilation.Syntax.Lowerer();
		if (diagnostics.Count == 0) _ = lowerer.Build(program, "StartupError");
		Assert.That(string.Join("; ", diagnostics.Concat(lowerer.Diagnostics)), Does.Contain(expected).IgnoreCase);
	}

	[TestCase(false)]
	[TestCase(true)]
	[Category("Directives")]
	public void StartupFailure(bool capabilityFailure)
	{
		var source = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n"
			+ (capabilityFailure ? "#Requires capability StartupOrderingProbe\n" : "")
			+ "#Startup FileAppend(\"startup\", \"*\")\n"
			+ (capabilityFailure ? "" : "#Startup Stop()\n#Startup FileAppend(\"unexpected\", \"*\")\n")
			+ "FileAppend(\"autoexec\", \"*\")\nStop() {\n    throw Error(\"startup-failure\")\n}\n";
		using var errors = new StringWriter();
		var previousError = Console.Error;

		try
		{
			Console.SetError(errors);
			Assert.That(RunScript(source, "startup_failure", true, false, 1), Is.EqualTo("startup"));
		}
		finally { Console.SetError(previousError); }

		Assert.That(errors.ToString(), Does.Contain(capabilityFailure ? "Unknown capability" : "startup-failure"));
		if (!capabilityFailure)
			Assert.That(errors.ToString(), Does.Contain($"({source[..source.IndexOf("throw Error", StringComparison.Ordinal)].Count(c => c == '\n') + 1})"));
	}

	[Test, Category("Directives")]
	public void AsmInfo()
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = Path.Combine(path, "directive-asminfo.ahk"),
			CompilationName = "directive-asminfo",
			Output = ScriptCompilationOutput.Assembly,
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var asm = Assembly.Load(compilation.AssemblyBytes);
		var title = asm.GetCustomAttribute<AssemblyTitleAttribute>();
		Assert.That(title, Is.Not.Null);
		Assert.That(title.Title, Is.EqualTo("This is a title!"));
		//
		var desc = asm.GetCustomAttribute<AssemblyDescriptionAttribute>();
		Assert.That(desc, Is.Not.Null);
		Assert.That(desc.Description, Is.EqualTo("This is a description!"));
		//
		var config = asm.GetCustomAttribute<AssemblyConfigurationAttribute>();
		Assert.That(config, Is.Not.Null);
		Assert.That(config.Configuration, Is.EqualTo("This is a config!"));
		//
		var comp = asm.GetCustomAttribute<AssemblyCompanyAttribute>();
		Assert.That(comp, Is.Not.Null);
		Assert.That(comp.Company, Is.EqualTo("This is a company!"));
		//
		var prod = asm.GetCustomAttribute<AssemblyProductAttribute>();
		Assert.That(prod, Is.Not.Null);
		Assert.That(prod.Product, Is.EqualTo("This is a product!"));
		//
		var copy = asm.GetCustomAttribute<AssemblyCopyrightAttribute>();
		Assert.That(copy, Is.Not.Null);
		Assert.That(copy.Copyright, Is.EqualTo("This is a copyright!"));
		//
		var tm = asm.GetCustomAttribute<AssemblyTrademarkAttribute>();
		Assert.That(tm, Is.Not.Null);
		Assert.That(tm.Trademark, Is.EqualTo("This is a trademark!"));
		//
		var ver = asm.GetCustomAttribute<AssemblyFileVersionAttribute>();
		Assert.That(ver, Is.Not.Null);
		Assert.That(ver.Version, Is.EqualTo("9.8.7.6"));
		Assert.That(asm.GetName().Version, Is.EqualTo(new Version(9, 8, 7, 6)));
		//
		// `#App { Name: ... }` sets the assembly's identity rather than an attribute, so it is read from the
		// name and not via GetCustomAttribute. It overrides the name derived from the script file.
		Assert.That(asm.GetName().Name, Is.EqualTo("ThisIsAnAsmName"));
		//
		// The artifact's graph carries the whole manifest.
		Assert.That(EmbeddedManifest(asm)?.Name, Is.EqualTo("ThisIsAnAsmName"));
		//
		Assert.IsTrue(TestScript("directive-asminfo", false));
	}

	[Test, Category("Directives")]
	public void AppErrors()
	{
		// #App is validated at compile time: every diagnostic here would otherwise produce a silently wrong program.
		static (string[] diags, string[] parse) Lower(string src)
		{
			try
			{
				var (prog, parseDiags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(src);

				if (parseDiags.Count > 0)
					return ([], parseDiags.ToArray());

				var lowerer = new Keysharp.Compilation.Syntax.Lowerer();
				_ = lowerer.Build(prog, "Test");
				return (lowerer.Diagnostics.ToArray(), []);
			}
			catch (Keysharp.Builtins.ParseException pe)
			{
				return ([], [pe.Message]);
			}
		}

		static void Rejects(string src, string expect)
		{
			var (diags, parse) = Lower(src);
			var all = string.Join("; ", diags.Concat(parse));
			Assert.IsTrue(all.Contains(expect, StringComparison.OrdinalIgnoreCase),
				$"expected '{expect}' for {src.Replace("\n", "\\n")} but got: {(all.Length == 0 ? "no diagnostic at all" : all)}");
		}

		Rejects("#App { NoSuchKey: 1 }\nx := 1\n", "unknown #App key");
		Rejects("#App { Title: A_ScriptDir }\nx := 1\n", "compile-time constant");
		Rejects("x := 1\n#Module M\n#App { Title: \"a\" }\n", "before any #Module");
		Rejects("#App { TrayIcon: \"icon.ico\" }\nx := 1\n", "unknown #App key");
		Rejects("#App { NoTrayIcon: true }\nx := 1\n", "unknown #App key");
		Rejects("#App { SingleInstance: \"Force\" }\nx := 1\n", "unknown #App key");
		Rejects("#App { ErrorStdOut: true }\nx := 1\n", "unknown #App key");
		Rejects("#App { ErrorStdOut: A_ScriptDir }\nx := 1\n", "unknown #App key");
		Rejects("#App { GuiTheme: \"Neon\" }\nx := 1\n", "Unknown GuiTheme \"Neon\"");
		Rejects("#App { Version: \"not-a-version\" }\nx := 1\n", "2 to 4 decimal components");
		Rejects("#App { Version: \"1\" }\nx := 1\n", "2 to 4 decimal components");
		Rejects("#App { Version: \"1.2.3.4.5\" }\nx := 1\n", "2 to 4 decimal components");
		Rejects("#App { Version: \"1.65535\" }\nx := 1\n", "0 to 65534");
		Rejects("#App { Title: -\"text\" }\nx := 1\n", "compile-time constant");
		Rejects("#App { Title: [1] . \"text\" }\nx := 1\n", "compile-time constant");
		Rejects("#App { ConsoleApp: \"maybe\" }\nx := 1\n", "must be true or false");
		Rejects("#App { DesktopEntry: \"\" }\nx := 1\n", "must be a non-empty string");
		Rejects("#App { ApplicationId: \"example.product\" }\nx := 1\n", "unknown #App key 'ApplicationId'");
		Rejects("#App { Icon: \"missing.png\" }\nx := 1\n", "must be a .ico file");
		Rejects("#App { Files: \"not-an-array\" }\nx := 1\n", "array of path strings");
		var rootedFile = Path.GetFullPath(string.Concat(path, "directive-misc.ahk"));
		var rootedIcon = Path.GetFullPath(string.Concat(path, "Gui/monkey.ico"));
		Rejects($"#App {{ Files: [\"{rootedFile}\"] }}\nx := 1\n", "relative paths");
		Rejects($"#App {{ Icon: \"{rootedIcon}\" }}\nx := 1\n", "relative path");
		Rejects("#App\nx := 1\n", "requires a { key: value");
		Rejects("#NoTrayIcon false\nx := 1\n", "#NoTrayIcon accepts no arguments");
		Rejects("#ErrorStdOut false\nx := 1\n", "#ErrorStdOut accepts no arguments");

		// Unsupported directive spellings point at the accepted #App key instead of a generic unknown-directive error.
		Rejects("#AssemblyTitle t\nx := 1\n", "#App { Title:");
		Rejects("#AssemblyName n\nx := 1\n", "#App { Name:");
		Rejects("#ConsoleApp\nx := 1\n", "#App { ConsoleApp:");
		Rejects("#HookMutexName m\nx := 1\n", "#App { HookMutexName:");

		// Valid blocks still compile: canonical directives beside independent keys, concatenation, and `.`-built values.
		foreach (var ok in new[]
		{
			"#SingleInstance Ignore\n#ErrorStdOut\n#NoTrayIcon\n#App { Title: \"a\" . \"b\" }\nx := 1\n",
			"#SingleInstance Force\n#App { Title: \"a\" }\nx := 1\n",
			"#App { Title: \"first\", Files: [] }\n#App { Title: \"second\", DesktopEntry: \"example.product.desktop\", Files: [] }\nx := 1\n",
			"#App { Title: \"first\", Title: true . false . -2, Version: \"0.65534.2.3\" }\nx := 1\n",
			"#App {\n\tTitle: \"multi\",\n\tCompany: \"line\",\n}\nx := 1\n",
		})
		{
			var (diags, parse) = Lower(ok);
			Assert.IsEmpty(string.Join("; ", diags.Concat(parse)), "valid #App rejected: " + ok.Replace("\n", "\\n"));
		}
	}

	[Test, Category("Directives")]
	public void AppSyntax()
	{
		static void Rejects(string src, string expect)
		{
			var (_, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(src);
			var all = string.Join("; ", diagnostics);
			Assert.IsTrue(all.Contains(expect, StringComparison.OrdinalIgnoreCase),
				$"expected '{expect}' for {src.Replace("\n", "\\n")} but got: {(all.Length == 0 ? "no parse diagnostic" : all)}");
		}

		Rejects("f() {\n#App { Title: \"a\" }\n}\nf()\n", "top level of the main module");
		Rejects("class C {\n#App { Title: \"a\" }\n}\n", "top level of the main module");
		Rejects("x := {\n#App { Title: \"a\" }\na: 1\n}\n", "top level of the main module");
		Rejects("#App { Title: \"a\" } FileAppend(\"x\", \"*\")\n", "must be alone on its line");
	}

	[Test, Category("Directives")]
	public void IncludeAsmInfo() => Assert.IsTrue(TestScript("directive-include-asminfo", false));

	[Test, Category("Directives")]
	public void AppData()
	{
		var ch = new CompilerHelper();

		// Tray suppression is explicit in the startup manifest and independent of a custom tray source.
		var (arrMani, codeMani, _) = ch.CompileCodeToByteArray("#NoTrayIcon\nx := 1\n", "app-mani", null, true, ScriptCompilationOutput.Assembly);
		Assert.That(arrMani, Is.Not.Null, codeMani);
		var asm = Assembly.Load(arrMani);
		Assert.That(EmbeddedManifest(asm)?.NoTrayIcon, Is.True, "canonical directives alone must still produce the manifest");

		// #App Icon and #TrayIcon are validated at compile time and embedded as distinct managed resources.
		var icon = Path.GetFullPath(string.Concat(path, "Gui/monkey.ico"));
		Assert.IsTrue(File.Exists(icon), $"test icon missing at {icon}");
		var iconRelative = @"Gui\monkey.ico";
		var (arrIcon, codeIcon, _) = ch.CompileCodeToByteArray(
			$"#App {{ Icon: \"{iconRelative}\" }}\n#TrayIcon \"{iconRelative}\", 1\nx := 1\n",
			"app-icon", null, true, ScriptCompilationOutput.Assembly, includeDirOverride: path);
		Assert.That(arrIcon, Is.Not.Null, codeIcon);
		var iconAsm = Assembly.Load(arrIcon);
		using var iconRes = iconAsm.GetManifestResourceStream("Keysharp.App.ico");
		Assert.That(iconRes, Is.Not.Null, "the #App icon must be embedded as a managed resource");
		Assert.That(iconRes.Length, Is.EqualTo(new FileInfo(icon).Length), "the embedded icon must be the declared file");
		using var trayRes = iconAsm.GetManifestResourceStream("Keysharp.App.Tray.ico");
		Assert.That(trayRes, Is.Not.Null, "the #TrayIcon payload must be embedded as its own managed resource");
		var iconManifest = EmbeddedManifest(iconAsm);
		Assert.That((iconManifest?.Icon, iconManifest?.TrayIcon, iconManifest?.TrayIconNumber),
			Is.EqualTo(("Gui/monkey.ico", "Gui/monkey.ico", (long?)1)), "the manifest names sources relative to the script");

		// Blocks and duplicate keys are applied in source order. Files: [] clears an earlier payload, while scalar
		// concatenation uses AHK's boolean spelling.
		var lastWinsSource = "#App { Title: \"first\", Files: [\"directive-misc.ahk\"] }\n"
			+ "#App { Title: \"second\", Files: [] }\n"
			+ "#App { Title: \"third\", Title: true . false . -2, Version: \"0.65534.2.3\", DesktopEntry: \"example.product\" }\n"
			+ "x := 1\n";
		var (arrLast, codeLast, lastCompilation) = ch.CompileCodeToByteArray(lastWinsSource, "app-last",
			emitCode: true, output: ScriptCompilationOutput.Executable, includeDirOverride: path);
		Assert.That(arrLast, Is.Not.Null, codeLast);
		Assert.IsEmpty(lastCompilation.Manifest.FileSources);
		Assert.That(lastCompilation.Manifest.DesktopEntry, Is.EqualTo("example.product"));
		var lastAsm = Assembly.Load(arrLast);
		Assert.That(lastAsm.GetManifestResourceNames().Any(n => n.StartsWith(AppManifest.FileResourcePrefix, StringComparison.Ordinal)), Is.False);
		var lastManifest = EmbeddedManifest(lastAsm);
		Assert.That((lastManifest?.Title, lastManifest?.DesktopEntry), Is.EqualTo(("10-2", "example.product")));
		Assert.IsEmpty(lastManifest.Files);
		Assert.That(lastManifest.TrayIcon, Is.Null);

		// A script with no manifest keys or canonical manifest directives embeds no manifest at all.
		var (arrNone, codeNone, _) = ch.CompileCodeToByteArray("x := 1\n", "app-none", null, true, ScriptCompilationOutput.Assembly);
		Assert.That(arrNone, Is.Not.Null, codeNone);
		Assert.IsNull(EmbeddedManifest(Assembly.Load(arrNone)), "a manifest-less script must not carry an empty manifest");
	}

	private static AppManifest EmbeddedManifest(Assembly artifact)
	{
		using var stream = artifact.GetManifestResourceStream(CompiledUnitFormat.ResourceName);
		return AppManifest.FromBinary(CompiledUnitFormat.Read(stream).Application.Manifest, artifact.GetManifestResourceStream, "The artifact's manifest");
	}

	[Test, Category("Directives")]
	public void TrayIcon()
	{
		static (Keysharp.Compilation.Syntax.Lowerer lowerer, string errors) Lower(string source, string root)
		{
			var (program, parseDiagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source, root);

			if (parseDiagnostics.Count > 0)
				return (null, string.Join("; ", parseDiagnostics));

			var lowerer = new Keysharp.Compilation.Syntax.Lowerer();
			_ = lowerer.Build(program, "tray-icon-directive", includeDir: root);
			return (lowerer, string.Join("; ", lowerer.Diagnostics));
		}

		static Keysharp.Compilation.Syntax.Lowerer Accepts(string source, string root)
		{
			var (lowerer, errors) = Lower(source, root);
			Assert.IsEmpty(errors, $"valid #TrayIcon rejected: {source.Replace("\n", "\\n")}");
			return lowerer;
		}

		static void Rejects(string source, string root, string expected)
		{
			var (_, errors) = Lower(source, root);
			Assert.IsTrue(errors.Contains(expected, StringComparison.OrdinalIgnoreCase),
				$"expected '{expected}' for {source.Replace("\n", "\\n")} but got: {(errors.Length == 0 ? "no diagnostic" : errors)}");
		}

		var root = Path.Combine(Path.GetTempPath(), "keysharp-tray-directive-" + Guid.NewGuid().ToString("N"));

		try
		{
			Directory.CreateDirectory(root);
			const string logicalIcon = "tray,icon.ico";
			File.Copy(Path.GetFullPath(string.Concat(path, "Gui/monkey.ico")), Path.Combine(root, logicalIcon));

			var ordinal = Accepts($"#TrayIcon \"{logicalIcon}\", 2\nx := 1\n", root).Manifest;
			Assert.That(ordinal.TrayIcon, Is.EqualTo(logicalIcon));
			Assert.That(ordinal.TrayIconNumber, Is.EqualTo(2L));
			Assert.IsNull(ordinal.TrayIconResource);
			Assert.IsNotEmpty(ordinal.TrayIconBytes);

			var resourceId = Accepts($"#TrayIcon \"{logicalIcon}\", -14\nx := 1\n", root).Manifest;
			Assert.That(resourceId.TrayIconNumber, Is.EqualTo(-14L));

			// Build a real managed-resource DLL so this exercises the string selector rather than assuming one of
			// Keysharp's implementation assemblies happens to expose a particular .resx key.
			var managedPath = Path.Combine(root, "managed-icons.dll");
			byte[] managedResources;
			using (var resourceStream = new MemoryStream())
			{
				using (var writer = new System.Resources.ResourceWriter(resourceStream))
				{
					writer.AddResource("ApplicationIcon", File.ReadAllBytes(Path.Combine(root, logicalIcon)));
					writer.Generate();
				}

				managedResources = resourceStream.ToArray();
			}

			var managedCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
				"ManagedIcons",
				[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("internal sealed class IconMarker { }")],
				[Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
				new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
					Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
			using (var managedOutput = File.Create(managedPath))
			{
				var emitted = managedCompilation.Emit(managedOutput, manifestResources:
				[
					new Microsoft.CodeAnalysis.ResourceDescription("ManagedIcons.resources",
						() => new MemoryStream(managedResources, writable: false), isPublic: true)
				]);
				Assert.IsTrue(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
			}

			var managed = Accepts("#TrayIcon \"managed-icons.dll\", \"ApplicationIcon\"\nx := 1\n", root).Manifest;
			Assert.That(managed.TrayIconResource, Is.EqualTo("ApplicationIcon"));
			Assert.IsNull(managed.TrayIconNumber);

			var restoredFromSuppressed = Accepts("#NoTrayIcon\n#TrayIcon\nx := 1\n", root).Manifest;
			Assert.IsNull(restoredFromSuppressed.TrayIcon);
			Assert.IsNull(restoredFromSuppressed.NoTrayIcon);
			Assert.IsNull(restoredFromSuppressed.TrayIconBytes);

			var suppressedLast = Accepts("#TrayIcon\n#NoTrayIcon\nx := 1\n", root).Manifest;
			Assert.That(suppressedLast.NoTrayIcon, Is.True);
			Assert.IsNull(suppressedLast.TrayIcon);

			var customLast = Accepts($"#NoTrayIcon\n#TrayIcon \"{logicalIcon}\"\nx := 1\n", root).Manifest;
			Assert.That(customLast.TrayIcon, Is.EqualTo(logicalIcon));
			Assert.IsNull(customLast.NoTrayIcon);

			var restoredLast = Accepts($"#TrayIcon \"{logicalIcon}\", 1\n#TrayIcon\nx := 1\n", root).Manifest;
			Assert.IsNull(restoredLast.TrayIcon);
			Assert.IsNull(restoredLast.TrayIconNumber);
			Assert.IsNull(restoredLast.TrayIconResource);

			// Load-time directives are lexical, even in AST containers whose normal lowering order differs.
			var conditionalOrder = Accepts("if true {\n#NoTrayIcon\n} else {\n#TrayIcon\n}\nx := 1\n", root).Manifest;
			Assert.IsNull(conditionalOrder.NoTrayIcon);
			var classOrder = Accepts("class C {\n#NoTrayIcon\nM() {\n#TrayIcon\n}\n}\nx := 1\n", root).Manifest;
			Assert.IsNull(classOrder.NoTrayIcon);

			// A directive contributed by an include still resolves its source against the main program root.
			var includeDirectory = Path.Combine(root, "included");
			Directory.CreateDirectory(includeDirectory);
			File.WriteAllText(Path.Combine(includeDirectory, "tray.ahk"), $"#TrayIcon \"{logicalIcon}\"\n");
			var included = Accepts("#Include \"included/tray.ahk\"\nx := 1\n", root).Manifest;
			Assert.That(included.TrayIcon, Is.EqualTo(logicalIcon));
			Assert.IsNotEmpty(included.TrayIconBytes);

#if WINDOWS
			// Exercise the selector against real native module resources rather than merely retaining it beside an .ico.
			var nativeOrdinal = Accepts("#TrayIcon \"shell32.dll\", 2\nx := 1\n", Environment.SystemDirectory).Manifest;
			Assert.That(nativeOrdinal.TrayIconNumber, Is.EqualTo(2L));
			Assert.IsNotEmpty(nativeOrdinal.TrayIconBytes);
			var nativeResource = Accepts("#TrayIcon \"user32.dll\", -32512\nx := 1\n", Environment.SystemDirectory).Manifest;
			Assert.That(nativeResource.TrayIconNumber, Is.EqualTo(-32512L));
			Assert.IsNotEmpty(nativeResource.TrayIconBytes);
#endif

			Rejects("#TrayIcon *\nx := 1\n", root, "bare #TrayIcon");
			Rejects($"#TrayIcon \"{logicalIcon}\", 0\nx := 1\n", root, "non-zero integer");
			Rejects($"#TrayIcon \"{logicalIcon}\", Keysharp.ico\nx := 1\n", root, "quoted managed-resource name");
			Rejects($"#TrayIcon \"{logicalIcon}\", 1, 2\nx := 1\n", root, "at most 2 arguments");
			Rejects($"#TrayIcon \"{Path.GetFullPath(Path.Combine(root, logicalIcon))}\"\nx := 1\n", root,
				"relative to the main program root");
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void Include() => Assert.IsTrue(TestScript("directive-include", false));

	[Test, Category("Directives")]
	public void IncludeSearchPaths()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-include-search-" + Guid.NewGuid().ToString("N"));
		var previousPath = Environment.GetEnvironmentVariable("AhkLibPath");
		var files = new (string Name, string Source)[]
		{
			("main.ahk", $$"""
				#NoTrayIcon
				#ErrorStdOut
				#Warn All, StdOut
				#Include "{{Path.Combine(path, "Lib", "assert.ahk")}}"
				#Include <Group_Item_Action>
				#Include <Choose_Full>
				#Include <Suffix>
				#Include "Nested/Importer.ahk"
				#Include <After>
				ReadLocal() {
				    #Requires AutoHotkey v2.1-alpha.35
				    #Include <LocalInFunction>
				    return LocalValue
				}
				class Holder {
				    #Requires AutoHotkey v2.1-alpha.35
				}
				#Include <CallableAfter>
				AssertEq(GroupValue, 1, A_LineNumber)
				AssertEq(ChooseValue, 2, A_LineNumber)
				AssertEq(SuffixValue, 3, A_LineNumber)
				AssertEq(NestedValue, 4, A_LineNumber)
				AssertEq(AfterValue, 5, A_LineNumber)
				AssertEq(ReadLocal(), 6, A_LineNumber)
				AssertEq(CallableValue, 7, A_LineNumber)
				FallbackLoaded := 0
				#Requires AutoHotkey v2.1-alpha.35
				#Include "Nested/Latest.ahk"
				#Include <Exact.data>
				#Include <ModernSuffix>
				#Include *i <Modern_Fallback>
				AssertEq(NearestValue, 8, A_LineNumber)
				AssertEq(ExactValue, 9, A_LineNumber)
				AssertEq(ModernValue, 10, A_LineNumber)
				AssertEq(FallbackLoaded, 0, A_LineNumber)
				if true {
				    #Requires AutoHotkey v2.0
				    #Include <InsideBlock>
				}
				#Include <AfterBlock>
				AssertEq(InsideBlockValue, 11, A_LineNumber)
				AssertEq(AfterBlockValue, 12, A_LineNumber)
				if true {
				    #Requires AutoHotkey v2.0
				    #Include "Nested/Close.ahk"
				#Include <AfterClose>
				AssertEq(AfterCloseValue, 13, A_LineNumber)
				FileAppend "pass", "*"
				"""),
			("Lib/Group_Item.ahk", "GroupValue := 1\n"),
			("Lib/Group.ahk", "GroupValue := -1\n"),
			("Lib/Choose.ahk", "ChooseValue := -2\n"),
			("Libraries/Choose_Full.ahk", "ChooseValue := 2\n"),
			("Suffix", "SuffixValue := -3\n"),
			("Lib/Suffix.ahk", "SuffixValue := 3\n"),
			("Nested/Importer.ahk", "#Include <NestedChoice>\n#Requires AutoHotkey v2.1-alpha.35\n"),
			("Nested/NestedChoice", "NestedValue := -4\n"),
			("Nested/Lib/NestedChoice.ahk", "NestedValue := -4\n"),
			("Lib/NestedChoice.ahk", "NestedValue := 4\n"),
			("After", "AfterValue := -5\n"),
			("Lib/After.ahk", "AfterValue := 5\n"),
			("LocalInFunction", "LocalValue := 6\n"),
			("Lib/LocalInFunction.ahk", "LocalValue := -6\n"),
			("CallableAfter", "CallableValue := -7\n"),
			("Lib/CallableAfter.ahk", "CallableValue := 7\n"),
			("Nested/Latest.ahk", "#Include <Nearest>\n"),
			("Nested/Nearest", "NearestValue := 8\n"),
			("Lib/Nearest.ahk", "NearestValue := -8\n"),
			("Exact.data", "ExactValue := 9\n"),
			("Lib/Exact.data.ahk", "ExactValue := -9\n"),
			("ModernSuffix.ahk", "ModernValue := 10\n"),
			("Lib/ModernSuffix.ahk", "ModernValue := -10\n"),
			("Lib/Modern.ahk", "FallbackLoaded := 1\n"),
			("InsideBlock", "InsideBlockValue := -11\n"),
			("Lib/InsideBlock.ahk", "InsideBlockValue := 11\n"),
			("AfterBlock", "AfterBlockValue := 12\n"),
			("Lib/AfterBlock.ahk", "AfterBlockValue := -12\n"),
			// A brace which another file closes is not closed in this one, so the directive lasts to its end.
			("Nested/Close.ahk", "}\n"),
			("AfterClose", "AfterCloseValue := -13\n"),
			("Lib/AfterClose.ahk", "AfterCloseValue := 13\n"),
		};
		try
		{
			foreach (var (name, source) in files)
			{
				var file = Path.Combine(root, name);
				_ = Directory.CreateDirectory(Path.GetDirectoryName(file));
				File.WriteAllText(file, "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n" + source);
			}
			Environment.SetEnvironmentVariable("AhkLibPath", "Libraries");
			var output = RunScript(Path.Combine(root, "main.ahk"), "include_search_paths", true, false);
			Assert.That(output.Trim(), Is.EqualTo("pass"), output);
		}
		finally
		{
			Environment.SetEnvironmentVariable("AhkLibPath", previousPath);
			try { Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void Defines() => Assert.IsTrue(TestScript("directive-defines", true));

	[Test, Category("Directives")]
	public void Misc() => Assert.IsTrue(TestScript("directive-misc", false));

	// A positional setting belongs to its module within its file, whatever the order of the imports. Calls use the owning
	// file's settings and later changes, and only #Startup's changes seed another file's declarations.
	[TestCase("first", "second"), TestCase("second", "first"), Category("Directives"), Category("Internal")]
	public void ModuleDeclarationSettings(string earlier, string later)
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-declaration-settings-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);
		try
		{
			const string header = "#Warn All, StdOut\n#Warn StdOut\n";
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(main, "#NoTrayIcon\n#ErrorStdOut\n" + header + $$"""
				#Import Ks { A_MaxThreadsBuffer, A_MaxThreadsPerHotkey }
				#Startup A_MaxThreadsPerHotkey := 2
				#Startup Hotstring("P4")
				#InputLevel 50
				#MaxThreadsPerHotkey 3
				#MaxThreadsBuffer true
				#UseHook
				#SuspendExempt
				#Hotstring X
				#HotIf true
				^!+F13::return
				:X0:kszqmain::a
				#Import Other
				#Import "{{earlier}}" as Earlier
				#Import "{{later}}" as Later
				Hotkey("^!+F17", (*) => 0)
				Module.Import("__Main:Owned").MakeOwned()
				MakeAhk()
				A_MaxThreadsPerHotkey := 5
				A_MaxThreadsBuffer := false
				Hotstring("P8")
				Module.Import("Reopen")
				Hotkey("^!+F18", (*) => 0)
				Module.Import("Startup")
				Module.Import("AfterStartup")
				Hotkey("^!+F19", (*) => 0)

				#Module Other
				^!+F14::return
				::kszqother::b
				#InputLevel 7
				Hotkey("^!+F15", (*) => 0)

				#Module __Main
				^!+F16::return
				""");
			// Both files declare in each module before setting it, so neither passes whatever the other left.
			string Contributor(string name, string keys) => header + $"""
				#Module __Main
				{keys}F13::return
				::kszq{name}text::[
				#HotIf true
				#InputLevel 9
				#MaxThreadsPerHotkey 4
				#MaxThreadsBuffer true
				#UseHook
				#SuspendExempt
				#Hotstring X P9
				{keys}F14::return
				::kszq{name}code::return
				#Module __Main:Owned
				{keys}F15::return
				#InputLevel 8
				#MaxThreadsPerHotkey 6
				#Module AHK
				{keys}F16::return
				#InputLevel 8
				#MaxThreadsPerHotkey 6
				#Module __Main
				{keys}F17::return

				""";
			File.WriteAllText(Path.Combine(root, "first.ahk"), Contributor("first", "^!#")
				+ "#Module __Main:Owned\nMakeOwned() => Hotkey(\"^!+F20\", (*) => 0)\n"
				+ "#Module AHK\nMakeAhk() => Hotkey(\"^!+F21\", (*) => 0)\n");
			File.WriteAllText(Path.Combine(root, "second.ahk"), Contributor("second", "^+#"));
			File.WriteAllText(Path.Combine(root, "Reopen.ahk"), header + "#Module __Main\n^!+F22::return\n::kszqruntime::[\n");
			File.WriteAllText(Path.Combine(root, "Startup.ahk"), header + "#Module __Main\n#Startup A_MaxThreadsBuffer := true\n^!+F23::return\n");
			File.WriteAllText(Path.Combine(root, "AfterStartup.ahk"), header + "#Module __Main\n^!+F24::return\n");
			var request = new ScriptCompileRequest { ScriptPath = main, CompilationName = "declaration-settings", Output = ScriptCompilationOutput.InMemory };
			var compilation = new CompilerComponent().Compile(request);
			Assert.That(compilation.CompiledGraph, Is.Not.Null, compilation.ErrorText);
			// As a launcher does, so Module.Import can compile against what the script loaded.
			ScriptExecutionState.SourcePath = main;
			ScriptExecutionState.CompileRequest = request;
			ScriptExecutionState.Assembly = CompiledUnitLoader.Load(compilation.CompiledGraph, isCompiled: false);
			var program = CompiledUnitLoader.EntryProgram(ScriptExecutionState.Assembly);
			// The startup phases alone, as an exit would remove the hotkeys to inspect.
			InvokeCompiledScript(() =>
			{
				_ = new Script(program);
				_ = Script.TheScript.Units.AutoExecSection();
			});

			void Check(string name, long level, uint threads, bool buffer, bool hook, bool exempt, bool condition = false)
			{
				var hotkey = s.HotkeyData.shk.Single(hotkey => hotkey.Name == name);
				var variant = hotkey.firstVariant;
				Assert.That((variant.inputLevel, variant.maxThreads, variant.maxThreadsBuffer, hotkey.keybdHookMandatory, variant.suspendExempt, variant.hotCriterion != null),
					Is.EqualTo((level, threads, buffer, hook, exempt, condition)), name);
			}
			Check("^!+F13", 50, 3, true, true, true, true);
			Check("^!+F14", 0, 1, false, false, false);
			Check("^!+F15", 7, 1, false, true, false);
			Check("^!+F16", 50, 3, true, true, true, true);
			// Hotkey applies the owning file's settings, but not #SuspendExempt and #HotIf, which only declarations take.
			Check("^!+F17", 50, 3, true, true, false);
			foreach (var keys in new[] { "^!#", "^+#" })
			{
				Check(keys + "F13", 0, 2, false, false, false);
				Check(keys + "F14", 9, 4, true, true, true, true);
				Check(keys + "F15", 0, 1, false, false, false);
				Check(keys + "F16", 0, 1, false, false, false);
				Check(keys + "F17", 9, 4, true, true, true, true);
			}
			// The main script owns __Main's nested modules and AHK, and sets nothing in either.
			Check("^!+F20", 0, 1, false, false, false);
			Check("^!+F21", 0, 1, false, false, false);
			// Run-time changes act on calls and seed no file, while an import's #Startup does both.
			Check("^!+F18", 50, 5, false, true, false);
			Check("^!+F22", 0, 2, false, false, false);
			Check("^!+F23", 0, 2, true, false, false);
			Check("^!+F24", 0, 2, true, false, false);
			Check("^!+F19", 50, 5, true, true, false);

			void CheckHotstring(string text, long level, long priority, string replacement)
			{
				var hotstring = hsm.Hotstrings.ToArray().Single(hotstring => hotstring.str == text);
				Assert.That((hotstring.inputLevel, hotstring.priority, hotstring.replacement), Is.EqualTo((level, priority, replacement)), text);
			}
			CheckHotstring("kszqmain", 50, 4, "a");
			CheckHotstring("kszqother", 0, 0, "b");
			foreach (var name in new[] { "first", "second" })
			{
				CheckHotstring($"kszq{name}text", 0, 4, "[");
				CheckHotstring($"kszq{name}code", 9, 9, null);
			}
			CheckHotstring("kszqruntime", 0, 4, "[");
		}
		finally
		{
			try { Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void SuspendExempt()
	{
		var scriptPath = Path.Combine(path, "directive-misc.ahk");
		var compiler = new CompilerHelper();
		var (assemblyBytes, diagnostics, compilation) = compiler.CompileCodeToByteArray(File.ReadAllText(scriptPath),
			"directive-misc-suspend-exempt", defines: ["SUSPENDEXEMPT_INSPECT"], includeDirOverride: path);
		Assert.That(assemblyBytes, Is.Not.Null, diagnostics);
		ScriptExecutionState.SourcePath = "*";
		ScriptExecutionState.Assembly = CompiledUnitLoader.Load(compilation.CompiledGraph, isCompiled: false);
		var program = CompiledUnitLoader.EntryProgram(ScriptExecutionState.Assembly);
		Assert.That(program, Is.Not.Null);
		// The application's script exists before its startup phases run, as a launch creates it.
		InvokeCompiledScript(() =>
		{
			_ = new Script(program);
			_ = Script.TheScript.Units.AutoExecSection();
		});
		Assert.IsTrue(s.FlowData.suspended);
		Assert.That(s.HotkeyData.shk.Length, Is.EqualTo(6));
		Assert.That(s.HotkeyData.shk[0].Name, Is.EqualTo("F1"));
		Assert.That(s.HotkeyData.shk[1].Name, Is.EqualTo("F2"));
		Assert.That(s.HotkeyData.shk[2].Name, Is.EqualTo("F3"));
		Assert.That(s.HotkeyData.shk[3].Name, Is.EqualTo("F4"));
		Assert.That(s.HotkeyData.shk[4].Name, Is.EqualTo("F6"));
		Assert.That(s.HotkeyData.shk[5].Name, Is.EqualTo("F5"));
		Assert.That(s.HotkeyData.shk[0].firstVariant.maxThreads, Is.EqualTo(150));
		Assert.IsTrue(s.HotkeyData.shk[0].firstVariant.maxThreadsBuffer);
		Assert.IsTrue(s.HotkeyData.shk[0].firstVariant.suspendExempt);
		Assert.IsTrue(s.HotkeyData.shk[1].firstVariant.suspendExempt);
		Assert.That(s.HotkeyData.shk[2].firstVariant.suspendExempt, Is.False);
		Assert.IsTrue(s.HotkeyData.shk[3].firstVariant.suspendExempt);
		Assert.IsTrue(s.HotkeyData.shk[4].firstVariant.suspendExempt);
		Assert.That(s.HotkeyData.shk[5].firstVariant.suspendExempt, Is.False);
		Assert.That(s.HotkeyData.shk[5].firstVariant.inputLevel, Is.EqualTo(50));
		Assert.That(hsm.Hotstrings[0].inputLevel, Is.Zero);
		Assert.That(hsm.Hotstrings[7].inputLevel, Is.EqualTo(50));
		// While suspended, exactly the exempt hotstrings stay enabled.
		bool[] exempt = [true, true, false, false, true, true, true, false, true, false];
		Assert.That(hsm.Hotstrings.Length, Is.EqualTo(exempt.Length));

		for (var i = 0; i < exempt.Length; i++)
		{
			Assert.That(hsm.Hotstrings[i].SuspendExempt, Is.EqualTo(exempt[i]), $"hotstring {i}");
			Assert.That(hsm.Hotstrings[i].suspended == 0, Is.EqualTo(exempt[i]), $"hotstring {i}");
		}

		Assert.That(hsm.enabledCount, Is.EqualTo(6));
		Keysharp.Builtins.Keyboard.Hotstring(":S:dynamic");
		Assert.That(hsm.Hotstrings[7].suspended, Is.Zero);
		Assert.That(hsm.enabledCount, Is.EqualTo(7));
		Keysharp.Builtins.Keyboard.Hotstring(":S0:dynamic");
		Assert.That(hsm.Hotstrings[7].suspended, Is.Not.Zero);
		Assert.That(hsm.enabledCount, Is.EqualTo(6));
#if WINDOWS
		using var suspendItem = new ToolStripMenuItem();
		s.suspendMenuItem = suspendItem;
		try
		{
			Keysharp.Builtins.Flow.Suspend(0);
			Assert.That(suspendItem.Checked, Is.False);
			Keysharp.Builtins.Flow.Suspend(1);
			Assert.IsTrue(suspendItem.Checked);
		}
		finally
		{
			s.suspendMenuItem = null;
		}
#endif
	}

	[Test, Category("Directives"), Category("Internal")]
	public void SuspendExemptModuleOrder()
	{
		const string source = "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#NoTrayIcon\n#SuspendExempt true\n#HotIf true\nF1::return\n"
			+ "#import \"module_suspend_exempt_target\"\n#Module Tail\nF3::return\n"
			+ "#SuspendExempt true\n#HotIf true\nF5::return\n#Module __Main\nF6::return\n"
			+ "#Module Tail\nF7::return\n#SuspendExempt false\n#HotIf\nF8::return\n";
		var compiler = new CompilerHelper();
		var (assemblyBytes, diagnostics, compilation) = compiler.CompileCodeToByteArray(source,
			"directive-suspend-exempt-modules", includeDirOverride: path);
		Assert.That(assemblyBytes, Is.Not.Null, diagnostics);
		ScriptExecutionState.SourcePath = "*";
		ScriptExecutionState.Assembly = CompiledUnitLoader.Load(compilation.CompiledGraph, isCompiled: false);
		var program = CompiledUnitLoader.EntryProgram(ScriptExecutionState.Assembly);
		Assert.That(program, Is.Not.Null);
		object leftCriterion = null;
		InvokeCompiledScript(() =>
		{
			_ = new Script(program);
			_ = Script.TheScript.Units.AutoExecSection();
			leftCriterion = Script.TheScript.Threads.CurrentThread.hotCriterion;
		});
		// No module's last #HotIf reaches the next module or the module bodies.
		Assert.That(leftCriterion, Is.Null);
		var hotkeys = Script.TheScript.HotkeyData.shk;
		Assert.That(hotkeys.Length, Is.EqualTo(8));
		var variants = hotkeys.ToDictionary(hotkey => hotkey.Name, hotkey => hotkey.firstVariant);
		foreach (var key in new[] { "F1", "F2", "F5", "F6", "F7" })
			Assert.IsTrue(variants[key].suspendExempt, key);
		foreach (var key in new[] { "F3", "F4", "F8" })
			Assert.That(variants[key].suspendExempt, Is.False, key);
		Assert.That(variants["F1"].hotCriterion, Is.Not.Null);
		Assert.That(variants["F6"].hotCriterion, Is.SameAs(variants["F1"].hotCriterion));
		Assert.That(variants["F5"].hotCriterion, Is.Not.Null);
		Assert.That(variants["F7"].hotCriterion, Is.SameAs(variants["F5"].hotCriterion));
		foreach (var key in new[] { "F2", "F3", "F4", "F8" })
			Assert.That(variants[key].hotCriterion, Is.Null, key);
	}

	[Test, Category("Directives")]
	public void ConditionalErrors()
	{
		// Every case below used to be accepted silently, and each one silently changed which code compiled:
		// a condition the grammar does not cover was dropped (taking the wrong branch), an unmatched #if
		// swallowed the rest of the file, and a stray/duplicate #else..#endif was ignored outright.
		static string Diag(string src) => string.Join("; ", Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(src).diagnostics);

		static void Rejects(string src, string expect)
		{
			var d = Diag(src);
			Assert.IsTrue(d.Contains(expect, StringComparison.OrdinalIgnoreCase),
				$"expected '{expect}' for {src.Replace("\n", "\\n")} but got: {(d.Length == 0 ? "no diagnostic at all" : d)}");
		}

		// Conditions outside the supported grammar. defined() and == are the dangerous ones: they look like C
		// but evaluated to a silent false/true, so the wrong branch compiled with nothing to notice it by.
		Rejects("#if defined(WINDOWS)\nx:=1\n#endif\n", "unexpected '('");
		Rejects("#if WINDOWS == 0\nx:=1\n#endif\n", "unexpected '=='");
		Rejects("#if\nx:=1\n#endif\n", "requires a condition");
		Rejects("#if (WINDOWS\nx:=1\n#endif\n", "missing ')'");
		Rejects("#if !\nx:=1\n#endif\n", "incomplete");
		// A dead branch's condition is validated too, so a typo is caught on every platform and not just on
		// the one that happens to take the branch.
		Rejects("#if WINDOWS\nx:=1\n#elif defined(LINUX)\nx:=2\n#endif\n", "unexpected '('");

		// #Else/#EndIf take no condition. Swallowing one silently compiled the block on every platform: `#else OSX`
		// reads as "the OSX case" but is just #else.
		Rejects("#if LINUX\nx:=1\n#else OSX\nx:=2\n#endif\n", "#else takes no condition");
		Rejects("#if WINDOWS\nx:=1\n#endif WINDOWS == 1\n", "#endif takes no condition");

		// Conditions are evaluated even in dead branches, so an unbounded recursion there used to kill the process
		// with an uncatchable StackOverflowException instead of reporting anything.
		Rejects($"#if LINUX\n#if {new string('(', 5000)}WINDOWS{new string(')', 5000)}\nx:=1\n#endif\n#endif\n", "nested too deeply");

		// Unbalanced blocks.
		Rejects("#if WINDOWS\nx:=1\n", "without a matching #EndIf");
		Rejects("#if LINUX\nx:=1\n", "without a matching #EndIf");
		Rejects("#endif\n", "#EndIf without a matching #If");
		Rejects("#else\n#endif\n", "#Else without a matching #If");
		Rejects("#elif WINDOWS\n#endif\n", "#ElIf without a matching #If");
		Rejects("#if LINUX\n#else\n#else\n#endif\n", "duplicate #Else");
		Rejects("#if LINUX\n#else\n#elif WINDOWS\n#endif\n", "#ElIf after #Else");

		// Valid forms must still compile: the whole point is to reject only what was already broken.
		foreach (var ok in new[]
		{
			"#if WINDOWS\nx:=1\n#elif LINUX\nx:=2\n#else\nx:=3\n#endif\n",
			"#if (((WINDOWS || LINUX || OSX) && 1))\nx:=1\n#endif\n",
			"#if !NOT_DEFINED_ANYWHERE\nx:=1\n#endif\n",
			"#if WINDOWS and not LINUX\nx:=1\n#endif\n",
			"x := (\n#if WINDOWS\n1\n#else\n2\n#endif\n)\n",       // a block may split one statement
			"#if WINDOWS\n#if LINUX\nx:=1\n#else\nx:=2\n#endif\n#endif\n",
		})
			Assert.IsEmpty(Diag(ok), "valid conditional rejected: " + ok.Replace("\n", "\\n"));
	}

	[Test, Category("Directives")]
	public void WarnExperimental()
	{
		static string[] Warnings(string source)
		{
			var (program, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source);
			Assert.IsEmpty(diagnostics);
			var lowerer = new Keysharp.Compilation.Syntax.Lowerer();
			Assert.That(lowerer.Build(program, "Experimental"), Is.Not.Null);
			Assert.IsEmpty(lowerer.Diagnostics);
			return lowerer.CompileWarnings.ToArray();
		}

		const string imports = "#Import Ks { Audio, Image, Monitor, Clr, Overlay }\n";
		var warnings = Warnings("#Warn Experimental\n" + imports);
		Assert.That(warnings.Length, Is.EqualTo(5));
		foreach (var name in new[] { "Audio", "Image", "Monitor", "Clr", "Overlay" })
			Assert.IsTrue(warnings.Any(w => w.Contains(name + " is experimental")));
		Assert.IsEmpty(Warnings(imports));
		Assert.That(Warnings("#Warn All, StdOut\n" + imports).Length, Is.EqualTo(5));
		Assert.IsEmpty(Warnings(imports + "#Warn All, StdOut\n#Warn Experimental, Off\n"));
		Assert.That(Warnings("#Warn Experimental\n#Import Ks { Image, Image as Picture }\n").Length, Is.EqualTo(1));
		Assert.That(Warnings("#Warn Experimental\n#Import Ks { * }\nx := Image\n").Length, Is.EqualTo(1));
		Assert.IsEmpty(Warnings("#Warn Experimental\n#Import Ks { * }\nclass Image {}\nx := Image\n"));
	}

	[Test, Category("Directives")]
	public void WarningNonFatal()
	{
		// #Warning is #Error's non-fatal sibling: reported at compile time, but the build still produces a unit.
		static (object unit, string[] diags, string[] warns) Lower(string src)
		{
			var (prog, parseDiags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(src);
			Assert.IsEmpty(parseDiags, "unexpected parse diagnostics: " + string.Join("; ", parseDiags));
			var lowerer = new Keysharp.Compilation.Syntax.Lowerer();
			var unit = lowerer.Build(prog, "Test");
			return (unit, lowerer.Diagnostics.ToArray(), lowerer.CompileWarnings.ToArray());
		}

		var w = Lower("#Warning untested on macOS\nx := 1\n");
		Assert.That(w.unit, Is.Not.Null, "#Warning must not abort the compile");
		Assert.IsEmpty(w.diags, "#Warning must not produce an error");
		Assert.That(w.warns.Length, Is.EqualTo(1), "expected exactly one warning");
		// Positioned like any other diagnostic, so it points at the directive rather than the top of the script.
		Assert.That(w.warns[0], Is.EqualTo("1:1: untested on macOS"));
		Assert.That(Lower("x := 1\ny := 2\n#Warning on line three\n").warns[0], Is.EqualTo("3:1: on line three"));

		// The message is free-form English text, captured verbatim: commas do not separate arguments, and an
		// apostrophe or a brace is literal. Lexed as code instead, "don't" is an unterminated string and a lone
		// "{" swallows every following line — silently, since #Warning does not fail the build.
		Assert.That(Lower("#Warning a, b, c\n").warns[0], Is.EqualTo("1:1: a, b, c"));
		Assert.That(Lower("#Warning don't use this\nx := 1\n").warns[0], Is.EqualTo("1:1: don't use this"));

		var brace = Lower("#Warning fix the { in ParseFoo\nx := 1\ny := 2\n");
		Assert.That(brace.warns[0], Is.EqualTo("1:1: fix the { in ParseFoo"));
		Assert.IsEmpty(brace.diags, "a brace in the message must not consume the rest of the script");

		// A bare #Warning still says something rather than emitting an empty line.
		Assert.That(Lower("#Warning\n").warns[0], Is.EqualTo("1:1: #Warning directive"));

		// Conditional compilation applies: a warning in a dead branch never fires. The symbol has to be one no
		// host ever defines — a platform symbol is live when the suite runs on that platform, so the branch is
		// only dead on the other ones. KEYSHARP is the control: always defined, so that branch must still warn.
		Assert.IsEmpty(Lower("#if KEYSHARP_NO_SUCH_SYMBOL\n#Warning dead\n#endif\nx := 1\n").warns,
			"a #Warning inside an excluded branch must not be reported");
		Assert.That(Lower("#if KEYSHARP\n#Warning live\n#endif\nx := 1\n").warns[0], Is.EqualTo("2:1: live"));

		// Control: #Error remains fatal, and does not land in Warnings.
		var e = Lower("#Error nope\nx := 1\n");
		Assert.IsNull(e.unit, "#Error must abort the compile");
		Assert.IsNotEmpty(e.diags, "#Error must produce an error");
		Assert.IsEmpty(e.warns);
	}

	[TestCase("\u0001"), TestCase("\u0001not,a-number\u0004"), TestCase("\u00010\u0004")]
	[TestCase("\u000199999999999,1\u0004"), TestCase("\u0002999,name\u0004")]
	[TestCase("\u00030,1,1\u0004"), TestCase("\u00050,-1,name\u0004")]
	[Category("Directives")]
	public void DiagnosticMarkers(string marker)
	{
		const string header = "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n";
		var message = "before" + marker + "after";
		var compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
		var warning = compiler.Compile(new ScriptCompileRequest
		{
			SourceText = header + "#Warning " + message + "\n", Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(warning.Success, Is.True, warning.ErrorText);
		Assert.That(warning.WarningText, Does.Contain(message));
		var error = compiler.Compile(new ScriptCompileRequest
		{
			SourceText = header + "#Error " + message + "\n", Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(error.Success, Is.False);
		Assert.That(error.ErrorText, Does.Contain(message));
		Assert.That(error.ErrorText, Does.Not.Contain("Stack trace:"));
	}

	[Test, Category("Directives")]
	public void DefineSwitch()
	{
		// Symbols belong to a compilation, not to the process: they are passed down to the parse rather than read
		// from ambient state, so a nested compile (Ks.RunScript) can choose its own.
		var script = Path.GetTempFileName();

		try
		{
			File.WriteAllText(script, "x := 1\n");

			static bool BranchTaken(string symbol, params string[] defines)
			{
				// The #if body is a syntax error, so it compiles cleanly only when the branch is excluded.
				var (_, diags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics($"#if {symbol}\n}} }} }}\n#endif\n", null, null, defines);
				return diags.Count > 0;
			}

			Assert.That(BranchTaken("FEATURE_X"), Is.False, "an undefined symbol should be false");
			Assert.IsTrue(BranchTaken("FEATURE_X", "FEATURE_X"), "a supplied symbol should be true");
			Assert.IsTrue(BranchTaken("feature_x", "FEATURE_X"), "symbols are case-insensitive, like #Define");
			Assert.That(BranchTaken("FEATURE_Y", "FEATURE_X"), Is.False, "only the supplied symbol should be defined");

			// The switch itself: accepted forms, comma lists, and rejection of a value-looking argument. The
			// parsed symbols ride on the command, like every other switch — nothing is published process-wide.
			// "/" is a switch prefix on Windows only: elsewhere a leading "/" begins an absolute path, so just the
			// AutoHotkey-compatible run options (/force, /restart, ...) are matched there, and --define is a
			// Keysharp addition rather than one of those.
			var forms = new List<string> { "--define:A_SYM", "-define:A_SYM" };
#if WINDOWS
			forms.Add("/define:A_SYM");
#endif

			foreach (var form in forms)
			{
				var cmd = Keysharp.Internals.Scripting.Runner.Parse([form, script]);
				Assert.IsNull(cmd.ErrorText, $"{form} should parse; got: {cmd.ErrorText}");
				Assert.Contains("A_SYM", cmd.Defines, $"{form} should define A_SYM");
			}

#if !WINDOWS
			// The other half of that rule: the slash spelling must NOT be swallowed as a switch where it is a
			// legitimate path, otherwise a script named like a switch could never be run.
			Assert.IsEmpty(Keysharp.Internals.Scripting.Runner.Parse(["/define:A_SYM", script]).Defines,
				"/define: must not be treated as a switch on a platform where it is a valid path");
#endif

			// A comma list and a repeated switch both accumulate.
			var multi = Keysharp.Internals.Scripting.Runner.Parse(["--define:P,Q", "--define:R", script]);
			foreach (var sym in new[] { "P", "Q", "R" })
				Assert.Contains(sym, multi.Defines, $"{sym} should be defined");

			// One command line's symbols cannot reach another.
			Assert.IsEmpty(Keysharp.Internals.Scripting.Runner.Parse([script]).Defines,
				"a command line without --define should carry no symbols");

			// A compiled script keeps launch symbols for source modules it imports at runtime.
			Assert.That(Keysharp.Internals.Scripting.Runner.Parse(["--define:X", "--asm", script]).Defines,
				Is.EqualTo(new[] { "X" }), "runtime imports inherit the compiled launch's symbols");

			// Symbols carry no value, so a name that could never be written in an #if is rejected outright
			// rather than defining something unusable. A colon-less --define is a typo, not a script name.
			foreach (var bad in new[] { "--define:FOO=1", "--define:9BAD", "--define:has space", "--define:a-b", "--define" })
			{
				var cmd = Keysharp.Internals.Scripting.Runner.Parse([bad, script]);
				Assert.That(cmd.ErrorText, Is.Not.Null, $"{bad} should be rejected");
				Assert.IsTrue(cmd.ErrorText.Contains("--define", StringComparison.Ordinal), $"{bad} should name the switch; got: {cmd.ErrorText}");
			}
		}
		finally
		{
			try
			{ File.Delete(script); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void HotIfCriterionIsAnExpression()
	{
		// A `#HotIf` criterion is an expression. At statement level a trailing primary chain is a zero-arg
		// call, which would invoke `Probe.Running` and `MyFlag` instead of reading them, while a criterion
		// that really is a call must still be called. Asserted on the generated C# (emitCode: true) because
		// firing a hotkey needs the hook and focus.
		static string Compile(string src)
		{
			var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(src, "hotiftest", null, true, ScriptCompilationOutput.InMemory);
			Assert.That(arr, Is.Not.Null, code);
			return code;
		}

		var code = Compile("class Probe {\n\tstatic Running := false\n}\n"
						   + "global MyFlag := false\n"
						   + "#HotIf Probe.Running\n*F13::return\n#HotIf\n"
						   + "#HotIf MyFlag\n*F14::return\n#HotIf\n"
						   + "#HotIf IsOn()\n*F15::return\n#HotIf\n"
						   + "IsOn() => 1\n");

		// A class static is read, not invoked.
		Assert.IsTrue(code.Contains("GetPropertyValue(probe, \"Running\")"),
					  "a `Class.Prop` criterion must read the property; generated:\n" + code);
		Assert.That(code.Contains("Invoke(probe, \"Running\")"),
					   Is.False,
					   "a `Class.Prop` criterion must not be invoked as a method; generated:\n" + code);
		// A plain variable is its own value, not something to call. A call lowers to the call form, which
		// names no member (see Script.InvokeOrNull).
		Assert.That(code.Contains("Invoke(myflag, null)"),
					   Is.False,
					   "a bare-variable criterion must not be called; generated:\n" + code);
		// A criterion that really is a call still is one.
		Assert.IsTrue(code.Contains("Invoke(ison, null)"),
					  "a `Func()` criterion must still be called; generated:\n" + code);
	}

	[Test, Category("Directives")]
	public void CompilationDefines()
	{
		// Symbols are an argument to a compilation, not process state, so two compiles in the same process can
		// disagree — which is what lets Ks.RunScript compile a nested script with its own set. Asserted on the
		// generated C# (emitCode: true) so nothing has to run.
		static string Compile(string src, params string[] defines)
		{
			var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(src, "definetest", null, true, ScriptCompilationOutput.InMemory, defines);
			Assert.That(arr, Is.Not.Null, code);
			return code;
		}

		const string src = "#if FEATURE_X\nx := \"on-marker\"\n#else\nx := \"off-marker\"\n#endif\n";

		Assert.IsTrue(Compile(src, "FEATURE_X").Contains("on-marker"), "the supplied symbol should select its branch");
		Assert.IsTrue(Compile(src).Contains("off-marker"), "no symbols should select the #else branch");
		// Back-to-back in one process, in both directions: neither compile can leak into the other.
		Assert.IsTrue(Compile(src, "FEATURE_X").Contains("on-marker"), "a later compile must not inherit the previous one's absence of symbols");
		Assert.IsTrue(Compile(src).Contains("off-marker"), "a later compile must not inherit the previous one's symbols");
	}

	[Test, Category("Directives")]
	public void RunScriptOptions()
	{
		// Ks.RunScript compiles before launching the child, so --define and --include apply to that compile;
		// other switches belong to the child process.
		static (string[] defines, string includeFile, string[] rest, string error) Split(params string[] args)
		{
			var err = Keysharp.Internals.Scripting.Runner.SplitCompileSwitches([.. args], out var d, out var include, out var r);
			return (d.ToArray(), include, r.ToArray(), err);
		}

		var (defines, includeFile, rest, error) = Split("--include", "lib.ahk", "--force");
		Assert.IsNull(error);
		Assert.That(includeFile, Is.EqualTo(Path.GetFullPath("lib.ahk")), "--include takes the next argument, resolved against the working folder");
		Assert.That(rest, Is.EqualTo(["--force"]).AsCollection);
		Assert.That(Split("--include", "a.ahk", "--include", "b.ahk").error, Is.Not.Null, "only one file can be given with --include");
		Assert.That(Split("--include").error, Is.Not.Null, "--include needs a file");

		// SplitCompileSwitches has to agree with Runner.Parse about what is a switch at all, so the slash form is
		// extracted only where Parse would also have accepted it — on Windows. Elsewhere "/define:A,B" is an
		// ordinary path-shaped argument and must be forwarded verbatim rather than silently eaten.
		var mixed = Split("--define:FEATURE_X", "--force", "/define:A,B", "--errorstdout");
		Assert.IsNull(mixed.error);
#if WINDOWS
		Assert.That(mixed.defines, Is.EqualTo(["FEATURE_X", "A", "B"]).AsCollection, "every --define form should be extracted");
		Assert.That(mixed.rest, Is.EqualTo(["--force", "--errorstdout"]).AsCollection, "other switches must be forwarded untouched");
#else
        Assert.That(mixed.defines, Is.EqualTo(["FEATURE_X"]).AsCollection, "only the dash forms are switches here");
        Assert.That(mixed.rest, Is.EqualTo(["--force", "/define:A,B", "--errorstdout"]).AsCollection, "a path-shaped argument must be forwarded untouched");
#endif

		// Nothing to extract: the whole command line is forwarded.
		var none = Split("--force", "--restart");
		Assert.IsEmpty(none.defines);
		Assert.That(none.rest, Is.EqualTo(["--force", "--restart"]).AsCollection);

		// A bad symbol is reported rather than forwarded as if it were an ordinary switch.
		Assert.That(Split("--define:FOO=1").error, Is.Not.Null, "an invalid symbol name should be rejected");

		// The string form of RunScript's Options: double quotes group and are removed, so a switch value containing
		// spaces survives as ONE argument. Split on whitespace alone, `--include "My include.ahk"` becomes
		// `--include`, `"My`, `include.ahk"` — three broken arguments carrying literal quotes.
		var split = typeof(Keysharp.Builtins.Ks).GetMethod("TrySplitCommandLine", BindingFlags.NonPublic | BindingFlags.Static);
		List<string> Args(object o)
		{
			object[] parameters = [o, null];
			Assert.IsTrue((bool)split.Invoke(null, parameters));
			return (List<string>)parameters[1];
		}

		Assert.That(
			Args(@"--define:FEATURE_X --include ""My include.ahk"" --force"),
			Is.EqualTo(["--define:FEATURE_X", "--include", "My include.ahk", "--force"]).AsCollection,
			"a quoted argument containing spaces must stay a single argument");

		// Quotes group anywhere in an argument, not just around the whole of it.
		Assert.That(Args(@"--include=""My include.ahk"""), Is.EqualTo(["--include=My include.ahk"]).AsCollection);
		// A deliberate empty argument survives, so the arguments after it keep their positions.
		Assert.That(Args(@"--a """" --b"), Is.EqualTo(["--a", "", "--b"]).AsCollection);
		// Tabs and runs of spaces separate exactly like single spaces.
		Assert.That(Args("  --a \t\t --b  "), Is.EqualTo(["--a", "--b"]).AsCollection);
		// An unterminated quote takes the rest of the line rather than dropping it.
		Assert.That(Args(@"--include ""My include.ahk"), Is.EqualTo(["--include", "My include.ahk"]).AsCollection);
		// An Array element is already one argument, so it needs no quoting even with spaces in it.
		Assert.That(Args(new Keysharp.Builtins.Array(["--include", "My include.ahk"])),
			Is.EqualTo(["--include", "My include.ahk"]).AsCollection);
	}

	[Test, Category("Directives")]
	public void ImportedDefines()
	{
		// A module file is parsed separately from the script that imports it, and is compiled once and shared by
		// every importer — so an importer's own #define cannot reach it, and the supplied symbols must.
		var dir = Path.Combine(Path.GetTempPath(), "ks_moddef_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			File.WriteAllText(Path.Combine(dir, "DefMod.ahk"),
							  "#if FEATURE_X\nexport Which() => \"module-on-marker\"\n#else\nexport Which() => \"module-off-marker\"\n#endif\n");
			var main = Path.Combine(dir, "defmain.ahk");
			// The main script also #defines the symbol, to prove that is NOT what reaches the module.
			File.WriteAllText(main, "#define FEATURE_X\n#import \"DefMod\" { Which }\nx := Which()\n");

			string Compile(params string[] defines)
			{
				var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(main, "defmain", null, true, ScriptCompilationOutput.InMemory, defines);
				Assert.That(arr, Is.Not.Null, code);
				return code;
			}

			Assert.IsTrue(Compile().Contains("module-off-marker"),
				"an importer's own #define must not reach the module it imports");
			Assert.IsTrue(Compile("FEATURE_X").Contains("module-on-marker"),
				"the compilation's symbols must reach the module it imports");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void RequiresCapability()
	{
		// `#Requires capability <names>` is a fact of the unit declaring it, which the application's schedule checks
		// after #Startup and before hooks are installed. Unlike the runtime RequestCapabilities builtin, denial of a
		// declared hard requirement terminates startup instead of allowing the script to continue without the required
		// permission. A bare version requirement (`#Requires AutoHotkey v2.0`) declares none. Only the descriptor is
		// inspected, so the check never contacts the permission daemon.
		var ch = new CompilerHelper();
		string[] Capabilities(string source, string name)
		{
			var (arr, text, compilation) = ch.CompileCodeToByteArray(source, name, null, false);
			Assert.That(arr, Is.Not.Null, text);
			return compilation.CompiledGraph.EntryUnit.Descriptor.Capabilities;
		}

		Assert.That(Capabilities("#Requires AutoHotkey v2.0\n#Requires capability ScreenCapture, InputMonitoring\nx := 1\n", "reqcap-emit"),
			Is.EqualTo(new[] { "ScreenCapture, InputMonitoring" }));
		// The plural alias also works.
		Assert.That(Capabilities("#Requires AutoHotkey v2.0\n#Requires capabilities InputMonitoring\nx := 1\n", "reqcap-plural"),
			Is.EqualTo(new[] { "InputMonitoring" }));
		// Control: a version-only #Requires requests no capability.
		Assert.That(Capabilities("#Requires AutoHotkey v2.0\nx := 1\n", "reqcap-none"), Is.Empty);
	}

	[TestCase("return\nclass Test {\n}\n", 2)]
	[TestCase("return\nclass Test {\nstatic Value := 1\n}\n", 2)]
	[TestCase("return\nHelper() => 1\nclass Test {\n}\nValue := 1\n", 3)]
	[TestCase("throw Error()\nclass Test {\n}\n", 2)]
	[TestCase("goto Done\nclass Test {\n}\nDone:\n", 2)]
	[TestCase("{\nreturn\nclass Test {\n}\n}\n", 3)]
	[TestCase("Loop {\nbreak\nclass Test {\n}\n}\n", 3)]
	[TestCase("Loop 1 {\ncontinue\nclass Test {\n}\n}\n", 3)]
	[TestCase("switch 1 {\ncase 1:\nreturn\nclass Test {\n}\n}\n", 4)]
	[TestCase("switch 1 {\ndefault:\nreturn\nclass Test {\n}\n}\n", 4)]
	[TestCase("class Test {\n}\n", 0)]
	[TestCase("return\nHelper() => 1\n", 0)]
	[TestCase("{\nreturn\nHelper() => 1\n}\n", 0)]
	[TestCase("{\nclass Test {\n}\n}\nreturn\n", 0)]
	[TestCase("goto Done\nHelper() => 1\nDone:\nclass Test {\n}\n", 0)]
	[Category("Directives")]
	public void WarnUnreachableClasses(string source, int line)
	{
		const string header = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n";
		var (bytes, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(header + source, "warn-unreachable-classes");
		Assert.That(bytes, Is.Not.Null, diagnostics);
		var metadata = compilation.CompiledGraph.EntryInstance.Source;
		var warnings = metadata.Warnings.Where(warning => warning.Message == "This line will never be executed.").ToArray();
		Assert.That(warnings, Has.Length.EqualTo(line == 0 ? 0 : 1));
		if (line != 0)
		{
			Assert.That(warnings[0].Mode, Is.EqualTo("StdOut"));
			Assert.That(metadata.Sites[warnings[0].Site].Line, Is.EqualTo(line + 3));
		}
	}

	[Test, Category("Directives")]
	public void WarnFile()
	{
		// Warning sites and excerpt text must refer to the same file. Inspect the metadata without opening dialogs.
		var dir = Path.Combine(Path.GetTempPath(), "ks_warnfile_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			// Line 3 of the include is unreachable. The main script's own lines 3/4 are
			// deliberately different text, so quoting the wrong file is unmistakable.
			var incPath = Path.Combine(dir, "warn-inc.ks");
			File.WriteAllText(incPath, "IncWarnHelper() {\n\treturn 1\n\tzzUnsetInInclude := zzUnsetInInclude + 1\n\tzzNeverRuns := 2\n}\n");
			var mainPath = Path.Combine(dir, "warn-main.ks");
			File.WriteAllText(mainPath, $"#Warn All, MsgBox\n#include \"{incPath}\"\nMainWarnHelper() {{\n\treturn zzUnsetInMain\n}}\n");

			var (arr, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(mainPath, "warn-main");
			Assert.That(arr, Is.Not.Null, diagnostics);
			var metadata = compilation.CompiledGraph.EntryInstance.Source;
			var unreachable = metadata.Warnings.Single(warning => warning.Message == "This line will never be executed.");
			var mainUnset = metadata.Warnings.Single(warning => warning.Message.Contains("zzUnsetInMain."));

			Assert.That(unreachable.Mode, Is.EqualTo("MsgBox"));
			var site = metadata.Sites[unreachable.Site];
			Assert.That(site.Line, Is.EqualTo(3));
			Assert.That(site.FileIndex, Is.GreaterThan(0));
			var file = metadata.Files[site.FileIndex];
			Assert.That(file.Name, Is.EqualTo(incPath));
			var lines = file.Text.Split('\n');
			Assert.That(lines[site.Line - 1].Trim(), Is.EqualTo("zzUnsetInInclude := zzUnsetInInclude + 1"));
			Assert.That(lines[site.Line].Trim(), Is.EqualTo("zzNeverRuns := 2"));

			var mainSite = metadata.Sites[mainUnset.Site];
			Assert.That(mainUnset.Mode, Is.EqualTo("MsgBox"));
			Assert.That(mainSite.Line, Is.EqualTo(4));
			Assert.That(mainSite.FileIndex, Is.Zero);
			Assert.That(metadata.Files[mainSite.FileIndex].Name, Is.EqualTo(mainPath));
			Assert.That(metadata.Files[mainSite.FileIndex].Text.Split('\n')[mainSite.Line - 1].Trim(),
				Is.EqualTo("return zzUnsetInMain"));
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	// As in AutoHotkey, each module has its own #Warn settings: a file's first one starts from the defaults and a new
	// #Module copies the module open before it, so neither a file before nor the importer changes another file's warnings.
	[TestCase("Off", "Plain"), TestCase("Plain", "Off"), Category("Directives")]
	public void WarnPerModule(string first, string second)
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-warn-modules-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);
		try
		{
			var files = new Dictionary<string, string>
			{
				["main.ahk"] = $$"""
					#NoTrayIcon
					#ErrorStdOut
					#Warn StdOut
					#Warn All, StdOut
					#Warn VarUnset, Off
					#Import "{{first}}.ahk" as First
					#Import "{{second}}.ahk" as Second
					FnMain() {
						return U_main
					}
					Module.Import("Late")
					FileAppend "pass", "*"
					#Module Copy
					FnCopy() {
						return U_copy
					}
					#Module Fresh
					#Warn VarUnset
					FnFresh() {
						return U_fresh
					}
					""",
				["Off.ahk"] = "#Warn VarUnset, Off\nFnOff() {\n\treturn U_off\n}\n",
				["Plain.ahk"] = "FnPlain() {\n\treturn U_plain\n}\n#Module PlainInner\n#Warn VarUnset, Off\nFnInner() {\n\treturn U_inner\n}\n",
				["Late.ahk"] = "FnLate() {\n\treturn U_late\n}\n",
			};

			foreach (var (name, text) in files)
				File.WriteAllText(Path.Combine(root, name), text);

			var output = RunScript(Path.Combine(root, "main.ahk"), "warn_per_module", true, false);
			Assert.That(output, Does.Contain("pass"));

			foreach (var warned in new[] { "U_plain", "U_fresh", "U_late" })
				Assert.That(output, Does.Contain(warned));

			foreach (var silent in new[] { "U_main", "U_copy", "U_off", "U_inner" })
				Assert.That(output, Does.Not.Contain(silent));
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	// #Include skips a file once per module within a file, and #StructPack starts at each module's default.
	[Test, Category("Directives")]
	public void IncludeAndStructPackPerModule()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-include-modules-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);
		try
		{
			File.WriteAllText(Path.Combine(root, "part.ahk"), "Part() => 1\nstruct Packed {\n\tA : Int8\n\tB : Int32\n}\n");
			var main = Path.Combine(root, "main.ahk");
			File.WriteAllText(main, """
				#NoTrayIcon
				#ErrorStdOut
				#Warn StdOut
				#Warn All, StdOut
				#Import Other { Part as OtherPart, Packed as OtherPacked }
				#StructPack 1
				#Include part.ahk
				#Include part.ahk
				FileAppend(Part() OtherPart() " " Packed().Size " " OtherPacked().Size, "*")
				#Module Other
				#Include part.ahk
				""");
			Assert.That(RunScript(main, "include_per_module", true, false).Trim(), Is.EqualTo("11 5 8"));

			// Each file includes for itself, so two of them contributing one file to __Main declare it twice.
			File.WriteAllText(Path.Combine(root, "more.ahk"), "#Module __Main\n#Include part.ahk\n");
			File.WriteAllText(main, "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"more.ahk\" as More\n#Include part.ahk\n");
			Assert.That(RunScript(main, "include_two_files", false, false), Does.Contain("conflicts with an existing"));
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	// A global a function only declares has no value until something assigns it, so reading it warns, as in
	// AutoHotkey, while one a function assigns does not, however it is global there.
	[Test, Category("Directives")]
	public void WarnVarUnsetDeclaredGlobal()
	{
		static SourceWarning[] Compiled(string source)
		{
			var (bytes, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray("#Warn VarUnset, StdOut\n" + source, "warn-declared-global");
			Assert.That(bytes, Is.Not.Null, diagnostics);
			Assert.That(compilation.CompiledGraph.EntryInstance.Source.Warnings.Where(warning => warning.Message.Contains("appears to never be assigned a value:"))
				.All(warning => warning.Mode == "StdOut"), Is.True);
			return compilation.CompiledGraph.EntryInstance.Source.Warnings;
		}

		static bool Warns(string source) => Compiled(source).Any(warning => warning.Message.Contains("appears to never be assigned a value: declaredOnly."));

		Assert.IsTrue(Warns("F() {\n\tglobal declaredOnly\n}\nx := declaredOnly\n"));
		Assert.IsTrue(Warns("F() {\n\tglobal declaredOnly\n}\nG() => declaredOnly\n"));
		Assert.That(Warns("F() {\n\tglobal declaredOnly := 1\n}\nx := declaredOnly\n"), Is.False);
		Assert.That(Warns("x := declaredOnly\nF() {\n\tglobal declaredOnly\n\tdeclaredOnly := 1\n}\n"), Is.False);
		Assert.That(Warns("x := declaredOnly\nF() {\n\tglobal declaredOnly\n\tG() => declaredOnly := 1\n}\n"), Is.False);
		Assert.That(Warns("x := declaredOnly\nF() {\n\tglobal\n\tG() {\n\t\tdeclaredOnly := 1\n\t}\n}\n"), Is.False);
		// A parameter or local of an assume-global function is none of its globals.
		Assert.IsTrue(Warns("x := declaredOnly\nF(declaredOnly) {\n\tglobal\n\tdeclaredOnly := 1\n}\n"));
		Assert.IsTrue(Warns("x := declaredOnly\nF() {\n\tglobal\n\tlocal declaredOnly := 1\n}\n"));
		// The top level assigns a global in any form, and a function's own variable is warned about as a local.
		Assert.That(Warns("declaredOnly ??= 3\nx := declaredOnly\n"), Is.False);
		Assert.That(Warns("declaredOnly += 1\nx := declaredOnly\nF() => declaredOnly\n"), Is.False);
		Assert.IsTrue(Compiled("F() {\n\tglobal declaredOnly\n}\nG() {\n\tdeclaredOnly += 1\n}\n")
			.Any(warning => warning.Message == "This local variable appears to never be assigned a value: declaredOnly."));
		// A function reading a global only an assume-global function assigns reads an assigned global.
		Assert.That(Warns("F() {\n\tglobal\n\tdeclaredOnly := 1\n}\nG() {\n\treturn declaredOnly\n}\n"), Is.False);
	}

	[Test, Category("Directives")]
	[TestCase("F1::", false)]
	[TestCase("F1::", true)]
	[TestCase("::trigger::", false)]
	[TestCase("::trigger::", true)]
	public void WarnHotCallbacks(string trigger, bool named)
	{
		var parameter = named ? "KeyName" : "ThisHotkey";
		SourceWarning[] Compiled(string body)
		{
			var source = "#ErrorStdOut\n#Warn All, StdOut\nReadShared() => sharedValue\n"
				+ trigger + "\n" + (named ? $"Handler({parameter})\n" : "") + "{\n" + body + "\n}\n";
			var (bytes, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(source, "warn-hot-callbacks");
			Assert.That(bytes, Is.Not.Null, diagnostics);
			Assert.That(compilation.CompiledGraph.EntryInstance.Source.Warnings.All(warning => warning.Mode == "StdOut"), Is.True);
			return compilation.CompiledGraph.EntryInstance.Source.Warnings;
		}

		// Compile only: registering these callbacks would install input hooks.
		Assert.That(Compiled($"global sharedValue := {parameter}\nNested() => sharedValue . {parameter}"), Is.Empty);
		Assert.That(Compiled($"global\nNested() => sharedValue := {parameter}"), Is.Empty);
		Assert.IsTrue(Compiled("global sharedValue")
			.Any(warning => warning.Message.Contains("appears to never be assigned a value: sharedValue.")));
		Assert.IsTrue(Compiled($"sharedValue := {parameter}")
			.Any(warning => warning.Message.Contains("appears to never be assigned a value: sharedValue.")));
		var warned = Compiled($"global sharedValue := {parameter}\nlocalValue := missingValue\nreturn\nlocalValue := 2");
		Assert.IsTrue(warned.Any(warning => warning.Message == "This local variable appears to never be assigned a value: missingValue."));
		Assert.IsTrue(warned.Any(warning => warning.Message == "This line will never be executed."));
	}

	[TestCase("F1:: result := ThisHotkey . missingValue"), Category("Directives")]
	[TestCase(":X:trigger:: result := ThisHotkey . missingValue")]
	[TestCase("F1::\nHandler(KeyName) => KeyName . missingValue")]
	[TestCase("::trigger::\nHandler(KeyName) => KeyName . missingValue")]
	public void WarnHotCallbackExpressions(string source)
	{
		SourceWarning[] Compiled(string mode)
		{
			var (bytes, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray(
				$"#ErrorStdOut\n#Warn All, {mode}\n" + source, "warn-hot-expressions");
			Assert.That(bytes, Is.Not.Null, diagnostics);
			Assert.That(compilation.CompiledGraph.EntryInstance.Source.Warnings.All(warning => warning.Mode == mode), Is.True);
			return compilation.CompiledGraph.EntryInstance.Source.Warnings;
		}

		var warned = Compiled("StdOut");
		Assert.IsTrue(warned.Any(warning => warning.Message == "This local variable appears to never be assigned a value: missingValue."));
		Assert.That(warned.Any(warning => warning.Message.Contains("appears to never be assigned a value: ThisHotkey.")), Is.False);
		Assert.That(warned.Any(warning => warning.Message.Contains("appears to never be assigned a value: KeyName.")), Is.False);
		Assert.That(Compiled("Off"), Is.Empty);
	}

	// As in AutoHotkey, only an undeclared local is compared against the globals, which include the module's functions and
	// classes and the built-in ones.
	[Test, Category("Directives")]
	public void WarnLocalSameAsGlobal()
	{
		static bool Warns(string source, string name = "g")
		{
			var (bytes, diagnostics, compilation) = new CompilerHelper().CompileCodeToByteArray("#Warn LocalSameAsGlobal, StdOut\ng := 1\n" + source, "warn-local-same-as-global");
			Assert.That(bytes, Is.Not.Null, diagnostics);
			var warnings = compilation.CompiledGraph.EntryInstance.Source.Warnings.Where(warning => warning.Message.Contains($"same name as a global variable: {name}.")).ToArray();
			Assert.That(warnings.All(warning => warning.Mode == "StdOut"), Is.True);
			return warnings.Length != 0;
		}

		Assert.IsTrue(Warns("UserFn() => 1\nF() {\n\tuserfn := 1\n}\n", "userfn"));
		Assert.IsTrue(Warns("class UserCls {\n}\nF() {\n\tusercls := 1\n}\n", "usercls"));
		Assert.IsTrue(Warns("F() {\n\tsort := 1\n}\n", "sort"));
		Assert.IsTrue(Warns("F() {\n\tmap := 1\n}\n", "map"));
		Assert.That(Warns("F() {\n\tunrelated := 1\n}\n", "unrelated"), Is.False);

		Assert.IsTrue(Warns("F() {\n\tg := 2\n}\n"));
		Assert.IsTrue(Warns("F() {\n\tg += 1\n}\n"));
		Assert.IsTrue(Warns("F() {\n\tfor g in [1]\n\t\treturn\n}\n"));
		Assert.IsTrue(Warns("F() {\n\tstatic\n\tg := 2\n}\n"));
		Assert.That(Warns("F(g) => g\n"), Is.False);
		Assert.That(Warns("F() => (g) => g\n"), Is.False);
		Assert.That(Warns("F() {\n\tg() => 1\n}\n"), Is.False);
		Assert.That(Warns("F() => IsSet(g)\n"), Is.False);
		Assert.That(Warns("F() {\n\tlocal g := 2\n}\n"), Is.False);
		Assert.That(Warns("F() {\n\tstatic g := 2\n}\n"), Is.False);
	}

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpBlock() => Assert.IsTrue(TestScript("directive-csharp", true));

	[Test, Category("Directives")]
	public void CSharpNativeResolver() => Assert.IsTrue(TestScript("directive-csharp-native-resolver", false));

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpSymbolOrder() => Assert.IsTrue(TestScript("directive-csharp-symbols", false));

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpExceptions() => Assert.IsTrue(TestScript("directive-csharp-errors", true));

	[Test, Category("Directives")]
	public void CSharpClassScope() => Assert.IsTrue(TestScript("directive-csharp-class", false));

	[Test, Category("Directives")]
	public void CSharpClrBoundary() => Assert.IsTrue(TestScript("directive-csharp-clr", false));

	[Test, Category("Directives")]
	public void CSharpClrEvents() => Assert.IsTrue(TestScript("directive-csharp-events", false));

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpAsyncBoundary() => Assert.IsTrue(TestScript("directive-csharp-async", false));

	[TestCase(true, "1:1"), TestCase(false, "2:2"), Category("Directives"), NonParallelizable]
	public void CSharpPreprocessor(bool supplied, string expected)
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = """
				#NoTrayIcon
				#ErrorStdOut
				#Warn StdOut
				#Warn All, StdOut
				#CSharp
				#if MYSYM
				public static long Pick() => 1;
				#else
				public static long Pick() => 2;
				#endif
				public static long ExpressionPick() =>
				#if MYSYM
				    1
				#else
				    2
				#endif
				    ;
				#EndCSharp
				FileAppend(Pick() ":" ExpressionPick(), "*")
				""",
			CompilationName = "csharp-preprocessor",
			Defines = supplied ? ["MYSYM"] : [],
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		Assert.That(RunGraph(compilation.CompiledGraph), Is.EqualTo(expected));
	}

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpScope()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_csplace_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			(byte[] Arr, string Code, string Inline) Compile(string src, string name)
			{
				var p = Path.Combine(dir, name + ".ks");
				File.WriteAllText(p, src);
				var ch = new CompilerHelper();
				var (arr, code, compilation) = ch.CompileCodeToByteArray(p, name);
				return (arr, code, compilation.InlineCode);
			}

			// A block after an in-file `#Module` belongs to THAT module's class, not to __Main.
			var (Arr, Code, Inline) = Compile("#NoTrayIcon\nx := 1\n#Module Helper\n#CSharp\npublic static long Only() => 7;\n#EndCSharp\n", "mod");
			Assert.That(Arr, Is.Not.Null, "a #CSharp block inside a #Module must compile:\n" + Code);
			var helperClass = Inline.IndexOf("class Helper", StringComparison.Ordinal);
			var onlyDecl = Inline.IndexOf("Only()", StringComparison.Ordinal);
			Assert.Greater(helperClass, -1, "the module's partial class must be emitted:\n" + Inline);
			Assert.Greater(onlyDecl, helperClass, "the member must land inside the module that declared it:\n" + Inline);

			// A block in a class body belongs to THAT class, the same way the module case above does.
			var cls = Compile("#NoTrayIcon\nclass Holder {\n#CSharp\npublic static object Who(object @this) => \"e\";\n#EndCSharp\n}\n", "cls");
			Assert.That(cls.Arr, Is.Not.Null, "a #CSharp block in a class body must compile:\n" + cls.Code);
			var holderClass = cls.Inline.IndexOf("class Holder", StringComparison.Ordinal);
			var whoDecl = cls.Inline.IndexOf("Who(", StringComparison.Ordinal);
			Assert.Greater(holderClass, -1, "the class's partial must be emitted:\n" + cls.Inline);
			Assert.Greater(whoDecl, holderClass, "the member must land inside the class that declared it:\n" + cls.Inline);

			// Below the top level of a script/module/class there is no type for members to belong to.
			var fn = Compile("#NoTrayIcon\nf() {\n#CSharp\npublic static long N() => 1;\n#EndCSharp\n}\nf()\n", "fn");
			Assert.IsNull(fn.Arr, "a #CSharp block inside a function must be rejected; generated:\n" + fn.Code);
			Assert.IsTrue(fn.Code.Contains("must appear at the top level"), "the diagnostic should say where it may go; got:\n" + fn.Code);

			// An unterminated block is reported, rather than swallowing the rest of the file.
			var unterm = Compile("#NoTrayIcon\n#CSharp\npublic static long N() => 1;\nx := 1\n", "unterm");
			Assert.IsNull(unterm.Arr, "a #CSharp block with no #EndCSharp must be rejected; generated:\n" + unterm.Code);
			Assert.IsTrue(unterm.Code.Contains("EndCSharp"), "the diagnostic should name the missing terminator; got:\n" + unterm.Code);

			// A hoisted `using` is anchored like a member, so a typo in one points at the author's own line (4).
			var badUsing = Compile("#NoTrayIcon\n#CSharp\nusing Systm.Text;\npublic static long N() => 1;\n#EndCSharp\nx := N()\n", "badusing");
			Assert.IsNull(badUsing.Arr, "an unresolvable using must fail the compile; generated:\n" + badUsing.Code);
			Assert.IsTrue(badUsing.Code.Contains("badusing.ks"),
						  "the error must point at the script the using was written in, not the generated file; got:\n" + badUsing.Code);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpModuleErrors()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_csdiag_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			string Compile(string src, string name)
			{
				var p = Path.Combine(dir, name + ".ks");
				File.WriteAllText(p, src);
				var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(p, name);
				Assert.IsNull(arr, $"{name} must be rejected; it compiled");
				return code;
			}

			void Rejects(string src, string name, string expect, int line = 0)
			{
				var code = Compile(src, name);
				Assert.IsTrue(code.Contains(expect), $"{name}: expected '{expect}'; got:\n{code}");

				if (line > 0)
					Assert.IsTrue(code.Contains($"{name}.ks {line}:"),
								  $"{name}: expected the diagnostic anchored at line {line}; got:\n{code}");
			}

			Rejects("#NoTrayIcon\nglobal Hits := 0\n#CSharp\npublic static long hits;\n#EndCSharp\nx := 1\n",
					"globalcol", "collides with a variable or function the script declares", line: 4);
			Rejects("#NoTrayIcon\n#CSharp\nstatic long AutoExecSection;\n#EndCSharp\nx := 1\n",
					"reserved", "is a name Keysharp generates");
			Rejects("#NoTrayIcon\n#CSharp\npublic static object RegisterDeclarations() => \"\";\n#EndCSharp\nx := 1\n",
					"reservedfunc", "is a name Keysharp generates");
			Rejects("#NoTrayIcon\n#CSharp\npublic static class KS_Operators { }\n#EndCSharp\nx := 1\n",
					"reservedclass", "is a name Keysharp generates");
			Rejects("#NoTrayIcon\n#CSharp\npublic static class KS_Module_0 { }\n#EndCSharp\nx := 1\n",
					"reservedalias", "is a name Keysharp generates");
			Rejects("#NoTrayIcon\n#CSharp\npublic static class KS_Program { }\n#EndCSharp\nx := 1\n",
					"reservedholder", "is a name Keysharp generates");
			foreach (var name in new[] { "KS_Program", "KS_Sites", "KS_Operators", "KS_Checkpoints", "KS_Module_0" })
				Rejects($"#NoTrayIcon\nclass C {{\n#CSharp\npublic static class {name} {{ public static int Base => 12345; }}\n#EndCSharp\nF() => 1\n}}\n",
					"reservednested" + name, "is a name Keysharp generates", line: 4);
			foreach (var (kind, member) in new[]
			{
				("enum", "public enum KS_Sites { Base }"),
				("delegate", "public delegate object KS_Sites();"),
				("eventfield", "public static event System.Action KS_Sites;"),
				("event", "public static event System.Action KS_Sites { add { } remove { } }")
			})
			{
				Rejects($"#NoTrayIcon\n#CSharp\n{member}\n#EndCSharp\nx := 1\n",
					"reservedmodule" + kind, "is a name Keysharp generates", line: 3);
				Rejects($"#NoTrayIcon\nclass C {{\n#CSharp\n{member}\n#EndCSharp\nF() => 1\n}}\n",
					"reservedclass" + kind, "is a name Keysharp generates", line: 4);
			}
			Rejects("#NoTrayIcon\n#CSharp\npublic class Raw : Keysharp.Builtins.Any {\npublic class KS_Sites { public static int Base => 0; }\n}\n#EndCSharp\nclass Child extends Raw {\nLine() => A_LineNumber\n}\n",
				"reservedbase", "is a name Keysharp generates", line: 4);
			Rejects("#NoTrayIcon\n#CSharp\n[PublicHiddenFromUser] public class Hidden : Keysharp.Builtins.Any {\npublic class KS_Sites { public static int Base => 0; }\n}\npublic class Visible : Hidden { }\n#EndCSharp\nclass Child extends Visible {\nLine() => A_LineNumber\n}\n",
				"reservedhiddenbase", "is a name Keysharp generates", line: 4);
			Rejects("#NoTrayIcon\n#Import Ks\nx := Ks.Cosh(1)\n#CSharp\npublic static object KS_Ks_Cosh() => 1;\n#EndCSharp\n",
					"cachedfield", "is a name Keysharp generates");
			Rejects("#NoTrayIcon\n#Import Ks\nx := Ks.Cosh(1)\n#CSharp\n[UserDeclaredName(\"Other\")] private static long KS_Ks_Cosh;\n#EndCSharp\n",
					"renamedcachedfield", "is a name Keysharp generates");
			Rejects("#NoTrayIcon\nf() => 1\n#CSharp\npublic static long F() => 2;\n#EndCSharp\nx := 1\n",
					"funccol", "declared both as a script function");
			Rejects("#NoTrayIcon\nf() => 1\n#CSharp\n[UserDeclaredName(\"F\")] public static long DifferentClrName() => 2;\n#EndCSharp\nx := 1\n",
					"renamedfunccol", "declared both as a script function");
			Rejects("#NoTrayIcon\n#CSharp\n[UserDeclaredName(\"Same\")] public static long One;\n[UserDeclaredName(\"sAME\")] public static long Two;\n#EndCSharp\nx := 1\n",
					"renamedfieldcol", "conflicts with another declaration");
			Rejects("#NoTrayIcon\n#Import M { F }\nclass Child extends F.ActualClass {\n}\n#Module M\nclass ActualClass {\n}\n#CSharp\npublic static long F() => 1;\n#EndCSharp\n",
					"functionbase", "Invalid base class: F.ActualClass");
			Rejects("#NoTrayIcon\n#CSharp\npublic static long R(ref long a) => a;\n#EndCSharp\nx := 1\n",
					"refparam", "cannot be passed from a script", line: 3);
			Rejects("#NoTrayIcon\n#CSharp\npublic static unsafe long* P() => null;\n#EndCSharp\nx := 1\n",
					"ptrret", "return type that cannot be handed");
			Rejects("#NoTrayIcon\n#CSharp\npublic static decimal D(decimal value) => value;\n#EndCSharp\nx := 1\n",
					"decimalparam", "cannot be passed from a script");
			Rejects("#NoTrayIcon\n#CSharp\npublic static char Ch() => 'x';\n#EndCSharp\nx := 1\n",
					"charret", "return type that cannot be handed");
			Rejects("#NoTrayIcon\n#CSharp\npublic static long Sum(params long[] values) => 0;\n#EndCSharp\nx := 1\n",
					"typedparams", "params object[]");
			Rejects("#NoTrayIcon\n#CSharp\nstatic long value;\npublic static ref long RefRet() => ref value;\n#EndCSharp\nx := 1\n",
					"refreturn", "return type that cannot be handed", line: 4);
			Rejects("#NoTrayIcon\n#CSharp\npublic static T Id<T>(T x) => x;\n#EndCSharp\nx := 1\n",
					"generic", "is generic", line: 3);
			Rejects("#NoTrayIcon\n#CSharp\npublic long M() => 1;\n#EndCSharp\nx := 1\n",
					"nonstatic", "must be 'static' to be callable", line: 3);
			Rejects("#NoTrayIcon\nx := 1\n#Module M\n#CSharp\npublic static long M() => 1;\n#EndCSharp\n",
					"modname", "its module's exact name", line: 5);
			Rejects("#NoTrayIcon\nx := 1\n#Module M:Inner\n#CSharp\npublic static long Inner() => 1;\n#EndCSharp\n",
					"nestedmodname", "its module's exact name", line: 5);
			// The spelled-out forms get the keyword verdicts — the boundary check is by WRITTEN name, so
			// `System.Char` must not slip past what `char` is rejected for.
			Rejects("#NoTrayIcon\n#CSharp\npublic static System.Char Ch() => 'x';\n#EndCSharp\nx := 1\n",
					"charspelled", "return type", line: 3);
			Rejects("#NoTrayIcon\n#CSharp\npublic static long N(System.Nullable<long> v) => 0;\n#EndCSharp\nx := 1\n",
					"nullspelled", "cannot be passed from a script", line: 3);
			// [Export] misuse is diagnosed on EVERY lowering path: a library validated standalone
			// (single-module, no importer in sight) must get the same verdict its importers will.
			Rejects("#NoTrayIcon\n#CSharp\n[Export]\nprivate static long Hidden() => 1;\n#EndCSharp\nx := 1\n",
					"exportprivate", "[Export] is supported only on public static module methods", line: 3);
			Rejects("#NoTrayIcon\n#CSharp\n[Export]\npublic static long Slot = 3;\n#EndCSharp\nx := 1\n",
					"exportfield", "[Export] is supported only on public static module methods", line: 3);
			Rejects("#NoTrayIcon\n#CSharp unsafe\npublic static long N() => 1;\n#EndCSharp\nx := 1\n",
					"options", "takes no options");
			Rejects("#NoTrayIcon\nclass C\n{\n#CSharp\n[Export]\npublic static long M() => 1;\n#EndCSharp\n}\n",
					"classexport", "[Export] is valid only at module scope");
			Rejects("#NoTrayIcon\n#CSharp\npublic class Raw : Keysharp.Builtins.Any {\npublic static long Bad(long value) => value;\n}\n#EndCSharp\nx := 1\n",
					"typereceiver", "must take the receiver as its first parameter", line: 4);
			Rejects("#NoTrayIcon\n#CSharp\npublic class Raw : Keysharp.Builtins.Any {\npublic long Bad(ref long value) => value;\n}\n#EndCSharp\nx := 1\n",
					"typerefparam", "cannot be passed from a script", line: 4);
			Rejects("#NoTrayIcon\n#CSharp\npublic class Raw : Keysharp.Builtins.Any {\npublic decimal Bad => 1m;\n}\n#EndCSharp\nx := 1\n",
					"typeproperty", "has a type that cannot be handed to a script", line: 4);
			Rejects("#NoTrayIcon\n#CSharp\npublic class Raw : Keysharp.Builtins.Any {\npublic class Nested : Keysharp.Builtins.Any {\n[Export] public long Bad() => 1;\n}\n}\n#EndCSharp\nx := 1\n",
					"typenestedexport", "[Export] is valid only at module scope", line: 5);
			Rejects("#NoTrayIcon\n#CSharp \"a.cs\" \"b.cs\"\nx := 1\n",
					"paths", "accepts exactly one quoted .cs file path");
			Rejects("#NoTrayIcon\n#EndCSharp\nx := 1\n", "stray", "#EndCSharp without a matching #CSharp");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CSharpBaseCycle()
	{
		if (!File.Exists(TestProcess.Launcher)) Assert.Ignore($"launcher not built at {TestProcess.Launcher}");
		var directory = Directory.CreateTempSubdirectory("ks-inline-cycle-").FullName;
		using var cleanup = new TestDirectory(directory);
		var script = Path.Combine(directory, "cycle.ahk");
		File.WriteAllText(script, "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n"
			+ "class ScriptRoot extends InlineDerived {\n}\n#CSharp\npublic class InlineDerived : Scriptroot { }\n#EndCSharp\n");
		var (exitCode, output, error) = TestProcess.Run(TestProcess.Launcher, directory, ["--errorstdout", "--validate", script], 60_000);
		Assert.That(exitCode, Is.Not.Zero);
		Assert.That(output + error, Does.Contain("Circular base type dependency"));
	}

	[TestCase("using var stream = Open();")]
	[TestCase("await using var stream = Open();")]
	[TestCase("await using (var stream = Open()) { Use(stream); }")]
	[TestCase("await using (Open()) { Use(); }")]
	[Category("Internal")]
	public void PrintUsingStatements(string source)
	{
		var statement = Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseStatement(source);
		Assert.That(PrettyPrinter.Print(statement), Is.EqualTo(statement.NormalizeWhitespace("\t", Environment.NewLine).ToString()));
	}

	[Test, Category("Directives"), NonParallelizable]
	public void TranspileInlineCSharp()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = Directory.CreateTempSubdirectory("ks_cstrans_").FullName;
		using var cleanup = new TestDirectory(dir);
		var script = Path.Combine(dir, "t.ks");
		File.WriteAllText(script, "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#CSharp\nusing System.Text;\npublic static object Marker() => new StringBuilder(\"m\").ToString();\n#EndCSharp\nx := Marker()\n");
		var (exitCode, _, error) = TestProcess.Run(launcher, null, ["--errorstdout", "--transpile", script]);
		Assert.That(exitCode, Is.Zero, error);
		var project = Path.Combine(dir, "t-csharp");
		Assert.IsTrue(File.Exists(Path.Combine(project, "t.csproj")), "the project must be exported beside the script");
		Assert.IsTrue(File.Exists(Path.Combine(project, "Modules", "t.cs")), "the lowered module's .cs must be written");
		var inline = Path.Combine(project, "Inline", "t.inline.cs");
		Assert.IsTrue(File.Exists(inline), "the inline C# must be written to its own .inline.cs");
		var text = File.ReadAllText(inline);
		Assert.IsTrue(text.Contains("Marker"), "the user's member must be in the inline file:\n" + text);
		// Members are indented to their scope's depth (module members sit three levels deep), so the
		// generated file reads like code rather than a paste at column zero.
		Assert.IsTrue(text.Contains("\t\t\tpublic static object Marker"),
					  "the member must be indented to its scope depth:\n" + text);
		Assert.That(File.ReadAllText(Path.Combine(project, "Modules", "t.cs")).Contains("Marker()"),
					   Is.False,
					   "the user's C# must not leak into the lowered tree's file");
	}

	[Test, Category("Directives"), NonParallelizable]
	public void CompiledCSharp()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = Path.Combine(Path.GetTempPath(), "ks_csexe_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var script = Path.Combine(dir, "csart.ks");
			File.WriteAllText(script,
							  "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#App { ConsoleApp: true }\n"
							  + "#CSharp\npublic static object Marker() => \"mod\";\n#EndCSharp\n"
							  + "class C {\n#CSharp\n"
							  + "[Keysharp.Runtime.Static] public static object Tag(object @this) => \"cls\";\n"
							  + "[Keysharp.Runtime.Static] public static object Boom(object @this) { throw new System.IndexOutOfRangeException(\"x\"); }\n"
							  + "#EndCSharp\n}\n"
							  + "caught := \"\"\ntry\n\tC.Boom()\ncatch\n\tcaught := \"caught\"\n"
							  + "FileAppend(Marker() \"-\" C.Tag() \"-\" caught, \"*\")\nExitApp()\n");
			var (compileExit, _, compileErr) = TestProcess.Run(launcher, null, ["--errorstdout", "--compile:exe", script], 240_000);
			Assert.That(compileExit, Is.Zero, "compile failed: " + compileErr);
			var exe = Path.ChangeExtension(script, OperatingSystem.IsWindows() ? ".exe" : null);
			Assert.IsTrue(File.Exists(exe), $"compile produced no exe at {exe}");
			Assert.That(Directory.GetFileSystemEntries(dir), Is.EquivalentTo(new[] { script, exe }), "the compiled executable must carry its dependencies inside one file");
			Assert.That(Directory.Exists(Path.Combine(dir, "components", "scripting")), Is.False, "this script needs no parser or compiler");
			var (runExit, stdout, stderr) = TestProcess.Run(exe, null, [], 240_000);
			Assert.That(runExit, Is.Zero, stderr);
			Assert.That(stdout.Trim(), Is.EqualTo("mod-cls-caught"),
							$"exit {runExit}, stderr: {stderr}");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void IncludedCSharp()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_csinc_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var inc = Path.Combine(dir, "inc.ahk");
			var main = Path.Combine(dir, "main.ks");
			File.WriteAllText(main, "#NoTrayIcon\n#Include \"inc.ahk\"\nx := IncFn()\n");

			File.WriteAllText(inc, "#CSharp\npublic static object IncFn() => \"inc\";\n#EndCSharp\n");
			var (arr, code, compilation) = new CompilerHelper().CompileCodeToByteArray(main, "incmain");
			Assert.That(arr, Is.Not.Null, "a block in an included file must compile:\n" + code);
			Assert.IsTrue(compilation.InlineCode.Contains("IncFn"), "the included block's member must be emitted:\n" + compilation.InlineCode);
			Assert.That(compilation.InlineCode.Contains("#line"),
						   Is.False,
						   "the inline unit is pretty-printed with no source mapping:\n" + compilation.InlineCode);

			File.WriteAllText(inc, "#CSharp\nusing Systm.Text;\npublic static object IncFn() => \"inc\";\n#EndCSharp\n");
			var (arr2, code2, _) = new CompilerHelper().CompileCodeToByteArray(main, "incmain");
			Assert.IsNull(arr2, "a broken using in an included block must fail the compile; generated:\n" + code2);
			Assert.IsTrue(code2.Contains("Systm"),
						  "the diagnostic must name the unknown namespace; got:\n" + code2);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives"), NonParallelizable]
	public void ValidateCSharp()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = Path.Combine(Path.GetTempPath(), "ks_csval_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var bad = Path.Combine(dir, "bad.ks");
			File.WriteAllText(bad, "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#CSharp\npublic static object F() => new NoSuchType();\n#EndCSharp\nF()\n");
			var (badExit, badOut, badErr) = TestProcess.Run(launcher, null, ["--errorstdout", "--validate", bad], 240_000);
			Assert.That(badExit, Is.Not.Zero, "an unknown type in a #CSharp block must fail --validate");
			Assert.IsTrue((badOut + badErr).Contains("NoSuchType"),
						  $"the failure should name the offending code; stdout:\n{badOut}\nstderr:\n{badErr}");

			var good = Path.Combine(dir, "good.ks");
			File.WriteAllText(good, "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#CSharp\npublic static object F() => 42L;\n#EndCSharp\nF()\n");
			var (goodExit, goodOut, goodErr) = TestProcess.Run(launcher, null, ["--errorstdout", "--validate", good], 240_000);
			Assert.That(goodExit, Is.Zero, $"a valid script must pass --validate; stdout:\n{goodOut}\nstderr:\n{goodErr}");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CSharpErrors()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_csharpsyn_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var script = Path.Combine(dir, "broken.ks");
			File.WriteAllText(script,
							  "#NoTrayIcon\n#CSharp\nusing System.Text\npublic static object Test() { return \"\"; }\n#EndCSharp\n\nTest()\n");
			var ch = new CompilerHelper();
			var (arr, code, _) = ch.CompileCodeToByteArray(script, "broken");
			Assert.IsNull(arr, "a #CSharp block that does not parse must not produce an assembly; generated:\n" + code);
			Assert.IsTrue(code.Contains("#CSharp:"), "the failure should be reported as a #CSharp diagnostic; got:\n" + code);
			Assert.IsTrue(code.Contains("broken.ks 3:"),
						  "the diagnostic should point at line 3, the `using` with no semicolon; got:\n" + code);
			Assert.That(code.Contains("is a statement"),
						   Is.False,
						   "a block that does not parse must report its syntax error, not be blamed on a statement; got:\n" + code);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CSharpStatementError()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_csharpstmt_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var ch = new CompilerHelper();

			string Compile(string block, string name)
			{
				var script = Path.Combine(dir, name + ".ks");
				File.WriteAllText(script, "#NoTrayIcon\n#CSharp\n" + block + "#EndCSharp\n\nTest()\n");
				var (arr, code, _) = ch.CompileCodeToByteArray(script, name);
				Assert.IsNull(arr, $"a statement in a #CSharp block must not produce an assembly; generated:\n{code}");
				Assert.IsTrue(code.Contains("is a statement, but a #CSharp block holds declarations only"),
							  $"the statement should be named as such; got:\n{code}");
				return code;
			}

			var one = Compile("public static object Test() { return \"\"; }\nSystem.Console.WriteLine(1);\n", "stmt");
			Assert.IsTrue(one.Contains("stmt.ks 4:"),
						  "the diagnostic should point at line 4, the statement; got:\n" + one);
			Assert.IsTrue(one.Contains("`System.Console.WriteLine(1);` is a statement"),
						  "the message should quote the offending statement; got:\n" + one);
			Assert.That(one.Contains("in a member declaration"),
						   Is.False,
						   "the cascading parser errors should be replaced by it, not joined by it; got:\n" + one);
			// A modifier-less field is a declaration to the script parser too, so the statement below it is
			// what gets named -- the assumption the whole detection rests on.
			var two = Compile("long n = 5;\npublic static object Test() { return \"\"; }\nn = 6;\n", "field");
			Assert.IsTrue(two.Contains("field.ks 5:") && two.Contains("`n = 6;` is a statement"),
						  "the field must not be mistaken for the statement three lines below it; got:\n" + two);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CSharpMemberReceiver()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_csharprecv_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var ch = new CompilerHelper();

			(byte[] Arr, string Code) Compile(string member, string name)
			{
				var script = Path.Combine(dir, name + ".ks");
				File.WriteAllText(script, "#NoTrayIcon\nclass C {\n#CSharp\n" + member + "\n#EndCSharp\n}\n");
				var (a, c, _) = ch.CompileCodeToByteArray(script, name);
				return (a, c);
			}

			foreach (var (member, why) in new[]
		{
			("[Keysharp.Runtime.Static] public static long Solo(long a) => a;", "[Static], no receiver"),
				("public static long staticSolo(long a) => a;", "static name prefix, no receiver"),
				("public static long Inst(long a) => a;", "instance member, no receiver"),
				("[Keysharp.Runtime.Static] public static long Var(params object[] args) => args.Length;", "variadic, receiver would be absorbed"),
				("public static long Mistyped(long a, long b) => a;", "leading parameter cannot hold a receiver"),
			})
			{
				var (arr, code) = Compile(member, "recv");
				Assert.IsNull(arr, $"a class member that cannot receive its receiver must not compile ({why}); generated:\n{code}");
				Assert.IsTrue(code.Contains("must take the receiver as its first parameter"),
							  $"the diagnostic should name the fix ({why}); got:\n{code}");
			}

			// A property has no parameter list, so a static one can never receive the class.
			var (parr, pcode) = Compile("[Keysharp.Runtime.Static] public static long Answer => 42;", "recvprop");
			Assert.IsNull(parr, "a static property in a class block must not compile; generated:\n" + pcode);
			Assert.IsTrue(pcode.Contains("cannot be static"), "the diagnostic should name the fix; got:\n" + pcode);

			// Class members obey the SAME boundary-signature rule as module functions. The regression: these
			// checks ran only at module scope, so every one of these compiled and then failed at the CALL — a
			// raw CLR error from delegate compilation, outside the [InlineCSharp] boundary.
			foreach (var (member, expect, why) in new[]
		{
			("public static long ByRef(object @this, ref long x) => x;", "cannot be passed from a script", "ref parameter"),
				("public object SpanArg(System.Span<long> s) => s.Length;", "cannot be passed from a script", "Span parameter on an instance member"),
				("public static unsafe long* Ptr(object @this) => null;", "return type", "pointer return"),
				("public static T Gen<T>(object @this, T t) => t;", "is generic", "generic member"),
				("public System.Span<byte> View => default;", "property", "Span-typed property"),
				// A Task<T> is unwrapped to a Ks.Task whose Result is T, so T faces the same rule -- otherwise
				// every rejection above is reachable again just by wrapping it in Task<>.
				("public static System.Threading.Tasks.Task<char> Ch(object @this) => null;", "return type", "Task of a rejected type"),
				// Only Task is intercepted on the way out, so a ValueTask would reach the script as an opaque
				// Clr object. Both the method and the property path have to say so.
				("public static async System.Threading.Tasks.ValueTask Vt(object @this) { await System.Threading.Tasks.Task.Delay(1); }", "ValueTask", "async ValueTask member"),
				("public System.Threading.Tasks.ValueTask<long> Pending => default;", "property", "ValueTask-typed property"),
				("public static async void OnFire(object @this) { await System.Threading.Tasks.Task.Delay(1); }", "async void", "async void member"),
			})
			{
				var (arr, code) = Compile(member, "clssig");
				Assert.IsNull(arr, $"a class member the dispatcher cannot marshal must not compile ({why}); generated:\n{code}");
				Assert.IsTrue(code.Contains(expect), $"the diagnostic should name the problem ({why}); got:\n{code}");
			}

			// The shapes that CAN receive one all compile: a declared receiver, a receiver typed more precisely
			// than `object`, and a C# instance member -- which needs none, C# having bound it already.
			foreach (var ok in new[]
		{
			"[Keysharp.Runtime.Static] public static long Fine(object @this, long a) => a;",
				"public static long Named(object self, long a) => a;",
				"public static object Typed(Keysharp.Builtins.KeysharpObject @this, long a) => a;",
				"public object InstMethod(long a) => a;",
				"public long InstProp => 42;",
				"static long Hidden(long a) => a;",
			})
			{
				var (arr, code) = Compile(ok, "recvok");
				Assert.That(arr, Is.Not.Null, $"this member can receive its receiver and must compile: {ok}\n{code}");
			}
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CSharpModuleExports() => Assert.IsTrue(TestScript("directive-csharp-modules", false));

	[Test, Category("Directives")]
	public void CSharpModuleUsingScopes() => Assert.IsTrue(TestScript("directive-csharp-module-scopes", false));

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpFileScopes()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks_csfilescope_" + Guid.NewGuid().ToString("N"));
		var mods = Path.Combine(root, "mods");
		_ = Directory.CreateDirectory(mods);
		var savedPath = Environment.GetEnvironmentVariable("AhkLibPath");

		try
		{
			File.WriteAllText(Path.Combine(root, "vec.cs"),
							  "[Keysharp.Runtime.Static] public static object Tag(object @this) => \"cls-file\";");
			var s1 = Path.Combine(root, "s1.ks");
			File.WriteAllText(s1, "#NoTrayIcon\nclass C {\n#CSharp \"vec.cs\"\n}\nx := C.Tag()\n");
			var (arr1, code1, compilation1) = new CompilerHelper().CompileCodeToByteArray(s1, "s1");
			Assert.That(arr1, Is.Not.Null, "a class-body file form must compile:\n" + code1);
			Assert.IsTrue(compilation1.InlineCode.Contains("cls-file"), "the file's member must be emitted:\n" + compilation1.InlineCode);

			File.WriteAllText(Path.Combine(mods, "Fast.ahk"),
				"#define MODULE_CSHARP\n#CSharp\n#if MODULE_CSHARP\npublic static object BlockSymbol() => \"module-symbol\";\n#endif\n#EndCSharp\n#CSharp \"impl.cs\"\n");
			File.WriteAllText(Path.Combine(mods, "impl.cs"), "public static object Crunch() => \"file-mod\";");
			var main = Path.Combine(root, "main.ks");
			File.WriteAllText(main, "#NoTrayIcon\n#import \"Fast\" { Crunch, BlockSymbol }\nx := Crunch()\ny := BlockSymbol()\n");
			Environment.SetEnvironmentVariable("AhkLibPath", mods);
			var (arr2, code2, compilation2) = new CompilerHelper().CompileCodeToByteArray(main, "main");
			Assert.That(arr2, Is.Not.Null, "a module file's file form must resolve beside the module file:\n" + code2);
			Assert.IsTrue(compilation2.InlineCode.Contains("file-mod"), "the module file's member must be emitted:\n" + compilation2.InlineCode);
			Assert.IsTrue(compilation2.InlineCode.Contains("module-symbol"), "module-local symbols must reach inline C#:\n" + compilation2.InlineCode);

			var ordered = Path.Combine(root, "ordered.ks");
			File.WriteAllText(ordered, "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n"
				+ "#CSharp\n#nullable enable\n#EndCSharp\nclass Holder {\n#CSharp\npublic object First() => null;\n#EndCSharp\n}\n");
			var orderedDiagnostics = UnitDiagnostics(ordered, "ordered", sourceIsFile: true);
			Assert.That(orderedDiagnostics.Any(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error), Is.False);
			Assert.IsTrue(orderedDiagnostics.Any(diagnostic => diagnostic.Id == "CS8603"),
				"the preceding module block's nullable context must reach the class block");

			File.WriteAllText(ordered, "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n"
				+ "#CSharp\n#nullable enable\n#EndCSharp\nclass Holder {\n#CSharp\npublic object First() => new object();\n"
				+ "#nullable disable\n#pragma warning disable CS0162\n#EndCSharp\n}\n"
				+ "#CSharp\npublic static object Later() { return null; return null; }\n#EndCSharp\nx := Later()\n");
			var laterDiagnostics = UnitDiagnostics(ordered, "later", sourceIsFile: true);
			Assert.That(laterDiagnostics.Any(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error), Is.False);
			Assert.That(laterDiagnostics.Any(diagnostic => diagnostic.Id is "CS8603" or "CS0162"),
				Is.False,
				"trailing class-block nullable and pragma directives must reach the later module block");
		}
		finally
		{
			Environment.SetEnvironmentVariable("AhkLibPath", savedPath);

			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CSharpLibraryFile()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks_cslib_" + Guid.NewGuid().ToString("N"));
		var lib = Path.Combine(root, "Lib");
		_ = Directory.CreateDirectory(lib);

		try
		{
			File.WriteAllText(Path.Combine(lib, "Fast.cs"), "public static object FastValue() => \"fast\";");
			File.WriteAllText(Path.Combine(lib, "Math.cs"), "public static long Add(long a, long b) => a + b;");
			File.WriteAllText(Path.Combine(lib, "My Lib.cs"), "public static object SpacedValue() => \"space\";");
			var script = Path.Combine(root, "main.ks");
			File.WriteAllText(script,
				"#NoTrayIcon\n#CSharp <Fast>\n#CSharp <Math_Add>\n#CSharp <My Lib>\nx := FastValue()\ny := Add(2, 3)\nz := SpacedValue()\n");

			var (arr, code, compilation) = new CompilerHelper().CompileCodeToByteArray(script, "cslib");
			Assert.That(arr, Is.Not.Null, "library and underscore-fallback C# files must compile:\n" + code);
			Assert.IsTrue(compilation.InlineCode.Contains("FastValue") && compilation.InlineCode.Contains("Add")
				&& compilation.InlineCode.Contains("SpacedValue"), "all library members must be emitted:\n" + compilation.InlineCode);

			File.WriteAllText(script, "#NoTrayIcon\n#CSharp <MissingLibrary>\n");
			var (missing, missingCode, _) = new CompilerHelper().CompileCodeToByteArray(script, "missingcslib");
			Assert.IsNull(missing, "a missing C# library must stop compilation:\n" + missingCode);
			Assert.IsTrue(missingCode.Contains("library not found") && missingCode.Contains("MissingLibrary"),
				"the diagnostic must name the missing library:\n" + missingCode);
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives"), NonParallelizable]
	public void CSharpSearchOrder()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks_csfile_" + Guid.NewGuid().ToString("N"));
		var local = Path.Combine(root, "local");
		var shared = Path.Combine(root, "shared");
		_ = Directory.CreateDirectory(local);
		_ = Directory.CreateDirectory(shared);
		var savedPath = Environment.GetEnvironmentVariable("AhkLibPath");
		var savedCwd = Directory.GetCurrentDirectory();

		try
		{
			var script = Path.Combine(local, "s.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#CSharp \"helper.cs\"\nHelp()\n");
			Environment.SetEnvironmentVariable("AhkLibPath", shared);

			File.WriteAllText(Path.Combine(shared, "helper.cs"), "public static object Help() => \"shared\";");
			var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(script, "s");
			Assert.That(arr, Is.Not.Null, "a file on the module search path must be found:\n" + code);

			File.WriteAllText(Path.Combine(local, "helper.cs"), "public static object Help() => \"local\";");
			var (arr2, code2, compilation2) = new CompilerHelper().CompileCodeToByteArray(script, "s");
			Assert.That(arr2, Is.Not.Null, code2);
			Assert.IsTrue(compilation2.InlineCode.Contains("\"local\""), "the directive's own directory must win; got:\n" + compilation2.InlineCode);

			File.Delete(Path.Combine(local, "helper.cs"));
			File.Delete(Path.Combine(shared, "helper.cs"));
			var cwd = Path.Combine(root, "cwd");
			_ = Directory.CreateDirectory(cwd);
			File.WriteAllText(Path.Combine(cwd, "helper.cs"), "public static object Help() => \"cwd\";");
			Directory.SetCurrentDirectory(cwd);
			Environment.SetEnvironmentVariable("AhkLibPath", "");
			var (arr3, code3, _) = new CompilerHelper().CompileCodeToByteArray(script, "s");
			Assert.IsNull(arr3, "the working directory must not be searched; generated:\n" + code3);
			Assert.IsTrue(code3.Contains("cannot find") && code3.Contains("Looked in:"),
						  "a miss should say where it looked; got:\n" + code3);
		}
		finally
		{
			Directory.SetCurrentDirectory(savedCwd);
			Environment.SetEnvironmentVariable("AhkLibPath", savedPath);

			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void CompileScriptCSharp() => Assert.IsTrue(TestScript("directive-csharp-compilescript", false));
}
