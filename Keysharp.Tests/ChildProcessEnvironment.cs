namespace Keysharp.Tests;

/// <summary>What every process the tests start inherits.</summary>
[SetUpFixture]
public class ChildProcessEnvironment
{
	private string extractionRoot;

	[OneTimeSetUp]
	public void SetEnvironment()
	{
		extractionRoot = Directory.CreateTempSubdirectory("keysharp-test-bundles-").FullName;
		Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", extractionRoot);
		// An executable the host cannot start reports on stderr instead of opening a window.
		Environment.SetEnvironmentVariable("DOTNET_DISABLE_GUI_ERRORS", "1");
	}

	[OneTimeTearDown]
	public void RemoveExtractedFiles()
	{
		Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", null);
		Environment.SetEnvironmentVariable("DOTNET_DISABLE_GUI_ERRORS", null);

		try { Directory.Delete(extractionRoot, true); }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
	}
}
