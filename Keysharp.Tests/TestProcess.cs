namespace Keysharp.Tests;

internal static class TestProcess
{
	internal static string Launcher => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Keysharp.exe" : "Keysharp");

	/// <summary>Runs a headless process with no compile daemon to its exit, which must come within the timeout.</summary>
	internal static (int ExitCode, string Output, string Error) Run(string executable, string directory, IEnumerable<string> arguments, int timeout = 120_000)
	{
		var start = StartInfo(executable, directory, arguments);
		start.Environment["KEYSHARP_DAEMON"] = "0";
		start.Environment["KEYSHARP_FORCE_HEADLESS"] = "1";
		return Run(start, timeout);
	}

	internal static ProcessStartInfo StartInfo(string executable, string directory = null, IEnumerable<string> arguments = null)
	{
		var start = new ProcessStartInfo(executable)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		};
		if (directory != null) start.WorkingDirectory = directory;
		ChildProcessEnvironment.Apply(start);
		// Daemon fingerprints and launch records include the runtime build, so children must share the test host's runtime.
		if (CompileDaemonClient.FindDotnetHost() is { } dotnet)
		{
			if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
				start.FileName = dotnet;
			start.Environment[$"DOTNET_ROOT_{RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()}"] = Path.GetDirectoryName(dotnet);
			start.Environment["DOTNET_HOST_PATH"] = dotnet;
		}
		foreach (var argument in arguments ?? []) start.ArgumentList.Add(argument);
		return start;
	}

	internal static (int ExitCode, string Output, string Error) Run(ProcessStartInfo start, int timeout, int pipeTimeout = 5000)
	{
		using var process = Process.Start(start);
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		WaitForExit(process, timeout, pipeTimeout, output, error);
		return (process.ExitCode, output.Result, error.Result);
	}

	internal static void WaitForExit(Process process, int timeout, params Task[] readers)
		=> WaitForExit(process, timeout, 5000, readers);

	internal static void WaitForExit(Process process, int timeout, int pipeTimeout, params Task[] readers)
	{
		try
		{
			Assert.That(process.WaitForExit(timeout), Is.True, $"Owned process did not exit: {process.StartInfo.FileName} {string.Join(" ", process.StartInfo.ArgumentList)}");
			Assert.That(Task.WaitAll(readers, pipeTimeout), Is.True, "Owned process output streams did not close.");
		}
		finally { Stop(process); }
	}

	internal static void Stop(Process process)
	{
		if (!process.HasExited)
		{
			process.Kill(entireProcessTree: true);
			Assert.That(process.WaitForExit(5000), Is.True, "Owned process did not stop.");
		}
	}

	internal static void CopyLeanHost(string destination)
	{
		var excluded = new[] { "Keysharp.Components.Scripting.Compiler", "Keysharp.Components.Scripting.Parser", "Microsoft.CodeAnalysis" };
		foreach (var source in Directory.EnumerateFiles(AppContext.BaseDirectory))
		{
			var file = Path.GetFileName(source);
			if (!(file.Equals("Keysharp.dll", StringComparison.OrdinalIgnoreCase)
					|| file.Equals("Keysharp.deps.json", StringComparison.OrdinalIgnoreCase)
					|| file.Equals("Keysharp.runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
					|| file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
					|| excluded.Any(prefix => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
				continue;

			File.Copy(source, Path.Combine(destination, file), true);
		}

		var native = CompilerHelper.ResolveAppNativeDependencyPath(AppContext.BaseDirectory,
			CompilerHelper.requiredNativeDependencies.Single());
		if (File.Exists(native))
			File.Copy(native, Path.Combine(destination, Path.GetFileName(native)), true);
	}
}

// Deletes the supplied directory when its test scope ends.
internal sealed class TestDirectory(string path) : IDisposable
{
	public void Dispose()
	{
		try { Directory.Delete(path, recursive: true); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
	}
}
