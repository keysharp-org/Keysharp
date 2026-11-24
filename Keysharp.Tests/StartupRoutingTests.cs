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
		Assert.That(tree.ToFullString(), Does.Contain("MainScript.LoadPackages(" + (enabled ? "true" : "false") + ")"));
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

	[TestCase(false), TestCase(true)]
	public void PackageStartupRestoresErrorRouting(bool previous)
	{
		var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("EmptyPackageManifest",
			[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class Program { }")],
			[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
			new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		using var image = new MemoryStream();
		var result = compilation.Emit(image, manifestResources:
			[new ResourceDescription(Keysharp.Internals.Os.PackageManifest.ResourceName, () => new MemoryStream("{}"u8.ToArray()), true)]);
		Assert.IsTrue(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
		var program = Assembly.Load(image.ToArray()).GetType("Program");
		var savedProgram = s.ProgramType;
		var savedRouting = s.ErrorStdOut;
		try
		{
			s.ProgramType = program;
			s.ErrorStdOut = previous;
			s.LoadPackages(true);
			Assert.That(s.ErrorStdOut, Is.EqualTo(previous));
		}
		finally
		{
			s.ProgramType = savedProgram;
			s.ErrorStdOut = savedRouting;
		}
	}
}
