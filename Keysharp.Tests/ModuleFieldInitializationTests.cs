namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void FirstUseFields() => Assert.IsTrue(TestScript("module-first-use-fields", false));
}
