namespace Keysharp.Internals.Scripting
{
	/// <summary>Runtime identity for an in-process compiled script; independent of how its assembly was produced.</summary>
	internal static class ScriptExecutionState
	{
		internal static Assembly Assembly { get; set; }
		internal static byte[] AssemblyImage { get; set; }
		internal static string SourcePath { get; set; }
		// The OS can supply a document after process startup, outside Environment.GetCommandLineArgs().
		internal static string[] LaunchArgs { get; set; }
		// The launcher's switches, which the script it runs reads, such as /force and /restart.
		internal static string[] KeysharpArgs { get; set; } = [];
		private static string debugAddress;
		internal static string DebugAddress { get => Volatile.Read(ref debugAddress); set => Volatile.Write(ref debugAddress, value); }
		internal static string TakeDebugAddress() => Interlocked.Exchange(ref debugAddress, null);
		// The original preprocessing and path context inherited by a runtime import.
		internal static Keysharp.Components.Scripting.ScriptCompileRequest CompileRequest { get; set; }
	}
}
