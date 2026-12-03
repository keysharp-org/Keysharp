namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Curated")]
public class NativeDeploymentTests : TestRunner
{
	[Test]
	public void FailedNativeLoadsReleaseCheckedFiles()
	{
#if !WINDOWS
		Assert.Ignore("Windows retains checked files through open handles.");
#else
		var root = Directory.CreateTempSubdirectory("keysharp-failed-native-").FullName;
		var previousFolder = Keysharp.Internals.Os.NativeLibraryStore.Folder;
		try
		{
			Keysharp.Internals.Os.NativeLibraryStore.Folder = root;
			var name = "invalid-" + Guid.NewGuid().ToString("N") + ".dll";
			Assert.Throws<DllNotFoundException>(() => Keysharp.Internals.Os.NativeLibraryStore.LoadNative([(name, new byte[] { 0 })], name));
			var files = Directory.GetFiles(root, name, SearchOption.AllDirectories);
			Assert.That(files, Has.Length.EqualTo(1), "the failed load checked a stored file");
			Assert.DoesNotThrow(() => File.Delete(files[0]), "a failed load leaves no checked file pinned");
		}
		finally
		{
			Keysharp.Internals.Os.NativeLibraryStore.Folder = previousFolder;
			try { Directory.Delete(root, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
		}
#endif
	}

	[Test]
	public void PackageResolverBoundary()
	{
		var root = Directory.CreateTempSubdirectory("keysharp-resolver-").FullName;
		var previous = Keysharp.Internals.Os.PackageResolver.Elevated;
		try
		{
			var native = "keysharp-test-" + Guid.NewGuid().ToString("N");
			Keysharp.Internals.Os.NuGetPackageLoader.AddNativeAliases(Path.Combine(root, native + ".dll"));
			string Build()
			{
				var name = "Resolver" + Guid.NewGuid().ToString("N");
				var text = "using System; using System.Runtime.InteropServices; public static class Native {"
					+ $"[DllImport(\"{native}\")] public static extern void Missing();"
					+ "public static void Register() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (_,_,_) => IntPtr.Zero); }";
				var file = Path.Combine(root, name + ".dll");
				var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
					.Where(path => Path.GetFileNameWithoutExtension(path) is "System.Private.CoreLib" or "System.Runtime" or "System.Runtime.InteropServices")
					.Select(path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));
				var emitted = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name,
					[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(text)], references,
					new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)).Emit(file);
				Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
				return file;
			}
			Keysharp.Internals.Os.PackageResolver.Elevated = false;
			var assembly = Keysharp.Internals.Os.NuGetPackageLoader.LoadPackageAssembly(System.Runtime.Loader.AssemblyLoadContext.Default, Build());
			Assert.DoesNotThrow(() => assembly.GetType("Native").GetMethod("Register").Invoke(null, null));
			Keysharp.Internals.Os.PackageResolver.Elevated = true;
			Assert.That(() => Keysharp.Internals.Os.NuGetPackageLoader.LoadPackageAssembly(System.Runtime.Loader.AssemblyLoadContext.Default, Build()),
				Throws.InvalidOperationException.With.Message.Contain("resolves its native libraries itself"));
		}
		finally
		{
			Keysharp.Internals.Os.PackageResolver.Elevated = previous;
			try { Directory.Delete(root, true); } catch { }
		}
	}

	[Test]
	public void NativeImportsAndPinning()
	{
#if !WINDOWS
		Assert.Ignore("Windows native import search and held handles");
#else
		var system = Environment.SystemDirectory;
		var source = Path.Combine(system, "aadjcsp.dll");
		var dependency = Path.Combine(system, "msvcp110_win.dll");
		if (!File.Exists(source) || !File.Exists(dependency)) Assert.Ignore("test system libraries unavailable");
		var content = File.ReadAllBytes(source);
		var at = content.AsSpan().IndexOf(Encoding.ASCII.GetBytes("msvcp110_win.dll"));
		if (at < 0) Assert.Ignore("test import unavailable");
		const string decoy = "ksdecoy3_win.dll";
		Encoding.ASCII.GetBytes(decoy).CopyTo(content, at);
		var bytes = File.ReadAllBytes(dependency);
		var root = Directory.CreateTempSubdirectory("keysharp-native-").FullName;
		var previousFolder = Keysharp.Internals.Os.NativeLibraryStore.Folder;
		var previousLimit = Keysharp.Internals.Os.NativeLibraryStore.Limit;
		var (previousDirectory, previousPath) = (Environment.CurrentDirectory, Environment.GetEnvironmentVariable("PATH"));
		try
		{
			Keysharp.Internals.Os.NativeLibraryStore.Folder = Path.Combine(root, "store");
			var working = Directory.CreateDirectory(Path.Combine(root, "working")).FullName;
			var path = Directory.CreateDirectory(Path.Combine(root, "path")).FullName;
			foreach (var folder in new[] { working, path }) File.WriteAllBytes(Path.Combine(folder, decoy), bytes);
			Environment.CurrentDirectory = working;
			Environment.SetEnvironmentVariable("PATH", path + Path.PathSeparator + previousPath);
			var missing = "native-" + Guid.NewGuid().ToString("N") + ".dll";
			Assert.Throws<DllNotFoundException>(() => Keysharp.Internals.Os.NativeLibraryStore.LoadNative([(missing, content)], missing));
			Assert.That(Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(module => module.ModuleName.Equals(decoy, StringComparison.OrdinalIgnoreCase)), Is.False);
			var name = "native-" + Guid.NewGuid().ToString("N") + ".dll";
			Assert.That(Keysharp.Internals.Os.NativeLibraryStore.LoadNative([(name, content), (decoy, bytes)], name), Is.Not.EqualTo(nint.Zero));
			var mapped = Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Single(module => module.ModuleName.Equals(name, StringComparison.OrdinalIgnoreCase)).FileName;
			Assert.That(mapped, Does.StartWith(Keysharp.Internals.Os.NativeLibraryStore.Folder));
			Assert.Throws<IOException>(() => File.WriteAllBytes(mapped, []), "the checked file remains held against changes");
			using (var held = File.OpenHandle(mapped, FileMode.Open, FileAccess.Read, FileShare.Read))
				Assert.That(Keysharp.Internals.Scripting.CompileDaemonSecurity.GetLabelLevel(held), Is.GreaterThanOrEqualTo(Keysharp.Internals.Os.NativeLibraryStore.Level));
			Keysharp.Internals.Os.NativeLibraryStore.Limit = 0;
			Keysharp.Internals.Os.NativeLibraryStore.Trim();
			Assert.That(File.Exists(mapped), Is.True, "a loaded native group survives trimming");
		}
		finally
		{
			Environment.CurrentDirectory = previousDirectory;
			Environment.SetEnvironmentVariable("PATH", previousPath);
			Keysharp.Internals.Os.NativeLibraryStore.Folder = previousFolder;
			Keysharp.Internals.Os.NativeLibraryStore.Limit = previousLimit;
			try { Directory.Delete(root, true); } catch { }
		}
#endif
	}
}
