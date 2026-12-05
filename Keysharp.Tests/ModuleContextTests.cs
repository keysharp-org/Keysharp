namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void ContextAliases() => Assert.IsTrue(TestScript("module-context-alias", false));

	[TestCase(ScriptCompilationOutput.InMemory), TestCase(ScriptCompilationOutput.Assembly), Category("Module")]
	public void FileModuleContext(ScriptCompilationOutput output)
	{
		var script = Path.Combine(path, "module-file-context.ahk");
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			ScriptPath = script, Output = output, OutputDirectory = Path.GetTempPath(),
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var graph = CompiledUnitFormat.Unpack(CompiledUnitFormat.Pack(compilation.CompiledGraph));
		ScriptExecutionState.SourcePath = script;
		Assert.That(RunGraph(graph), Is.EqualTo("pass"));
	}
}
