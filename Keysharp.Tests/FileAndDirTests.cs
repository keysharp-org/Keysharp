namespace Keysharp.Tests;

public class FileAndDirTests : TestRunner
{
	// The bytes a standard stream receives are only observable from outside the process.
	[Test, Category("FileAndDir")]
	public void StandardStreamEncoding()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = Path.Combine(Path.GetTempPath(), "ks_stdstream_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var script = Path.Combine(dir, "t.ahk");
			File.WriteAllText(script, """
				#NoTrayIcon
				#ErrorStdOut
				FileEncoding("UTF-8")
				for target in ["*", "**"]
				{
					FileAppend(Chr(233) "`n", target, "UTF-8")
					FileAppend(Chr(233) "`n", target, "UTF-16")
					FileAppend(Chr(233) "`n", target, "CP1252")
					FileAppend(Chr(233) "`n", target, "RAW")
					FileAppend(Chr(233) "`n", target)
					FileAppend(Chr(233) "`n", target, "UTF-8 `n")
				}
				""");
			var start = new ProcessStartInfo(launcher)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				ArgumentList = { script }
			};
			start.Environment["KEYSHARP_DAEMON"] = "0";
			start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
			using var process = Process.Start(start);
			using var stdout = new MemoryStream();
			using var stderr = new MemoryStream();
			var readOutput = process.StandardOutput.BaseStream.CopyToAsync(stdout);
			var readError = process.StandardError.BaseStream.CopyToAsync(stderr);

			if (!process.WaitForExit(30000))
			{
				process.Kill(entireProcessTree: true);
				Assert.Fail("the script did not exit");
			}

			System.Threading.Tasks.Task.WaitAll(readOutput, readError);
			Assert.That(process.ExitCode, Is.Zero, Encoding.UTF8.GetString(stderr.ToArray()));
			byte[] expected = [0xC3, 0xA9, 0x0A, 0xE9, 0, 0x0A, 0, 0xE9, 0x0A,
				0xE9, 0, 0x0A, 0, 0xC3, 0xA9, 0x0A, 0xC3, 0xA9, 0x0D, 0x0A];
			Assert.That(stdout.ToArray(), Is.EqualTo(expected));
			Assert.That(stderr.ToArray(), Is.EqualTo(expected));
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test, Category("FileAndDir")]
	public void DirCopy() => Assert.IsTrue(TestScript("file-dircopy", false));

	[Test, Category("FileAndDir")]
	public void DirCopyArchive()
	{
		var src = string.Concat(path, "DirCopy");
		var work = Path.Combine(Path.GetTempPath(), string.Concat("KeysharpDirCopyArchive-", Guid.NewGuid().ToString("N")));
		_ = Directory.CreateDirectory(work);

		try
		{
			//Build the tar/gzip fixtures from the checked in DirCopy folder so no binaries need to be committed.
			var tar = Path.Combine(work, "DirCopy.tar");
			System.Formats.Tar.TarFile.CreateFromDirectory(src, tar, false);
			var targz = Path.Combine(work, "DirCopy.tar.gz");
			GzipFile(tar, targz);
			var tgz = Path.Combine(work, "DirCopy.tgz");
			GzipFile(tar, tgz);
			var zip = Path.Combine(src, "DirCopy.zip");

			//Archives extract their entries into dest, which must work on a fresh destination and again with overwrite.
			foreach (var archive in new[] { zip, tar, targz, tgz })
			{
				var dest = Path.Combine(work, string.Concat("out-", Path.GetFileName(archive)));
				_ = Dir.DirCopy(archive, dest);
				AssertExtracted(dest);
				_ = Dir.DirCopy(archive, dest, true);
				AssertExtracted(dest);
				Assert.IsTrue(Throws(() => Dir.DirCopy(archive, dest, false)), $"{Path.GetFileName(archive)} did not fail on an existing destination with overwrite off.");
			}

			//A plain .gz holds one compressed file, so dest names the decompressed FILE and must not be created as a directory.
			var file1 = Path.Combine(src, "file1.txt");
			var gz = Path.Combine(work, "file1.txt.gz");
			GzipFile(file1, gz);
			var gzdest = Path.Combine(work, "gz-fresh", "file1.txt");//Nonexistent parent: the .gz path must create it.
			_ = Dir.DirCopy(gz, gzdest);
			Assert.IsTrue(File.Exists(gzdest));
			Assert.That(Directory.Exists(gzdest), Is.False);
			Assert.That(File.ReadAllBytes(gzdest), Is.EqualTo(File.ReadAllBytes(file1)));
			_ = Dir.DirCopy(gz, gzdest, true);
			Assert.That(File.ReadAllBytes(gzdest), Is.EqualTo(File.ReadAllBytes(file1)));
			Assert.IsTrue(Throws(() => Dir.DirCopy(gz, gzdest, false)), "A plain .gz did not fail on an existing destination file with overwrite off.");
		}
		finally
		{
			if (Directory.Exists(work))
				Directory.Delete(work, true);
		}

		static void GzipFile(string source, string dest)
		{
			using var input = File.OpenRead(source);
			using var output = File.Create(dest);
			using var compressor = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress);
			input.CopyTo(compressor);
		}

		static void AssertExtracted(string dest)
		{
			Assert.IsTrue(Directory.Exists(dest));
			Assert.IsTrue(File.Exists(Path.Combine(dest, "file1.txt")));
			Assert.IsTrue(File.Exists(Path.Combine(dest, "file2.txt")));
			Assert.IsTrue(File.Exists(Path.Combine(dest, "file3txt")));
		}

		static bool Throws(Action action)
		{
			try
			{
				action();
				return false;
			}
			catch
			{
				return true;
			}
		}
	}

	[Test, Category("FileAndDir")]
	public void DirCreate() => Assert.IsTrue(TestScript("file-dircreate", true));

	[Test, Category("FileAndDir")]
	public void DirDelete() => Assert.IsTrue(TestScript("file-dirdelete", true));

	[Test, Category("FileAndDir")]
	public void DirExist() => Assert.IsTrue(TestScript("file-direxist", true));

	[Test, Category("FileAndDir")]
	public void DirMove() => Assert.IsTrue(TestScript("file-dirmove", true));

	[Test, Category("FileAndDir")]
	public void FileAppend() => Assert.IsTrue(TestScript("file-fileappend", true));

	[Test, Category("FileAndDir")]
	public void FileCopy() => Assert.IsTrue(TestScript("file-filecopy", true));

	[Test, Category("FileAndDir")]
	public void FileCreateShortcut() => Assert.IsTrue(TestScript("file-filecreateshortcut", true));

	[Test, Category("FileAndDir")]
	public void FileCreateTemp() => Assert.IsTrue(TestScript("file-filecreatetemp", true));

	[Test, Category("FileAndDir")]
	public void FileDelete() => Assert.IsTrue(TestScript("file-filedelete", true));

	[Test, Category("FileAndDir")]
	public void FileEncoding() => Assert.IsTrue(TestScript("file-fileencoding", true));

	[Test, Category("FileAndDir")]
	public void FileExist() => Assert.IsTrue(TestScript("file-fileexist", true));

	[Test, Category("FileAndDir")]
	public void FileGetAttrib() => Assert.IsTrue(TestScript("file-filegetattrib", true));

	[Test, Category("FileAndDir")]
	public void FileGetShortcut() => Assert.IsTrue(TestScript("file-filegetshortcut", false));

	[Test, Category("FileAndDir")]
	public void FileGetSize() => Assert.IsTrue(TestScript("file-filegetsize", true));

	[Test, Category("FileAndDir")]
	public void FileGetTime() => Assert.IsTrue(TestScript("file-filegettime", true));

	[Test, Category("FileAndDir")]
	public void FileGetVersion() => Assert.IsTrue(TestScript("file-filegetversion", true));

	[Test, Category("FileAndDir")]
	public void FileInstall()
	{
		var workingDirectory = Environment.CurrentDirectory;

		try
		{
			Environment.CurrentDirectory = path;
			Assert.IsTrue(TestScript("file-fileinstall", false));
		}
		finally
		{
			Environment.CurrentDirectory = workingDirectory;
		}
	}

	[Test, Category("FileAndDir")]
	public void FileInstallResources()
	{
		const string resourcePrefix = "Keysharp.App.Files/";
		var scriptPath = Path.Combine(path, "file-fileinstall.ahk");
		var helper = new CompilerHelper();
		var (memoryBytes, memoryError, memoryCompilation) = helper.CompileCodeToByteArray(
			scriptPath, "file-install-memory", output: ScriptCompilationOutput.InMemory, sourceIsFile: true);
		Assert.That(memoryBytes, Is.Not.Null, memoryError);
		Assert.That(
			memoryCompilation.Manifest.Files, Is.EqualTo(["file-fileinstall.ahk", "Gui/monkey.ico"]).AsCollection);
		Assert.IsEmpty(memoryCompilation.Manifest.FileSources,
			"source execution keeps logical declarations but must not carry build-machine payload paths");
		var memoryAssembly = Assembly.Load(memoryBytes);
		Assert.That(memoryAssembly.GetManifestResourceNames().Any(n => n.StartsWith(resourcePrefix, StringComparison.Ordinal)), Is.False);

		var (artifactBytes, artifactError, artifactCompilation) = helper.CompileCodeToByteArray(
			scriptPath, "file-install-artifact", output: ScriptCompilationOutput.Assembly, sourceIsFile: true);
		Assert.That(artifactBytes, Is.Not.Null, artifactError);
		Assert.That(artifactCompilation.Manifest.FileSources.Count, Is.EqualTo(2));
		var artifactAssembly = Assembly.Load(artifactBytes);
		var resources = artifactAssembly.GetManifestResourceNames();
		Assert.That(new[]
		{
			resourcePrefix + "file-fileinstall.ahk",
			resourcePrefix + "Gui/monkey.ico",
		}, Is.SubsetOf(resources));
		Assert.That(resources.Any(n => n.Contains("Keysharp_clone", StringComparison.OrdinalIgnoreCase)),
			Is.False,
			"managed resource names must not expose the physical build path");
		using (var manifestStream = artifactAssembly.GetManifestResourceStream("Keysharp.App.json"))
		{
			Assert.That(manifestStream, Is.Not.Null);
			var json = new StreamReader(manifestStream).ReadToEnd();
			var physicalPath = Path.GetFullPath(path);
			Assert.That(json.Contains(physicalPath, StringComparison.OrdinalIgnoreCase), Is.False, json);
			Assert.That(json.Contains(physicalPath.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase), Is.False, json);
		}

		var priorAssembly = ScriptExecutionState.Assembly;
		var priorWorkingDirectory = Environment.CurrentDirectory;
		var temp = Path.Combine(Path.GetTempPath(), "keysharp-fileinstall-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(temp);

		try
		{
			Environment.CurrentDirectory = temp;
			ScriptExecutionState.Assembly = CompiledUnitLoader.Load(memoryCompilation.CompiledGraph, isCompiled: false);
			using (var sourceScript = new Script(ScriptExecutionState.Assembly.GetType("Keysharp.CompiledMain.Program", throwOnError: true))
				{ ErrorStdOut = true, SuppressErrorOccurredDialog = true, NoTrayIcon = true, NoMainWindow = true })
			{
				sourceScript.SetApplicationName();
				var fallbackDest = Path.Combine(temp, "source.ahk");
				_ = Files.FileInstall("file-fileinstall.ahk", fallbackDest);
				Assert.That(File.ReadAllText(fallbackDest), Is.EqualTo(File.ReadAllText(scriptPath)));
				_ = Files.FileInstall(scriptPath, scriptPath);
			}

			ScriptExecutionState.Assembly = CompiledUnitLoader.Load(artifactCompilation.CompiledGraph, artifactAssembly, isCompiled: false);
			using (var artifactScript = new Script(ScriptExecutionState.Assembly.GetType("Keysharp.CompiledMain.Program", throwOnError: true))
				{ ErrorStdOut = true, SuppressErrorOccurredDialog = true, NoTrayIcon = true, NoMainWindow = true })
			{
				artifactScript.SetName(Path.Combine(temp, "missing-script.ahk"));
				var iconDest = Path.Combine(temp, "icon.ico");
				_ = Files.FileInstall(@"Gui\monkey.ico", iconDest);
				Assert.That(
					File.ReadAllBytes(iconDest), Is.EqualTo(File.ReadAllBytes(Path.Combine(path, "Gui", "monkey.ico"))).AsCollection);
			}
		}
		finally
		{
			ScriptExecutionState.Assembly = priorAssembly;
			Script.TheScript = s;
			Environment.CurrentDirectory = priorWorkingDirectory;

			if (Directory.Exists(temp))
				Directory.Delete(temp, true);
		}
	}

	[Test, Category("FileAndDir")]
	public void FileMove() => Assert.IsTrue(TestScript("file-filemove", true));

	[Test, Category("FileAndDir"), NonParallelizable]
	public void FileOpen() => Assert.IsTrue(TestScript("file-fileopen", true));

	[Test, Category("FileAndDir")]
	public void FileRead() => Assert.IsTrue(TestScript("file-fileread", true));

	[Test, Category("FileAndDir"), NonParallelizable]
	public void FileRecycle() => Assert.IsTrue(TestScript("file-filerecycle", true));

	[Test, Category("FileAndDir"), NonParallelizable]
	public void FileRecycleEmpty() => Assert.IsTrue(TestScript("file-filerecycleempty", true));

#if LINUX
	// A scratch directory stands in for a mounted volume to keep the user's own trash out of the test.
	[Test, Category("FileAndDir"), Category("Internal")]
	[System.Runtime.Versioning.SupportedOSPlatform("linux")]
	public void LinuxVolumeTrash()
	{
		var root = Directory.CreateTempSubdirectory("ks-trash-").FullName;
		var volume = Path.Combine(root, "volume");
		var outside = Path.Combine(root, "outside");
		var uid = Keysharp.Internals.Platform.Process.EffectiveUserId();
		var shared = Directory.CreateDirectory(Path.Combine(volume, ".Trash")).FullName;
		var sharedTrash = Path.Combine(shared, uid.ToString(CultureInfo.InvariantCulture));
		var own = Path.Combine(volume, ".Trash-" + uid);
		string Prepare(string trash)
		{
			var files = Directory.CreateDirectory(Path.Combine(trash, "files")).FullName;
			_ = Directory.CreateDirectory(Path.Combine(trash, "info"));
			File.WriteAllText(Path.Combine(files, "item"), "keep");
			File.WriteAllText(Path.Combine(trash, "info", "item.trashinfo"), "[Trash Info]");
			return Path.Combine(files, "item");
		}

		try
		{
			var keep = Prepare(outside);
			var item = Prepare(sharedTrash);
			_ = Directory.CreateSymbolicLink(own, outside);
			Keysharp.Internals.Linux.Trash.EmptyVolumeTrash(volume);
			Assert.That(File.Exists(item), Is.True);
			Assert.That(File.Exists(keep), Is.True);

			File.SetUnixFileMode(shared, File.GetUnixFileMode(shared) | UnixFileMode.StickyBit);
			_ = Directory.CreateSymbolicLink(Path.Combine(sharedTrash, "files", "link"), outside);
			_ = Directory.CreateDirectory(Path.Combine(sharedTrash, "files", "nested", "child"));
			Keysharp.Internals.Linux.Trash.EmptyVolumeTrash(volume);
			Assert.That(Directory.EnumerateFileSystemEntries(Path.Combine(sharedTrash, "files")), Is.Empty);
			Assert.That(Directory.EnumerateFileSystemEntries(Path.Combine(sharedTrash, "info")), Is.Empty);
			Assert.That(File.ReadAllText(keep), Is.EqualTo("keep"));

			File.Delete(own);
			var ownItem = Prepare(own);
			// Permissions do not matter, so a trash others can write to is emptied too.
			File.SetUnixFileMode(own, File.GetUnixFileMode(own) | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
			Keysharp.Internals.Linux.Trash.EmptyVolumeTrash(volume);
			Assert.That(File.Exists(ownItem), Is.False);
			Assert.IsInstanceOf<OSError>(Assert.Throws<KeysharpException>(() => Files.FileRecycleEmpty(Path.Combine(root, "missing"))).UserError);
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}
#endif

	[Test, Category("FileAndDir")]
	public void FileSetAttrib() => Assert.IsTrue(TestScript("file-filesetattrib", true));

	[Test, Category("FileAndDir")]
	public void FileSetTime() => Assert.IsTrue(TestScript("file-filesettime", true));

	[Test, Category("FileAndDir")]
	public void FixFilters()
	{
		var str = Dialogs.FixFilters("");
		Assert.That(str, Is.EqualTo("All Files (*.*)|*.*"));
		str = Dialogs.FixFilters("Text (*.txt)");
		Assert.That(str, Is.EqualTo("Text (*.txt)|*.txt"));
		str = Dialogs.FixFilters("Text (*.txt)|*.txt");
		Assert.That(str, Is.EqualTo("Text (*.txt)|*.txt"));
		str = Dialogs.FixFilters("Images(*.png,*.jpg)");
		Assert.That(str, Is.EqualTo("Images(*.png,*.jpg)|*.png;*.jpg"));
		str = Dialogs.FixFilters("Images(*.png,*.jpg)|*.png;*.jpg");
		Assert.That(str, Is.EqualTo("Images(*.png,*.jpg)|*.png;*.jpg"));
		str = Dialogs.FixFilters("Text (*.txt)|Images(*.png,*.jpg)");
		Assert.That(str, Is.EqualTo("Text (*.txt)|*.txt|Images(*.png,*.jpg)|*.png;*.jpg"));
		str = Dialogs.FixFilters("Text (*.txt)|*.txt|Images(*.png,*.jpg)");
		Assert.That(str, Is.EqualTo("Text (*.txt)|*.txt|Images(*.png,*.jpg)|*.png;*.jpg"));
		str = Dialogs.FixFilters("Text (*.txt)|*.txt|Images(*.png,*.jpg)|*.png;*.jpg");
		Assert.That(str, Is.EqualTo("Text (*.txt)|*.txt|Images(*.png,*.jpg)|*.png;*.jpg"));
	}

	[Test, Category("FileAndDir")]
	public void IniReadWriteDelete() => Assert.IsTrue(TestScript("file-inireadwritedelete", true));

	[Test, Category("FileAndDir")]
	public void SetWorkingDir() => Assert.IsTrue(TestScript("file-filesetworkingdir", false));

	[Test, Category("FileAndDir")]
	public void SplitPath() => Assert.IsTrue(TestScript("file-filesplitpath", false));
}
