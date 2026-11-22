namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class KeyviewCompilationTests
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
		using var reader = new BinaryReader(new MemoryStream(result.Program, writable: false), Encoding.UTF8);
		Assert.That(reader.ReadByte(), Is.EqualTo(7), "the program starts with the runtime graph");
		var request = CompileDaemonProtocol.ReadRequest(reader, "child-runtime");
		Assert.That((request.SourceText, request.ScriptPath, request.CompilationName, request.IncludeDirectory),
			Is.EqualTo(("Value := 42", (string)null, "Keyview", Path.GetTempPath())));
		Assert.That(request.Defines, Is.Empty);
		Assert.That((request.Output, request.CodePage, request.IncludeFile), Is.EqualTo((ScriptCompilationOutput.InMemory, 0, "")));
		Assert.That(reader.BaseStream.Position, Is.EqualTo(reader.BaseStream.Length));
		Assert.That(compiler.Request.EmitGeneratedCode, Is.True);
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

	private sealed class Compiler(IScriptCompilationResult compilation) : IScriptCompiler
	{
		public string Id => ScriptingComponentIds.Compiler;
		public ScriptingCapability Capabilities => ScriptingCapability.Compilation;
		internal ScriptCompileRequest Request;
		public IScriptCompilationResult Compile(ScriptCompileRequest request) { Request = request; return compilation; }
	}

	private sealed class Compilation(string code, string inline) : IScriptCompilationResult
	{
		internal int FullReads;
		public bool Success => true;
		// Keyview runs the runtime graph; packaging an artifact would only be unwrapped again.
		public byte[] AssemblyBytes => throw new NotSupportedException();
		public CompiledUnitGraph CompiledGraph => null;
		public ScriptSupportFile[] SupportFiles => [];
		public ScriptProjectFile[] ProjectFiles => [];
		public UnitReuseReport UnitReuseReport => null;
		public bool ErrorStdOut => false;
		public bool PackageRestoreNeeded => false;
		public void WriteRuntimeGraph(Stream stream) => stream.WriteByte(7);
		public string GeneratedCode => code;
		public string CompiledCode { get { ++FullReads; return "// Exact code" + Environment.NewLine + code; } }
		public string ErrorText => null;
		public string WarningText => null;
		public string InlineCode => inline;
		public IReadOnlyCollection<string> RequiredComponents => [];
		public bool ConsoleApp => false;
	}
}
