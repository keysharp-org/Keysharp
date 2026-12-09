using Keysharp.Builtins;

namespace Keysharp.Runtime.Keyboard
{
	[PublicHiddenFromUser]
	public static class HotstringManager
	{
		/// <summary>Registers a declared hotstring with its module's #SuspendExempt state.</summary>
		public static object AddHotstring(
			string name,
			KeysharpFunc funcObj,
			ReadOnlySpan<char> options,
			string hotstring,
			string replacement,
			bool hasContinuationSection)
		{
			var colon = options.IndexOf(':');
			if (colon >= 0) options = options[..colon];
			var script = Script.TheScript;
			script.Units.RequestBody(script.CurrentModuleType);
			var manager = script.HotstringManager;
			var result = manager.AddHotstring(
				name,
				funcObj,
				options,
				hotstring,
				replacement,
				hasContinuationSection,
				declarationSuspendExempt: script.DeclarationDefaults.DeclarationSuspendExempt);
			if (result is Keysharp.Internals.Input.Keyboard.HotstringDefinition { suspended: 0 })
				manager.enabledCount++;
			return result;
		}

		/// <summary>
		/// What #Hotstring NoMouse sets. Unlike Hotstring("MouseReset"), it leaves the hooks alone, as the declarations
		/// manifest them once they have all registered.
		/// </summary>
		public static void SetMouseReset(bool reset)
			=> Script.TheScript.HotstringManager.hsResetUponMouseClick = reset;
	}
}
