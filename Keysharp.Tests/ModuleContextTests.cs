namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void ContextAliases() => Assert.IsTrue(TestScript("module-context-alias", false));
}
