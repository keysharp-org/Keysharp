namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void Start() => Assert.IsTrue(TestScript("module-start", false));
}
