namespace Keysharp.Internals.Input.Keyboard
{
	/// <summary>
	/// What hotkeys and hotstrings are created with. A module has one, which the positional directives of the file that
	/// owns it set in source order as its declarations register, and which Hotkey, Hotstring and the A_ accessors read and
	/// change at run time. Another file's declarations in the module register with a copy of what the module's #Startup
	/// sections changed, which that file's directives then set. The owning file's declarations register once; running them
	/// again would start from the settings the first run left.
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

		internal DeclarationDefaults Clone() => (DeclarationDefaults)MemberwiseClone();

		/// <summary>Applies the options of #Hotstring or Hotstring(Options), or returns false for invalid ones.</summary>
		internal bool SetHotstringOptions(ReadOnlySpan<char> options, ref string errorMessage)
		{
			var execute = false; // X is no default: it decides how declared bodies are read.
			return HotstringDefinition.ParseOptions(options, ref Priority, ref KeyDelay, ref SendMode, ref CaseSensitive, ref ConformToCase,
				ref DoBackspace, ref OmitEndChar, ref SendRaw, ref EndCharRequired, ref DetectWhenInsideWord, ref DoReset, ref execute,
				ref SuspendExempt, ref HotstringInputLevel, ref errorMessage);
		}
	}
}
