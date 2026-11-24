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
			frame.Location = location;
			frame.DebugColumn = column;

			if (Script.TheScript?.debugger is { } session)
				session.OnCheckpoint(frame);
		}

		/// <summary>Passes a function's return value through, letting a step that leaves the function stop at its caller.</summary>
		public static T Leave<T>(CallStack.Frame frame, T value)
		{
			Leave(frame);
			return value;
		}

		// For a value with no type of its own, such as `c ? 0 : ""`, which the function's object return type gives one.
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
