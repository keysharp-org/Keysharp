// Lowered by Keysharp --transpile from: MsgBox "Hello from Keysharp!"
// The project's entry point differs from an export's: it carries no metadata, so the runtime describes the program type.
namespace Keysharp.CompiledMain
{
	// The program holder's fields read the registration RunProgram makes, so the entry point is a type of its own.
	internal static class Bootstrap
	{
		[global::System.STAThread]
		private static int Main(string[] args) => global::Keysharp.Runtime.CompiledUnitLoader.RunProgram(typeof(Program), args);
	}
}

namespace Keysharp.CompiledMain
{
	public partial class Program
	{
		private static readonly global::Keysharp.Runtime.Script MainScript = global::Keysharp.Runtime.Script.ForProgram(typeof(Program));
		private static readonly int SourceBase = global::Keysharp.CompiledMain.Program.MainScript.Units.GetSiteBase(typeof(Program));
		static Program()
		{
		}
	}
}

namespace Keysharp.CompiledMain
{
	partial class Program
	{
		[global::Keysharp.Runtime.CompatibilityMode("2.0.0")]
		public class __KSFile_0 : global::Keysharp.Runtime.Module
		{
			static __KSFile_0()
			{
			}

			private static readonly object msgbox = global::Keysharp.Builtins.Functions.Func((global::System.Delegate)global::Keysharp.Builtins.Dialogs.MsgBox);
			public static object RegisterDeclarations()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				return "";
			}

			public static object AutoExecSection()
			{
				global::Keysharp.Runtime.CallStack.Frame KS_frame = global::Keysharp.Runtime.CallStack.Top;
				KS_frame.Location = __KSSites.Base + 0;
				global::Keysharp.Runtime.Script.InvokeOrNull(msgbox, null, "Hello from Keysharp!");
				return "";
			}

			private static class __KSSites
			{
				internal static readonly int Base = global::Keysharp.CompiledMain.Program.SourceBase + 1;
			}
		}
	}
}
