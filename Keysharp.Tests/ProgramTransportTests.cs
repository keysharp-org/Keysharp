namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class ProgramTransportTests : TestRunner
{
	private const string Directives = "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n";
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
	private string directory;

	[SetUp]
	public void CreateRoot() => directory = Directory.CreateTempSubdirectory("keysharp-program-transport-").FullName;

	[TearDown]
	public void RemoveRoot() => Directory.Delete(directory, recursive: true);

	[TestCase(false), TestCase(true)]
	public async Task ProgramPreservesInputAndSourceImports(bool inlineEncoding)
	{
		var includes = Directory.CreateDirectory(Path.Combine(directory, "modules")).FullName;
		File.WriteAllText(Path.Combine(includes, "Lib.ahk"), Directives + "Value() => \"Tere, 世界\"\n");
		var encoding = inlineEncoding
			? "#CSharp\npublic static object UseUtf8Input() => System.Console.InputEncoding = System.Text.Encoding.UTF8;\n#EndCSharp\n#Startup UseUtf8Input()\n"
			: "#Import Ks { Clr }\nSystem := Clr.Load(\"System\")\nSystem.Console.InputEncoding := System.Text.Encoding.UTF8\n";
		var source = Directives + "padding := \"" + new string('x', 256 << 10) + "\"\n" + encoding
			+ "#Import \"Lib\" { Value }\nFileAppend(Value() \"|\" FileOpen(\"*\", \"r\").Read(), \"*\", \"UTF-8-RAW\")\n";
		var program = await CompileProgram(source, includes);
		Assert.That(program.Length, Is.GreaterThan(128 << 10), "The program must exceed the pipe buffer.");
		var result = await Run(program, Encoding.UTF8.GetBytes("sisend-é🙂"));
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("Tere, 世界|sisend-é🙂"));
		Assert.That(result.Error, Is.Empty);
	}

	[TestCase(-1), TestCase(0), TestCase(CompiledUnitFormat.MaximumArtifactBytes + 1), TestCase(int.MaxValue)]
	public void ProgramRejectsInvalidFrameLengths(int length)
	{
		var frame = ProgramTransport.Pack(stream => stream.WriteByte(1));
		BitConverter.TryWriteBytes(frame.AsSpan(8, sizeof(int)), length);
		using var input = new MemoryStream(frame);
		Assert.That(() => ProgramTransport.Read(input), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("length"));
	}

	[Test]
	public void ProgramRejectsOversizedLegacyInput()
	{
		using var input = new OversizedLegacyInput();
		Assert.That(() => ProgramTransport.Read(input), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("size limit"));
		Assert.That(input.Position, Is.EqualTo(4), "the advertised length is rejected before copying the payload");
	}

	private sealed class OversizedLegacyInput() : MemoryStream([0x4d, 0x5a, 0, 0])
	{
		public override long Length => CompiledUnitFormat.MaximumArtifactBytes + 1L;
	}

	[Test]
	public async Task AssemblyInput()
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = Directives + "FileAppend(\"legacy\", \"*\", \"UTF-8-RAW\")\n",
			CompilationName = "legacy_transport",
			RuntimeDirectory = AppContext.BaseDirectory,
			Output = ScriptCompilationOutput.Assembly,
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var result = await Run(compilation.AssemblyBytes);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo("legacy"));
		Assert.That(result.Error, Is.Empty);
	}

	[Test]
	public async Task FileLaunchIdentityAndContext()
	{
		var source = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "source")).FullName, "main.ahk");
		File.WriteAllText(source, Directives + "FileAppend(A_ScriptFullPath \"|\" A_ScriptDir, \"*\", \"UTF-8-RAW\")\n");
		var request = new ScriptCompileRequest
		{
			ScriptPath = source,
			RuntimeDirectory = AppContext.BaseDirectory,
			Defines = ["TRANSPORT_TEST"],
			Output = ScriptCompilationOutput.InMemory,
		};
		var compilation = new CompilerComponent().Compile(request);
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var program = Runner.ChildProgram(compilation.WriteRuntimeGraph, request);
		using (var input = new MemoryStream(program))
		{
			using var payload = new MemoryStream(ProgramTransport.Read(input));
			_ = CompiledUnitLoader.Snapshot.Read(payload);
			using var reader = new BinaryReader(payload, Encoding.UTF8, leaveOpen: true);
			var childRequest = CompileDaemonProtocol.ReadRequest(reader, AppContext.BaseDirectory);
			Assert.That((childRequest.ScriptPath, childRequest.Defines), Is.EqualTo((source, request.Defines)));
			Assert.That(payload.Position, Is.EqualTo(payload.Length));
		}
		var result = await Run(program);
		Assert.That(result.ExitCode, Is.Zero, result.Error);
		Assert.That(result.Output, Is.EqualTo(source + "|" + Path.GetDirectoryName(source)));
	}

	[Test]
	public async Task ScriptInputFollowsProgram()
	{
		var program = await CompileProgram(Directives + "padding := \"" + new string('x', 256 << 10) + "\"\n"
			+ "#CSharp\npublic static object UseUtf8Input() => System.Console.InputEncoding = System.Text.Encoding.UTF8;\n#EndCSharp\n#Startup UseUtf8Input()\n"
			+ "FileAppend(FileOpen(\"*\", \"r\").Read(), \"*\", \"UTF-8-RAW\")\n");
		using var process = Process.Start(StartInfo("--errorstdout", "--assembly", "*"));
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		var info = new ScriptProcess(process);
		try
		{
			info.SendProgram(program);
			await Task.Run(() =>
			{
				var input = (KeysharpFile)info.StdIn;
				input.Write("sisend-é🙂");
				input.Close();
			}).WaitAsync(Deadline);
			await process.WaitForExitAsync().WaitAsync(Deadline);
			Assert.That(process.ExitCode, Is.Zero, await error.WaitAsync(Deadline));
			Assert.That(await output.WaitAsync(Deadline), Is.EqualTo("sisend-é🙂"));
		}
		finally { TestProcess.Stop(process); info.Close(); }
	}

	[TestCase(false), TestCase(true)]
	public async Task TruncatedProgram(bool request)
	{
		var program = await CompileProgram(Directives + "FileAppend(\"must-not-run\", \"*\")\n");
		var result = await Run(request ? program[..^1] : program[..2]);
		Assert.That(result.ExitCode, Is.Not.Zero);
		Assert.That(result.Output, Is.Empty);
		Assert.That(result.Error, Does.Contain("is not a valid compiled script").And.Not.Contain("   at "));
	}

	[Test]
	public async Task CloseSuppliesInputEof()
	{
		var program = await CompileProgram(Directives
			+ "FileAppend(\"ready\", \"ready.txt\", \"UTF-8-RAW\")\n"
			+ "if FileOpen(\"*\", \"r\").Read() != \"\"\nthrow Error(\"unexpected script input\")\n"
			+ "FileAppend(\"closed\", \"closed.txt\", \"UTF-8-RAW\")\n");
		using var process = Process.Start(StartInfo("--errorstdout", "--assembly", "*"));
		using var watcher = Process.GetProcessById(process.Id);
		_ = watcher.Handle;
		var info = new ScriptProcess(process);
		try
		{
			info.SendProgram(program);
			var ready = Path.Combine(directory, "ready.txt");
			Assert.That(SpinWait.SpinUntil(() => File.Exists(ready) || watcher.HasExited, Deadline), Is.True,
				"The owned child did not finish reading its program.");
			Assert.That(File.Exists(ready), Is.True, "The child exited before its stdin read.");
			await Task.Run(() => info.Close()).WaitAsync(Deadline);
			await watcher.WaitForExitAsync().WaitAsync(Deadline);
			Assert.That(watcher.ExitCode, Is.Zero);
			Assert.That(File.ReadAllText(Path.Combine(directory, "closed.txt")), Is.EqualTo("closed"));
		}
		finally
		{
			TestProcess.Stop(watcher);
			_ = info.Close();
		}
	}

	// The child runs a script from a file, so it never reads the program written to its stdin. A command such as
	// --version would do the same, but on Windows it reports through a message box.
	[Test]
	public async Task ChildExitsBeforeReadingFrame()
	{
		var compilation = new CompilerComponent().Compile(new ScriptCompileRequest
		{
			SourceText = Directives + "#Warn StdOut\n#SingleInstance Off\n",
			CompilationName = "early_exit",
			RuntimeDirectory = AppContext.BaseDirectory,
			Output = ScriptCompilationOutput.Assembly,
		});
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		var assembly = Path.Combine(directory, "early-exit.cks");
		File.WriteAllBytes(assembly, compilation.AssemblyBytes);
		using var process = Process.Start(StartInfo("--errorstdout", "--assembly", assembly));
		var error = process.StandardError.ReadToEndAsync();
		var info = new ScriptProcess(process);
		var exited = false;
		try
		{
			info.SendProgram(new byte[256 << 10]);
			await process.WaitForExitAsync().WaitAsync(Deadline);
			exited = true;
			Assert.That(process.ExitCode, Is.Zero, await error.WaitAsync(Deadline));
			await Task.Run(() => info.Close()).WaitAsync(Deadline);
		}
		finally
		{
			if (!exited) TestProcess.Stop(process);
			_ = info.Close();
		}
	}

	private Task<byte[]> CompileProgram(string source, string includes = null)
	{
		var request = new ScriptCompileRequest
		{
			SourceText = source,
			CompilationName = "program_transport_" + Guid.NewGuid().ToString("N"),
			RuntimeDirectory = AppContext.BaseDirectory,
			IncludeDirectory = includes ?? directory,
			Output = ScriptCompilationOutput.InMemory,
		};
		var compilation = new CompilerComponent().Compile(request);
		Assert.That(compilation.Success, Is.True, compilation.ErrorText);
		return Task.FromResult(Runner.ChildProgram(compilation.WriteRuntimeGraph, request));
	}
	private ProcessStartInfo StartInfo(params string[] arguments)
	{
		var start = TestProcess.StartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp"), directory, arguments);
		start.RedirectStandardInput = true;
		start.StandardInputEncoding = new UTF8Encoding(false);
		start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
		start.Environment["KEYSHARP_DAEMON"] = "0";
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		return start;
	}

	private async Task<(int ExitCode, string Output, string Error)> Run(byte[] program, byte[] input = null)
	{
		using var process = Process.Start(StartInfo("--errorstdout", "--assembly", "*"));
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		try
		{
			await process.StandardInput.BaseStream.WriteAsync(program).AsTask().WaitAsync(Deadline);
			if (input != null) await process.StandardInput.BaseStream.WriteAsync(input).AsTask().WaitAsync(Deadline);
			process.StandardInput.Close();
			await process.WaitForExitAsync().WaitAsync(Deadline);
			return (process.ExitCode, await output.WaitAsync(Deadline), await error.WaitAsync(Deadline));
		}
		finally { TestProcess.Stop(process); }
	}

}
