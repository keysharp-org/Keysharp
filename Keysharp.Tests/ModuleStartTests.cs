namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void ReferenceInitialization() => Assert.IsTrue(TestScript("module-start", false));
}
