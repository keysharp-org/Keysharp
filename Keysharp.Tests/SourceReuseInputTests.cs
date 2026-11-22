namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class SourceReuseInputTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n";
	private string directory;
	private readonly CompilerComponent compiler = new();
	private bool verifySourceReuse;
	private CultureInfo culture, uiCulture;

	[SetUp]
	public void CreateSourceReuseFixture()
	{
		directory = Path.Combine(Path.GetTempPath(), "ks-source-reuse-inputs-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		UnitCodeCache.Clear();
		verifySourceReuse = CompilerHelper.VerifySourceReuse;
		CompilerHelper.VerifySourceReuse = true;
		culture = CultureInfo.CurrentCulture;
		uiCulture = CultureInfo.CurrentUICulture;
		CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
		CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
	}

	[TearDown]
	public void RemoveSourceReuseFixture()
	{
		CompilerHelper.VerifySourceReuse = verifySourceReuse;
		CultureInfo.CurrentCulture = culture;
		CultureInfo.CurrentUICulture = uiCulture;
		UnitCodeCache.Clear();
		Directory.Delete(directory, recursive: true);
	}

	[Test]
	public void RootBodyEditsReuseImportedLowering()
	{
		Write("Lib.ks", "Value() => 42\n");
		WriteMain("#Import \"Lib.ks\" as Lib\nValue() => Lib.Value()\n");
		var first = Compile();
		Assert.That(Instance(first, "Lib.ks").Lowered, Is.True);
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
		WriteMain("#Import \"Lib.ks\" as Lib\nValue() => Lib.Value() + 1\nAdded := 1\n");
		var edited = Compile();
		Assert.That(Instance(edited, "main.ks").Lowered, Is.True);
		Assert.That(Instance(edited, "Lib.ks").Lowered, Is.False);
		Assert.That(Instance(edited, "Lib.ks").CodeId, Is.EqualTo(Instance(first, "Lib.ks").CodeId));
		Assert.That(Instance(edited, "main.ks").CodeId, Is.Not.EqualTo(Instance(first, "main.ks").CodeId));
		AssertMatchesFull(edited);
	}

	[Test]
	public void MutableCultureChangesInvalidateImportedLowering()
	{
		var mutable = new CultureInfo("");
		CultureInfo.CurrentCulture = mutable;
		Write("Lib.ks", "#MaxThreads +2\nValue() => 1\n");
		WriteMain("#Import \"Lib.ks\" as Lib\n");
		var before = Compile();
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
		mutable.NumberFormat.PositiveSign = "~";
		var changed = Compile();
		Assert.That(Instance(changed, "Lib.ks").Lowered, Is.True);
		Assert.That(Instance(changed, "Lib.ks").CodeId, Is.Not.EqualTo(Instance(before, "Lib.ks").CodeId),
			"the positive sign changes #MaxThreads integer parsing");
		AssertMatchesFull(changed);
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
	}

	[Test]
	public void RepeatedIncludesKeepEverySelectedOccurrence()
	{
		Write("a/Foo_A.ks", "Value += 1\n");
		Write("b/Foo_A.ks", "Value += 2\n");
		Write("Lib.ks", "Value := 0\n#IncludeAgain \"a/Foo_A.ks\"\n#IncludeAgain \"b/Foo_A.ks\"\n"
			+ "#IncludeAgain <Foo_A>\nGet() => Value\n");
		WriteMain("#Import \"Lib.ks\" as Lib\n");
		var libraryPath = Environment.GetEnvironmentVariable("AhkLibPath");
		try
		{
			Environment.SetEnvironmentVariable("AhkLibPath", Path.Combine(directory, "a"));
			var before = Compile();
			Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
			Environment.SetEnvironmentVariable("AhkLibPath", Path.Combine(directory, "b"));
			var changed = Compile();
			Assert.That(Instance(changed, "Lib.ks").Lowered, Is.True);
			Assert.That(Instance(changed, "Lib.ks").CodeId, Is.Not.EqualTo(Instance(before, "Lib.ks").CodeId),
				"both files are in the source dictionary, but the final included occurrence changed");
			AssertMatchesFull(changed);
		}
		finally { Environment.SetEnvironmentVariable("AhkLibPath", libraryPath); }
	}

	[Test]
	public void IncomingImportsKeepFinalBindingOrder()
	{
		Write("Dep.ks", "A() => 1\nB() => 2\n");
		Write("Lib.ks", "#Import \"Dep.ks\" { * }\n");
		const string main = "#Import \"Lib.ks\" as Lib\n";
		WriteMain(main);
		var before = Compile();
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
		WriteMain(main + "#Import \"Lib.ks\" { B }\n");
		var changed = Compile();
		Assert.That(Instance(changed, "Dep.ks").Lowered, Is.False);
		Assert.That(Instance(changed, "Lib.ks").Lowered, Is.True);
		Assert.That(Instance(changed, "Lib.ks").CodeId, Is.Not.EqualTo(Instance(before, "Lib.ks").CodeId),
			"the incoming named import pre-populates B before the wildcard binds A");
		AssertMatchesFull(changed);
	}

	[Test]
	public void ReflectionAndCompatibilityContextsInvalidateImportedLowering()
	{
		Write("Lib.ks", "Value() => 1\n");
		WriteMain("#Import \"Lib.ks\" as Lib\n");
		_ = Compile();
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
		var types = Script.TheScript.ReflectionsData.stringToTypes;
		var added = "SourceReuseFixture" + Guid.NewGuid().ToString("N");
		try
		{
			types.Add(added, typeof(string));
			var changed = Compile();
			Assert.That(Instance(changed, "Lib.ks").Lowered, Is.True);
			AssertMatchesFull(changed);
		}
		finally { types.Remove(added); }
		_ = Compile();
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
		var compatibility = Script.currentCompatibilityLevel;
		try
		{
			Script.currentCompatibilityLevel = Script.RequiresVersion(2, 1) ? 0 : CompatibilityVersions.Level(2, 1);
			var changed = Compile();
			Assert.That(Instance(changed, "Lib.ks").Lowered, Is.True);
			AssertMatchesFull(changed);
		}
		finally { Script.currentCompatibilityLevel = compatibility; }
	}

	[Test]
	public void PreprocessorOnlyIncludesAndNullDefinesRemainDistinct()
	{
		Write("flags.inc", "#define FLAG\n");
		Write("Lib.ks", "#Include flags.inc\n#if FLAG\nValue() => 1\n#else\nValue() => 2\n#endif\n#undef FLAG\n");
		WriteMain("#Import \"Lib.ks\" as Lib\n");
		var before = Compile();
		Assert.That(Instance(Compile(), "Lib.ks").Lowered, Is.False);
		Write("flags.inc", "#undef FLAG\n");
		var changed = Compile();
		Assert.That(Instance(changed, "Lib.ks").Lowered, Is.True);
		Assert.That(Instance(changed, "Lib.ks").CodeId, Is.Not.EqualTo(Instance(before, "Lib.ks").CodeId));
		AssertMatchesFull(changed);

		var nullDefine = Compile(defines: [null]);
		Assert.That(Instance(Compile(defines: [null]), "Lib.ks").Lowered, Is.False);
		var nulDefine = Compile(defines: ["\0"]);
		Assert.That(Instance(nulDefine, "Lib.ks").Lowered, Is.True);
		Assert.That(Instance(nulDefine, "Lib.ks").CodeId, Is.Not.EqualTo(Instance(nullDefine, "Lib.ks").CodeId));
		AssertMatchesFull(nulDefine, ["\0"]);
	}

	private IScriptCompilationResult Compile(bool reuse = true, string[] defines = null)
	{
		var result = compiler.Compile(new ScriptCompileRequest
		{
			ScriptPath = Path.Combine(directory, "main.ks"),
			CompilationName = "source-reuse-inputs",
			Output = ScriptCompilationOutput.InMemory,
			ReuseUnchangedUnits = reuse,
			ReportUnitReuse = true,
			Defines = defines,
		});
		Assert.That(result.Success, Is.True, result.ErrorText);
		Assert.That(result.UnitReuseReport, Is.Not.Null);
		return result;
	}

	private void AssertMatchesFull(IScriptCompilationResult result, string[] defines = null)
	{
		var full = Compile(reuse: false, defines: defines);
		Assert.That(CompiledUnitFormat.Pack(result.CompiledGraph), Is.EqualTo(CompiledUnitFormat.Pack(full.CompiledGraph)));
		Assert.That(result.WarningText, Is.EqualTo(full.WarningText));
	}

	private static UnitInstanceReport Instance(IScriptCompilationResult result, string file) =>
		result.UnitReuseReport.Instances.Single(instance => instance.Files.Any(path => Path.GetFileName(path).Equals(file, StringComparison.Ordinal)));

	private void WriteMain(string source) => Write("main.ks", Directives + source);

	private void Write(string name, string source)
	{
		var path = Path.Combine(directory, name);
		Directory.CreateDirectory(Path.GetDirectoryName(path));
		File.WriteAllText(path, source);
	}
}
