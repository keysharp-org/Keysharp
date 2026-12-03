// Lowered by Keysharp 0.0.0.19. Edits to this file change the program.
namespace Keysharp.CompiledMain
{
	internal static class Bootstrap
	{
		[global::System.STAThread]
		private static int Main(string[] args) => global::Keysharp.Runtime.CompiledUnitLoader.RunProgram(typeof(Bootstrap).Assembly, args);
	}
}
