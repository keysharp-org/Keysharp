namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class KeyviewCompilationTests : TestRunner
{
	[TestCase(false)]
	[TestCase(true)]
	public async Task PreservesCompilerOutput(bool inlineEntryPointAttribute)
	{
		var generated = string.Join(Environment.NewLine,
			"// Unit 0: main.ahk", "namespace Example", "{", "\tpublic class Module", "\t{", "\t\tpublic static object Value = 42;", "\t}", "}");
		var inline = inlineEntryPointAttribute ? "public class Inline { [System.STAThread] public static void Work() {} }" : null;
		var compilation = new Compilation(generated, inline);
		var compiler = new Compiler(compilation);
		var result = await Keyview.KeyviewCompilerRunner.RunCompile("Value := 42", Path.GetTempPath(), compiler);

		Assert.That(result.Success, Is.True, result.Error);
		using var transport = new MemoryStream(result.Program, writable: false);
		var program = ProgramTransport.Read(transport);
		using var reader = new BinaryReader(new MemoryStream(program, writable: false), Encoding.UTF8);
		Assert.That(reader.ReadByte(), Is.EqualTo(7), "the program starts with the runtime graph");
		var request = CompileDaemonProtocol.ReadRequest(reader, "child-runtime");
		Assert.That((request.SourceText, request.ScriptPath, request.CompilationName, request.IncludeDirectory),
			Is.EqualTo(("Value := 42", (string)null, "Keyview", Path.GetTempPath())));
		Assert.That(request.Defines, Is.Empty);
		Assert.That((request.Output, request.CodePage, request.IncludeFile), Is.EqualTo((ScriptCompilationOutput.InMemory, 0, "")));
		Assert.That(reader.BaseStream.Position, Is.EqualTo(reader.BaseStream.Length));
		Assert.That(compiler.Request.EmitGeneratedCode, Is.True);
		// The live view does not restore packages; the run it prepares may.
		Assert.That((compiler.Request.AllowPackageRestore, request.AllowPackageRestore), Is.EqualTo((false, true)));
		Assert.That(result.TrimmedCode, Does.StartWith(generated));
		if (inline == null)
			Assert.That(result.TrimmedCode, Is.EqualTo(generated));
		else
			Assert.That(result.TrimmedCode, Does.Contain("// ---- #CSharp (compiled as a separate file) ----").And.EndWith(inline));
		Assert.That(compilation.FullReads, Is.Zero);
		Assert.That(result.FullCode.Value, Does.StartWith("// Exact code" + Environment.NewLine + generated));
		_ = result.FullCode.Value;
		Assert.That(compilation.FullReads, Is.EqualTo(1));
	}

	// Keyview's compile takes an unchanged library unit from the store without emitting it, and shows the C# a compile with
	// an empty store shows.
	[Test]
	public async Task TakesStoredUnitsAndShowsTheSameCode()
	{
		var root = Directory.CreateTempSubdirectory("ks-keyview-store-").FullName;
		var store = CompiledStore.Folder;
		try
		{
			File.WriteAllText(Path.Combine(root, "Lib.ahk"), "Twice(x) => x * 2\n");
			const string main = "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#Import \"Lib\" {Twice}\nFileAppend(Twice(21), \"*\")\n";
			async Task<(string Trimmed, string Full)> Show()
			{
				var result = await Keyview.KeyviewCompilerRunner.RunCompile(main, root, new CompilerComponent());
				Assert.That(result.Success, Is.True, result.Error);
				return (result.TrimmedCode, result.FullCode.Value);
			}
			CompiledStore.Folder = Path.Combine(root, "clean");
			CompiledStore.ClearMemory();
			var clean = await Show();
			CompiledStore.Folder = Path.Combine(root, "store");
			CompiledStore.ClearMemory();
			_ = await Show();
			// As in a new Keyview process: the library comes from the store's folder, and the source text is compiled again.
			CompiledStore.ClearMemory();
			Assert.That(await Show(), Is.EqualTo(clean));
			CompiledStore.ClearMemory();
			var report = new CompilerComponent().Compile(new ScriptCompileRequest
			{
				SourceText = main, CompilationName = "Keyview", IncludeDirectory = root, Output = ScriptCompilationOutput.InMemory,
				EmitGeneratedCode = true, AllowPackageRestore = false, ReportUnitReuse = true,
			}).UnitReuseReport;
			Assert.That(report.Instances.Single(instance => !instance.IsEntryInstance) is { Reused: true, Emitted: false }, Is.True);
			Assert.That(report.Instances.Single(instance => instance.IsEntryInstance).Emitted, Is.True);
		}
		finally
		{
			CompiledStore.Folder = store;
			CompiledStore.ClearMemory();
			try { Directory.Delete(root, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
		}
	}

	[TestCase(false, false), TestCase(true, false), TestCase(false, true), TestCase(true, true)]
	public void FailedDeploymentPreservesAssembly(bool existingAssembly, bool copyFailure)
	{
		var root = Directory.CreateTempSubdirectory("ks-keyview-deploy-").FullName;
		try
		{
			var source = Path.Combine(root, "main.ahk");
			var output = Path.ChangeExtension(source, ".cks");
			byte[] previous = [1, 2, 3];
			if (existingAssembly) File.WriteAllBytes(output, previous);
			var support = Path.Combine(root, "support.dll");
			if (copyFailure)
			{
				File.WriteAllBytes(support, [7, 8, 9]);
				_ = Directory.CreateDirectory(Path.Combine(root, "blocked.dll"));
			}
			var compiler = new Compiler(new Compilation("", null, [4, 5, 6], [new(support, "blocked.dll")]));
			Assert.That(Keyview.KeyviewDocumentCompiler.TryCompile(source, compiler, out var path, out var error), Is.False);
			Assert.That(path, Is.EqualTo(output));
			Assert.That(error, Does.Contain(copyFailure ? "Copying compiled script support files" : "was not found"));
			Assert.That(File.Exists(output), Is.EqualTo(existingAssembly));
			if (existingAssembly) Assert.That(File.ReadAllBytes(output), Is.EqualTo(previous));
			Assert.That(Directory.GetFiles(root, "*.tmp"), Is.Empty);
		}
		finally { Directory.Delete(root, true); }
	}

	[Test]
	public void PackagingFailureKeepsWarnings()
	{
		const string warning = "warning from a successful compilation";
		var compilation = new Compilation("", null, warnings: warning);
		var outcome = CompileOutcome.From(new ScriptCompileRequest { Output = ScriptCompilationOutput.Assembly }, compilation);
		Assert.That(outcome.Status, Is.EqualTo(CompileDaemonStatus.CompileFailed));
		Assert.That(outcome.ErrorText, Does.StartWith("Preparing compiled artifact failed:").And.EndWith(Environment.NewLine + warning));
		Assert.That(outcome.ErrorText.Split([warning], StringSplitOptions.None), Has.Length.EqualTo(2), "the failure text includes its warning once");
		Assert.That(outcome.WarningText, Is.EqualTo(warning));
		Assert.That(outcome.HasProgram, Is.False);
	}

	private sealed class Compiler(IScriptCompilationResult compilation) : IScriptCompiler
	{
		public string Id => ScriptingComponentIds.Compiler;
		public ScriptingCapability Capabilities => ScriptingCapability.Compilation;
		internal ScriptCompileRequest Request;
		public IScriptCompilationResult Compile(ScriptCompileRequest request) { Request = request; return compilation; }
	}

	private sealed class Compilation(string code, string inline, byte[] image = null, ScriptSupportFile[] support = null, string warnings = null) : IScriptCompilationResult
	{
		internal int FullReads;
		public bool Success => true;
		// Keyview runs the runtime graph; packaging an artifact would only be unwrapped again.
		public byte[] AssemblyBytes => image ?? throw new NotSupportedException();
		public CompiledUnitGraph CompiledGraph => null;
		public ScriptSupportFile[] SupportFiles => support ?? [];
		public ScriptProjectFile[] ProjectFiles => [];
		public UnitReuseReport UnitReuseReport => null;
		public bool ErrorStdOut => false;
		public bool PackageRestoreNeeded => false;
		public void WriteRuntimeGraph(Stream stream) => stream.WriteByte(7);
		public string GeneratedCode => code;
		public string CompiledCode { get { ++FullReads; return "// Exact code" + Environment.NewLine + code; } }
		public string ErrorText => null;
		public string WarningText => warnings;
		public string InlineCode => inline;
		public IReadOnlyCollection<string> RequiredComponents => [];
		public bool ConsoleApp => false;
	}
}
