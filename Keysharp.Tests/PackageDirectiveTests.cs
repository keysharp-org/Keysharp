using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KC = Keysharp.Compilation.Syntax;
using KP = Keysharp.Parsing.Syntax;

namespace Keysharp.Tests;

/// <summary>
/// Covers the `#Package` directive. The compile-time half (validation and, crucially, batching) is tested here
/// against the lowerer directly; tests which may need a package-feed connection are kept in their own category
/// and out of the curated CI set.
/// </summary>
[Category("Internal")]
public class PackageDirectiveTests : TestRunner
{
	/// <summary>
	/// The package set the last <see cref="Lower"/> collected, rendered in the shape the lowerer USED to emit
	/// into the script. `#Package` now carries its data in a build-time manifest rather than in the generated
	/// call (see PackageManifest), so these assertions read it from here — what they pin is the version
	/// translation, the batching and the order, none of which moved.
	/// </summary>
	private static IReadOnlyList<Keysharp.Internals.Os.PackageResolver.PackageRef> lastPackages;
	private static bool lastLoadsPackages;

	/// <summary>
	/// However many packages a script declares, the COMPILER resolves them as ONE graph, exactly once — the
	/// batching now happens where the resolution moved. Resolving them one at a time would let a later resolution
	/// pick a version of a shared dependency that differs from an earlier one's, which .NET cannot unload.
	/// Counting resolutions rather than restores is deliberate: it holds whether the cache is warm or cold.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void BatchedRestore()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_pkgbatch_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);
		// Counters accumulate per process, so zero them here rather than trusting this test to run first.
		Keysharp.Internals.Os.PackageResolver.ResetCounters();

		try
		{
			var script = Path.Combine(dir, "batch.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#Package Newtonsoft.Json 13.0.3\n#Package Serilog 4.0.0\nx := 1\n");
			var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(script, "batch");
			Assert.That(arr, Is.Not.Null, "compile failed:\n" + code);
			Assert.That(Keysharp.Internals.Os.PackageResolver.ResolveCount, Is.EqualTo(1),
							"two directives in one script must resolve as one graph, not once each");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}

		// The contrast: the imperative runtime form cannot batch, so each call resolves again — over the UNION,
		// which is what keeps it correct despite not being able to.
		Keysharp.Internals.Os.NuGetPackageLoader.ResetForTests();
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "13.0.3", false, out _);
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Serilog", "4.0.0", false, out _);
		Assert.That(Keysharp.Internals.Os.PackageResolver.ResolveCount, Is.EqualTo(2));
	}

	/// <summary>The cache key must not depend on the order packages were written in, or every reorder re-restores.</summary>
	[Test, Category("Directives")]
	public void CacheKey()
	{
		static string Key(params (string, string)[] p) =>
			Keysharp.Internals.Os.PackageResolver.CacheKeyFor(
				p.Select(x => new Keysharp.Internals.Os.PackageResolver.PackageRef(x.Item1, x.Item2, false)).ToList());

		Assert.That(Key(("B", "[2.0]"), ("A", "[1.0]")), Is.EqualTo(Key(("A", "[1.0]"), ("B", "[2.0]"))));
		Assert.That(Key(("A", "[1.1]")), Is.Not.EqualTo(Key(("A", "[1.0]"))));
		Assert.That(Key(("A", "[1.0]"), ("B", "[2.0]")), Is.Not.EqualTo(Key(("A", "[1.0]"))));
	}

	/// <summary>The package graphs are rebuildable, so they live in the per-user cache folder rather than in roaming settings.</summary>
	[Test, Category("Directives")]
	public void PackageGraphsAreInTheCacheFolder()
	{
		var cache = Keysharp.Internals.Os.CacheFolder.Root;
		Assert.That(Keysharp.Internals.Os.PackageResolver.CacheRoot(), Is.EqualTo(Path.Combine(cache, "packages")));
#if WINDOWS
		Assert.That(cache, Is.EqualTo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Keysharp", "Cache")));
#endif
	}

	/// <summary>
	/// An elevated process can't be started here, so the decision is tested with injected levels and the refusal by taking
	/// the elevated standing: nothing is resolved or restored, so a run or validate from source and Clr.LoadPackage are
	/// refused with the route, and only assets deployed beside the program are located, never the cache paths.
	/// </summary>
	[Test, Category("Directives"), NonParallelizable]
	public void ElevatedProcessTakesNoPackageFromTheCache()
	{
		Assert.That(Keysharp.Internals.Os.PackageResolver.ElevationRefusal("#Package", false), Is.Null);
		Assert.That(Keysharp.Internals.Os.PackageResolver.ElevationRefusal("#Package", true),
			Does.StartWith("#Package: ").And.Contain("--compile").And.Contain(Keysharp.Internals.Os.PackageResolver.ElevatedRoute));
#if WINDOWS
		Assert.That(CompileDaemonSecurity.IsAboveMediumLevel(0x1000), Is.False, "low");
		Assert.That(CompileDaemonSecurity.IsAboveMediumLevel(0x2000), Is.False, "medium");
		Assert.That(CompileDaemonSecurity.IsAboveMediumLevel(0x2100), Is.True, "medium plus");
		Assert.That(CompileDaemonSecurity.IsAboveMediumLevel(0x3000), Is.True, "high");
		Assert.That(CompileDaemonSecurity.IsAboveMediumLevel(0x4000), Is.True, "system");
		Assert.That(CompileDaemonSecurity.IsAboveMediumLevel(null), Is.True, "a level that cannot be read");
#endif
		var dir = Path.Combine(Path.GetTempPath(), "ks-elevated-packages-" + Guid.NewGuid().ToString("N"));
		var id = "Keysharp.Elevated." + Guid.NewGuid().ToString("N");
		var relative = Path.Combine(".keysharp", "packages", "nuget", id, "managed", "lib", "Elevated.dll");
		var deployed = Path.Combine(AppContext.BaseDirectory, relative);
		var wasElevated = Keysharp.Internals.Os.PackageResolver.Elevated;
		_ = Directory.CreateDirectory(dir);

		try
		{
			Keysharp.Internals.Os.PackageResolver.Elevated = true;
			Keysharp.Internals.Os.PackageResolver.ResetCounters();
			var route = Keysharp.Internals.Os.PackageResolver.ElevatedRoute;

			Assert.That(Keysharp.Internals.Os.PackageResolver.TryResolve([new("Newtonsoft.Json", "[13.0.3]", false)], true, "#Package", out _, out var failure),
				Is.False);
			Assert.That(failure, Does.Contain(route));
			Assert.That(Keysharp.Internals.Os.PackageResolver.ResolveCount, Is.Zero, "no provider is asked, so none reads the user's configuration");

			var script = Path.Combine(dir, "elevated.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#Package Newtonsoft.Json 13.0.3\nx := 1\n");
			foreach (var restore in new[] { true, false })
			{
				var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(script, "elevated", allowPackageRestore: restore);
				Assert.That(arr, Is.Null, restore ? "a run" : "a validate");
				Assert.That(code, Does.Contain(route), restore ? "a run" : "a validate");
			}

			Assert.That(Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "13.0.3", false, out var error), Is.Null);
			Assert.That(error, Does.StartWith("Clr.LoadPackage: ").And.Contain(route));
			Assert.That(Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "13.0.3", true, out error), Is.Null);
			Assert.That(error, Is.Null, "an optional package is still optional");
			Assert.That(Keysharp.Internals.Os.PackageResolver.RestoreCount, Is.Zero);

			// A manifest whose asset is only in the cache, as a run from source has it, and then also deployed beside the program.
			var cached = Path.Combine(dir, "Elevated.dll");
			File.WriteAllText(cached, "");
			var manifest = new Keysharp.Internals.Os.PackageManifest();
			manifest.Packages.Add(new() { Id = id, Resolved = "1.0.0", Direct = true, Managed = [new() { Source = cached, Deployed = relative }] });
			Assert.That(manifest.TryLocate(null, out _, out var missing), Is.False);
			Assert.That(missing, Does.Contain("not deployed").And.Contain(route));
			Keysharp.Internals.Os.PackageResolver.Elevated = false;
			Assert.That(manifest.TryLocate(null, out var located, out missing), Is.True, missing);
			Assert.That(located.Single().Managed.Single(), Is.EqualTo(cached), "unelevated, the cache stays the fallback");

			_ = Directory.CreateDirectory(Path.GetDirectoryName(deployed));
			File.WriteAllText(deployed, "");
			manifest.Packages[0].Managed[0].Source = cached;
			Keysharp.Internals.Os.PackageResolver.Elevated = true;
			Assert.That(manifest.TryLocate(null, out located, out missing), Is.True, missing);
			Assert.That(located.Single().Managed.Single(), Is.EqualTo(Path.GetFullPath(deployed)), "assets deployed beside the program load as before");
		}
		finally
		{
			Keysharp.Internals.Os.PackageResolver.Elevated = wasElevated;
			try { Directory.Delete(dir, true); } catch { }
			try { Directory.Delete(Path.Combine(AppContext.BaseDirectory, ".keysharp", "packages", "nuget", id), true); } catch { }
			// The folders above it go too where nothing else is in them.
			foreach (var folder in new[] { Path.Combine(".keysharp", "packages", "nuget"), Path.Combine(".keysharp", "packages"), ".keysharp" })
				try { Directory.Delete(Path.Combine(AppContext.BaseDirectory, folder)); } catch { }
		}
	}

	/// <summary>
	/// `--compile` (a `.cks` beside the script, run later by the installed launcher) deploys package assets
	/// beside it: the launcher runs the `.cks` from the script's directory, so its packages
	/// must sit in the private `.keysharp/packages` hierarchy beside it (CompiledScriptDeployment.Copy).
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void CompiledCksPackages()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks-package-cks", Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			// Compiled in-process: this asserts only WHERE the assets land, and spawning the launcher for that
			// costs seconds without covering anything the component API does not. That the CLI writes the .cks
			// itself is covered by CompiledCksUsesLauncherProviderWithoutSidecarCopy, which also runs one.
			var compiler = new Keysharp.Components.Scripting.Compiler.CompilerComponent();
			var result = compiler.Compile(new Keysharp.Components.Scripting.ScriptCompileRequest
			{
				SourceText = "#NoTrayIcon\n#Package Newtonsoft.Json 13.0.3\nx := 1\nExitApp()\n",
				CompilationName = "sidecar",
				RuntimeDirectory = AppContext.BaseDirectory,
				Output = Keysharp.Components.Scripting.ScriptCompilationOutput.Assembly,
			});
			Assert.IsTrue(result.Success, result.ErrorText);
			Assert.IsNull(CompiledScriptDeployment.Copy(() => result.SupportFiles, dir));
			var deployed = Path.Combine(dir, ".keysharp", "packages");
			Assert.IsTrue(Directory.Exists(deployed)
						  && Directory.GetFiles(deployed, "*.dll", SearchOption.AllDirectories).Length != 0,
						  "the .cks must carry its package assets in the private hierarchy beside it");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("NuGet"), NonParallelizable]
	public void CompiledCksUsesLauncherProviderWithoutSidecarCopy()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = FixedTestDirectory(nameof(CompiledCksUsesLauncherProviderWithoutSidecarCopy));

		try
		{
			var script = Path.Combine(dir, "provider-sidecar.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#ErrorStdOut\n#Warn All, StdOut\n#Import Ks { Clr }\n"
				+ "Clr.LoadPackage(\"nuget:Newtonsoft.Json\", \"v13.0.3\")\n"
				+ "FileAppend(Clr.Newtonsoft.Json.JsonConvert.SerializeObject([6, 7]), \"*\")\nExitApp()\n");
			Assert.That(Run(launcher, $"--errorstdout --compile \"{script}\"", out _, out var error), Is.Zero, error);
			var compiled = Path.ChangeExtension(script, ".cks");
			Assert.IsTrue(File.Exists(compiled));
			Assert.That(Directory.Exists(Path.Combine(dir, "components", "packages")),
				Is.False,
				"a .cks already requires the Keysharp launcher and must not duplicate its provider payload");
			Assert.That(Directory.Exists(Path.Combine(dir, "providers")),
				Is.False,
				"a .cks must not recreate the legacy providers subtree");
			Assert.That(Run(launcher, $"--errorstdout \"{compiled}\"", out var stdout, out error), Is.Zero, error);
			Assert.That(stdout.Trim(), Is.EqualTo("[6,7]"), "stderr: " + error);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	/// <summary>
	/// A compiled script whose package assets are not beside it, as an elevated run that may not take them from the cache
	/// finds it, stops before auto-execution, which #ErrorStdOut or --errorstdout reports on standard error rather than in a
	/// dialog.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void CompiledCksMissingPackageReportsToStandardError()
	{
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = FixedTestDirectory(nameof(CompiledCksMissingPackageReportsToStandardError));

		try
		{
			// With the directive, and with only the switch, which also covers this load-time error. Both runs pass the switch:
			// a run without it could meet another failure before the script, reported in a dialog.
			foreach (var directive in new[] { "#ErrorStdOut\n", "" })
			{
				var script = Path.Combine(dir, directive.Length != 0 ? "directive.ks" : "switch.ks");
				File.WriteAllText(script, "#NoTrayIcon\n" + directive + "#Warn StdOut\n#Warn All, StdOut\n#SingleInstance Off\n"
					+ "#Package Newtonsoft.Json 13.0.3\nFileAppend(\"ran\", \"*\")\nExitApp()\n");
				Assert.That(Run(launcher, $"--errorstdout --compile \"{script}\"", out _, out var error), Is.Zero, error);
				Directory.Delete(Path.Combine(dir, ".keysharp"), true);
				Assert.That(Run(launcher, $"--errorstdout \"{Path.ChangeExtension(script, ".cks")}\"", out var stdout, out error, 30000), Is.Not.Zero, script);
				Assert.That(stdout, Is.Empty, script);
				Assert.That(error, Does.Contain("#Package: package 'Newtonsoft.Json 13.0.3'"), script);
			}
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	/// <summary>
	/// Imperative package loading is the one compiled-script path which still needs a provider at run time, so the
	/// executable carries the provider inside itself.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void CompiledLoadPackageCarriesProvider() => AssertSingleFileRun(nameof(CompiledLoadPackageCarriesProvider),
		"#Import Ks { Clr }\nClr.LoadPackage(\"Newtonsoft.Json\", \"v13.0.3\")\n"
		+ "FileAppend(Clr.Newtonsoft.Json.JsonConvert.SerializeObject([4, 5]), \"*\")\nExitApp()\n", "[4,5]");

	/// <summary>The executable runs from the package graph pinned on the build machine, with every asset inside it.</summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void CompiledPackages() => AssertSingleFileRun(nameof(CompiledPackages),
		"#Package Newtonsoft.Json 13.0.3\n#import \"Ks\" { Clr }\n"
		+ "FileAppend(Clr.Newtonsoft.Json.JsonConvert.SerializeObject([1, 2, 3]), \"*\")\nExitApp()\n", "[1,2,3]");

	/// <summary>
	/// A package that resolves its native libraries itself works in an ordinary run, where Keysharp leaves its native libraries
	/// to it and to .NET's search, and is refused with a clear error above medium integrity, where Keysharp resolves them first.
	/// The elevated standing is injected: the test does not run elevated.
	/// </summary>
	[Test, Category("Directives")]
	public void APackageResolvesItsOwnNativesOnlyBelowTheBoundary()
	{
		var dir = FixedTestDirectory(nameof(APackageResolvesItsOwnNativesOnlyBelowTheBoundary));
		var native = "ks_own_native_" + Guid.NewGuid().ToString("N");
		Keysharp.Internals.Os.NuGetPackageLoader.AddNativeAliases(Path.Combine(dir, native + ".dll"));
		string Build(string name)
		{
			var source = "using System;\nusing System.Runtime.InteropServices;\npublic static class Native\n{\n"
				+ $"\t[DllImport(\"{native}\")] public static extern int Missing();\n"
				+ "\tpublic static bool Register() { NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (_, _, _) => IntPtr.Zero); return true; }\n}\n";
			var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
				.Where(path => Path.GetFileNameWithoutExtension(path) is "System.Private.CoreLib" or "System.Runtime" or "System.Runtime.InteropServices")
				.Select(path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));
			var path = Path.Combine(dir, name + ".dll");
			var emitted = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name, [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)], framework,
				new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)).Emit(path);
			Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
			return path;
		}

		var wasElevated = Keysharp.Internals.Os.PackageResolver.Elevated;
		try
		{
			Keysharp.Internals.Os.PackageResolver.Elevated = false;
			var ordinary = Keysharp.Internals.Os.NuGetPackageLoader.LoadPackageAssembly(System.Runtime.Loader.AssemblyLoadContext.Default,
				Build("KsOwnResolver" + Guid.NewGuid().ToString("N")));
			Assert.That(ordinary.GetType("Native").GetMethod("Register").Invoke(null, null), Is.EqualTo(true), "its own resolver is set");

			Keysharp.Internals.Os.PackageResolver.Elevated = true;
			var elevated = Build("KsOwnResolver" + Guid.NewGuid().ToString("N"));
			Assert.That(() => Keysharp.Internals.Os.NuGetPackageLoader.LoadPackageAssembly(System.Runtime.Loader.AssemblyLoadContext.Default, elevated),
				Throws.InvalidOperationException.With.Message.Contain("resolves its native libraries itself").And.Message.Contain(native));
		}
		finally
		{
			Keysharp.Internals.Os.PackageResolver.Elevated = wasElevated;
		}
	}

	/// <summary>
	/// A deployed package native's missing import is not supplied by the working folder or PATH when a .cks runs.
	/// The offline fixture substitutes a System32 library whose import has a name used only by this test.
	/// </summary>
	[Test, Category("Directives")]
	public void CompiledCksNativeImportsIgnoreWorkingFolderAndPath()
	{
#if !WINDOWS
		Assert.Ignore("Windows native import search");
#else
		var launcher = Path.Combine(AppContext.BaseDirectory, "Keysharp.exe");
		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");
		var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
		var libraryPath = Path.Combine(system, "aadjcsp.dll");
		var dependency = Path.Combine(system, "msvcp110_win.dll");
		if (!File.Exists(libraryPath) || !File.Exists(dependency))
			Assert.Ignore("no aadjcsp.dll importing msvcp110_win.dll in System32");
		var library = File.ReadAllBytes(libraryPath);
		var at = library.AsSpan().IndexOf(Encoding.ASCII.GetBytes("msvcp110_win.dll"));
		if (at < 0)
			Assert.Ignore("aadjcsp.dll does not name msvcp110_win.dll");
		const string decoy = "ksdecoy2_win.dll";
		Encoding.ASCII.GetBytes(decoy).CopyTo(library, at);
		var dir = FixedTestDirectory(nameof(CompiledCksNativeImportsIgnoreWorkingFolderAndPath));
		try
		{
			var feed = Path.Combine(dir, "feed");
			OwnedPackageFeed.WritePackage(feed, "native-probe");
			OwnedPackageFeed.Configure(dir, feed, Path.Combine(dir, "cache"));
			var native = "ks-package-native-" + Guid.NewGuid().ToString("N");
			var source = "using System; using System.Runtime.InteropServices; namespace Owned.Fixture { public static class Value {\n"
				+ $"[DllImport(\"{native}\", EntryPoint = \"KeysharpMissingExport\")] private static extern void Missing();\n"
				+ "public static string Get() { try { Missing(); return \"unexpected\"; } catch (DllNotFoundException) { return \"blocked\"; }"
				+ " catch (EntryPointNotFoundException) { return \"loaded\"; } } } }";
			var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
				.Where(path => Path.GetFileNameWithoutExtension(path) is "System.Private.CoreLib" or "System.Runtime" or "System.Runtime.InteropServices")
				.Select(path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));
			using (var managed = new MemoryStream())
			{
				var emitted = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Owned.Fixture",
					[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)], framework,
					new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)).Emit(managed);
				Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
				using var package = System.IO.Compression.ZipFile.Open(Path.Combine(feed, "owned.fixture.1.0.0.nupkg"), System.IO.Compression.ZipArchiveMode.Update);
				package.GetEntry("lib/netstandard2.0/Owned.Fixture.dll").Delete();
				package.GetEntry(OwnedPackageFeed.NativeAsset).Delete();
				using (var entry = package.CreateEntry("lib/netstandard2.0/Owned.Fixture.dll").Open())
					entry.Write(managed.ToArray());
				using (var entry = package.CreateEntry($"runtimes/{RuntimeInformation.RuntimeIdentifier}/native/{native}.dll").Open())
					entry.Write(library);
			}
			var script = Path.Combine(dir, "native-import.ks");
			File.WriteAllText(script, "#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#NoTrayIcon\n#SingleInstance Off\n"
				+ OwnedPackageFeed.Directive + OwnedPackageFeed.InlineValue
				+ $"FileAppend(PackageValue() \"|\" (DllCall(\"GetModuleHandleW\", \"str\", \"{decoy}\", \"ptr\") = 0), \"*\")\nExitApp()\n");
			Assert.That(Run(launcher, $"--errorstdout --compile \"{script}\"", out _, out var error, configure: start =>
			{
				start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
				start.Environment["KEYSHARP_DAEMON"] = "0";
			}), Is.Zero, error);
			foreach (var folder in new[] { "working", "path" })
				File.Copy(dependency, Path.Combine(Directory.CreateDirectory(Path.Combine(dir, folder)).FullName, decoy));
			void ConfigureRun(ProcessStartInfo start)
			{
				start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
				start.WorkingDirectory = Path.Combine(dir, "working");
				start.Environment["PATH"] = Path.Combine(dir, "path") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
			}
			var arguments = $"--errorstdout \"{Path.ChangeExtension(script, ".cks")}\"";
			Assert.That(Run(launcher, arguments, out var stdout, out error, configure: ConfigureRun), Is.Zero, error);
			Assert.That(stdout.Trim(), Is.EqualTo("blocked|1"), "stderr: " + error);
			var deployed = Directory.GetFiles(Path.Combine(dir, ".keysharp", "packages"), native + ".dll", SearchOption.AllDirectories).Single();
			File.Copy(dependency, Path.Combine(Path.GetDirectoryName(deployed), decoy));
			Assert.That(Run(launcher, arguments, out stdout, out error, configure: ConfigureRun), Is.Zero, error);
			Assert.That(stdout.Trim(), Is.EqualTo("loaded|0"), "an import beside the deployed library is loaded; stderr: " + error);
		}
		finally
		{
			try { Directory.Delete(dir, true); } catch { }
		}
#endif
	}

	/// <summary>
	/// A package's native library reaches the disk through the store, while its managed dependencies, deferred until a type
	/// lookup needs them, load from inside the executable. On Windows a copy of the library in the working folder and another
	/// on the path are not loaded: the store's is, before any search.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void CompiledNativePackage()
	{
		var decoy = Path.Combine(Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } packages ? packages
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"),
			"sqlitepclraw.lib.e_sqlite3", "2.1.10", "runtimes", RuntimeInformation.RuntimeIdentifier, "native", "e_sqlite3.dll");
		var windows = OperatingSystem.IsWindows() && File.Exists(decoy);
		AssertSingleFileRun(nameof(CompiledNativePackage),
			"#Package SQLitePCLRaw.bundle_e_sqlite3 2.1.10\n#import \"Ks\" { Clr }\nClr.SQLitePCL.Batteries_V2.Init()\n"
			+ "out := Clr.SQLitePCL.raw.sqlite3_libversion_number() > 3000000\n"
			+ (windows ? "buf := Buffer(65536)\nlength := DllCall('GetModuleFileNameW', 'ptr', DllCall('GetModuleHandleW', 'str', 'e_sqlite3.dll', 'ptr'), 'ptr', buf, 'uint', 32768, 'uint')\n"
				+ "out .= '|' (InStr(StrGet(buf, length), '\\compiled\\natives\\') > 0)\n" : "")
			+ "FileAppend(out, \"*\")\nExitApp()\n", windows ? "1|1" : "1", windows ? (dir, start) =>
			{
				foreach (var folder in new[] { "cwd", "path" })
					File.Copy(decoy, Path.Combine(Directory.CreateDirectory(Path.Combine(dir, folder)).FullName, "e_sqlite3.dll"));
				start.WorkingDirectory = Path.Combine(dir, "cwd");
				start.Environment["PATH"] = Path.Combine(dir, "path") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
			} : null);
	}

	// Compiles the script with --compile:exe into an empty folder, and runs the one file it writes there, from which the host
	// extracts nothing.
	private static void AssertSingleFileRun(string name, string body, string expected, Action<string, ProcessStartInfo> setUp = null)
	{
		// Driven through the real launcher: running the executable is the whole point here.
		var launcher = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

		if (!File.Exists(launcher))
			Assert.Ignore($"launcher not built at {launcher}");

		var dir = FixedTestDirectory(name);
		var output = Path.Combine(dir, "out");

		try
		{
			var script = Path.Combine(dir, "compiled.ks");
			// A console script, which is a bare executable on macOS too rather than an application bundle.
			File.WriteAllText(script, "#NoTrayIcon\n#ErrorStdOut\n#Warn StdOut\n#Warn All, StdOut\n#App { ConsoleApp: true }\n" + body);
			_ = Directory.CreateDirectory(output);
			Assert.That(Run(launcher, $"--errorstdout --compile:exe --dest \"{output}\" \"{script}\"", out _, out var compileError),
				Is.Zero, "compile failed: " + compileError);
			var exe = Path.Combine(output, OperatingSystem.IsWindows() ? "compiled.exe" : "compiled");
			Assert.That(Directory.GetFileSystemEntries(output), Is.EqualTo(new[] { exe }), "the executable must be the only output");
			var extraction = Path.Combine(dir, "extracted");
			Assert.That(Run(exe, "--errorstdout", out var stdout, out var stderr, extraction: extraction,
				configure: setUp == null ? null : start => setUp(dir, start)), Is.Zero, stderr);
			Assert.That(stdout.Trim(), Is.EqualTo(expected), "stderr: " + stderr);
			var extracted = Directory.Exists(extraction) ? Directory.GetFiles(extraction, "*", SearchOption.AllDirectories) : [];
			Assert.That(extracted, Is.Empty,
				"the host extracts nothing: native libraries reach the disk through the store");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void DuplicateBasenames()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-package-assets", Guid.NewGuid().ToString("N"));
		var first = Path.Combine(root, "source-a", "Shared.dll");
		var second = Path.Combine(root, "source-b", "Shared.dll");
		var output = Path.Combine(root, "output");
		_ = Directory.CreateDirectory(Path.GetDirectoryName(first));
		_ = Directory.CreateDirectory(Path.GetDirectoryName(second));
		File.WriteAllText(first, "first");
		File.WriteAllText(second, "second");

		try
		{
			var manifest = new Keysharp.Internals.Os.PackageManifest();
			var a = new Keysharp.Internals.Os.PackageResolver.ResolvedPackage { Id = "Package.A", Version = "1.0.0" };
			var b = new Keysharp.Internals.Os.PackageResolver.ResolvedPackage { Id = "Package.B", Version = "2.0.0" };
			a.Managed.Add(first);
			b.Managed.Add(second);
			manifest.Add(a, "[1.0.0]", false, true);
			manifest.Add(b, "[2.0.0]", false, true);

			Assert.IsNull(manifest.CopyTo(output));
			var deployed = Directory.GetFiles(output, "Shared.dll", SearchOption.AllDirectories);
			Assert.That(deployed.Length, Is.EqualTo(2), "same-named assets from different packages must not overwrite each other");
			Assert.That(deployed.Select(File.ReadAllText).ToArray(), Is.EquivalentTo(new[] { "first", "second" }));
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void DuplicatePackage()
	{
		var (_, diags) = Lower("#Package Newtonsoft.Json 13.0.3\n#Package nuget:Newtonsoft.Json 13.0.3\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
		Assert.That(lastPackages.Count, Is.EqualTo(1), "default and explicit NuGet spellings are one provider-qualified identity");
		AssertEmits(Packages(), "LoadPackages((\"Newtonsoft.Json\", \"[13.0.3]\", false))");
	}

	/// <summary>
	/// The point of resolving at build time: inline C# can name a type from a package the script declared.
	/// <para>It could not before, and the reason was structural rather than a missing lookup — `#Package` was
	/// lowered into a RUNTIME call, so the assemblies did not exist until the script was already running and the
	/// compiler was never told they would. `using Newtonsoft.Json;` was a CS0246 no matter what the script
	/// declared.</para>
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void InlineCSharpPackage()
	{
		var dir = FixedTestDirectory(nameof(InlineCSharpPackage));

		try
		{
			var script = Path.Combine(dir, "p.ks");
			File.WriteAllText(script,
							  "#NoTrayIcon\n#Package Newtonsoft.Json 13.0.3\n#CSharp\nusing Newtonsoft.Json;\n"
							  + "public static object Ser(object o) => JsonConvert.SerializeObject(42);\n#EndCSharp\nx := Ser(1)\n");
			var ch = new CompilerHelper();
			var (arr, code, compilation) = ch.CompileCodeToByteArray(script, "p");
			Assert.That(arr, Is.Not.Null, "inline C# must be able to bind a declared package's types:\n" + code);

			// The manifest is the artifact that makes the build reproducible: it records what the constraint
			// RESOLVED to, not what the script asked for.
			Assert.That(compilation.Packages, Is.Not.Null, "a script with #Package must carry a resolved manifest");
			var entry = compilation.Packages.Packages.FirstOrDefault(p => p.Id.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase));
			Assert.That(entry, Is.Not.Null, "the declared package must be in the manifest");
			Assert.That(entry.Resolved, Is.EqualTo("13.0.3"), "the manifest records the resolved version");
			Assert.IsNotEmpty(entry.Managed, "the manifest must record the assemblies the script was compiled against");
			Assert.IsTrue(File.Exists(entry.Managed[0].Source), "recorded assembly paths must exist: " + entry.Managed[0].Source);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void InvalidId()
	{
		var (_, diags) = Lower("#Package Some/Bad;Id 1.0.0\n");
		Assert.That(diags.Count, Is.EqualTo(1));
		Assert.That(diags[0], Does.Contain("is not a valid package name"));
	}

	/// <summary>
	/// A dependency the script never named must be (a) resolvable by type name and (b) not loaded until it is.
	/// Both halves matter: (a) is what the resolving hook alone cannot do â€” it fires on an assembly-name miss, and a
	/// lookup by TYPE name never gets that far â€” and (b) is the whole point of deferring at all. SQLitePCLRaw.core is
	/// a transitive dependency of the bundle package.
	/// </summary>
	[Test, Category("NuGet")]
	public void LazyDependency()
	{
		Assert.IsNull(Loaded("SQLitePCLRaw.core"), "test precondition: the dependency must not be loaded yet");
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("SQLitePCLRaw.bundle_e_sqlite3", "2.1.10", false, out _);

		// The requested package is loaded; its dependency is only registered by name.
		Assert.That(Loaded("SQLitePCLRaw.batteries_v2"), Is.Not.Null, "the requested package should be loaded");
		Assert.IsNull(Loaded("SQLitePCLRaw.core"), "a dependency must not be loaded before it is used");

		// Naming a type from it is what materializes it.
		var t = Keysharp.Builtins.TypeResolver.Resolve("SQLitePCL.raw");
		Assert.That(t, Is.Not.Null, "a dependency's type must still be resolvable by name");
		Assert.That(Loaded("SQLitePCLRaw.core"), Is.Not.Null, "resolving the type should have loaded its assembly");

		// The bundle's initialization reaches SQLitePCLRaw.provider.e_sqlite3 and then P/Invokes the selected
		// RID-specific e_sqlite3 asset. This proves that preserving a runtimes/ folder is not enough: the provider
		// selected the correct native file and the runtime loader registered its logical import name.
		var batteries = Loaded("SQLitePCLRaw.batteries_v2")?.GetType("SQLitePCL.Batteries_V2");
		Assert.That(batteries, Is.Not.Null);
		Assert.DoesNotThrow(() => batteries.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null));
	}

	/// <summary>
	/// The runtime form. Its accumulate-then-re-resolve behaviour is the mitigation for the hazard that makes the
	/// directive preferable: two independent resolutions could each pick a different version of a shared
	/// dependency, so each new request resolves the union of everything requested so far.
	/// </summary>
	[Test, Category("NuGet")]
	public void LoadPackage()
	{
		var pkg = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "13.0.3", false, out var error);
		Assert.IsNull(error, error);
		Assert.That(pkg, Is.Not.Null);
		Assert.IsTrue(pkg.Any(a => string.Equals(a.GetName().Name, "Newtonsoft.Json", StringComparison.OrdinalIgnoreCase)));

		// Same package/version again is a no-op, not a second resolution.
		Keysharp.Internals.Os.PackageResolver.ResetCounters();
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "13.0.3", false, out var again);
		Assert.IsNull(again, again);
		var unversioned = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "", false, out var unversionedError);
		Assert.IsNull(unversionedError, unversionedError);
		Assert.That(unversioned, Is.EqualTo(pkg).AsCollection);
		Assert.That(Keysharp.Internals.Os.PackageResolver.ResolveCount, Is.Zero);

		// A different version for an already-requested package is reported rather than silently loading a second copy.
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "12.0.3", false, out var conflict);
		Assert.That(conflict, Is.Not.Null);
		Assert.That(conflict, Does.Contain("already requested"));

		// An unavailable optional package yields no assemblies and no error.
		var opt = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Keysharp.No.Such.Package.XYZ", "1.0.0", true, out var optErr);
		Assert.IsNull(opt);
		Assert.IsNull(optErr, optErr);
	}

	[Test, Category("Directives")]
	public void LoadPackageValidation()
	{
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Some/Bad;Id", "", false, out var e1);
		Assert.That(e1, Does.Contain("not a valid package name"));

		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "not a version", false, out var e2);
		Assert.That(e2, Does.Contain("not a valid version"));
	}

	[Test, Category("Directives")]
	public void MalformedVersion()
	{
		var (_, diags) = Lower("#Package Newtonsoft.Json 13.0.3 extra\n");
		Assert.That(diags.Count, Is.EqualTo(1), string.Join("; ", diags));
		Assert.That(diags[0], Does.Contain("is not a valid version"));
	}

	/// <summary>Package assets retain their relative paths when deployed beside compiled scripts.</summary>
	[Test, Category("Directives")]
	public void ManifestAssetPaths()
	{
		var root = Path.Combine(Path.GetTempPath(), "ks-assets-fixture", Guid.NewGuid().ToString("N"));
		var pkgDir = Path.Combine(root, "packages", "demo.pkg", "1.0.0");
		_ = Directory.CreateDirectory(Path.Combine(pkgDir, "lib", "net6.0"));
		_ = Directory.CreateDirectory(Path.Combine(pkgDir, "runtimes", "win-x64", "native"));
		File.WriteAllText(Path.Combine(pkgDir, "lib", "net6.0", "Demo.dll"), "");
		File.WriteAllText(Path.Combine(pkgDir, "lib", "net6.0", "_._"), "");
		File.WriteAllText(Path.Combine(pkgDir, "runtimes", "win-x64", "native", "demo_native.dll"), "");
		var package = new Keysharp.Internals.Os.PackageResolver.ResolvedPackage
		{
			Id = "demo.pkg",
			Version = "1.0.0",
			Root = pkgDir
		};
		package.Managed.Add(Path.Combine(pkgDir, "lib", "net6.0", "Demo.dll"));
		package.Native.Add(Path.Combine(pkgDir, "runtimes", "win-x64", "native", "demo_native.dll"));
		var manifest = new Keysharp.Internals.Os.PackageManifest();
		manifest.Add(package, "[1.0.0]", false, true);
		Assert.That(manifest.Packages[0].Managed[0].Deployed, Does.EndWith(Path.Combine("managed", "lib", "net6.0", "Demo.dll")));
		Assert.That(manifest.Packages[0].Native[0].Deployed,
			Does.EndWith(Path.Combine("native", "runtimes", "win-x64", "native", "demo_native.dll")));

		try
		{ Directory.Delete(root, true); }
		catch { }
	}

	[Test, Category("Directives")]
	public void ManifestPinsFloatingRequest()
	{
		var manifest = new Keysharp.Internals.Os.PackageManifest();
		manifest.Add(new Keysharp.Internals.Os.PackageResolver.ResolvedPackage
		{
			Provider = "nuget",
			Id = "Example.Package",
			Version = "1.9.4",
			PinnedVersion = "[1.9.4]"
		}, "1.*", false, true);

		var roundTrip = Keysharp.Internals.Os.PackageManifest.Read(manifest.Write());
		Assert.That(roundTrip.Packages[0].Requested, Is.EqualTo("1.*"));
		Assert.That(roundTrip.Direct[0].Version, Is.EqualTo("[1.9.4]"));
		Assert.That(roundTrip.Write().Contains("\"compile\"", StringComparison.Ordinal),
			Is.False,
			"reference assets are build-only and must not be deployed in runtime manifests");
	}

	[Test, Category("Directives")]
	public void MissingId()
	{
		var (_, diags) = Lower("#Package\n");
		Assert.That(diags.Count, Is.EqualTo(1));
		Assert.That(diags[0], Does.Contain("expected a package name"));
	}

	[Test, Category("Directives")]
	public void MissingOptionalProviderIsOptional()
	{
		var (_, diags) = Lower("#Package *i providernotinstalled:dev/name v1\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
		Assert.That(lastPackages.Count, Is.EqualTo(1));
		Assert.That(lastPackages[0].Provider, Is.EqualTo("providernotinstalled"));
		Assert.That(lastPackages[0].Id, Is.EqualTo("dev/name"));
		Assert.That(lastPackages[0].Version, Is.EqualTo("v1"),
			"an absent provider owns the grammar, so its optional request must remain opaque until it is skipped");

		var assemblies = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne(
			"providernotinstalled:dev/name", "v1", true, out var error);
		Assert.IsNull(assemblies);
		Assert.IsNull(error, "Optional runtime packages include an optional provider installation.");
	}

	/// <summary>A P/Invoke names a native library in several ways; all of them have to find the one file.</summary>
	[Test, Category("Directives")]
	public void NativeAliases()
	{
		// Composed with Path.Combine rather than written as a literal Windows path: a native asset path always
		// reaches this function in the host platform's own separator style, and '\' is not a separator on Unix —
		// a hard-coded "C:\...\e_sqlite3.dll" makes GetFileName there return the whole string, not the file name.
		var dll = Keysharp.Internals.Os.NuGetPackageLoader.NativeAliasesFor(
			Path.Combine("p", "runtimes", "win-x64", "native", "e_sqlite3.dll"));
		Assert.That(dll, Is.EquivalentTo(new[] { "e_sqlite3.dll", "e_sqlite3" }));

		// On Unix the "lib" prefix and the version suffix are both conventionally omitted in DllImport.
		var so = Keysharp.Internals.Os.NuGetPackageLoader.NativeAliasesFor("/p/runtimes/linux-x64/native/libfoo.so.1");
		Assert.That(so, Is.EquivalentTo(new[] { "libfoo.so.1", "libfoo.so", "libfoo", "foo" }));
	}

	/// <summary>
	/// The same requirement written both at the top level and inside a function. The nested one must still be
	/// reported: if misplacement were judged by the directive's TEXT rather than by which node the prescan
	/// visited, the nested copy would pass for its top-level twin and the whole batch would be emitted from
	/// inside the function body — i.e. only when that function is called, and on its thread.
	/// </summary>
	[Test, Category("Directives")]
	public void NestedDuplicate()
	{
		var (_, diags) = Lower("f() {\n#Package Newtonsoft.Json 13.0.3\n}\n#Package Newtonsoft.Json 13.0.3\nf()\n");
		Assert.That(diags.Count, Is.EqualTo(1), string.Join("; ", diags));
		Assert.That(diags[0], Does.Contain("top level"));
	}

	/// <summary>
	/// A package requirement is program-wide, so one buried in a function body cannot be honoured at the point it
	/// appears. It must be reported rather than silently vanishing.
	/// </summary>
	[Test, Category("Directives")]
	public void NestedPackage()
	{
		var (_, diags) = Lower("f() {\n#Package Newtonsoft.Json 13.0.3\n}\nf()\n");
		Assert.That(diags.Count, Is.EqualTo(1), string.Join("; ", diags));
		Assert.That(diags[0], Does.Contain("top level"));
	}

	/// <summary>
	/// `--validate` and <c>Ks.CompileScript</c> are checks, not builds, so an unrestored package set must be
	/// REPORTED rather than fetched. Without this a syntax check could block for up to three minutes on a
	/// network restore the user never asked for — and Keyview runs one on a keystroke debounce.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void OfflineRestore()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_pkgoff_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var script = Path.Combine(dir, "off.ks");
			// A package id that cannot be in any cache, so the set is guaranteed cold.
			File.WriteAllText(script, "#NoTrayIcon\n#Package Keysharp.NoSuchPackage.ForTests 9.9.9\nx := 1\n");
			Keysharp.Internals.Os.PackageResolver.ResetCounters();
			// Passed per call: there is no mode to save, restore, or leak into a concurrent compile.
			var (arr, code, _) = new CompilerHelper().CompileCodeToByteArray(script, "off", allowPackageRestore: false);
			Assert.IsNull(arr, "an unrestored package set must fail an offline compile rather than resolve");
			Assert.That(Keysharp.Internals.Os.PackageResolver.RestoreCount, Is.Zero,
							"an offline compile must not invoke the provider restore");
			Assert.IsTrue(code.Contains("not been restored"), "the report should name the actual situation; got:\n" + code);
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	/// <summary>
	/// `#Package *i` on a package that cannot be resolved must leave a script that still RUNS. It compiles either
	/// way; the regression was that it then died at startup with "carries no package manifest", because the
	/// compiler produced no manifest while the lowerer still emitted the call that looks for one.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void OptionalManifest()
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks_pkgopt_" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(dir);

		try
		{
			var script = Path.Combine(dir, "o.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#Package *i Keysharp.NoSuchPackage.ForTests 9.9.9\nx := 1\n");
			var ch = new CompilerHelper();
			var (arr, code, compilation) = ch.CompileCodeToByteArray(script, "o", output: ScriptCompilationOutput.Assembly);
			Assert.That(arr, Is.Not.Null, "an unavailable *i package must not fail the build:\n" + code);
			Assert.That(compilation.Packages, Is.Not.Null, "a script that declares any package must carry a manifest, even an empty one");
			Assert.IsEmpty(compilation.Packages.Packages, "nothing resolved, so the manifest is empty rather than absent");
			Assert.That(Keysharp.Internals.Os.PackageManifest.FromAssembly(Assembly.Load(arr)),
							 Is.Not.Null,
							 "the empty manifest must still be embedded, or the script cannot start");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	/// <summary>
	/// The copy step that makes a compiled artifact portable: the manifest's assemblies land beside the output,
	/// a stale copy from an earlier version IS overwritten (skipping it silently reintroduced the version drift
	/// the manifest exists to prevent), and Keysharp's own files are never clobbered.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void PackageDeployment()
	{
		var dir = FixedTestDirectory(nameof(PackageDeployment));

		try
		{
			var script = Path.Combine(dir, "c.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#Package Newtonsoft.Json 13.0.3\nx := 1\n");
			var ch = new CompilerHelper();
			var (arr, code, compilation) = ch.CompileCodeToByteArray(script, "c");
			Assert.That(arr, Is.Not.Null, code);

			var outDir = Path.Combine(dir, "out");
			Assert.IsNull(compilation.Packages.CopyTo(outDir));
			// Assets deploy under .keysharp/packages/<id>/, so they can never collide with the host's own
			// files beside the artifact — and repeating the copy after a version change overwrites in place.
			var deployed = Directory.GetFiles(Path.Combine(outDir, ".keysharp", "packages"), "Newtonsoft.Json.dll", SearchOption.AllDirectories);
			Assert.IsNotEmpty(deployed, "the package assembly must deploy under .keysharp/packages");
			File.WriteAllText(deployed[0], "stale");
			Assert.IsNull(compilation.Packages.CopyTo(outDir));
			Assert.Greater(new FileInfo(deployed[0]).Length, 100, "a re-copy must replace a stale file, not keep it");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	/// <summary>
	/// Packages are the application's, so they load from ONE fixed position: when the runtime launches the application,
	/// before it starts the auto-exec — not at the position of the directive that happened to declare them (modules
	/// execute in dependency order, so an imported module's top-level code could run against packages not loaded yet).
	/// No module's code calls the load; the application metadata asks for it.
	/// </summary>
	[Test, Category("Directives")]
	public void PackageLoadOrder()
	{
		var (code, diags) = Lower("#Package Newtonsoft.Json 13.0.3\nx := 1\n#Module Helper\ny := 2\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
		Assert.That(lastLoadsPackages, Is.True);
		Assert.That(CountCalls(code), Is.Zero, "no module's code loads the packages; generated:\n" + code);
	}

	/// <summary>
	/// The manifest is what a built script actually loads from, so it has to be exercised as a manifest — not via
	/// the resolve-and-load helper the other runtime tests use.
	/// <para>Every bug in the first version of this feature lived here and none was visible to a green suite: the
	/// manifest could not be found in a precompiled script at all; an all-optional set produced no manifest and
	/// the script refused to start; and the whole dependency closure was recorded as directly requested, which
	/// both defeated lazy registration and made an unloadable transitive dependency fatal.</para>
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void PackageManifest()
	{
		var dir = FixedTestDirectory(nameof(PackageManifest));

		try
		{
			// Serilog.Sinks.Console pulls Serilog in transitively, so the closure is strictly bigger than the ask.
			var script = Path.Combine(dir, "m.ks");
			File.WriteAllText(script, "#NoTrayIcon\n#Package Serilog.Sinks.Console 6.0.0\nx := 1\n");
			var ch = new CompilerHelper();
			var (arr, code, compilation) = ch.CompileCodeToByteArray(script, "m", output: ScriptCompilationOutput.Assembly);
			Assert.That(arr, Is.Not.Null, "compile failed:\n" + code);

			var direct = compilation.Packages.Packages.Where(p => p.Direct).ToList();
			var transitive = compilation.Packages.Packages.Where(p => !p.Direct).ToList();
			Assert.That(direct.Count, Is.EqualTo(1), "only the package the script named is direct");
			Assert.That(direct[0].Id, Is.EqualTo("Serilog.Sinks.Console"));
			Assert.IsNotEmpty(transitive, "the closure must be recorded too, so its types are still resolvable");
			Assert.IsTrue(transitive.Any(p => p.Id.Equals("Serilog", StringComparison.OrdinalIgnoreCase)),
						  "a transitive dependency belongs in the manifest, flagged not-direct");

			// A round trip through the embedded form: this is exactly what the runtime reads back.
			var round = Keysharp.Internals.Os.PackageManifest.Read(compilation.Packages.Write());
			Assert.That(round.Direct.Count, Is.EqualTo(1), "only direct packages are unioned into the loader's request list");
			// The CONSTRAINT survives, in its translated form — a full version means exactly that version, so the
			// lowerer turned `6.0.0` into the NuGet range `[6.0.0]`. What must NOT appear here is a raw resolved
			// version, which is what a transitive entry carries and what used to collide with Clr.LoadPackage.
			Assert.That(round.Direct[0].Version, Is.EqualTo("[6.0.0]"), "the constraint the script wrote survives the round trip");
			Assert.IsTrue(round.TryLocate(null, out var located, out var missing), missing);
			Assert.That(located.Count, Is.EqualTo(compilation.Packages.Packages.Count), "every recorded package must be locatable");

			// And it is embedded in the assembly the script will actually ask, rather than only living in memory.
			Assert.That(Keysharp.Internals.Os.PackageManifest.FromAssembly(Assembly.Load(arr)),
							 Is.Not.Null,
							 "the manifest must be readable from the compiled assembly itself");
		}
		finally
		{
			try
			{ Directory.Delete(dir, true); }
			catch { }
		}
	}

	/// <summary>
	/// End-to-end: actually resolves and loads a package. It may need the network on the first run for a given
	/// package set, so it is deliberately outside the curated CI categories.
	/// </summary>
	[Test, Category("NuGet")]
	public void PackageRestore()
	{
		// The canonical spelling the lowerer emits. It matters that every test in this fixture agrees on it: the
		// requested-package set is process-wide by design (loaded assemblies cannot be unloaded), so a different
		// spelling here would be reported as a version conflict with whatever ran first.
		_ = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "[13.0.3]", false, out _);
		var loaded = Loaded("Newtonsoft.Json");
		Assert.That(loaded, Is.Not.Null, "Newtonsoft.Json was not loaded");
		Assert.That(loaded.GetName().Version, Is.EqualTo(new Version(13, 0, 0, 0)));
		// The point of loading is that Clr can reach the types, which goes through TypeResolver's assembly index.
		Assert.That(loaded.GetType("Newtonsoft.Json.JsonConvert"), Is.Not.Null);
	}

	[Test, Category("Curated")]
	public void ProviderCryptography()
	{
		const string name = "System.Security.Cryptography.Pkcs";
		if (OperatingSystem.IsWindows())
			_ = Assembly.Load(name);
		Assert.IsTrue(Keysharp.Internals.Os.PackageProviderRegistry.TryGet("nuget", out var provider, out var failure), failure);
		var providerAssembly = provider.GetType().Assembly;
		var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(providerAssembly);
		var packaging = context.LoadFromAssemblyName(new AssemblyName("NuGet.Packaging"));
		var pkcs = context.LoadFromAssemblyName(packaging.GetReferencedAssemblies().Single(reference => reference.Name == name));
		Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(providerAssembly.Location), name + ".dll")));
		Assert.That(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(pkcs), Is.SameAs(context));

		using var key = RSA.Create(2048);
		var request = new CertificateRequest("CN=Keysharp provider test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
		byte[] payload = [1, 2, 3];
		var content = Activator.CreateInstance(pkcs.GetType(name + ".ContentInfo"), [payload]);
		dynamic signed = Activator.CreateInstance(pkcs.GetType(name + ".SignedCms"), content);
		dynamic signer = Activator.CreateInstance(pkcs.GetType(name + ".CmsSigner"), certificate);
		signed.ComputeSignature(signer, true);
		dynamic decoded = Activator.CreateInstance(pkcs.GetType(name + ".SignedCms"));
		decoded.Decode(signed.Encode());
		decoded.CheckSignature(true);
		Assert.That((byte[])decoded.ContentInfo.Content, Is.EqualTo(payload));
	}

	[Test, Category("NuGet")]
	public async Task ProviderAudit()
	{
		Assert.IsTrue(Keysharp.Internals.Os.PackageProviderRegistry.TryGet("NuGet", out var provider, out var failure), failure);
		var cache = Path.Combine(Path.GetTempPath(), "keysharp-provider-audit-" + Guid.NewGuid().ToString("N"));

		try
		{
			var context = new Keysharp.Components.Packages.PackageResolveContext(cache, Environment.CurrentDirectory,
				Keysharp.Internals.Os.PackageResolver.TargetFramework, Keysharp.Internals.Os.PackageResolver.RuntimeId,
				true, TimeSpan.FromMinutes(3), "audit test");
			var result = await provider.ResolveAsync(context,
				[new Keysharp.Components.Packages.PackageRequest("Newtonsoft.Json", "[12.0.1]")], CancellationToken.None);
			Assert.IsTrue(result.Success, result.Failure);
			Assert.IsTrue(result.Diagnostics.Any(message => message.Contains("NU190", StringComparison.Ordinal)),
				"NuGetAudit was configured but emitted no NU190x advisory: " + string.Join("; ", result.Diagnostics));
		}
		finally
		{
			try
			{ Directory.Delete(cache, true); }
			catch { }
		}
	}

	[Test, Category("NuGet")]
	public async Task ProviderNativeAssets()
	{
		Assert.IsTrue(Keysharp.Internals.Os.PackageProviderRegistry.TryGet("nuget", out var provider, out var failure), failure);
		var cache = Path.Combine(Path.GetTempPath(), "keysharp-provider-native-" + Guid.NewGuid().ToString("N"));

		try
		{
			//A package whose only assets are native and RID-specific, so it says nothing at all unless the
			//RID the host reports resolves through the fallback chain to the portable one it publishes.
			var context = new Keysharp.Components.Packages.PackageResolveContext(cache, Environment.CurrentDirectory,
				Keysharp.Internals.Os.PackageResolver.TargetFramework, Keysharp.Internals.Os.PackageResolver.RuntimeId,
				true, TimeSpan.FromMinutes(3), "native asset test");
			var result = await provider.ResolveAsync(context,
				[new Keysharp.Components.Packages.PackageRequest("SQLitePCLRaw.lib.e_sqlite3", "[2.1.10]")], CancellationToken.None);
			Assert.IsTrue(result.Success, result.Failure);
			var resolved = result.Packages.Single(package => package.Id.Equals("SQLitePCLRaw.lib.e_sqlite3", StringComparison.OrdinalIgnoreCase));
			Assert.IsNotEmpty(resolved.Native, $"no native asset was selected for '{Keysharp.Internals.Os.PackageResolver.RuntimeId}'");
		}
		finally
		{
			try
			{ Directory.Delete(cache, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void ProviderQualification()
	{
		var (_, diags) = Lower("#Package nuget:Newtonsoft.Json v13.0\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
		Assert.That(lastPackages.Count, Is.EqualTo(1));
		Assert.That(lastPackages[0].Provider, Is.EqualTo("nuget"));
		Assert.That(lastPackages[0].Id, Is.EqualTo("Newtonsoft.Json"));
		Assert.That(lastPackages[0].Version, Is.EqualTo("13.0.*"));

		(_, diags) = Lower("#Package 9aris:dev/name\n");
		Assert.That(diags.Count, Is.EqualTo(1));
		Assert.That(diags[0], Does.Contain("not a valid package provider name"));
	}

	[Test, Category("NuGet")]
	public async Task ProviderRestoreLockHonorsCancellation()
	{
		Assert.IsTrue(Keysharp.Internals.Os.PackageProviderRegistry.TryGet("nuget", out var provider, out var failure), failure);
		var root = Path.Combine(Path.GetTempPath(), "keysharp-provider-lock-" + Guid.NewGuid().ToString("N"));
		var cache = Path.Combine(root, "cache");
		_ = Directory.CreateDirectory(cache);

		try
		{
			using var held = new FileStream(Path.Combine(cache, "restore.lock"), FileMode.OpenOrCreate,
				FileAccess.ReadWrite, FileShare.None);
			using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
			var context = new Keysharp.Components.Packages.PackageResolveContext(cache, root,
				Keysharp.Internals.Os.PackageResolver.TargetFramework, Keysharp.Internals.Os.PackageResolver.RuntimeId,
				true, TimeSpan.FromMinutes(3), "lock test");

			_ = await Assert.CatchAsync<OperationCanceledException>(async () => await provider.ResolveAsync(context,
				[new Keysharp.Components.Packages.PackageRequest("Newtonsoft.Json", "[13.0.3]")], timeout.Token));
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void ProviderSpecificIdsCannotCollideInDeploymentPaths()
	{
		static string DeployedFor(string id)
		{
			var root = Path.Combine(Path.GetTempPath(), "keysharp-provider-path-test");
			var source = Path.Combine(root, "lib", "Example.dll");
			var package = new Keysharp.Internals.Os.PackageResolver.ResolvedPackage
			{
				Provider = "aris",
				Id = id,
				Version = "1.0.0",
				PinnedVersion = "1.0.0",
				Root = root
			};
			package.Managed.Add(source);
			var manifest = new Keysharp.Internals.Os.PackageManifest();
			manifest.Add(package, "1.0.0", false, true);
			return manifest.Packages.Single().Managed.Single().Deployed;
		}

		Assert.That(DeployedFor("dev_name"), Is.Not.EqualTo(DeployedFor("dev/name")),
			"opaque provider ids must not collide when mapped to filesystem-safe artifact paths");
		Assert.That(DeployedFor("dev/name"), Is.Not.EqualTo(DeployedFor("Dev/name")),
			"Core must not assume an external provider's identifier is case-insensitive");
	}

	/// <summary>
	/// A package which hands its assemblies over through its own MSBuild targets rather than a lib/ folder
	/// NuGet selects from. Restore succeeds either way; without the targets being read it contributes
	/// nothing, and the feature built on it (Gui.WebView's Edge backend) silently never activates.
	/// </summary>
	[Test, Category("NuGet")]
	public async Task ProviderTargetSuppliedAssemblies()
	{
		Assert.IsTrue(Keysharp.Internals.Os.PackageProviderRegistry.TryGet("nuget", out var provider, out var failure), failure);
		var cache = Path.Combine(Path.GetTempPath(), "keysharp-provider-targets-" + Guid.NewGuid().ToString("N"));

		try
		{
			//Its assemblies live under lib_manual/, and its only lib/ folder is net462, which NuGet will not
			//select for a modern host. Its targets name the ones each framework should reference.
			var context = new Keysharp.Components.Packages.PackageResolveContext(cache, Environment.CurrentDirectory,
				Keysharp.Internals.Os.PackageResolver.TargetFramework, Keysharp.Internals.Os.PackageResolver.RuntimeId,
				true, TimeSpan.FromMinutes(3), "target-supplied asset test");
			var result = await provider.ResolveAsync(context,
				[new Keysharp.Components.Packages.PackageRequest("Microsoft.Web.WebView2", "[1.0.2957.106]")], CancellationToken.None);
			Assert.IsTrue(result.Success, result.Failure);
			var resolved = result.Packages.Single(package => package.Id.Equals("Microsoft.Web.WebView2", StringComparison.OrdinalIgnoreCase));
			Assert.IsNotEmpty(resolved.Runtime, "no assembly was taken from the package's own build targets");
			Assert.That(resolved.Runtime.Select(Path.GetFileName).ToList(), Has.Member("Microsoft.Web.WebView2.WinForms.dll"));
			Assert.That(resolved.Compile.Select(Path.GetFileName).ToList(), Has.Member("Microsoft.Web.WebView2.Core.dll"));
			//Chosen the way a lib/ folder is chosen, not by replaying the targets' own conditions: every
			//assembly must come from one framework-compatible directory.
			Assert.That(resolved.Runtime.Select(Path.GetDirectoryName).Distinct().Count(), Is.EqualTo(1),
				"assemblies were taken from more than one framework folder");
		}
		finally
		{
			try
			{ Directory.Delete(cache, true); }
			catch { }
		}
	}

	[Test, Category("Directives")]
	public void ProviderVersionNormalization()
	{
		static void Check(string written, string expected)
		{
			Assert.IsTrue(Keysharp.Internals.Os.PackageResolver.TryNormalizeVersion("NuGet", written,
				out var normalized, out var error), error);
			Assert.That(normalized, Is.EqualTo(expected));
		}

		Check("v1", "1.*");
		Check("v1.2", "1.2.*");
		Check("v1.2.3", "[1.2.3]");
		Check("v1.2.3-beta.1", "[1.2.3-beta.1]");
		Check(">=v1.2 <v2", "[1.2,2)");
	}

	[Test, Category("NuGet")]
	public async Task ProviderWarmCacheValidation()
	{
		Assert.IsTrue(Keysharp.Internals.Os.PackageProviderRegistry.TryGet("nuget", out var provider, out var failure), failure);
		var root = Path.Combine(Path.GetTempPath(), "keysharp-provider-cache-" + Guid.NewGuid().ToString("N"));
		var cache = Path.Combine(root, "cache");
		_ = Directory.CreateDirectory(root);
		var config = Path.Combine(root, "NuGet.Config");
		File.WriteAllText(config, "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>");

		try
		{
			var context = new Keysharp.Components.Packages.PackageResolveContext(cache, root,
				Keysharp.Internals.Os.PackageResolver.TargetFramework, Keysharp.Internals.Os.PackageResolver.RuntimeId,
				true, TimeSpan.FromMinutes(3), "cache test");
			var request = new[] { new Keysharp.Components.Packages.PackageRequest("Newtonsoft.Json", "[13.0.3]") };
			var cold = await provider.ResolveAsync(context, request, CancellationToken.None);
			Assert.IsTrue(cold.Success, cold.Failure);
			Assert.IsTrue(cold.RestoreAttempted);

			var warm = await provider.ResolveAsync(context, request, CancellationToken.None);
			Assert.IsTrue(warm.Success, warm.Failure);
			Assert.That(warm.RestoreAttempted, Is.False, "a complete, matching lock graph should be served before RestoreRunner");

			var assetsPath = Directory.GetFiles(cache, "project.assets.json", SearchOption.AllDirectories).Single();
			var assets = File.ReadAllText(assetsPath);
			Assert.That(assets, Does.Contain("Newtonsoft.Json.dll"));
			File.WriteAllText(assetsPath, assets.Replace("Newtonsoft.Json.dll", "Newtonsoft.Json.missing.dll", StringComparison.Ordinal));
			var repaired = await provider.ResolveAsync(context, request, CancellationToken.None);
			Assert.IsTrue(repaired.Success, repaired.Failure);
			Assert.IsTrue(repaired.RestoreAttempted, "a lock graph selecting a missing asset must be restored, not accepted as warm");

			File.AppendAllText(config, "<!-- fingerprint change -->");
			var reconfigured = await provider.ResolveAsync(context, request, CancellationToken.None);
			Assert.IsTrue(reconfigured.Success, reconfigured.Failure);
			Assert.IsTrue(reconfigured.RestoreAttempted, "NuGet.Config content changes must invalidate the provider cache stamp");
		}
		finally
		{
			try
			{ Directory.Delete(root, true); }
			catch { }
		}
	}

	/// <summary>
	/// A REQUIRED package that does not exist must be reported and must name itself. The provider is already
	/// installed locally, so a plain "package not found" must not turn into advice about unrelated tools. The failed
	/// request must also roll back, so a later good call is not poisoned by a set that is known to fail.
	/// </summary>
	[Test, Category("NuGet")]
	public void RequiredPackageFailure()
	{
		var missing = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Keysharp.No.Such.Package.XYZ", "1.0.0", false, out var error);
		Assert.IsNull(missing);
		Assert.That(error, Is.Not.Null, "a required package that cannot be resolved must be reported");
		Assert.That(error, Does.Contain("Keysharp.No.Such.Package.XYZ"));
		Assert.That(error, Does.Contain("Clr.LoadPackage"));   // not "#Package": this script contains no directive
		Assert.That(error.Contains("dotnet.microsoft.com"),
					   Is.False,
					   "a package that does not exist is not an SDK problem; error was:\n" + error);

		// Rolled back, so the next request resolves on its own merits rather than dragging the bad id along.
		var good = Keysharp.Internals.Os.NuGetPackageLoader.LoadOne("Newtonsoft.Json", "13.0.3", false, out var goodErr);
		Assert.IsNull(goodErr, goodErr);
		Assert.That(good, Is.Not.Null);
	}

	/// <summary>
	/// Having its own directive is what keeps package names out of `#Requires`'s first-token space, where the
	/// product name decides the form — a package literally named `Keysharp.Extensions` would otherwise have been
	/// read as a version requirement.
	/// </summary>
	[Test, Category("Directives")]
	public void RequiresSeparation()
	{
		var (_, diags) = Lower("#Package Keysharp.Extensions 1.2.3\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
		AssertEmits(Packages(), "LoadPackages((\"Keysharp.Extensions\", \"[1.2.3]\", false))");

		// The #Requires forms still lower to their own things, and never to a package load.
		foreach (var other in new[] { "#Requires AutoHotkey v2.0\n", "#Requires Keysharp >=0.0.0.1\n", "#Requires capability ScreenCapture\n" })
		{
			var (c, d) = Lower(other);
			Assert.IsEmpty(d, other + " -> " + string.Join("; ", d));
			Assert.That(lastLoadsPackages, Is.False, other + " must not load a package");
		}
	}

	/// <summary>
	/// The loader accumulates every package requested in the process (deliberately — see its `requested` field),
	/// so without this the tests below would be order-coupled: one leaving a bad id behind sends every later one
	/// through the optional-drop path and an extra restore.
	/// </summary>
	[SetUp]
	public void ResetPackageState() => Keysharp.Internals.Os.NuGetPackageLoader.ResetForTests();

	[Test, Category("Directives")]
	public void RuntimeProviderMetadata()
	{
		static IReadOnlyCollection<string> Required(string source)
		{
			var (prog, parseDiags) = KP.Parser.ParseWithDiagnostics(source);
			Assert.IsEmpty(parseDiags, "unexpected parse diagnostics: " + string.Join("; ", parseDiags));
			var lowerer = new KC.Lowerer();
			_ = lowerer.Build(prog, "providertest");
			return lowerer.RequiredProviders;
		}

		Assert.IsEmpty(Required("#Package Newtonsoft.Json 13.0.3\n"),
			"declarative packages are resolved at compile time and must not deploy the resolver");
		Assert.That(Required("#import Ks { Clr }\nClr.LoadPackage(\"A\",, true)\n"), Has.Member("nuget"));
		Assert.That(Required("Ks.Clr.LoadPackage(\"A\",, true)\n"), Has.Member("nuget"));
		Assert.That(Required("loader := Clr.LoadPackage\nloader(\"A\")\n"), Has.Member("nuget"),
			"a statically visible member reference must carry its provider even when invoked through an alias");
		Assert.That(Required("Clr.LoadPackage(\"aris:dev/name\")\n"), Has.Member("aris"),
			"a literal provider-qualified id makes the deployment metadata provider-specific");
		Assert.That(Required("Clr.LoadPackage(\"aris:dev/name\")\n").Contains("nuget"),
			Is.False,
			"a known non-NuGet call should not carry an unrelated provider");
		Assert.That(Required("id := \"aris:dev/name\"\nClr.LoadPackage(id)\n"), Has.Member("nuget"),
			"computed package ids use the conservative default provider");
	}

	/// <summary>
	/// Every directive reaches the runtime as its own `(id, version, optional)` tuple, in source order. The
	/// pieces are never packed into a string, so this pins the whole lowerer-to-loader contract — there is no
	/// separate format for the two ends to disagree about.
	/// </summary>
	[Test, Category("Directives")]
	public void Specs()
	{
		var (code, diags) = Lower("#Package Newtonsoft.Json 13.0.3\n#Package *i Serilog >=4.0 <5\n#Package A.B\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
		Assert.That(lastLoadsPackages, Is.True, "the application loads its packages in one batch");
		AssertEmits(Packages(), "LoadPackages((\"Newtonsoft.Json\", \"[13.0.3]\", false), (\"Serilog\", \"[4.0,5)\", true), (\"A.B\", \"*\", false))");
	}

	/// <summary>
	/// A directive nobody handles is rejected rather than dropped: dropping it runs the script with the setting
	/// silently absent, so the failure surfaces somewhere unrelated. Deprecated AutoHotkey v1 directives are in
	/// that set deliberately — Keysharp targets v2, and ignoring a v1 leftover hides a porting bug.
	/// </summary>
	[Test, Category("Directives")]
	public void UnknownDirectives()
	{
		foreach (var bad in new[]
		{
			"#Packge Newtonsoft.Json 1.0\n", "#NuGet Newtonsoft.Json 1.0\n", "#TotallyMadeUp x\n",
			// AutoHotkey v1 directives, deliberately not carried over.
			"#InstallMouseHook\n", "#InstallKeybdHook\n", "#NoEnv\n", "#LTrim\n", "#MaxMem 64\n",
			"#KeyHistory 0\n", "#HotkeyInterval 2000\n",
			"#ſingleInstance Off\n", "#ſuspendExempt\n",
		})
		{
			var (_, diags) = Lower(bad);
			Assert.That(diags.Count, Is.EqualTo(1), bad + " -> " + string.Join("; ", diags));
			Assert.That(diags[0], Does.Contain("Unrecognized directive"));
		}

		Assert.IsEmpty(Lower("#sUsPeNdExEmPt false\n#sInGlEiNsTaNcE Off\n").Diags);
	}

	[Test, Category("Directives")]
	public void VersionConflict()
	{
		var (_, diags) = Lower("#Package Newtonsoft.Json 13.0.3\n#Package Newtonsoft.Json 12.0.0\n");
		Assert.That(diags.Count, Is.EqualTo(1));
		Assert.That(diags[0], Does.Contain("requested twice with different versions"));
	}

	/// <summary>
	/// Versions may be omitted, partial, exact, or bounded — the shapes `#Requires` accepts — and are translated
	/// to NuGet ranges at compile time. The translation is provider input, not a formatting convenience: every
	/// equivalent AHK spelling must describe the same dependency constraint to the in-process restore engine.
	/// </summary>
	[Test, Category("Directives")]
	public void VersionRanges()
	{
		static void Check(string written, string expected)
		{
			var ok = Keysharp.Internals.Os.PackageResolver.TryNormalizeVersion("nuget", written, out var range, out var err);
			Assert.IsTrue(ok, $"'{written}' -> {err}");
			Assert.That(range, Is.EqualTo(expected), $"'{written}'");
		}

		Check("", "*");                       // omitted -> newest stable
		Check("13", "13.*");                  // partial -> newest within it
		Check("13.0", "13.0.*");
		Check("13.0.3", "[13.0.3]");          // full -> exact
		Check("1.2.3.4", "[1.2.3.4]");
		Check("1.0.0-beta.1", "[1.0.0-beta.1]");
		Check("1.0-beta", "[1.0-beta]");
		Check("v13.0", "13.0.*");             // #Requires-style "v" prefix
		Check("=13.0.3", "[13.0.3]");
		Check(">=13.0", "[13.0,)");
		Check(">13.0", "(13.0,)");
		Check("<14", "(,14)");
		Check("<=14", "(,14]");
		Check(">=13.0 <14", "[13.0,14)");
		Check("13.*", "13.*");                // already floating
		Check("[13.0,14)", "[13.0,14)");      // literal NuGet range

		// Nothing may emit a character that is illegal inside Version="…".
		foreach (var v in new[] { "", "13", "13.0.3", ">=13.0 <14", "<14", "v2" })
		{
			_ = Keysharp.Internals.Os.PackageResolver.TryNormalizeVersion("nuget", v, out var r, out _);
			Assert.That(r.Contains('<') || r.Contains('>') || r.Contains('"') || r.Contains('&'), Is.False, $"'{v}' -> '{r}'");
		}

		Check("[13.0.3]", "[13.0.3]");        // literal exact
		Check("(13.0,)", "(13.0,)");          // literal open upper bound
		Check("*", "*");

		foreach (var bad in new[] { "abc", "1.0 2.0", ">=", "1.0 >=2.0", ">=x", "1..2", "1.",
										 "1.2.3.4.5", "1.0-", "1.0+", "1.0-beta..1" })
			Assert.That(Keysharp.Internals.Os.PackageResolver.TryNormalizeVersion("nuget", bad, out _, out _), Is.False, bad);

		// A literal range is passed through to the provider, so a malformed one has to be caught here rather
		// than surfacing during graph resolution — this method's whole contract is compile-time rejection.
		foreach (var bad in new[] { "[[[", "***", "[]", "[,]", "(1.0)", "[1.0,2.0,3.0]", "[abc,)", "1.*.3", "*.1" })
			Assert.That(Keysharp.Internals.Os.PackageResolver.TryNormalizeVersion("nuget", bad, out _, out _), Is.False, bad);
	}

	/// <summary>
	/// The feature's headline promise: a feed is needed only the FIRST time a package set is used on a machine.
	/// Every later run reads the graph the in-process provider already wrote, spawning no subprocess.
	/// Nothing else observes that — a regression would just make startup quietly slow.
	/// </summary>
	[Test, Category("NuGet"), NonParallelizable]
	public void WarmCache()
	{
		var pkgs = new List<Keysharp.Internals.Os.PackageResolver.PackageRef> { new("Newtonsoft.Json", "[13.0.3]", false) };
		// Warm the set (this may or may not restore, depending on what earlier tests left in the on-disk cache).
		Assert.IsTrue(Keysharp.Internals.Os.PackageResolver.TryResolve(pkgs, true, "#Package", out _, out var err), err);
		// Zeroes the counters AND the in-process memo, so the second call must go back to DISK — which is the
		// cache this test exists to pin. Only the network/restore step may be skipped.
		Keysharp.Internals.Os.PackageResolver.ResetCounters();
		Assert.IsTrue(Keysharp.Internals.Os.PackageResolver.TryResolve(pkgs, true, "#Package", out _, out err), err);
		Assert.That(Keysharp.Internals.Os.PackageResolver.RestoreCount, Is.Zero,
						"a package set already resolved on this machine must not invoke the provider restore again");
	}

	/// <summary>Win-modifier hotkeys start with '#' too; they must never be mistaken for directives.</summary>
	[Test, Category("Directives")]
	public void WinHotkeys()
	{
		var (_, diags) = Lower("#c::MsgBox 'win-c'\n#z::MsgBox 'win-z'\n");
		Assert.IsEmpty(diags, string.Join("; ", diags));
	}

	/// <summary>
	/// Asserts the lowered tree contains <paramref name="expected"/>. A synthesized syntax tree carries no
	/// incidental whitespace, so both sides are compared with whitespace removed and the expectation stays
	/// readable rather than being written out unspaced.
	/// </summary>
	private static void AssertEmits(string code, string expected)
	{
		static string Strip(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", "");
		Assert.That(Strip(code), Does.Contain(Strip(expected)));
	}

	private static int CountCalls(string code) =>
		System.Text.RegularExpressions.Regex.Matches(code, @"LoadPackages\(").Count;

	/// <summary>
	/// The restore cache keys on the script's directory, so a fresh folder per run would cold-restore every time.
	/// The path stays fixed per test case and its contents are emptied, so no earlier build output can satisfy the assertions.
	/// </summary>
	private static string FixedTestDirectory(string test, string mode = null)
	{
		var dir = Path.Combine(Path.GetTempPath(), "ks-package-tests", test, mode ?? "");

		if (Directory.Exists(dir))
			Directory.Delete(dir, true);

		_ = Directory.CreateDirectory(dir);
		return dir;
	}

	private static Assembly Loaded(string simpleName) =>
		AppDomain.CurrentDomain.GetAssemblies()
				 .FirstOrDefault(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));

	private static (string Code, List<string> Diags) Lower(string src)
	{
		var (prog, parseDiags) = KP.Parser.ParseWithDiagnostics(src);
		Assert.IsEmpty(parseDiags, "unexpected parse diagnostics: " + string.Join("; ", parseDiags));
		var lowerer = new KC.Lowerer();
		var unit = lowerer.Build(prog, "nugettest").Tree();
		lastPackages = lowerer.Packages;
		lastLoadsPackages = unit != null && lowerer.Application.LoadPackages;
		return (unit?.ToFullString() ?? "", lowerer.Diagnostics);
	}

	private static string Packages() =>
		"LoadPackages(" + string.Join(", ", lastPackages.Select(p => $"(\"{p.Id}\", \"{p.Version}\", {(p.Optional ? "true" : "false")})")) + ")";

	private static int Run(string exe, string args, out string stdout, out string stderr, int timeoutMs = 240000, string extraction = null,
		Action<ProcessStartInfo> configure = null)
	{
		var start = new ProcessStartInfo(exe, args)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		if (extraction != null)
			start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extraction;
		configure?.Invoke(start);
		using var proc = Process.Start(start);
		var o = proc.StandardOutput.ReadToEndAsync();
		var e = proc.StandardError.ReadToEndAsync();

		if (!proc.WaitForExit(timeoutMs))
		{
			try
			{ proc.Kill(true); }
			catch { }

			Assert.Fail($"{Path.GetFileName(exe)} did not exit within {timeoutMs / 1000}s");
		}

		stdout = o.GetAwaiter().GetResult();
		stderr = e.GetAwaiter().GetResult();
		return proc.ExitCode;
	}
}
