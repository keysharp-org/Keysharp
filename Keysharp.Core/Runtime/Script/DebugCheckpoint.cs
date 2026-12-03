namespace Keysharp.Runtime
{
	/// <summary>
	/// The calls debug-instrumented code makes: one before each statement, and one as each function returns. Code compiled
	/// without debug instrumentation never calls them.
	/// </summary>
	public static class DebugCheckpoint
	{
		/// <summary>Records the location, as a normal stamp does, then lets an attached debugger stop there.</summary>
		public static void Hit(CallStack.Frame frame, int location, int column)
		{
			// Exported C# keeps this signature; the debugger reads the column from source metadata.
			frame.Location = location;

			if (Script.TheScript?.debugger is { } session)
				session.OnCheckpoint(frame);
		}

		/// <summary>Passes a function's return value through, letting a step that leaves the function stop at its caller.</summary>
		public static object Leave(CallStack.Frame frame, object value)
		{
			Leave(frame);
			return value;
		}

		public static void Leave(CallStack.Frame frame)
		{
			if (Script.TheScript?.debugger is { } session)
				session.OnLeave(frame);
		}
	}
}
