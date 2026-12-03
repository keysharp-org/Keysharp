namespace Keysharp.Tests;

[Category("Internal"), Category("Curated")]
public class StartupRoutingTests : TestRunner
{
	[TestCase(false), TestCase(true)]
	public void PackageDeclarationRoutesLoadErrors(bool enabled)
	{
		var source = (enabled ? "#ErrorStdOut\n" : "") + "#Warn StdOut\n#Warn All, StdOut\n#Package Example.Package 1.0.0\n";
		var (program, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source);
		Assert.IsEmpty(diagnostics);
		var lowerer = new Keysharp.Compilation.Syntax.Lowerer();
		var tree = lowerer.Build(program, "package-routing");
		Assert.That(tree, Is.Not.Null, string.Join(Environment.NewLine, lowerer.Diagnostics));
		Assert.That(lowerer.Application.LoadPackages, Is.True);
		Assert.That(lowerer.Application.ErrorStdOut, Is.EqualTo(enabled));
	}

	[Test]
	public void HeadlessInformationUsesStandardOutput()
	{
		var previous = Environment.GetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS");
		try
		{
			Environment.SetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS", "1");
			var chooseDialog = typeof(Keysharp.Internals.Scripting.Runner).GetMethod("TryShowInfoMessageBox", BindingFlags.NonPublic | BindingFlags.Static);
			Assert.IsFalse((bool)chooseDialog.Invoke(null, ["information"]));
		}
		finally { Environment.SetEnvironmentVariable("KEYSHARP_FORCE_HEADLESS", previous); }
	}

	// The switch routes a failing #DllLoad, a load-time error, but not an error the script raises once it runs.
	[TestCase("#DllLoad \"keysharp-routing-missing.dll\"\n", false, null)]
	[TestCase("#DllLoad \"keysharp-routing-missing.dll\"\n", true, "Failed to load DLL")]
	[TestCase("#DllLoad \"*i keysharp-routing-missing.dll\"\nthrow Error(\"runtime-routing\")\n", true, null)]
	public void SwitchRoutesLoadErrorsOnly(string body, bool withSwitch, string expected)
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = "#NoTrayIcon\n#Warn StdOut\n#Warn All, StdOut\n" + body,
			CompilationName = "switch-routing",
			Output = ScriptCompilationOutput.InMemory,
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var previousArgs = ScriptExecutionState.KeysharpArgs;
		var previousError = Console.Error;
		using var error = new StringWriter();
		try
		{
			ScriptExecutionState.KeysharpArgs = withSwitch ? ["--errorstdout"] : [];
			var entry = CompiledUnitLoader.Load(compilation.CompiledGraph, isCompiled: false);
			Console.SetError(error);
			InvokeCompiledScript(() =>
			{
#if WINDOWS
				_ = StaTask.RunSync(() => CompiledUnitLoader.Execute(entry, []));
#else
				try { _ = CompiledUnitLoader.Execute(entry, []); }
				catch (Keysharp.Builtins.Flow.UserRequestedExitException) { }
#endif
			});
		}
		finally
		{
			Console.SetError(previousError);
			ScriptExecutionState.KeysharpArgs = previousArgs;
		}
		if (expected == null)
			Assert.That(error.ToString(), Does.Not.Contain("Failed to load DLL").And.Not.Contain("runtime-routing"));
		else
			Assert.That(error.ToString(), Does.Contain(expected));
	}
}
