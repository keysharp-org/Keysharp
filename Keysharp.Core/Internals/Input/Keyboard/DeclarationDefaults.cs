namespace Keysharp.Internals.Input.Keyboard
{
	/// <summary>
	/// What one module's hotkeys and hotstrings are created with. Its positional directives set these in source order as
	/// its declarations register, and Hotkey, Hotstring and the A_ accessors read and change the calling module's at run
	/// time, so one module's directives never reach another module's hotkeys. A module's declarations register once,
	/// starting from these defaults; running them again would start from the settings the first run left.
	/// </summary>
	internal sealed class DeclarationDefaults
	{
		// Hotstring options, from #Hotstring and Hotstring(Options).
		internal bool CaseSensitive;
		internal bool ConformToCase = true;
		internal bool DetectWhenInsideWord;
		internal bool DoBackspace = true;
		internal bool DoReset;
		internal bool EndCharRequired = true;
		internal long KeyDelay;
		// The I option, which falls back to InputLevel while unset.
		internal long HotstringInputLevel = -1;
		internal bool OmitEndChar;
		internal long Priority;
		internal SendModes SendMode = SendModes.Input;
		internal SendRawModes SendRaw = SendRawModes.NotRaw;
		// The S option.
		internal bool SuspendExempt;
		// #InputLevel, #UseHook, #MaxThreadsPerHotkey and #MaxThreadsBuffer, which Hotkey and Hotstring also apply.
		internal long InputLevel;
		internal bool UseHook;
		internal uint MaxThreadsPerHotkey = 1u;
		internal bool MaxThreadsBuffer;
		// #SuspendExempt, which applies to declarations alone, as AutoHotkey stops applying it once the script has loaded.
		internal bool DeclarationSuspendExempt;
	}
}
