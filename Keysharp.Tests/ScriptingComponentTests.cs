namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class ScriptingComponentTests : TestRunner
{
	[SetUp]
	public void ResetComponents() => ScriptingComponentRegistry.ResetForTests();

	[TearDown]
	public void ClearComponents() => ScriptingComponentRegistry.ResetForTests();

	private const string leanBody = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\nFileAppend(RegExReplace('lean-fail', 'fail', 'pass') '|' A_ScriptFullPath '|' A_ScriptDir, '*')\nExitApp(0)\n";
	private readonly string sharedRoot = Path.Combine(Path.GetTempPath(), "ks-component-shared-" + Guid.NewGuid().ToString("N"));
	private readonly Lazy<string> leanExecutable;
	private readonly Lazy<(string Target, string HostRoot)> cksTarget;

	// Artifacts that several tests only read are built on first use, so a filtered run pays only for what it needs.
	public ScriptingComponentTests()
	{
		leanExecutable = new(BuildLeanExecutable);
		cksTarget = new(BuildCksTarget);
	}

	[OneTimeTearDown]
	public void DeleteSharedArtifacts()
	{
		try
		{ Directory.Delete(sharedRoot, true); }
		catch { }
	}

	[Test]
	public void RoslynIsolation()
	{
		var coreReferences = typeof(Script).Assembly.GetReferencedAssemblies().Select(reference => reference.Name).ToArray();
		Assert.That(coreReferences.Any(name => name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)),
			Is.False,
			"Keysharp.Core must remain runnable without Roslyn.");
		Assert.That(coreReferences, Does.Not.Contain("System.CodeDom"), "CodeDOM diagnostics belong to the compiler component.");

		Assert.IsTrue(ScriptingComponentRegistry.TryGetSyntaxValidator(out var parser, out var failure), failure);
		Assert.That(parser.Id, Is.EqualTo(ScriptingComponentIds.Parser));
		var parserReferences = parser.GetType().Assembly.GetReferencedAssemblies().Select(reference => reference.Name).ToArray();
		Assert.That(parserReferences.Any(name => name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)),
			Is.False,
			"the parser component must support validation without Roslyn.");

		Assert.IsTrue(ScriptingComponentRegistry.TryGetCompiler(out var compiler, out failure), failure);
		Assert.That(compiler.Id, Is.EqualTo(ScriptingComponentIds.Compiler));
		Assert.IsTrue((compiler.Capabilities & ScriptingCapability.Compilation) != 0);
	}

	[Test]
	public void ParserOnly()
	{
		Assert.IsTrue(ScriptingComponentRegistry.TryGetSyntaxValidator(out var parser, out var failure), failure);
		Assert.IsTrue(parser.ValidateSyntax(new ScriptSyntaxValidationRequest { SourceText = "x := 1" }).Success);
		var scriptPath = Path.GetFullPath(Path.Combine("component-tests", "invalid.ahk"));
		var invalid = parser.ValidateSyntax(new ScriptSyntaxValidationRequest { SourceText = "x := (", ScriptPath = scriptPath });
		Assert.That(invalid.Success, Is.False);
		Assert.IsNotEmpty(invalid.Diagnostics);
		Assert.IsTrue(invalid.Diagnostics.All(diagnostic => diagnostic.FilePath == scriptPath),
			"parser diagnostics should retain the caller's complete script path");

		var routed = parser.ValidateSyntax(new ScriptSyntaxValidationRequest { SourceText = "#ErrorStdOut\nx := (" });
		Assert.That(routed.Success, Is.False);
		Assert.IsTrue(routed.ErrorStdOut);
	}

	[Test]
	public void WarningSuccess()
	{
		var warning = new ScriptSyntaxValidationResult
		{
			Diagnostics = [new("warning", ScriptDiagnosticSeverity.Warning)]
		};
		Assert.IsTrue(warning.Success);
		Assert.That(new ScriptSyntaxValidationResult
		{
			Diagnostics = [new("error", ScriptDiagnosticSeverity.Error)]
		}.Success, Is.False);
	}

	[Test]
	public void SourceSelection()
	{
		var compiler = new CompilerComponent();
		_ = Assert.Throws<ArgumentException>(() => compiler.Compile(new ScriptCompileRequest()));
		_ = Assert.Throws<ArgumentException>(() => compiler.Compile(new ScriptCompileRequest
		{
			SourceText = "x := 1",
			ScriptPath = "script.ks",
		}));
	}

	[TestCase(ScriptCompilationOutput.InMemory)]
	[TestCase(ScriptCompilationOutput.Assembly)]
	[TestCase(ScriptCompilationOutput.Executable)]
	[TestCase(ScriptCompilationOutput.CSharpProject)]
	public void CompilationResultOutputs(ScriptCompilationOutput output)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\nx := 1\n",
			CompilationName = "result-outputs",
			Output = output,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		Assert.That(result.CompiledGraph, Is.Not.Null);
		Assert.That(result.AssemblyBytes != null, Is.EqualTo(output is ScriptCompilationOutput.Assembly or ScriptCompilationOutput.Executable));
		Assert.That(result.ProjectFiles.Length > 0, Is.EqualTo(output == ScriptCompilationOutput.CSharpProject));
		Assert.That(result.GeneratedCode, Is.Null);
		Assert.That(result.CompiledCode, Is.Null);
	}

	[TestCase("#ErrorStdOut\nx := (\n", true)]
	[TestCase("x := (\n#ErrorStdOut\n", false)]
	[TestCase("text := \"#ErrorStdOut\"\n; #ErrorStdOut\nx := (\n", false)]
	[TestCase("#if false\n#ErrorStdOut\n#endif\nx := (\n", false)]
	[TestCase("#if false\n#ErrorStdOut\n#else\n#ErrorStdOut\n#endif\nx := (\n", true)]
	[TestCase("#if false\nx := \"unterminated\n#endif\n#ErrorStdOut\nx := (\n", true)]
	[TestCase("#ErrorStdOut\n#EndIf\n", true)]
	[TestCase("#EndIf\n#ErrorStdOut\n", false)]
	[TestCase("#ErrorStdOut\nx := \"unterminated\n", true)]
	[TestCase("x := \"unterminated\n#ErrorStdOut\n", false)]
	public void ErrorStdOutOrder(string source, bool expected)
	{
		var result = new ParserComponent().ValidateSyntax(new ScriptSyntaxValidationRequest { SourceText = source });
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorStdOut, Is.EqualTo(expected));
	}

	[Test]
	public void ErrorStdOutIncludes()
	{
		var root = NewComponentRoot();
		_ = Directory.CreateDirectory(root);
		var dependency = Path.Combine(root, "Routing.ahk");
		var parser = new ParserComponent();

		using (new TestDirectory(root))
		{
			ScriptSyntaxValidationResult Validate(string source) => parser.ValidateSyntax(new()
			{
				SourceText = source,
				ScriptPath = Path.Combine(root, "main.ahk"),
				IncludeDirectory = root,
			});

			Assert.IsTrue(Validate("#ErrorStdOut\n#Include \"missing.ahk\"\n").ErrorStdOut);
			Assert.That(Validate("#Include \"missing.ahk\"\n#ErrorStdOut\n").ErrorStdOut, Is.False);

			foreach (var body in new[] { "#ErrorStdOut\n#EndIf\n", "#ErrorStdOut\nx := \"unterminated\n" })
			{
				File.WriteAllText(dependency, body);
				var included = Validate("#Include \"Routing.ahk\"\nx := 1\n");
				Assert.That(included.Success, Is.False);
				Assert.IsTrue(included.ErrorStdOut);
			}

			IScriptCompilationResult CompileImport(string source) => new CompilerComponent().Compile(new ScriptCompileRequest
			{
				SourceText = source,
				IncludeDirectory = root,
				CompilationName = "routing-import",
				Output = ScriptCompilationOutput.InMemory,
			});

			File.WriteAllText(dependency, "#ErrorStdOut\nvalue := (\n");
			var imported = CompileImport("#Import \"Routing\"\nvalue := 1\n");
			Assert.That(imported.Success, Is.False);
			Assert.IsTrue(imported.ErrorStdOut);
			Assert.That(imported.ErrorText, Does.Contain("Routing.ahk"));

			File.WriteAllText(dependency, "value := (\n");
			Assert.IsTrue(CompileImport("#ErrorStdOut\n#Import \"Routing\"\n").ErrorStdOut);
			Assert.That(CompileImport("#Import \"Routing\"\n#ErrorStdOut\n").ErrorStdOut, Is.False);

			// An include that exists but cannot be read fails to load as AutoHotkey's does, or is skipped under *i.
			var locked = Path.Combine(root, "Locked.ahk");
			File.WriteAllText(locked, "x := 1\n");
			FileStream holder = null;
			if (OperatingSystem.IsWindows())
				holder = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
			else
				File.SetUnixFileMode(locked, UnixFileMode.None);
			try
			{
				var unreadable = true;
				if (holder == null)
					try { File.ReadAllText(locked); unreadable = false; }
					catch (UnauthorizedAccessException) { }
				if (unreadable)
				{
					var failed = CompileImport("#ErrorStdOut\n#Include \"Locked.ahk\"\n");
					Assert.That(failed.Success, Is.False);
					Assert.IsTrue(failed.ErrorStdOut);
					Assert.That(failed.ErrorText, Does.Contain("cannot be opened").And.Not.Contain(" at Keysharp."));
					Assert.That(CompileImport("#Include \"Locked.ahk\"\n#ErrorStdOut\n").ErrorStdOut, Is.False);
					var skipped = CompileImport("#ErrorStdOut\n#Include \"*i Locked.ahk\"\nx := 1\n");
					Assert.That(skipped.Success, Is.True, skipped.ErrorText);
				}
			}
			finally
			{
				holder?.Dispose();
				if (!OperatingSystem.IsWindows())
					File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			}

			const string nestedRouting = "SetRouting() {\n#ErrorStdOut\n}\n";
			const string missingImport = "#Import \"MissingRoutingImport.ahk\"\n";
			const string module = "#Module Routed\n";

			void AssertMissingImport(string source, bool routesToStdOut)
			{
				var result = CompileImport(source);
				Assert.That(result.Success, Is.False);
				Assert.That(result.ErrorText, Does.Contain("module not found: MissingRoutingImport.ahk"));
				Assert.That(result.ErrorStdOut, Is.EqualTo(routesToStdOut), source);
			}

			AssertMissingImport(module + nestedRouting + missingImport, true);
			AssertMissingImport(module + missingImport + nestedRouting, false);

			File.WriteAllText(dependency, "#Module __Main:Routed\n" + missingImport);
			AssertMissingImport("#Import \"Routing\"\n" + module + nestedRouting, true);
			const string brokenInline = "#CSharp\npublic static object Broken() => ;\n#EndCSharp\n";
			foreach (var before in new[] { true, false })
			{
				File.WriteAllText(dependency, (before ? "#ErrorStdOut\n" : "") + brokenInline + (before ? "" : "#ErrorStdOut\n"));
				foreach (var directive in new[] { "#Include \"Routing.ahk\"\n", "#Import \"Routing\"\n" })
				{
					var result = CompileImport(directive);
					Assert.That(result.Success, Is.False);
					Assert.That(result.ErrorText, Does.Contain("#CSharp"));
					Assert.That(result.ErrorStdOut, Is.EqualTo(before), directive);
				}
			}
			Assert.That(CompileImport("#ErrorStdOut\n#Import \"Routing\"\n").ErrorStdOut, Is.True,
				"the main header also covers an imported file whose own directive follows its error");
		}
	}

	[TestCase("#ErrorStdOut\nx := (\n", null, true)]
	[TestCase("#ErrorStdOut invalid\nx := 1\n", "accepts no arguments", true)]
	[TestCase("#ErrorStdOut\n#App { GuiTheme: \"Bad\" }\n", "GuiTheme", true)]
	[TestCase("#App { GuiTheme: \"Bad\" }\n#ErrorStdOut\n", "GuiTheme", false)]
	[TestCase("SetRouting() {\n#ErrorStdOut\n}\n#App { GuiTheme: \"Bad\" }\n", "GuiTheme", true)]
	[TestCase("#App { GuiTheme: \"Bad\" }\nSetRouting() {\n#ErrorStdOut\n}\n", "GuiTheme", false)]
	[TestCase("#ErrorStdOut\n#CSharp\npublic static object Broken() => ;\n#EndCSharp\n", "#CSharp", true)]
	[TestCase("#CSharp\npublic static object Broken() => ;\n#EndCSharp\n#ErrorStdOut\n", "#CSharp", false)]
	[TestCase("#CSharp\npublic static object Broken() => ;\n#EndCSharp\n#ErrorStdOut\n#CSharp\npublic static object Later() => 1L;\n#EndCSharp\n", "#CSharp", false)]
	[TestCase("#Module First\n#CSharp\npublic static object Broken() => ;\n#EndCSharp\n#Module Later\n#ErrorStdOut\n#CSharp\npublic static object Valid() => 1L;\n#EndCSharp\n", "#CSharp", false)]
	[TestCase("#ErrorStdOut\n#CSharp \"MissingRoutingInline.cs\"\n", "#CSharp", true)]
	[TestCase("#CSharp \"MissingRoutingInline.cs\"\n#ErrorStdOut\n", "#CSharp", false)]
	[TestCase("#ErrorStdOut\nf() {\n}\nf() {\n}\n", "function declaration conflicts", true)]
	[TestCase("f() {\n}\nf() {\n}\n#ErrorStdOut\n", "function declaration conflicts", false)]
	[TestCase("#ErrorStdOut\nclass C {\n}\nclass C {\n}\n", "class declaration conflicts", true)]
	[TestCase("class C {\n}\nclass C {\n}\n#ErrorStdOut\n", "class declaration conflicts", false)]
	[TestCase("#ErrorStdOut\nclass A {\nclass B {\n}\nclass B {\n}\n}\n", "class declaration conflicts", true)]
	[TestCase("class A {\nclass B {\n}\nclass B {\n}\n}\n#ErrorStdOut\n", "class declaration conflicts", false)]
	[TestCase("class A {\n#ErrorStdOut\nclass B {\n}\nclass B {\n}\n}\n", "class declaration conflicts", true)]
	[TestCase("class A {\nclass B {\n}\n#ErrorStdOut\nclass B {\n}\n}\n", "class declaration conflicts", true)]
	[TestCase("class A {\nclass B {\n}\nclass B {\n}\n#ErrorStdOut\n}\n", "class declaration conflicts", false)]
	[TestCase("#ErrorStdOut\nWork() {\n}\n#CSharp\npublic static object Work() => 1L;\n#EndCSharp\n", "declared both as a script function", true)]
	[TestCase("Work() {\n}\n#CSharp\npublic static object Work() => 1L;\n#EndCSharp\n#ErrorStdOut\n", "declared both as a script function", false)]
	[TestCase("#ErrorStdOut\n#CSharp\npublic static object Twice() => 1L;\n#EndCSharp\n#CSharp\npublic static object Twice() => 2L;\n#EndCSharp\n", "conflicts with another declaration", true)]
	[TestCase("#CSharp\npublic static object Twice() => 1L;\n#EndCSharp\n#CSharp\npublic static object Twice() => 2L;\n#EndCSharp\n#ErrorStdOut\n", "conflicts with another declaration", false)]
	[TestCase("#ErrorStdOut\nfn := Named(p, p) => p\n", "existing parameter", true)]
	[TestCase("fn := Named(p, p) => p\n#ErrorStdOut\n", "existing parameter", false)]
	public void ErrorStdOutCompilation(string source, string diagnostic, bool expected)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = source,
			CompilationName = "routing-error",
			Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorStdOut, Is.EqualTo(expected));
		if (diagnostic != null)
			Assert.That(result.ErrorText, Does.Contain(diagnostic));
	}

	[Test]
	public void AppThemeIsolation()
	{
		const string hostTheme = "HostTheme";
		s.AccessorData.guiTheme = hostTheme;
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#App { GuiTheme: \"Dark\" }\nx := 1\n",
			CompilationName = "app-theme-host-isolation",
			Output = ScriptCompilationOutput.InMemory,
		});

		Assert.IsTrue(result.Success, result.ErrorText);
		Assert.That(Script.TheScript, Is.SameAs(s));
		Assert.That(s.AccessorData.guiTheme, Is.EqualTo(hostTheme));
	}

	// Keyview's full view shows the code as compiled, while its readable view leaves the
	// location stamps and global:: roots out and stays parseable as C#: names that are C# keywords end up inside
	// generated identifiers (a nested function's FN_add_1, a label's KS_lbl_fixed), where '@' is not allowed.
	[Test]
	public void GeneratedCode()
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "Outer() {\n\tadd(x) => x + 1\n\tlock(x) {\n\t\treturn x * 2\n\t}\n\tGoto fixed\nfixed:\n\treturn lock(add(1))\n}\nOuter()\nswitch 2 {\ncase Outer(): y := 1\n}\n",
			CompilationName = "generated-code",
			Output = ScriptCompilationOutput.InMemory,
			EmitGeneratedCode = true,
		});

		Assert.IsTrue(result.Success, result.ErrorText);
		Assert.That(result.CompiledCode, Does.Contain("KS_frame.Location ="));
		Assert.That(result.GeneratedCode, Does.Not.Contain("KS_frame"));
		Assert.That(result.CompiledCode, Does.Contain(": global::Keysharp.Runtime.Module"));
		Assert.That(result.GeneratedCode, Does.Not.Contain("global::"));
		Assert.That(result.GeneratedCode, Does.Contain(".SwitchCase("));
		var errors = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(result.GeneratedCode).GetDiagnostics()
			.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
		Assert.IsEmpty(errors, string.Join("\n", errors));
	}

	[Test]
	public void GeneratedCodeAcrossUnits()
	{
		var root = NewComponentRoot();
		Directory.CreateDirectory(root);
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(Path.Combine(root, "Library.ahk"), "#ErrorStdOut\n#Warn All, StdOut\nWork() => 42\n");
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#Import \"Library.ahk\" as Library\nValue := Library.Work()\n",
			CompilationName = "generated-code-units",
			IncludeDirectory = root,
			Output = ScriptCompilationOutput.InMemory,
			EmitGeneratedCode = true,
		});

		Assert.IsTrue(result.Success, result.ErrorText);
		var header = @"(?m)^// Unit [0-9]+:.*\r?$";
		var readableHeaders = System.Text.RegularExpressions.Regex.Matches(result.GeneratedCode, header).Select(match => match.Value).ToArray();
		var exactHeaders = System.Text.RegularExpressions.Regex.Matches(result.CompiledCode, header).Select(match => match.Value).ToArray();
		Assert.That(readableHeaders, Has.Length.EqualTo(2));
		Assert.That(exactHeaders, Is.EqualTo(readableHeaders));

		foreach (var code in new[] { result.GeneratedCode, result.CompiledCode })
		{
			// A unit names another unit's module class through the namespace of the slot it binds.
			Assert.That(code, Does.Match(@"using KS_Module_Library = (global::)?N\d{20}00001\.Program\.KS_File_0;"));
			foreach (var unit in System.Text.RegularExpressions.Regex.Split(code, header).Where(unit => !string.IsNullOrWhiteSpace(unit)))
			{
				var errors = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(unit).GetDiagnostics()
					.Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToArray();
				Assert.That(errors, Is.Empty, string.Join("\n", errors.Select(error => error.ToString())));
			}
		}
		Assert.That(result.GeneratedCode, Does.Not.Contain("global::"));
	}

	[Test]
	public void NativeConstructors()
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\nclass NativeBase extends Buffer {\n}\nclass NativeDerived extends NativeBase {\n}\nstruct NativeStorage {\nNumber: Int32\n}\n",
			CompilationName = "native-constructors",
			Output = ScriptCompilationOutput.InMemory,
		});
		Assert.IsTrue(result.Success, result.ErrorText);
		var types = CompiledUnitLoader.Load(result.CompiledGraph, isCompiled: false).GetTypes();
		var classes = types.Where(type => typeof(Keysharp.Builtins.Buffer).IsAssignableFrom(type) || typeof(Struct).IsAssignableFrom(type)).ToArray();
		Assert.That(classes, Has.Length.EqualTo(3));
		var callbacks = 0;
		var callback = new KeysharpFunc((Func<object, object>)(_ => ++callbacks));

		foreach (var type in classes.Where(type => typeof(Keysharp.Builtins.Buffer).IsAssignableFrom(type)))
		{
			var prototype = new Prototype(type);
			prototype.DefinePropInternal("__Init", new OwnPropsDesc(null, null, null, callback));
			prototype.DefinePropInternal("__New", new OwnPropsDesc(null, null, null, callback));
			var instance = FastCtor.Create(prototype);
			try
			{
				Assert.That(instance.Base, Is.SameAs(prototype));
				Assert.That(instance.GetType(), Is.EqualTo(type));
				Assert.That(instance.type, Is.EqualTo(type));
			}
			finally
			{
				(instance as IDisposable)?.Dispose();
			}
		}
		Assert.That(callbacks, Is.Zero);

		var module = types.Single(type => typeof(Keysharp.Runtime.Module).IsAssignableFrom(type));
		Assert.That(module.IsAbstract, Is.False);
		Assert.That(FastCtor.Instantiate(module).GetType(), Is.EqualTo(module));

		var storageType = classes.Single(type => typeof(Struct).IsAssignableFrom(type));
		var storagePrototype = new Prototype(storageType);
		var int32 = StructDefinition.Of(Script.TheScript.Vars.Prototypes[typeof(StructInt32)]);
		Assert.That(StructDefinition.DefineField(storagePrototype, "Later", int32), Is.EqualTo(StructFieldDefinition.Defined),
			"a prototype alone must leave the struct layout open");
		using var storage = (Struct)FastCtor.Create(storagePrototype);
		Assert.That(storage.GetType(), Is.EqualTo(storageType));
		Assert.That(storage.Base, Is.SameAs(storagePrototype));
		Assert.That(storage.Ptr, Is.Zero, "memory comes from initialization");
		Assert.That(StructDefinition.Of(storagePrototype).Layout.Size, Is.EqualTo(4));
	}

	[Test]
	public void DefaultRuntimeDirectory()
	{
		var root = NewComponentRoot();

		using (new TestDirectory(root))
		{
			var compiler = new CompilerComponent();
			var result = compiler.Compile(new ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#ErrorStdOut\nx := 1\n",
				CompilationName = "default-runtime-directory",
				Output = ScriptCompilationOutput.Executable,
			});
			Assert.IsTrue(result.Success, result.ErrorText);
			// The runtime's files are deployed whatever the working directory holds, such as a checkout with a stray
			// Keysharp.Core.dll that a launcher is started from.
			var workingDirectory = Path.Combine(root, "working");
			var output = Path.Combine(root, "output");
			_ = Directory.CreateDirectory(workingDirectory);
			File.WriteAllText(Path.Combine(workingDirectory, "Keysharp.Core.dll"), "decoy");
			var previous = Environment.CurrentDirectory;
			try
			{
				Environment.CurrentDirectory = workingDirectory;
				Assert.IsNull(CompiledScriptDeployment.Copy(() => result.SupportFiles, output));
			}
			finally { Environment.CurrentDirectory = previous; }
			Assert.That(File.ReadAllBytes(Path.Combine(output, "Keysharp.Core.dll")),
				Is.EqualTo(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Keysharp.Core.dll"))));
			Assert.That(Directory.GetFiles(root, "*", SearchOption.AllDirectories)
				.Where(file => !file.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray(), Has.Length.EqualTo(1),
				"nothing is written outside the destination");
		}
	}

	[Test]
	public void ComponentPolicy()
	{
		var compiler = new CompilerComponent();
		_ = Assert.Throws<ArgumentException>(() => compiler.Compile(new ScriptCompileRequest
		{
			SourceText = "x := 1",
			AdditionalComponents = ["typo"],
		}));
		_ = Assert.Throws<ArgumentException>(() => compiler.Compile(new ScriptCompileRequest
		{
			SourceText = "x := 1",
			AdditionalComponents = [ScriptingComponentIds.Compiler],
			ExcludedComponents = [ScriptingComponentIds.Compiler],
		}));
	}

	[Test]
	public void LoadableDiscovery()
	{
		var root = NewComponentRoot();

		using (new TestDirectory(root))
		{
			var malformed = ComponentDirectory(root, "parser");
			_ = Directory.CreateDirectory(malformed);
			File.WriteAllText(Path.Combine(malformed, "component.json"), "{not-json");
			ScriptingComponentRegistry.SetSearchRootsForTests(root);
			Assert.That(ScriptingComponentRegistry.IsAvailable(ScriptingCapability.SyntaxValidation), Is.False);
			Assert.That(ScriptingComponentRegistry.TryGetSyntaxValidator(out _, out var failure), Is.False);
			Assert.That(failure, Does.Contain("No installed 'parser' scripting component"));

			Directory.Delete(malformed, true);
			_ = Directory.CreateDirectory(malformed);
			File.WriteAllText(Path.Combine(malformed, "component.json"),
				// Declares the parser's full capability set on purpose: anything else is rejected as an
				// incomplete descriptor, and this fixture is meant to fail on its missing assembly instead.
				$"{{\"schemaVersion\":1,\"build\":\"{ScriptingComponentRegistry.CoreBuild}\",\"id\":\"parser\",\"version\":\"1.0.0\",\"assembly\":\"missing.dll\",\"type\":\"Missing.Parser\",\"capabilities\":[\"SyntaxValidation\",\"Tokenization\"],\"files\":[\"missing.dll\"]}}");
			ScriptingComponentRegistry.SetSearchRootsForTests(root);
			Assert.That(ScriptingComponentRegistry.IsAvailable(ScriptingCapability.SyntaxValidation), Is.False);
			Assert.That(ScriptingComponentRegistry.TryGetSyntaxValidator(out _, out failure), Is.False);
			Assert.That(failure.ToLowerInvariant(), Does.Contain("missing"));

			Directory.Delete(malformed, true);
			CopyComponentPayload(root, "parser");
			var descriptorPath = Path.Combine(malformed, "component.json");
			var descriptor = File.ReadAllText(descriptorPath).Replace(
				"Keysharp.Components.Scripting.Parser.ParserComponent", "System.String", StringComparison.Ordinal);
			File.WriteAllText(descriptorPath, descriptor);
			ScriptingComponentRegistry.SetSearchRootsForTests(root);
			Assert.That(ScriptingComponentRegistry.IsAvailable(ScriptingCapability.SyntaxValidation), Is.False);
			Assert.That(ScriptingComponentRegistry.TryGetSyntaxValidator(out _, out failure), Is.False);
			Assert.That(failure, Does.Contain("System.String"));
		}
	}

	[Test]
	public void ComponentBuild()
	{
		var staleRoot = NewComponentRoot();
		var currentRoot = NewComponentRoot();
		const string staleBuild = "0.0.0.1+00000000-0000-0000-0000-000000000000";
		var currentBuild = ScriptingComponentRegistry.CoreBuild;

		using (new TestDirectory(staleRoot))
		using (new TestDirectory(currentRoot))
		{
			foreach (var id in new[] { ScriptingComponentIds.Parser, ScriptingComponentIds.Compiler })
			{
				CopyComponentPayload(staleRoot, id);
				CopyComponentPayload(currentRoot, id);
				var descriptorPath = Path.Combine(ComponentDirectory(staleRoot, id), "component.json");
				var descriptor = File.ReadAllText(descriptorPath);
				Assert.That(descriptor, Does.Contain($"\"build\":\"{currentBuild}\""), $"the {id} is stamped with this build");
				File.WriteAllText(descriptorPath, descriptor.Replace(currentBuild, staleBuild, StringComparison.Ordinal));
			}

			ScriptingComponentRegistry.SetSearchRootsForTests(staleRoot);
			Assert.That(ScriptingComponentRegistry.TryGetSyntaxValidator(out _, out var failure), Is.False);
			Assert.That(failure, Does.Contain(staleBuild).And.Contain(currentBuild));
			Assert.That(ScriptingComponentRegistry.TryGetCompiler(out _, out failure), Is.False);
			Assert.That(failure, Does.Contain(staleBuild).And.Contain(currentBuild));
			Assert.That(ScriptingComponentRegistry.TryGetPayload(ScriptingComponentIds.Compiler, out _, out failure), Is.False);
			Assert.That(failure, Does.Contain(staleBuild).And.Contain(currentBuild), "a component of another build is not deployed");

			ScriptingComponentRegistry.SetSearchRootsForTests(staleRoot, currentRoot);
			Assert.IsTrue(ScriptingComponentRegistry.TryGetSyntaxValidator(out _, out failure), failure);
			Assert.IsTrue(ScriptingComponentRegistry.TryGetCompiler(out _, out failure), failure);
		}
	}

	[Test]
	public void DiscoveryFallback()
	{
		var brokenRoot = NewComponentRoot();
		var validRoot = NewComponentRoot();

		using (new TestDirectory(brokenRoot))
		using (new TestDirectory(validRoot))
		{
			var broken = ComponentDirectory(brokenRoot, "parser");
			_ = Directory.CreateDirectory(broken);
			File.WriteAllText(Path.Combine(broken, "component.json"),
				// Declares the parser's full capability set on purpose: anything else is rejected as an
				// incomplete descriptor, and this fixture is meant to fail on its missing assembly instead.
				$"{{\"schemaVersion\":1,\"build\":\"{ScriptingComponentRegistry.CoreBuild}\",\"id\":\"parser\",\"version\":\"1.0.0\",\"assembly\":\"missing.dll\",\"type\":\"Missing.Parser\",\"capabilities\":[\"SyntaxValidation\",\"Tokenization\"],\"files\":[\"missing.dll\"]}}");
			CopyComponentPayload(validRoot, "parser");
			var canonical = ComponentDirectory(validRoot, "parser");
			var ignored = ComponentDirectory(validRoot, "unrelated");
			Directory.Move(canonical, ignored);
			ScriptingComponentRegistry.SetSearchRootsForTests(validRoot);
			Assert.That(ScriptingComponentRegistry.IsAvailable(ScriptingCapability.SyntaxValidation), Is.False);
			Directory.Move(ignored, canonical);
			ScriptingComponentRegistry.SetSearchRootsForTests(brokenRoot, validRoot);

			Assert.IsTrue(ScriptingComponentRegistry.IsAvailable(ScriptingCapability.SyntaxValidation));
			Assert.IsTrue(ScriptingComponentRegistry.TryGetSyntaxValidator(out var parser, out var failure), failure);
			Assert.That(parser.Id, Is.EqualTo(ScriptingComponentIds.Parser));
		}
	}

	[Test]
	public void ParserRequired()
	{
		var root = NewComponentRoot();

		using (new TestDirectory(root))
		{
			CopyComponentPayload(root, "compiler");
			ScriptingComponentRegistry.SetSearchRootsForTests(root);
			Assert.IsTrue(ScriptingComponentRegistry.TryGetCompiler(out _, out var failure), failure);
			Assert.That(ScriptingComponentRegistry.TryGetSyntaxValidator(out _, out failure), Is.False);
			Assert.That(ScriptingComponentRegistry.IsAvailable(ScriptingCapability.SyntaxValidation), Is.False);
			Assert.That(failure.ToLowerInvariant(), Does.Contain("parser"));
		}
	}

	[Test]
	public void CliPolicy()
	{
		var script = Path.Combine(path, "assign-int.ahk");
		var syntax = Runner.Parse(["--validate-syntax", script]);
		Assert.IsTrue(syntax.SyntaxOnly);
		Assert.That(Runner.Parse(["--compile:exe", script]).Kind, Is.EqualTo(CliCommandKind.CompileExe));
		Assert.That(Runner.Parse(["--compile", "exe", script]).Kind, Is.EqualTo(CliCommandKind.Error));
		Assert.That(Runner.Parse(["--compile", "exe-min", script]).Kind, Is.EqualTo(CliCommandKind.Error));

		var policy = Runner.Parse(["--compile", "--with-parser", "--without-compiler", script]);
		Assert.That(policy.IncludeComponents, Has.Member("parser"));
		Assert.That(policy.ExcludeComponents, Has.Member("compiler"));

		var conflict = Runner.Parse(["--with-compiler", "--without-compiler", script]);
		Assert.That(conflict.Kind, Is.EqualTo(CliCommandKind.Error));

		Assert.That(Runner.Parse(["--with-component", "parsing", script]).Kind, Is.EqualTo(CliCommandKind.Error),
			"deployment policy accepts fixed unit IDs, not capability aliases");
		Assert.IsTrue((bool)Ks.IsComponentAvailable("parser"));
		Assert.IsTrue((bool)Ks.IsComponentAvailable("parsing"));
		Assert.IsTrue((bool)Ks.IsComponentAvailable("compiler"));
		Assert.IsTrue((bool)Ks.IsComponentAvailable("compilation"));
	}

	[Test]
	public void DeploymentPolicy()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-components-" + Guid.NewGuid().ToString("N"));
		var automaticRoot = Path.Combine(root, "automatic");
		var parserRoot = Path.Combine(root, "parser");

		using (new TestDirectory(root))
		{
			var compiler = new CompilerComponent();
			var automatic = compiler.Compile(new ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#ErrorStdOut\n#import \"Ks\" { IsComponentAvailable, RunScript }\nif IsComponentAvailable(\"compiler\")\n\tRunScript(\"x := 1\")\n",
				CompilationName = "automatic-component",
				RuntimeDirectory = AppContext.BaseDirectory,
				Output = ScriptCompilationOutput.Assembly,
			});
			Assert.IsTrue(automatic.Success, automatic.ErrorText);
			Assert.That(automatic.RequiredComponents, Has.Member("compiler"), automatic.GeneratedCode);
			Assert.IsNull(CompiledScriptDeployment.Copy(() => automatic.SupportFiles, automaticRoot));
			Assert.IsTrue(File.Exists(Path.Combine(automaticRoot, "components", "scripting", "compiler", "Microsoft.CodeAnalysis.CSharp.dll")));
			ScriptingComponentRegistry.ResetForTests();
			ScriptingComponentRegistry.AddSearchRoot(automaticRoot);
			Assert.IsTrue(ScriptingComponentRegistry.TryGetCompiler(out var deployedCompiler, out var loadFailure), loadFailure);
			Assert.That(deployedCompiler.Id, Is.EqualTo(ScriptingComponentIds.Compiler));

			var parserOnly = compiler.Compile(new ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#ErrorStdOut\nx := 1\n",
				CompilationName = "parser-component",
				RuntimeDirectory = AppContext.BaseDirectory,
				AdditionalComponents = [ScriptingComponentIds.Parser],
				Output = ScriptCompilationOutput.Assembly,
			});
			Assert.IsTrue(parserOnly.Success, parserOnly.ErrorText);
			Assert.That(parserOnly.RequiredComponents, Is.EquivalentTo(new[] { "parser" }));
			Assert.IsNull(CompiledScriptDeployment.Copy(() => parserOnly.SupportFiles, parserRoot));
			Assert.IsTrue(File.Exists(Path.Combine(parserRoot, "components", "scripting", "parser", "Keysharp.Components.Scripting.Parser.dll")));
			Assert.That(Directory.GetFiles(parserRoot, "Microsoft.CodeAnalysis*.dll", SearchOption.AllDirectories).Any(), Is.False);
			ScriptingComponentRegistry.ResetForTests();
			ScriptingComponentRegistry.AddSearchRoot(parserRoot);
			Assert.IsTrue(ScriptingComponentRegistry.TryGetSyntaxValidator(out var deployedParser, out loadFailure), loadFailure);
			Assert.IsTrue(deployedParser.ValidateSyntax(new ScriptSyntaxValidationRequest { SourceText = "x := 1" }).Success);

			var excluded = compiler.Compile(new ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#ErrorStdOut\n#import \"Ks\" { IsComponentAvailable, RunScript }\nif IsComponentAvailable(\"compiler\")\n\tRunScript(\"x := 1\")\n",
				CompilationName = "excluded-component",
				RuntimeDirectory = AppContext.BaseDirectory,
				ExcludedComponents = [ScriptingComponentIds.Compiler],
				Output = ScriptCompilationOutput.Assembly,
			});
			Assert.IsTrue(excluded.Success, excluded.ErrorText);
			Assert.IsEmpty(excluded.RequiredComponents);

			// Each run-time check pulls in the component it needs, so a compiled program carries it automatically.
			foreach (var (function, component) in new[] { ("CompileScript", "compiler"), ("ValidateScript", "parser") })
			{
				var checkedScript = compiler.Compile(new ScriptCompileRequest
				{
					SourceText = $"#NoTrayIcon\n#ErrorStdOut\n#import \"Ks\" {{ {function} }}\nresult := {function}(\"x := 1\")\n",
					CompilationName = "automatic-" + function + "-component",
					RuntimeDirectory = AppContext.BaseDirectory,
					Output = ScriptCompilationOutput.Assembly,
				});
				Assert.IsTrue(checkedScript.Success, checkedScript.ErrorText);
				Assert.That(checkedScript.RequiredComponents, Has.Member(component), function);
			}
		}
	}

	[Test]
	public void ReturnedGraphCannotChangeACachedLibrary()
	{
		var root = Directory.CreateTempSubdirectory("ks-component-ownership-").FullName;
		var compiler = new CompilerComponent();
		var previousMerging = CompiledUnitLoader.MergingOverride;
		try
		{
			CompiledUnitLoader.MergingOverride = true;
			File.WriteAllText(Path.Combine(root, "First.ahk"), "#Import \"Second\" {Value}\nFirstValue() => Value()\n");
			File.WriteAllText(Path.Combine(root, "Second.ahk"), "Value() => 1\n");
			IScriptCompilationResult Compile(int literal)
			{
				var result = compiler.Compile(new ScriptCompileRequest
				{
					SourceText = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"First\" {FirstValue}\nResult := FirstValue() + " + literal,
					IncludeDirectory = root, CompilationName = "ownership", Output = ScriptCompilationOutput.InMemory, ReportUnitReuse = true,
				});
				Assert.That(result.Success, Is.True, result.ErrorText);
				return result;
			}

			var first = Compile(1);
			var graph = first.CompiledGraph;
			var merged = graph.Merged.Single();
			var instance = graph.Instances[merged.Instances[0]];
			var unit = graph.GetUnit(instance.CodeId);
			var expectedImage = unit.CodeImage.ToArray();
			var expectedMerged = merged.CodeImage.ToArray();
			var expectedFile = instance.Source.Files[0];
			unit.CodeImage[0] ^= 0xff;
			merged.CodeImage[0] ^= 0xff;
			instance.Source.Files[0] = expectedFile with { Text = "changed by host" };
			first.UnitReuseReport.Merged.Single().Instances[0] = -1;

			using var stream = new MemoryStream();
			first.WriteRuntimeGraph(stream);
			stream.Position = 0;
			Assert.That(CompiledUnitFormat.Read(stream).Merged.Single().CodeImage, Is.EqualTo(expectedMerged));
			var edited = Compile(2);
			Assert.That(edited.UnitReuseReport.FrontendFilesReused, Is.EqualTo(2));
			var next = edited.CompiledGraph;
			Assert.That(next.GetUnit(instance.CodeId).CodeImage, Is.EqualTo(expectedImage));
			Assert.That(next.Merged.Single().CodeImage, Is.EqualTo(expectedMerged));
			Assert.That(next.Instances.Single(item => item.CodeId == instance.CodeId).Source.Files[0], Is.EqualTo(expectedFile));
		}
		finally
		{
			CompiledUnitLoader.MergingOverride = previousMerging;
			Directory.Delete(root, true);
		}
	}

	[Test]
	public void CodeImageIgnoresSourceCoordinates()
	{
		var root = NewComponentRoot();
		var original = Path.Combine(root, "original");
		var moved = Path.Combine(root, "moved");
		Directory.CreateDirectory(original);
		Directory.CreateDirectory(moved);
		const string main = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warning unit-compile-warning\n#Include helper.ahk\ntry Fail()\ncatch as problem {\nFileAppend(\"ROOT=\" A_ScriptFullPath \"|LINE=\" A_LineNumber \"|HELPER=\" HelperFile() \"|ERRORFILE=\" problem.File \"|ERRORLINE=\" problem.Line \"|STACK=\" problem.Stack, \"*\")\n}\n";
		const string helper = "NeverCalled() => UnitUnsetMarker\nHelperFile() => A_LineFile\nFail() {\nthrow Error(\"unit-location\")\n}\n";
		const string prefix = "; harmless source metadata change\n\n";
		var compiler = new CompilerComponent();
		using var cleanup = new TestDirectory(root);
		IScriptCompilationResult Compile(string directory, string padding)
		{
			File.WriteAllText(Path.Combine(directory, "main.ahk"), padding + main);
			File.WriteAllText(Path.Combine(directory, "helper.ahk"), padding + helper);
			var result = compiler.Compile(new ScriptCompileRequest
			{
				ScriptPath = Path.Combine(directory, "main.ahk"),
				CompilationName = "source-metadata",
				Output = ScriptCompilationOutput.InMemory,
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			Assert.That(result.CompiledGraph, Is.Not.Null);
			return result;
		}

		var before = Compile(original, "");
		var relocated = Compile(moved, "");
		Assert.That(relocated.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(before.CompiledGraph.EntryUnit.CodeImage));
		Assert.That(relocated.CompiledGraph.EntryUnit.Descriptor.CodeId, Is.EqualTo(before.CompiledGraph.EntryUnit.Descriptor.CodeId));
		var after = Compile(moved, prefix);
		Assert.That(after.CompiledGraph.EntryUnit.Descriptor.CodeId, Is.EqualTo(before.CompiledGraph.EntryUnit.Descriptor.CodeId));
		Assert.That(after.CompiledGraph.EntryUnit.CodeImage, Is.EqualTo(before.CompiledGraph.EntryUnit.CodeImage));
		Assert.That(after.WarningText, Does.Contain("6:1: unit-compile-warning"));
		Assert.That(before.WarningText, Does.Contain("4:1: unit-compile-warning"));
		Assert.That(after.CompiledGraph.EntryInstance.Source.Files.Select(file => file.Name), Does.Contain(Path.Combine(moved, "helper.ahk")));

		var firstOutput = RunGraph(before.CompiledGraph);
		var nextOutput = RunGraph(after.CompiledGraph);
		Assert.That(firstOutput, Does.Contain("ROOT=" + Path.Combine(original, "main.ahk")));
		Assert.That(firstOutput, Does.Contain("|LINE=8|"));
		Assert.That(firstOutput, Does.Contain("|ERRORLINE=4|"));
		Assert.That(nextOutput, Does.Contain("ROOT=" + Path.Combine(moved, "main.ahk")));
		Assert.That(nextOutput, Does.Contain("|LINE=10|"));
		Assert.That(nextOutput, Does.Contain("|HELPER=" + Path.Combine(moved, "helper.ahk")));
		Assert.That(nextOutput, Does.Contain("|ERRORFILE=" + Path.Combine(moved, "helper.ahk")));
		Assert.That(nextOutput, Does.Contain("|ERRORLINE=6|"));
		Assert.That(nextOutput, Does.Contain("(3) : ==> Warning:"));
		Assert.That(nextOutput, Does.Contain("throw Error(\"unit-location\")"));
		Assert.That(nextOutput, Does.Not.Contain(original));
	}

	// The entry instance's one #DllLoad as the runtime runs it, found by the location its code passes.
	private static SourceDllLoad EntryDllLoad(CompiledUnitGraph graph, Type program)
	{
		var units = CompiledUnitLoader.ForProgram(program);
		return units.GetDllLoad(units.GetSiteBase(program) + graph.EntryInstance.Source.DllLoads.Single().Site).Load;
	}

	[Test]
	public void CodeImageKeepsDllExpansionInMetadata()
	{
		var previousDirectory = Directory.GetCurrentDirectory();
		var root = Directory.CreateTempSubdirectory("ks-dll-expansion-").FullName;
		using var cleanup = new TestDirectory(root);
		var path = "%A_ScriptDir%" + Path.DirectorySeparatorChar + "unit-missing.dll";
		var compiler = new CompilerComponent();
		try
		{
			IScriptCompilationResult Compile(string directory)
			{
				Directory.SetCurrentDirectory(directory);
				var result = compiler.Compile(new ScriptCompileRequest
				{
					SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#DllLoad \"*i " + path + "\"\nx := 1\n",
					CompilationName = "unit-dll-input",
					Output = ScriptCompilationOutput.InMemory,
				});
				Assert.That(result.Success, Is.True, result.ErrorText);
				return result;
			}

			var firstDirectory = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
			var nextDirectory = Directory.CreateDirectory(Path.Combine(root, "next")).FullName;
			var first = Compile(firstDirectory).CompiledGraph;
			var firstAssembly = CompiledUnitLoader.Load(first, isCompiled: false);
			var firstProgram = CompiledUnitLoader.EntryProgram(firstAssembly);
			var firstSnapshot = EntryDllLoad(first, firstProgram);
			var next = Compile(nextDirectory).CompiledGraph;
			var nextAssembly = CompiledUnitLoader.Load(next, isCompiled: false);
			var nextProgram = CompiledUnitLoader.EntryProgram(nextAssembly);
			var nextSnapshot = EntryDllLoad(next, nextProgram);
			Assert.That(next.EntryUnit.CodeImage, Is.EqualTo(first.EntryUnit.CodeImage));
			Assert.That(next.EntryUnit.Descriptor.CodeId, Is.EqualTo(first.EntryUnit.Descriptor.CodeId));
			Assert.That(first.EntryInstance.Source.DllLoads.Single().Path, Is.EqualTo(path));
			Assert.That(next.EntryInstance.Source.DllLoads.Single().Path, Is.EqualTo(path));
			Assert.That(firstSnapshot.Path, Is.EqualTo(AsProcessPath(Path.Combine(firstDirectory, "unit-missing.dll"))));
			Assert.That(nextSnapshot.Path, Is.EqualTo(AsProcessPath(Path.Combine(nextDirectory, "unit-missing.dll"))));
			Assert.That(next.EntryInstance.Source.DllLoads.Single().IgnoreMissing, Is.True);
		}
		finally { Directory.SetCurrentDirectory(previousDirectory); }
	}

	[Test]
	public void PersistedUnitUsesArtifactIdentity()
	{
		var root = NewComponentRoot();
		Directory.CreateDirectory(root);
		var artifactPath = Path.Combine(root, "beta.cks");
		var previousPath = ScriptExecutionState.SourcePath;
		try
		{
			var result = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#DllLoad \"*i %A_ScriptName%\"\nx := 1\n",
				CompilationName = "alpha",
				Output = ScriptCompilationOutput.InMemory,
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			var graph = result.CompiledGraph;
			var direct = CompiledUnitLoader.Load(graph, isCompiled: false);
			var directProgram = CompiledUnitLoader.EntryProgram(direct);
			Assert.That(EntryDllLoad(graph, directProgram).Path, Is.EqualTo("alpha"));
			InvokeCompiledScript(() =>
			{
				_ = new Script(directProgram);
				Script.TheScript.SetApplicationName();
				Assert.That(A_ScriptName, Is.EqualTo("alpha"));
				Assert.That(A_ScriptFullPath, Is.EqualTo("*"));
			});

			var compiled = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#DllLoad \"*i %A_ScriptName%\"\nx := 1\n",
				CompilationName = "alpha",
				Output = ScriptCompilationOutput.Assembly,
			});
			Assert.That(compiled.Success, Is.True, compiled.ErrorText);
			File.WriteAllBytes(artifactPath, compiled.AssemblyBytes);
			var artifact = Assembly.Load(File.ReadAllBytes(artifactPath));
			ScriptExecutionState.SourcePath = artifactPath;
			var persisted = CompiledUnitLoader.LoadCompiled(artifact, isCompiled: false);
			var persistedProgram = CompiledUnitLoader.EntryProgram(persisted);
			Assert.That(EntryDllLoad(compiled.CompiledGraph, persistedProgram).Path, Is.EqualTo("beta.cks"));
			InvokeCompiledScript(() =>
			{
				_ = new Script(persistedProgram);
				Script.TheScript.SetApplicationName();
				Assert.That(A_ScriptName, Is.EqualTo("beta.cks"));
				Assert.That(A_ScriptFullPath, Is.EqualTo(artifactPath));
			});
		}
		finally
		{
			ScriptExecutionState.SourcePath = previousPath;
			Directory.Delete(root, true);
		}
	}

	[Test]
	public void AppAssetsStayOutOfTheCodeImage()
	{
		var root = NewComponentRoot();
		Directory.CreateDirectory(root);
		var main = Path.Combine(root, "main.ahk");
		var asset = Path.Combine(root, "payload.txt");
		using var cleanup = new TestDirectory(root);
		File.WriteAllText(main, "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#App { Files: [\"payload.txt\"] }\nx := 1\n");
		var compiler = new CompilerComponent();
		IScriptCompilationResult Compile(string text)
		{
			File.WriteAllText(asset, text);
			var result = compiler.Compile(new ScriptCompileRequest
			{
				ScriptPath = main,
				CompilationName = "unit-app-assets",
				Output = ScriptCompilationOutput.Assembly,
				OutputDirectory = root,
			});
			Assert.That(result.Success, Is.True, result.ErrorText);
			return result;
		}

		// An embedded file is the application's, which its program's own unit carries (D18), so changing it changes that
		// unit and its assembly; the graph's source metadata stays out of the code.
		var first = Compile("first payload");
		var next = Compile("other payload");
		Assert.That(next.CompiledGraph.EntryUnit.Descriptor.CodeId, Is.Not.EqualTo(first.CompiledGraph.EntryUnit.Descriptor.CodeId));
		Assert.That(next.AssemblyBytes, Is.Not.EqualTo(first.AssemblyBytes));
		Assert.That(Compile("first payload").AssemblyBytes, Is.EqualTo(first.AssemblyBytes), "the same input gives the same bytes");
		string Asset(IScriptCompilationResult result)
		{
			var artifact = Assembly.Load(result.AssemblyBytes);
			using var stream = artifact.GetManifestResourceStream(AppManifest.FileResourceName("payload.txt"));
			Assert.That(stream, Is.Not.Null);
			using var reader = new StreamReader(stream);
			return reader.ReadToEnd();
		}
		Assert.That(Asset(first), Is.EqualTo("first payload"));
		Assert.That(Asset(next), Is.EqualTo("other payload"));
	}

	[Test]
	public void CompiledUnitRejectsIncompatibleMetadata()
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Startup FileAppend('unexpected-startup', '*')\nx := 1\n",
			CompilationName = "unit-validation",
			Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		var graph = result.CompiledGraph;
		var unit = graph.EntryUnit;
		var originalScript = Script.TheScript;
		var packed = CompiledUnitFormat.Pack(graph);
		var roundtrip = CompiledUnitFormat.Unpack(packed);
		Assert.That(roundtrip.EntryUnit.CodeImage, Is.EqualTo(unit.CodeImage));
		Assert.That(roundtrip.EntryInstance.Source.Sites, Is.EqualTo(graph.EntryInstance.Source.Sites));
		CompiledUnitGraph WithUnit(CompiledUnit changed) => graph with { Units = [changed] };
		var invalidSites = graph with { Instances = [graph.EntryInstance with { Source = graph.EntryInstance.Source with { Sites = [default] } }] };
		Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Validate(invalidSites));
		var creator = Version.Parse(unit.Descriptor.CreatorVersion);
		var incompatibleCreator = WithUnit(unit with { Descriptor = unit.Descriptor with { CreatorVersion = $"{creator.Major + 1}.0.0.0" } });
		Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Validate(incompatibleCreator));
		var sameMinor = WithUnit(unit with { Descriptor = unit.Descriptor with { CreatorVersion = $"{creator.Major}.{creator.Minor}.{Math.Max(0, creator.Build)}.{Math.Max(0, creator.Revision) + 1}" } });
		// A compiled unit runs only on the build that wrote it, and nothing newer is accepted even from a transpiled project.
		Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Validate(sameMinor));
		Assert.Throws<InvalidDataException>(() => CompiledUnitFormat.Validate(sameMinor, transpiled: true));
		Assert.That(Script.TheScript, Is.SameAs(originalScript));
	}

	[Test, NonParallelizable]
	public void LeanExecutable()
	{
		ChildProcessEnvironment.RequireCache();
		// BuildLeanExecutable asserts the build carries no scripting components.
		var (ExitCode, StdOut, StdErr) = RunProcess(leanExecutable.Value, []);
		Assert.That(ExitCode, Is.Zero, StdErr);
		var path = AsProcessPath(leanExecutable.Value);
		Assert.That(StdOut.Trim(), Is.EqualTo($"lean-pass|{path}|{Path.GetDirectoryName(path)}"), StdErr);
	}

	/// <summary>
	/// The host checks that every file the bundled deps.json lists exists when a shared store is set, as profilers set one.
	/// </summary>
	[Test, NonParallelizable]
	public void LeanExecutableDependencies()
	{
		ChildProcessEnvironment.RequireCache();
		var store = Directory.CreateTempSubdirectory("ks-component-store-").FullName;

		try
		{
			_ = Directory.CreateDirectory(Path.Combine(store, RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
				$"net{Script.dotNetMajorVersion}.0"));
			var (ExitCode, _, StdErr) = RunProcess(leanExecutable.Value, [], start => start.Environment["DOTNET_SHARED_STORE"] = store);
			Assert.That(ExitCode, Is.Zero, StdErr);
		}
		finally
		{
			Directory.Delete(store, true);
		}
	}

	/// <summary>
	/// A build that fails after staging began leaves the previous executable as it was and removes what it staged. A script
	/// named after a file Keysharp's runtime deploys fails there, when its application files are checked with the runtime's.
	/// A build that would write over its own script fails before staging.
	/// </summary>
	[Test, NonParallelizable]
	public void FailedBuildKeepsPreviousExecutable()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-component-failed-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);

		using (new TestDirectory(root))
		{
			var script = Path.Combine(root, "Semver.ks");
			File.WriteAllText(script, "#App { ConsoleApp: true }\n" + leanBody);
			var executable = Path.ChangeExtension(script, OperatingSystem.IsWindows() ? ".exe" : null);
			File.WriteAllText(executable, "previous");
			var (ExitCode, StdOut, StdErr) = RunLauncher(["--errorstdout", "--compile:exe", script]);
			Assert.That(ExitCode, Is.Not.Zero);
			// A program named like an assembly it references is refused before anything is deployed (D24).
			Assert.That(StdOut + StdErr, Does.Contain("The script file name 'Semver.ks' is the name of an assembly the program references"));
			Assert.That(File.ReadAllText(executable), Is.EqualTo("previous"));
			Assert.That(Directory.GetDirectories(root), Is.Empty, "the build folder must be removed");

			// A --dest folder the failed build created is removed with it.
			var created = Path.Combine(root, "created");
			(ExitCode, _, _) = RunLauncher(["--errorstdout", "--compile:exe", "--dest", created + Path.DirectorySeparatorChar, script]);
			Assert.That(ExitCode, Is.Not.Zero);
			Assert.IsFalse(Directory.Exists(created));

			// A script whose name is the executable's, as an extensionless one is on Linux and macOS, is not overwritten.
			var self = Path.Combine(root, OperatingSystem.IsWindows() ? "self.exe" : "self");
			var source = "#App { ConsoleApp: true }\n" + leanBody;
			File.WriteAllText(self, source);
			(ExitCode, StdOut, StdErr) = RunLauncher(["--errorstdout", "--compile:exe", self]);
			Assert.That(ExitCode, Is.Not.Zero);
			Assert.That(StdOut + StdErr, Does.Contain("would replace its source script"));
			Assert.That(File.ReadAllText(self), Is.EqualTo(source));
		}
	}

#if WINDOWS
	/// <summary>A .cks or .dll carries only an #App icon, and an executable falls back to Keysharp's.</summary>
	[Test]
	public void DefaultIcon()
	{
		var root = Directory.CreateTempSubdirectory("ks-component-icon-").FullName;

		using (new TestDirectory(root))
		{
			var defaultIcon = Path.Combine(RepositoryRoot, "assets", "Keysharp.ico");
			var appIcon = Path.Combine(root, "app.ico");
			File.Copy(Path.Combine(RepositoryRoot, "Keysharp.Tests", "Code", "Gui", "monkey.ico"), appIcon);
			var plain = Path.Combine(root, "plain.ks");
			File.WriteAllText(plain, "#App { Version: \"1.2.3.4\" }\n" + leanBody);
			var custom = Path.Combine(root, "custom.ks");
			File.WriteAllText(custom, "#App { Version: \"1.2.3.4\", Icon: \"app.ico\" }\n" + leanBody);

			// The launcher compiles, as only its assembly carries the default icon.
			string Build(string script, string kind, string extension)
			{
				var output = Path.ChangeExtension(script, extension);
				var (exitCode, _, stdErr) = RunLauncher(["--errorstdout", kind, "--dest", output, script]);
				Assert.That(exitCode, Is.Zero, stdErr);
				return output;
			}

			static int[] IconPixels(string file)
			{
				using var icon = ImageHelper.ExtractIconWithSizeFromModule(file, 0, 32, 32);
				using var image = icon?.ToBitmap();
				return image == null ? null : [.. from y in Enumerable.Range(0, image.Height) from x in Enumerable.Range(0, image.Width) select image.GetPixel(x, y).ToArgb()];
			}

			var (keysharpPixels, appPixels) = (IconPixels(defaultIcon), IconPixels(appIcon));

			foreach (var extension in new[] { ".cks", ".dll" })
			{
				var withoutIcon = Build(plain, "--compile", extension);
				Assert.That(new FileInfo(withoutIcon).Length, Is.LessThan(new FileInfo(defaultIcon).Length), extension);
				Assert.That(IconPixels(withoutIcon), Is.Null, extension);
				Assert.That(Keysharp.Builtins.Files.FileGetVersion(withoutIcon), Is.EqualTo("1.2.3.4"), extension);
				Assert.That(File.ReadAllText(withoutIcon), Does.Contain("PerMonitorV2"), "the manifest is kept");

				var withIcon = Build(custom, "--compile", extension);
				Assert.That(IconPixels(withIcon), Is.EqualTo(appPixels), extension);
				Assert.That(Keysharp.Builtins.Files.FileGetVersion(withIcon), Is.EqualTo("1.2.3.4"), extension);
			}

			Assert.That(IconPixels(Build(plain, "--compile:exe", ".exe")), Is.EqualTo(keysharpPixels));
		}
	}

#endif
	/// <summary>
	/// An executable is a compiled script whatever its name, and finds components installed beside it.
	/// </summary>
	[Test, NonParallelizable]
	public void ExecutableIdentity()
	{
		var root = Directory.CreateTempSubdirectory("ks-component-identity-").FullName;

		using (new TestDirectory(root))
		{
			var script = Path.Combine(root, "identity.ks");
			File.WriteAllText(script, "#App { ConsoleApp: true }\n#NoTrayIcon\n#SingleInstance Off\n#ErrorStdOut\n#Warn All, StdOut\n"
				+ "#Import \"Ks\" { IsComponentAvailable }\n"
				+ "FileAppend(A_IsCompiled \"|\" A_ScriptFullPath \"|\" A_WorkingDir \"|\" IsComponentAvailable(\"compiler\"), \"*\")\nExitApp()\n");
			var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
			var executable = Path.Combine(output, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");
			var built = RunLauncher(["--errorstdout", "--compile:exe", "--without-compiler", "--dest", executable, script]);
			Assert.That(built.ExitCode, Is.Zero, built.StdErr);

			var expected = $"1|{AsProcessPath(executable)}|{AsProcessPath(root)}|";
			var (ExitCode, StdOut, StdErr) = RunProcess(executable, [], start => start.WorkingDirectory = root);
			Assert.Multiple(() =>
			{
				Assert.That(ExitCode, Is.Zero, StdErr);
				Assert.That(StdOut.Trim(), Is.EqualTo(expected + "0"), StdErr);

				var components = Path.Combine("components", "scripting", "compiler");
				var installed = Path.Combine(AppContext.BaseDirectory, components);

				foreach (var file in Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories))
				{
					var target = Path.Combine(output, components, Path.GetRelativePath(installed, file));
					_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
					File.Copy(file, target);
				}

				var withComponent = RunProcess(executable, [], start => start.WorkingDirectory = root);
				Assert.That(withComponent.StdOut.Trim(), Is.EqualTo(expected + "1"), withComponent.StdErr);
			});
		}
	}

	/// <summary>
	/// An executable runs Keysharp's managed code, its components and its own program from inside itself, as .NET's single-file
	/// mode does: compiling, running a child script, importing a module at run time and installing an embedded file all work,
	/// and the .NET host extracts nothing, as native libraries reach the disk through the store. A_KsCorePath names where the
	/// executable carries Keysharp.Core, which Keysharp's own icon functions read though no file is there.
	/// </summary>
	[Test, NonParallelizable]
	public void ExecutableRunsFromItself()
	{
		ChildProcessEnvironment.RequireCache();
		var root = Directory.CreateTempSubdirectory("ks-component-itself-").FullName;

		using (new TestDirectory(root))
		{
			var script = Path.Combine(root, "itself.ks");
			File.WriteAllText(Path.Combine(root, "data.txt"), "installed");
			File.WriteAllText(script, "#App { ConsoleApp: true, Files: [\"data.txt\"] }\n#NoTrayIcon\n#SingleInstance Off\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n"
				+ "#Import \"Ks\" { A_KsCorePath, CompileScript, RunScript }\n"
				+ "out := A_IsCompiled\n"
				+ "SplitPath(A_KsCorePath, &coreName, &coreDir)\n"
				+ "out .= '|' (coreDir = A_ScriptDir && coreName = 'Keysharp.Core.dll')\n"
				// Headless, as the run below is, Linux and macOS load no icon at all.
				+ (OperatingSystem.IsWindows() ? "TraySetIcon(A_KsCorePath, \"Keysharp_s.ico\")\nout .= (A_IconFile = A_KsCorePath)\n" : "out .= 1\n")
				+ "out .= '|' FileExist(A_KsCorePath) '|' CompileScript('x := 1').IsValid\n"
				+ "child := RunScript(\"#NoTrayIcon`n#ErrorStdOut`n#Warn StdOut`n#Warn All, StdOut`nFileAppend 'child', '*'`nExitApp 3\", false)\n"
				+ "out .= '|' child.ExitCode child.StdOut.Read() '|' Module.Import('mod').F()\n"
				// A native library the executable carries, loaded from the store.
				+ "out .= '|' RegExReplace('a-b', '-', '+')\n"
				+ "FileInstall('data.txt', A_ScriptDir '/got.txt', 1)\n"
				+ "FileAppend(out '|' FileRead(A_ScriptDir '/got.txt'), '*')\nExitApp()\n");
			var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
			File.WriteAllText(Path.Combine(output, "mod.ks"), "#Warn StdOut\nF() => 42\n");
			var executable = Path.Combine(output, OperatingSystem.IsWindows() ? "itself.exe" : "itself");
			var built = RunLauncher(["--errorstdout", "--compile:exe", "--dest", executable, script]);
			Assert.That(built.ExitCode, Is.Zero, built.StdErr);

			var extraction = Path.Combine(root, "extracted");
			(int ExitCode, string StdOut, string StdErr) Run(string file) => RunProcess(file, [], start =>
			{
				start.WorkingDirectory = output;
				start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extraction;
				start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
			});
			var (ExitCode, StdOut, StdErr) = Run(executable);
			Assert.That(ExitCode, Is.Zero, StdErr);
			Assert.That(StdOut.Trim(), Is.EqualTo("1|11||1|3child|42|a+b|installed"), StdErr);
			var extracted = Directory.Exists(extraction) ? Directory.GetFiles(extraction, "*", SearchOption.AllDirectories) : [];
			Assert.That(extracted, Is.Empty,
				"the host extracts nothing: native libraries reach the disk through the store");

			// Renamed, it still imports against the copy of the program it carries, and an unrelated assembly named after it
			// beside it is not taken for the program.
			var renamed = Path.Combine(output, OperatingSystem.IsWindows() ? "renamed.exe" : "renamed");
			File.Copy(executable, renamed);
			File.Copy(Path.Combine(AppContext.BaseDirectory, "Semver.dll"), Path.Combine(output, "renamed.dll"));
			(ExitCode, StdOut, StdErr) = Run(renamed);
			Assert.That(ExitCode, Is.Zero, StdErr);
			Assert.That(StdOut.Trim(), Is.EqualTo("1|11||1|3child|42|a+b|installed"), StdErr);
		}
	}

	/// <summary>
	/// ConsoleApp selects the Windows PE subsystem and a bare executable on macOS instead of an application bundle.
	/// </summary>
	[Test, NonParallelizable]
	public void ConsoleHost()
	{
		ChildProcessEnvironment.RequireCache();
		var root = Path.Combine(Path.GetTempPath(), "ks-component-console-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);

		using (new TestDirectory(root))
		{
			var consoleScript = Path.Combine(root, "console.ks");
			File.WriteAllText(consoleScript, "#App { ConsoleApp: true }\n" + leanBody);
			// A successful build replaces an earlier output.
			File.WriteAllText(Path.ChangeExtension(consoleScript, OperatingSystem.IsWindows() ? ".exe" : null), "previous");
			var consoleExe = BuildExecutable(consoleScript);
#if WINDOWS
			Assert.That(PeSubsystem(consoleExe), Is.EqualTo(3), "#App { ConsoleApp: true } must produce a console-subsystem executable");
			Assert.That(PeSubsystem(leanExecutable.Value), Is.EqualTo(2), "without the directive the executable must stay a GUI one");
#endif
			// The stamped host still has to run: a subsystem edit that corrupted it would fail only here.
			var (ExitCode, StdOut, StdErr) = RunProcess(consoleExe, []);
			Assert.That(ExitCode, Is.Zero, StdErr);
			var path = AsProcessPath(consoleExe);
			Assert.That(StdOut.Trim(), Is.EqualTo($"lean-pass|{path}|{Path.GetDirectoryName(path)}"), StdErr);
		}
	}

	[TestCase("apphost"), TestCase("dotnet"), TestCase("compiled")]
	public void InspectorProcess(string host)
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-inspector-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);

		using (new TestDirectory(root))
		{
			var helper = Path.Combine(root, "inspector helper.ks");
			File.WriteAllText(helper, "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n"
				+ "FileAppend('helper-pass:' A_Args.Length, '*')\nExitApp()\n");
			var compile = RunLauncher(["--errorstdout", "--compile", helper]);
			Assert.That(compile.ExitCode, Is.Zero, compile.StdErr);
			var parent = Path.Combine(root, "inspector parent.ks");
			File.WriteAllText(parent, """
				#NoTrayIcon
				#ErrorStdOut
				#Warn StdOut
				#Warn All, StdOut
				#CSharp
				public static object LaunchInspector(object target)
				{
					var runner = typeof(Keysharp.Runtime.Script).Assembly.GetType("Keysharp.Internals.Scripting.Runner", true);
					var method = runner.GetMethod("CreateRestartStartInfo", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
					var start = (System.Diagnostics.ProcessStartInfo)method.Invoke(null, new object[] { new string[] { "--script", (string)target } });
					start.RedirectStandardOutput = true;
					start.RedirectStandardError = true;
					using var child = System.Diagnostics.Process.Start(start);
					var output = child.StandardOutput.ReadToEndAsync();
					var error = child.StandardError.ReadToEndAsync();
					if (!child.WaitForExit(60000))
					{
						child.Kill(true);
						throw new System.TimeoutException("Inspector helper did not exit.");
					}
					if (child.ExitCode != 0)
						throw new System.Exception(error.GetAwaiter().GetResult());
					return output.GetAwaiter().GetResult();
				}
				#EndCSharp
				FileAppend(LaunchInspector(A_Args[1]), '*')
				ExitApp()
				""");
			var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");
			if (host == "compiled")
				executable = BuildExecutable(parent, "--with-compiler");

			foreach (var target in new[] { helper, Path.ChangeExtension(helper, ".cks") })
			{
				string[] arguments = host == "compiled" ? [target, "parent-only"] : [parent, target, "parent-only"];
				var (ExitCode, StdOut, StdErr) = host == "dotnet"
					? RunLauncher(arguments) : RunProcess(executable, arguments);
				Assert.That(ExitCode, Is.Zero, StdErr);
				Assert.That(StdOut.Trim(), Is.EqualTo("helper-pass:0"), target + ": " + StdErr);
			}
		}
	}

	[Test, NonParallelizable]
	public void EmbeddedCompilerProcess()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-component-embedded-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);

		using (new TestDirectory(root))
		{
			var script = Path.Combine(root, "embedded-compiler.ks");
			File.WriteAllText(script,
				"#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Ks\" { RunScript }\n"
				+ "info := RunScript(\"#NoTrayIcon`n#ErrorStdOut`n#Warn StdOut`n#Warn All, StdOut`nFileAppend('nested-pass', '*')`nExitApp(0)\")\n"
				+ "FileAppend(info.ExitCode ':' info.StdOut.Read(64), '*')\nExitApp()\n");

			var executable = BuildExecutable(script);
			Assert.IsTrue(ExecutableBuildTests.CarriedFiles(executable).Contains("components/scripting/compiler/component.json"),
				"the executable must carry the compiler its RunScript call needs");
			Assert.That(ExecutableBuildTests.BundledFiles(executable).Where(file => file.StartsWith("components/", StringComparison.Ordinal)), Is.Empty,
				"the compiler is in the payload, not a file of the bundle the host would extract");

			var (ExitCode, StdOut, StdErr) = RunProcess(executable, []);
			Assert.That(ExitCode, Is.Zero, StdErr);
			Assert.That(StdOut.Trim(), Is.EqualTo("0:nested-pass"), StdErr);
		}
	}

	[Test, NonParallelizable]
	public void CksSidecar()
	{
		// BuildCksTarget asserts the sidecar compiler was deployed and the host carries none of its own.
		var (target, hostRoot) = cksTarget.Value;
		var (ExitCode, StdOut, StdErr) = RunProcess("dotnet", [Path.Combine(hostRoot, "Keysharp.dll"), "--errorstdout", target]);
		Assert.That(ExitCode, Is.Zero, StdErr);
		Assert.That(StdOut.Trim(), Is.EqualTo($"{target}:0:nested-pass"), StdErr);
	}

	[Test, NonParallelizable]
	public void RunScriptCks()
	{
		var (target, hostRoot) = cksTarget.Value;
		var root = Path.Combine(Path.GetTempPath(), "ks-component-runscript-cks-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);

		using (new TestDirectory(root))
		{
			var outerSource = Path.Combine(root, "outer.ks");
			var outer = Path.Combine(root, "outer.cks");
			File.WriteAllText(outerSource,
				"#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Ks\" { RunScript }\n"
				+ $"info := RunScript('{target.Replace("'", "''")}')\n"
				+ "FileAppend(info.ExitCode ':' info.StdOut.Read(512), '*')\nExitApp()\n");
			var (ExitCode, StdOut, StdErr) = RunLauncher(["--errorstdout", "--compile", "--without-compiler", "--dest", outer, outerSource]);
			Assert.That(ExitCode, Is.Zero, "outer compile failed: " + StdErr);
			Assert.That(Directory.Exists(Path.Combine(root, "components", "scripting")),
				Is.False,
				"the outer artifact must not carry its own compiler");

			var run = RunProcess("dotnet", [Path.Combine(hostRoot, "Keysharp.dll"), "--errorstdout", outer]);
			Assert.That(run.ExitCode, Is.Zero, run.StdErr);
			Assert.That(run.StdOut.Trim(), Is.EqualTo($"0:{target}:0:nested-pass"), run.StdErr);
		}
	}

	[Test, NonParallelizable]
	public void StdoutSidecar()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-component-stdout-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(root);

		using (new TestDirectory(root))
		{
			var script = Path.Combine(root, "stdout.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#ErrorStdOut\nx := 1\n");
			var (ExitCode, StdOut, StdErr) = RunLauncher(["--errorstdout", "--compile", "--with-compiler", "--dest", "*", script]);
			Assert.That(ExitCode, Is.Not.Zero);
			Assert.IsTrue((StdOut + StdErr).Contains("requires sidecar scripting components", StringComparison.Ordinal),
				StdErr);
		}
	}

	private string BuildLeanExecutable()
	{
		var root = Path.Combine(sharedRoot, "lean");
		_ = Directory.CreateDirectory(root);
		var script = Path.Combine(root, "lean.ks");
		File.WriteAllText(script, leanBody);
		var executable = BuildExecutable(script);
		// Checked before any test runs it, so the lean shape cannot depend on test order.
		var files = ExecutableBuildTests.BundledFiles(executable);
		Assert.That(files, Does.Contain("lean.dll").And.Contain("lean.deps.json").And.Contain("lean.runtimeconfig.json"));
		Assert.That(files.Concat(ExecutableBuildTests.CarriedFiles(executable)).Where(file => file.StartsWith("components/scripting/", StringComparison.Ordinal)
			|| file.EndsWith("Microsoft.CodeAnalysis.dll", StringComparison.Ordinal)), Is.Empty);
#if LINUX
		// A GUI script carries the GUI backend, which the compiler's references leave out.
		Assert.That(files, Does.Contain("Eto.Gtk.dll").And.Contain("GtkSharp.dll"));
#endif
		return executable;
	}

	/// <summary>
	/// A .cks carrying a sidecar compiler, whose script runs a nested RunScript and prints its own path, plus a
	/// launcher host with no compiler of its own. Tests only run these, never modify them.
	/// </summary>
	private (string Target, string HostRoot) BuildCksTarget()
	{
		var root = Path.Combine(sharedRoot, "cks");
		var artifactRoot = Path.Combine(root, "artifact");
		var hostRoot = Path.Combine(root, "host");
		_ = Directory.CreateDirectory(artifactRoot);
		_ = Directory.CreateDirectory(hostRoot);

		var targetSource = Path.Combine(root, "target.ks");
		var target = Path.Combine(artifactRoot, "target.cks");
		File.WriteAllText(targetSource,
			"#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Ks\" { RunScript }\n"
			+ "ownPath := A_ScriptFullPath\n"
			+ "info := RunScript(\"#NoTrayIcon`n#ErrorStdOut`n#Warn StdOut`n#Warn All, StdOut`nFileAppend('nested-pass', '*')`nExitApp(0)\")\n"
			+ "FileAppend(ownPath ':' info.ExitCode ':' info.StdOut.Read(64), '*')\nExitApp()\n");

		var (ExitCode, _, StdErr) = RunLauncher(["--errorstdout", "--compile", "--with-compiler", "--dest", target, targetSource]);
		Assert.That(ExitCode, Is.Zero, "target compile failed: " + StdErr);
		Assert.IsTrue(File.Exists(target));
		Assert.IsTrue(File.Exists(Path.Combine(artifactRoot, "components", "scripting", "compiler", "component.json")));

		TestProcess.CopyLeanHost(hostRoot);
		Assert.That(Directory.Exists(Path.Combine(hostRoot, "components", "scripting")), Is.False);
		Assert.That(Directory.GetFiles(hostRoot, "Microsoft.CodeAnalysis*.dll", SearchOption.AllDirectories).Any(), Is.False);
		return (target, hostRoot);
	}

	/// <summary>
	/// Compiles a script to a single-file executable through the real launcher and returns its path. The name differs per
	/// platform: only Windows appends .exe, and on macOS a GUI script's executable sits inside an application bundle.
	/// </summary>
	private static string BuildExecutable(string script, params string[] switches)
	{
		var (ExitCode, StdOut, StdErr) = RunLauncher(["--errorstdout", "--compile:exe", .. switches, script]);
		Assert.That(ExitCode, Is.Zero, "compile failed: " + StdErr);
		var name = Path.GetFileNameWithoutExtension(script);
		var bundle = Path.ChangeExtension(script, ".app");
		var executable = OperatingSystem.IsWindows() ? Path.ChangeExtension(script, ".exe")
			: Directory.Exists(bundle) ? Path.Combine(bundle, "Contents", "MacOS", name) : Path.ChangeExtension(script, null);
		Assert.IsTrue(File.Exists(executable), $"compile produced no executable at {executable}");
		Assert.That(Directory.GetFiles(Path.GetDirectoryName(script), "*.dll"), Is.Empty, "the executable must carry its dependencies inside itself");
		return executable;
	}

	/// <summary>
	/// Reads the PE subsystem field (2 = Windows GUI, 3 = console) straight out of the file, since nothing in
	/// the .NET API surfaces it: the DOS header's e_lfanew at 0x3C locates the PE signature, and the field sits
	/// 92 bytes past it (4 signature + 20 COFF header + 68 into the optional header).
	/// </summary>
	private static int PeSubsystem(string executable)
	{
		var image = File.ReadAllBytes(executable);
		return BitConverter.ToUInt16(image, BitConverter.ToInt32(image, 0x3C) + 92);
	}

	private static (int ExitCode, string StdOut, string StdErr) RunLauncher(IReadOnlyList<string> arguments) =>
		RunProcess("dotnet", [Path.Combine(AppContext.BaseDirectory, "Keysharp.dll"), .. arguments]);

	// macOS resolves the links in a process's own path and working directory, and its temporary folder lies below one.
	private static string AsProcessPath(string path) => OperatingSystem.IsMacOS()
		&& (path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal)) ? "/private" + path : path;

	private static (int ExitCode, string StdOut, string StdErr) RunProcess(string executable, IReadOnlyList<string> arguments,
		Action<ProcessStartInfo> configure = null)
	{
		using var process = new Process { StartInfo = TestProcess.StartInfo(executable) };
		process.StartInfo.Environment["KEYSHARP_DAEMON"] = "0";
		process.StartInfo.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		configure?.Invoke(process.StartInfo);
		foreach (var argument in arguments)
			process.StartInfo.ArgumentList.Add(argument);

		_ = process.Start();
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		if (!process.WaitForExit(240000))
		{
			try
			{ process.Kill(true); }
			catch { }

			Assert.Fail($"'{executable}' did not exit within 240 seconds.");
		}

		// A crashed child can leave a grandchild (its dump writer, an orphaned spawn) holding the redirected
		// pipes open; an unbounded read here then hangs the whole test host until the blame collector aborts
		// the run. Fail just this test instead, naming the survivors so the holder is identifiable from CI logs.
		if (!Task.WaitAll([output, error], 60000))
			Assert.Fail($"'{executable}' exited (code {process.ExitCode}) but its output pipes stayed open; a child process is still attached to them."
				+ $"\nstdout so far: [{PipeContent(output)}]\nstderr so far: [{PipeContent(error)}]\nsurviving processes:\n{SurvivingProcesses()}");

		return (process.ExitCode, output.Result, error.Result);
	}

	private static string PipeContent(Task<string> pipe) => pipe.IsCompletedSuccessfully ? pipe.Result.Trim() : "<still open>";

	private static string SurvivingProcesses()
#if WINDOWS
		=>
		"<not captured on Windows>";

#else
	{
		try
		{
			using var ps = Process.Start(new ProcessStartInfo("ps", "-axo pid,ppid,etime,args")
			{
				RedirectStandardOutput = true,
				UseShellExecute = false,
			});
			var listing = ps.StandardOutput.ReadToEnd();
			_ = ps.WaitForExit(5000);
			return string.Join('\n', listing.Split('\n').Where(line =>
				line.Contains("dotnet") || line.Contains("Keysharp") || line.Contains("createdump")));
		}
		catch (Exception ex)
		{
			return $"<ps failed: {ex.Message}>";
		}
	}
#endif

	private static string NewComponentRoot() => Path.Combine(Path.GetTempPath(), "ks-components-" + Guid.NewGuid().ToString("N"));

	private static string ComponentDirectory(string root, string name) =>
		Path.Combine(root, "components", "scripting", name);

	private static void CopyComponentPayload(string root, string name)
	{
		var source = Path.Combine(AppContext.BaseDirectory, "components", "scripting", name);
		Assert.IsTrue(Directory.Exists(source), $"canonical {name} payload is missing at {source}");
		var destination = ComponentDirectory(root, name);
		_ = Directory.CreateDirectory(destination);
		foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
		{
			var copy = Path.Combine(destination, Path.GetRelativePath(source, file));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(copy));
			File.Copy(file, copy, true);
		}
	}
}
