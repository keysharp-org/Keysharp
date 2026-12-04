namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void InitializationMainExit() => Assert.IsTrue(TestScript("module-initialization-main-exit", false));

	[Test, Category("Module")]
	public void InitializationAhkExit() => Assert.IsTrue(TestScript("module-initialization-ahk-exit", false));

	[Test, Category("Module")]
	public void InitializationMainFailure() => Assert.IsTrue(TestScript("module-initialization-main-failure", false));
}
