using Keysharp.Builtins;

namespace Keysharp.Runtime.Keyboard
{
	/// <summary>
	/// What a module's generated declarations call. Each directive sets the defaults of the module and file being
	/// registered, which the hotkeys, hotstrings and remaps registered after it take.
	/// </summary>
	[PublicHiddenFromUser]
	public static class HotkeyDefinition
	{
		/// <summary>
		/// Begins the declarations of a file that doesn't own the module, with no #HotIf and the state the module's #Startup
		/// sections left. They leave what Hotkey and Hotstring use as it is.
		/// </summary>
		public static void BeginFileDeclarations()
		{
			var script = Script.TheScript;
			var thread = script.Threads.CurrentThread;
			thread.hotCriterion = null;
			thread.fileDefaults = script.CreateFileDefaults();
		}

		public static void SetInputLevel(long level)
			=> Script.TheScript.DeclarationDefaults.InputLevel = level;

		public static void SetUseHook(bool useHook)
			=> Script.TheScript.DeclarationDefaults.UseHook = useHook;

		public static void SetSuspendExempt(bool exempt)
			=> Script.TheScript.DeclarationDefaults.DeclarationSuspendExempt = exempt;

		public static void SetMaxThreadsPerHotkey(long threads)
			=> Script.TheScript.DeclarationDefaults.MaxThreadsPerHotkey = (uint)threads;

		public static void SetMaxThreadsBuffer(bool buffer)
			=> Script.TheScript.DeclarationDefaults.MaxThreadsBuffer = buffer;

		public static object AddHotkey(KeysharpFunc callback, uint hookAction, string name)
		{
			var script = Script.TheScript;
			script.Units.UseModule(script.CurrentModuleType, force: true);
			return Keysharp.Internals.Input.Keyboard.HotkeyDefinition.AddHotkey(script, callback, hookAction, name,
				script.DeclarationDefaults.DeclarationSuspendExempt);
		}

		public static void AddRemap(string source, string target, uint firmwareSourceModifiersLR)
		{
			var script = Script.TheScript;
			script.Units.UseModule(script.CurrentModuleType, force: true);
			Keysharp.Internals.Input.Keyboard.RemapDefinition.Add(script, source, target, firmwareSourceModifiersLR,
				script.DeclarationDefaults.DeclarationSuspendExempt);
		}

		public static object ManifestAllHotkeysHotstringsHooks()
			=> Keysharp.Internals.Input.Keyboard.HotkeyDefinition.ManifestAllHotkeysHotstringsHooks(Script.TheScript);
	}
}
