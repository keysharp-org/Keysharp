namespace Keysharp.Internals.Scripting;

/// <summary>
/// Opt-in aggregate launch timings on stderr, for benchmarking a launch; request and receive intervals include their
/// nested stages.
/// </summary>
internal static class LaunchDiagnostics
{
	private static readonly bool enabled = Environment.GetEnvironmentVariable("KEYSHARP_LAUNCH_PROFILE") == "1";
	internal static long Start() => enabled ? Stopwatch.GetTimestamp() : 0;
	internal static void End(string stage, long start)
	{
		if (start == 0) return;
		try
		{
			Console.Error.WriteLine(FormattableString.Invariant($"Keysharp launch: {stage} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} ms"));
		}
		// A detached daemon can outlive the caller's stderr pipe.
		catch (Exception error) when (error is IOException or ObjectDisposedException) { }
	}
}
