namespace Keysharp.Tests;

/// <summary>
/// All hotstring tests must be run sequentially, hence the usage of lock (syncroot).
/// </summary>
public partial class HotstringTests : TestRunner
{
	private static bool btwtyped = false;
	private static readonly ManualResetEventSlim btwTypedEvent = new(false);
	private QueuedSynchronizationContext mainContext;

	private void SimulateKeyPress(uint key)
	{
		s.HookThread.SimulateKeyPress(key);
		PumpSchedulers();
	}

	private void PumpSchedulers()
	{
		mainContext?.DrainAll();
		Keysharp.Internals.Flow.TryDoEvents(s.EventScheduler, propagateExit: true, pumpUi: false);
		mainContext?.DrainAll();
		Keysharp.Internals.Flow.TryDoEvents(s.UIEventScheduler, propagateExit: true, pumpUi: false);
		mainContext?.DrainAll();
	}

	// The hotstring callback runs on a pseudo-thread, whose admission (IsInterruptible/AnyThreadsAvailable)
	// can be momentarily blocked when the trigger key is pumped. When that happens the queued event is put
	// back on the scheduler and must be pumped again once it becomes admissible. A real script keeps pumping
	// via its message loop; this mirrors that (and the WaitWithUiPump pattern in RealThreadTests)
	// instead of blocking on the event, which would never reprocess a momentarily-blocked event.
	private bool WaitForCallback(ManualResetEventSlim signal, int timeoutMs = 2000)
	{
		var deadline = Environment.TickCount64 + timeoutMs;

		while (!signal.IsSet)
		{
			if (Environment.TickCount64 >= deadline)
				return false;

			PumpSchedulers();
			_ = signal.Wait(1);
		}

		return true;
	}

	public static object Label_9F201721(params object[] args)
	{
		btwtyped = true;
		btwTypedEvent.Set();
		return string.Empty;
	}

	[Test, Category("Hotstring"), NonParallelizable]
	public void AutoCorrect()
	{
		string val;
		HotstringDefinition hs1, hs2;
		var filename = Path.Combine(RepositoryRoot, "Keysharp.Tests", "HotstringTests.txt");
		var hotstrings = File.ReadLines(filename);
		var delimiters = new char[] { ',' };
		hsm.ClearHotstrings();
		hsm.RestoreDefaults();
		_ = Keyboard.Hotstring("Reset");

		// As in AutoHotkey, the first hotstring defined fires, so one added before this one may win if it also ends the text.
		static void AssertFires(HotstringDefinition added, HotstringDefinition fired, string typed)
		{
			Assert.That(fired, Is.Not.Null);
			var text = fired.EndCharRequired ? typed[..^1] : typed;
			Assert.IsTrue(ReferenceEquals(fired, added) || text.EndsWith(fired.str, StringComparison.OrdinalIgnoreCase), $"{fired.Name} fired for {added.Name}");
		}

		foreach (var hotstring in hotstrings)
		{
			var splits = hotstring.Split(delimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			var split0 = splits[0][(splits[0].IndexOf('(') + 1)..].Trim('"');
			var split3 = splits[3].Trim('"');
			hs1 = (HotstringDefinition)Keysharp.Runtime.Keyboard.HotstringManager.AddHotstring(split0, null, splits[2].Trim('"'), split3, splits[4].Trim('"'), false);
			//System.Diagnostics.Debug.WriteLine(split0);

			val = !split0.Contains('*') ? split3 + " " : split3;
			hs2 = MatchHotstring(val);//Test as is.
			AssertFires(hs1, hs2, val);
			var prefixed = Guid.NewGuid() + " " + val;
			hs2 = MatchHotstring(prefixed);//Test with text before it.
			AssertFires(hs1, hs2, prefixed);
			//Need to ensure the other tests with ? and * work.
			var opts = split0[1..split0.IndexOf(':', 1)];
			var newOptsName = ":*B0OSZRK123P10:" + split3;//Change options except for ? and C.

			//Still need to do the rest of the autocorrect file here.//TODO
			_ = opts.Contains('?') ? Keyboard.Hotstring("?") : Keyboard.Hotstring("?0");
			_ = opts.Contains('C') ? Keyboard.Hotstring("C") : Keyboard.Hotstring("C0");

			var found = Keyboard.Hotstring(newOptsName) as HotstringDefinition;
			Assert.That(found, Is.Not.Null);
			Assert.That(found.EndCharRequired, Is.False);
			Assert.That(found.DoBackspace, Is.False);
			Assert.That(found.OmitEndChar, Is.True);
			Assert.That(found.SuspendExempt, Is.True);
			Assert.That(found.DoReset, Is.True);
			Assert.That(found.SendRaw, Is.EqualTo(SendRawModes.Raw));
			Assert.That(found.KeyDelay, Is.EqualTo(123L));
			Assert.That(found.Priority, Is.EqualTo(10L));
			_ = Keyboard.Hotstring("?0");
			_ = Keyboard.Hotstring("C0");
		}
	}

	[Test, Category("Hotstring"), NonParallelizable]
	public void ChangeDefaultOptions()
	{
		hsm.RestoreDefaults();
		//End char required.
		var newVal = false;
		var origVal = A_DefaultHotstringEndCharRequired;
		Assert.That(!newVal, Is.EqualTo(origVal));
		var oldVal = Keyboard.Hotstring("*");
		Assert.That(A_DefaultHotstringEndCharRequired, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringEndCharRequired));
		Assert.That(oldVal, Is.Empty);
		//Case sensitivity.
		newVal = true;
		origVal = A_DefaultHotstringCaseSensitive;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("C");
		Assert.That(A_DefaultHotstringCaseSensitive, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringCaseSensitive));
		Assert.That(oldVal, Is.Empty);
		//Case sensitivity restore to default.
		newVal = false;
		origVal = A_DefaultHotstringCaseSensitive;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("C0");
		Assert.That(A_DefaultHotstringCaseSensitive, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringCaseSensitive));
		Assert.That(oldVal, Is.Empty);
		//Inside word.
		newVal = true;
		origVal = A_DefaultHotstringDetectWhenInsideWord;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("?");
		Assert.That(A_DefaultHotstringDetectWhenInsideWord, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringDetectWhenInsideWord));
		Assert.That(oldVal, Is.Empty);
		//Automatic backspacing off.
		newVal = false;
		origVal = A_DefaultHotstringDoBackspace;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("B0");
		Assert.That(A_DefaultHotstringDoBackspace, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringDoBackspace));
		Assert.That(oldVal, Is.Empty);
		//Automatic backspacing back on.
		newVal = true;
		origVal = A_DefaultHotstringDoBackspace;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("B");
		Assert.That(A_DefaultHotstringDoBackspace, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringDoBackspace));
		Assert.That(oldVal, Is.Empty);
		//Do not conform to typed case.
		newVal = false;
		origVal = A_DefaultHotstringConformToCase;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("C1");
		Assert.That(A_DefaultHotstringConformToCase, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringConformToCase));
		Assert.That(oldVal, Is.Empty);
		//Omit ending character.
		newVal = true;
		origVal = A_DefaultHotstringOmitEndChar;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("O");
		Assert.That(A_DefaultHotstringOmitEndChar, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringOmitEndChar));
		Assert.That(oldVal, Is.Empty);
		//Restore ending character.
		newVal = false;
		origVal = A_DefaultHotstringOmitEndChar;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("O0");
		Assert.That(A_DefaultHotstringOmitEndChar, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringOmitEndChar));
		Assert.That(oldVal, Is.Empty);
		//Exempt from suspend.
		newVal = true;
		origVal = s.DeclarationDefaults.SuspendExempt;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("S");
		Assert.That(s.DeclarationDefaults.SuspendExempt, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(s.DeclarationDefaults.SuspendExempt));
		Assert.That(oldVal, Is.Empty);
		//Remove suspend exempt.
		newVal = false;
		origVal = s.DeclarationDefaults.SuspendExempt;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("S0");
		Assert.That(s.DeclarationDefaults.SuspendExempt, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(s.DeclarationDefaults.SuspendExempt));
		Assert.That(oldVal, Is.Empty);
		//Reset on trigger.
		newVal = true;
		origVal = A_DefaultHotstringDoReset;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("Z");
		Assert.That(A_DefaultHotstringDoReset, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringDoReset));
		Assert.That(oldVal, Is.Empty);
		//Restore reset on trigger.
		newVal = false;
		origVal = A_DefaultHotstringDoReset;
		Assert.That(!newVal, Is.EqualTo(origVal));
		oldVal = Keyboard.Hotstring("Z0");
		Assert.That(A_DefaultHotstringDoReset, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringDoReset));
		Assert.That(oldVal, Is.Empty);
		//Send replacement text raw.
		var newMode = SendRawModes.Raw.ToString();
		var origMode = A_DefaultHotstringSendRaw;
		Assert.That(SendRawModes.NotRaw.ToString(), Is.EqualTo(origMode));
		oldVal = Keyboard.Hotstring("R");
		Assert.That(A_DefaultHotstringSendRaw, Is.Not.EqualTo(origMode));
		Assert.That(newMode, Is.EqualTo(A_DefaultHotstringSendRaw));
		Assert.That(oldVal, Is.Empty);
		//Restore replacement text mode.
		newMode = SendRawModes.NotRaw.ToString();
		origMode = A_DefaultHotstringSendRaw;
		Assert.That(SendRawModes.Raw.ToString(), Is.EqualTo(origMode));
		oldVal = Keyboard.Hotstring("R0");
		Assert.That(A_DefaultHotstringSendRaw, Is.Not.EqualTo(origMode));
		Assert.That(newMode, Is.EqualTo(A_DefaultHotstringSendRaw));
		Assert.That(oldVal, Is.Empty);
		//Send replacement text mode.
		newMode = SendRawModes.RawText.ToString();
		origMode = A_DefaultHotstringSendRaw;
		Assert.That(SendRawModes.NotRaw.ToString(), Is.EqualTo(origMode));
		oldVal = Keyboard.Hotstring("T");
		Assert.That(A_DefaultHotstringSendRaw, Is.Not.EqualTo(origMode));
		Assert.That(newMode, Is.EqualTo(A_DefaultHotstringSendRaw));
		Assert.That(oldVal, Is.Empty);
		//Restore replacement text mode.
		newMode = SendRawModes.NotRaw.ToString();
		origMode = A_DefaultHotstringSendRaw;
		Assert.That(SendRawModes.RawText.ToString(), Is.EqualTo(origMode));
		oldVal = Keyboard.Hotstring("T0");
		Assert.That(A_DefaultHotstringSendRaw, Is.Not.EqualTo(origMode));
		Assert.That(newMode, Is.EqualTo(A_DefaultHotstringSendRaw));
		Assert.That(oldVal, Is.Empty);
		//Key delay.
		var newInt = 42;
		var origInt = A_DefaultHotstringKeyDelay;
		Assert.That(origInt, Is.Zero);
		oldVal = Keyboard.Hotstring($"K{newInt}");
		Assert.That(A_DefaultHotstringKeyDelay, Is.Not.EqualTo(origInt));
		Assert.That(newInt, Is.EqualTo(A_DefaultHotstringKeyDelay));
		Assert.That(oldVal, Is.Empty);
		//Priority.
		newInt = 42;
		origInt = A_DefaultHotstringPriority;
		Assert.That(origInt, Is.Zero);
		oldVal = Keyboard.Hotstring($"P{newInt}");
		Assert.That(A_DefaultHotstringPriority, Is.Not.EqualTo(origInt));
		Assert.That(newInt, Is.EqualTo(A_DefaultHotstringPriority));
		Assert.That(oldVal, Is.Empty);
		//Send mode Event.
		var newSendMode = SendModes.Event.ToString();
		var origSendMode = A_DefaultHotstringSendMode;
		Assert.That(SendModes.Input.ToString(), Is.EqualTo(origSendMode));
		oldVal = Keyboard.Hotstring("SE");
		Assert.That(A_DefaultHotstringSendMode, Is.Not.EqualTo(origSendMode));
		Assert.That(newSendMode, Is.EqualTo(A_DefaultHotstringSendMode));
		Assert.That(oldVal, Is.Empty);
		//Send mode Play.
		newSendMode = SendModes.Play.ToString();
		origSendMode = A_DefaultHotstringSendMode;
		Assert.That(SendModes.Event.ToString(), Is.EqualTo(origSendMode));
		oldVal = Keyboard.Hotstring("SP");
		Assert.That(A_DefaultHotstringSendMode, Is.Not.EqualTo(origSendMode));
		Assert.That(newSendMode, Is.EqualTo(A_DefaultHotstringSendMode));
		Assert.That(oldVal, Is.Empty);
		//Send mode Input.
		newSendMode = SendModes.InputThenPlay.ToString();
		origSendMode = A_DefaultHotstringSendMode;
		Assert.That(SendModes.Play.ToString(), Is.EqualTo(origSendMode));
		oldVal = Keyboard.Hotstring("SI");
		Assert.That(A_DefaultHotstringSendMode, Is.Not.EqualTo(origSendMode));
		Assert.That(newSendMode, Is.EqualTo(A_DefaultHotstringSendMode));//InputThenPlay gets used when Input is specified. See HotstringDefinition.ParseOptions().
		Assert.That(oldVal, Is.Empty);
		//Try changing multiple options at once.
		//First reset everything back to the default state.
		_ = Keyboard.Hotstring("*0");
		origVal = A_DefaultHotstringEndCharRequired;
		Assert.That(origVal, Is.True);
		_ = Keyboard.Hotstring("C0");
		origVal = A_DefaultHotstringCaseSensitive;
		Assert.That(origVal, Is.False);
		_ = Keyboard.Hotstring("?0");
		origVal = A_DefaultHotstringDetectWhenInsideWord;
		Assert.That(origVal, Is.False);
		_ = Keyboard.Hotstring("B");
		origVal = A_DefaultHotstringDoBackspace;
		Assert.That(origVal, Is.True);
		_ = Keyboard.Hotstring("O0");
		origVal = A_DefaultHotstringOmitEndChar;
		Assert.That(origVal, Is.False);
		_ = Keyboard.Hotstring("S0");
		origVal = s.DeclarationDefaults.SuspendExempt;
		Assert.That(origVal, Is.False);
		_ = Keyboard.Hotstring("Z0");
		origVal = A_DefaultHotstringDoReset;
		Assert.That(origVal, Is.False);
		_ = Keyboard.Hotstring("R0");
		Assert.That(SendRawModes.NotRaw.ToString(), Is.EqualTo(A_DefaultHotstringSendRaw));
		_ = Keyboard.Hotstring("T0");
		Assert.That(SendRawModes.NotRaw.ToString(), Is.EqualTo(A_DefaultHotstringSendRaw));
		_ = Keyboard.Hotstring("K-1");
		Assert.That(A_DefaultHotstringKeyDelay, Is.EqualTo(-1L));
		_ = Keyboard.Hotstring("P-1");
		Assert.That(A_DefaultHotstringPriority, Is.EqualTo(-1L));
		_ = Keyboard.Hotstring("SI");
		Assert.That(SendModes.InputThenPlay.ToString(), Is.EqualTo(A_DefaultHotstringSendMode));
		//Now test a multi-option string.
		_ = Keyboard.Hotstring("*?CB0OSZRK123P10");
		Assert.That(A_DefaultHotstringEndCharRequired, Is.False);
		Assert.That(A_DefaultHotstringDetectWhenInsideWord, Is.True);
		Assert.That(A_DefaultHotstringCaseSensitive, Is.True);
		Assert.That(A_DefaultHotstringDoBackspace, Is.False);
		Assert.That(A_DefaultHotstringOmitEndChar, Is.True);
		Assert.That(s.DeclarationDefaults.SuspendExempt, Is.True);
		Assert.That(A_DefaultHotstringDoReset, Is.True);
		Assert.That(SendRawModes.Raw.ToString(), Is.EqualTo(A_DefaultHotstringSendRaw));
		Assert.That(A_DefaultHotstringKeyDelay, Is.EqualTo(123L));
		Assert.That(A_DefaultHotstringPriority, Is.EqualTo(10L));
	}

	[Test, Category("Hotstring"), NonParallelizable]
	public void ChangeEndChars()
	{
		hsm.RestoreDefaults();
		var newVal = "newendchars";
		var origVal = A_DefaultHotstringEndChars;
		Assert.That(origVal, Is.EqualTo("-()[]{}:;'\"/\\,.?!\r\n \t"));
		var oldVal = Keyboard.Hotstring("EndChars", newVal);
		Assert.That(A_DefaultHotstringEndChars, Is.Not.EqualTo(origVal));
		Assert.That(newVal, Is.EqualTo(A_DefaultHotstringEndChars));
		Assert.That(oldVal, Is.EqualTo(origVal));
	}

	// Real hotstring firing needs existing input permissions and a working global keyboard/mouse hook.
	[Test, Category("Hotstring"), Category("RequiresHook"), NonParallelizable]
	public void CreateHotstring()
	{
		var permission = s.Permissions.RequestCapabilities(inputMonitoring: true, inputControl: true, prompt: false);
		if (!permission.IsGranted)
			Assert.Ignore("Hotstring hook integration requires input monitoring and control: " + permission.Message);

		//Can't seem to simulate uppercase here, so we can't test case sensitive hotstrings.
		btwtyped = false;
		btwTypedEvent.Reset();
		hsm.ClearHotstrings();
		hsm.RestoreDefaults();
		_ = Keyboard.Hotstring("Reset");
		_ = Keysharp.Runtime.Keyboard.HotstringManager.AddHotstring("::btw", Functions.Func(Label_9F201721, null), ":btw", "btw", "", false);
		_ = HotkeyDefinition.ManifestAllHotkeysHotstringsHooks(Script.TheScript);
		Assert.That(A_KeybdHookInstalled & 1L, Is.EqualTo(1L), "The script's keyboard hook must be installed.");
		Assert.That(A_MouseHookInstalled & 1L, Is.EqualTo(1L), "Hotstring mouse reset requires the script's mouse hook.");
		SimulateKeyPress((uint)Keysharp.Builtins.Keyboard.GetKeyVK("b"));
		SimulateKeyPress((uint)Keysharp.Builtins.Keyboard.GetKeyVK("t"));
		SimulateKeyPress((uint)Keysharp.Builtins.Keyboard.GetKeyVK("w"));
		SimulateKeyPress((uint)Keysharp.Builtins.Keyboard.GetKeyVK("Enter"));
		Assert.IsTrue(WaitForCallback(btwTypedEvent), "Timed out waiting for hotstring callback.");
		Assert.That(btwtyped, Is.True);
	}

	[Test, Category("Hotstring"), NonParallelizable]
	public void GetKey()
	{
		var sc = Keysharp.Builtins.Keyboard.GetKeySC("Esc");
		var vk = Keysharp.Builtins.Keyboard.GetKeyVK("Esc");
		Assert.IsTrue(sc > 0);
		Assert.That(vk, Is.EqualTo(27L));
		var fromSc = $"sc{sc:x}";
		Assert.That(Keysharp.Builtins.Keyboard.GetKeyVK(fromSc), Is.EqualTo(vk));
	}

#if LINUX || OSX
	[Test, Category("Hotstring"), Category("Internal")]
	public void UnixNumpadScanCodes()
	{
		var expected = new (string Name, long Vk, long Sc)[]
		{
#if LINUX
			("NumpadIns", 0x2D, 82),
			("NumpadEnd", 0x23, 79),
			("NumpadDown", 0x28, 80),
			("NumpadPgDn", 0x22, 81),
			("NumpadLeft", 0x25, 75),
			("NumpadClear", 0x0C, 76),
			("NumpadRight", 0x27, 77),
			("NumpadHome", 0x24, 71),
			("NumpadUp", 0x26, 72),
			("NumpadPgUp", 0x21, 73),
			("NumpadDel", 0x2E, 83),
#else
			("NumpadIns", 0x2D, 0x52),
			("NumpadEnd", 0x23, 0x53),
			("NumpadDown", 0x28, 0x54),
			("NumpadPgDn", 0x22, 0x55),
			("NumpadLeft", 0x25, 0x56),
			("NumpadClear", 0x0C, 0x47),
			("NumpadRight", 0x27, 0x58),
			("NumpadHome", 0x24, 0x59),
			("NumpadUp", 0x26, 0x5B),
			("NumpadPgUp", 0x21, 0x5C),
			("NumpadDel", 0x2E, 0x41),
#endif
		};

		foreach (var (name, vk, sc) in expected)
		{
			Assert.AreEqual(vk, Keyboard.GetKeyVK(name), name);
			Assert.AreEqual(sc, Keyboard.GetKeySC(name), name);
		}

#if LINUX
		Assert.AreEqual(72u, Keysharp.Internals.Input.Keyboard.KeyCodes.MapVkToSc(0x26));
		Assert.AreEqual(103u, Keysharp.Internals.Input.Keyboard.KeyCodes.MapVkToSc(0x26, true));
		Assert.AreEqual(103L, Keyboard.GetKeySC("Up"));
#else
		Assert.AreEqual(0x5Bu, Keysharp.Internals.Input.Keyboard.KeyCodes.MapVkToSc(0x26));
		Assert.AreEqual(0x7Eu, Keysharp.Internals.Input.Keyboard.KeyCodes.MapVkToSc(0x26, true));
		Assert.AreEqual(0x7EL, Keyboard.GetKeySC("Up"));
#endif
	}
#endif

#if LINUX
	[Test, Category("Hotstring"), Category("Internal")]
	public void LinuxEvdevMappings()
	{
		static uint VkToEvdev(uint vk) => Keysharp.Internals.Input.Keyboard.KeyCodes.VkToEvdev(vk);
		static uint EvdevToVk(uint evdev) => Keysharp.Internals.Input.Keyboard.KeyCodes.EvdevToVk(evdev);

		Assert.AreEqual(86u, VkToEvdev(0xE2)); // VK_OEM_102 -> KEY_102ND
		Assert.AreEqual(0xE2u, EvdevToVk(86));
		Assert.AreEqual(0xE2u, EvdevToVk(89)); // KEY_RO
		Assert.AreEqual(93u, VkToEvdev(0x15)); // VK_KANA
		foreach (var evdev in new uint[] { 90, 91, 93, 122 })
			Assert.AreEqual(0x15u, EvdevToVk(evdev));
		Assert.AreEqual(123u, VkToEvdev(0x19)); // VK_HANJA
		Assert.AreEqual(0x19u, EvdevToVk(123));
		Assert.AreEqual(0x5Du, EvdevToVk(139)); // KEY_MENU -> VK_APPS
		Assert.AreEqual(0x6Cu, EvdevToVk(95)); // KEY_KPJPCOMMA -> VK_SEPARATOR
		Assert.AreEqual(0xBBu, EvdevToVk(117)); // KEY_KPEQUAL -> VK_OEM_PLUS
		Assert.AreEqual(0xDCu, EvdevToVk(124)); // KEY_YEN -> VK_OEM_5
		Assert.AreEqual(0xACu, EvdevToVk(150)); // KEY_WWW -> VK_BROWSER_HOME
		Assert.AreEqual(156u, VkToEvdev(0xAB)); // VK_BROWSER_FAVORITES -> KEY_BOOKMARKS
		Assert.AreEqual(0xABu, EvdevToVk(364)); // KEY_FAVORITES
		Assert.AreEqual(155u, VkToEvdev(0xB4)); // VK_LAUNCH_MAIL -> KEY_MAIL
		Assert.AreEqual(0xB4u, EvdevToVk(215)); // KEY_EMAIL
		Assert.AreEqual(0xB3u, EvdevToVk(207)); // KEY_PLAY -> VK_MEDIA_PLAY_PAUSE
		Assert.AreEqual(223u, VkToEvdev(0x03)); // VK_CANCEL -> KEY_CANCEL
		Assert.AreEqual(0x26u, Keysharp.Internals.Input.Keyboard.KeyCodes.ApplyNumpadState(
			EvdevToVk(72), numLockOn: false, shiftDown: false)); // KEY_KP8 -> VK_UP
		Assert.AreEqual(0x68u, Keysharp.Internals.Input.Keyboard.KeyCodes.ApplyNumpadState(
			EvdevToVk(72), numLockOn: true, shiftDown: false)); // KEY_KP8 -> VK_NUMPAD8
		Assert.AreEqual(0x68u, Keysharp.Internals.Input.Keyboard.KeyCodes.ApplyNumpadState(
			EvdevToVk(72), numLockOn: false, shiftDown: true));
		Assert.AreEqual(0x26u, Keysharp.Internals.Input.Keyboard.KeyCodes.ApplyNumpadState(
			EvdevToVk(72), numLockOn: true, shiftDown: true));
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void LinuxScanCodes()
	{
		static uint[] CodesFor(uint vk) => Keysharp.Internals.Input.Keyboard.KeyCodes.ScanCodesForVk(vk).ToArray();
		static uint TwinOf(uint vk, bool numLockOn, bool shiftDown)
			=> Keysharp.Internals.Input.Keyboard.KeyCodes.NumpadTwinVk(vk, numLockOn, shiftDown);

        // The whole point of the reverse map: a key-state query must see every code that reports as the VK,
        // not just the one MapVkToSc names.
        Assert.That(CodesFor(0x5D), Is.EqualTo(new uint[] { 127, 139 }).AsCollection); // VK_APPS: KEY_COMPOSE, KEY_MENU
        Assert.That(CodesFor(0xB4), Is.EqualTo(new uint[] { 155, 215 }).AsCollection); // VK_LAUNCH_MAIL: KEY_MAIL, KEY_EMAIL
        Assert.That(CodesFor(0xAB), Is.EqualTo(new uint[] { 156, 364 }).AsCollection); // VK_BROWSER_FAVORITES
        Assert.That(CodesFor(0xB3), Is.EqualTo(new uint[] { 164, 200, 201, 207 }).AsCollection); // VK_MEDIA_PLAY_PAUSE
        Assert.That(CodesFor(0x0D), Is.EqualTo(new uint[] { 28, 96 }).AsCollection); // VK_RETURN: KEY_ENTER, KEY_KPENTER
        Assert.That(CodesFor(0x26), Is.EqualTo(new uint[] { 103 }).AsCollection); // VK_UP
        Assert.That(CodesFor(0x68), Is.EqualTo(new uint[] { 72 }).AsCollection); // VK_NUMPAD8
        Assert.That(CodesFor(0), Is.Empty); // no such key

		// NumLock and Shift cancelling out is what folds KEY_KP8 into VK_UP, so that is exactly when a query
		// about VK_UP must also consider Numpad8's code (and never the other way round).
		Assert.AreEqual(0x68u, TwinOf(0x26, numLockOn: false, shiftDown: false));
		Assert.AreEqual(0x68u, TwinOf(0x26, numLockOn: true, shiftDown: true));
		Assert.AreEqual(0u, TwinOf(0x26, numLockOn: true, shiftDown: false));
		Assert.AreEqual(0u, TwinOf(0x68, numLockOn: false, shiftDown: false));
		Assert.AreEqual(0x65u, TwinOf(0x0C, numLockOn: false, shiftDown: false)); // VK_CLEAR -> VK_NUMPAD5
		Assert.AreEqual(0u, TwinOf((uint)'A', numLockOn: false, shiftDown: false));
	}
#endif

#if OSX
	[Test, Category("Hotstring"), Category("Internal")]
	public void MacKeyCodeMappings()
	{
		Assert.AreEqual(0x2Fu, Keysharp.Internals.Input.Keyboard.KeyCodes.MapScToVk(0x72)); // kVK_Help
		Assert.AreEqual(0x5Du, Keysharp.Internals.Input.Keyboard.KeyCodes.MapScToVk(0x6E)); // kVK_ContextualMenu
		Assert.AreEqual(0xE2u, Keysharp.Internals.Input.Keyboard.KeyCodes.MapScToVk(0x5E)); // kVK_JIS_Underscore
		Assert.AreEqual(0x6Cu, Keysharp.Internals.Input.Keyboard.KeyCodes.MapScToVk(0x5F)); // kVK_JIS_KeypadComma
		Assert.AreEqual(0x15u, Keysharp.Internals.Input.Keyboard.KeyCodes.MapScToVk(0x68)); // kVK_JIS_Kana
	}
#endif

	[Test, Category("Hotstring"), NonParallelizable]
	public void HotstringDirectives()
	{
		Assert.IsTrue(TestScript("hotstring-directives", false));
		Assert.That(hsm.Hotstrings.Length, Is.EqualTo(2));
		Assert.IsTrue(hsm.Hotstrings[0].SuspendExempt);
		Assert.That(hsm.Hotstrings[1].SuspendExempt, Is.False);
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void HotstringInputLevel()
	{
		Assert.IsTrue(TestScript("hotstring-input-level", false));
		var definitions = hsm.Hotstrings.ToArray().ToDictionary(definition => definition.str);
		(string Trigger, long Level)[] levels =
		[
			("initial", 3), ("fallback", 4), ("directiveDefault", 15),
			("explicitPlay", 2), ("shadowedFallback", 15), ("directiveEvent", 17),
			("explicitZero", 0), ("explicitMaximum", 100), ("modeOnly", 17),
			("zeroDefault", 0), ("finalDirective", 8), ("dynamicDirective", 8),
			("dynamicDefault", 23), ("dynamicAfterFailure", 23), ("dynamicModeOnly", 23),
			("dynamicInvalid", 41), ("dynamicPreserved", 41), ("dynamicReset", 0), ("dynamicMaximum", 100),
			("dynamicZero", 0), ("mixInputAfter", 1), ("mixInputBefore", 2),
			("mixPlayAfter", 3), ("mixPlayBefore", 4), ("mixEventAfter", 5),
			("mixEventBefore", 6), ("mixSuspendAfter", 7), ("mixSuspendBefore", 8),
			("mixRawAfter", 9), ("mixRawBefore", 10), ("mixSigned", 1),
			("mixLastLevel", 12)
		];

		foreach (var (trigger, level) in levels)
			Assert.That(definitions[trigger].inputLevel, Is.EqualTo(level), trigger);

		Assert.That(definitions.Count, Is.EqualTo(levels.Length));
		Assert.That(definitions["directiveDefault"].SendMode, Is.EqualTo(SendModes.InputThenPlay));
		Assert.That(definitions["directiveDefault"].SendRaw, Is.EqualTo(SendRawModes.Raw));
		Assert.That(definitions["explicitPlay"].SendMode, Is.EqualTo(SendModes.Play));
		Assert.That(definitions["directiveEvent"].SendMode, Is.EqualTo(SendModes.Event));
		Assert.IsTrue(definitions["explicitZero"].SuspendExempt);
		Assert.That(definitions["explicitZero"].SendRaw, Is.EqualTo(SendRawModes.Raw));
		Assert.That(definitions["dynamicAfterFailure"].SuspendExempt, Is.False);
		Assert.That(definitions["dynamicInvalid"].Replacement, Is.EqualTo("original"));
		Assert.IsTrue(definitions["dynamicInvalid"].EndCharRequired);
		Assert.That(definitions["dynamicInvalid"].SuspendExempt, Is.False);
		Assert.That(definitions["dynamicPreserved"].Replacement, Is.EqualTo("updated"));
		Assert.That(definitions["mixInputAfter"].SendMode, Is.EqualTo(SendModes.InputThenPlay));
		Assert.That(definitions["mixInputBefore"].SendMode, Is.EqualTo(SendModes.InputThenPlay));
		Assert.That(definitions["mixPlayAfter"].SendMode, Is.EqualTo(SendModes.Play));
		Assert.That(definitions["mixPlayBefore"].SendMode, Is.EqualTo(SendModes.Play));
		Assert.That(definitions["mixEventAfter"].SendMode, Is.EqualTo(SendModes.Event));
		Assert.That(definitions["mixEventBefore"].SendMode, Is.EqualTo(SendModes.Event));
		Assert.IsTrue(definitions["mixSuspendAfter"].SuspendExempt);
		Assert.IsTrue(definitions["mixSuspendBefore"].SuspendExempt);
		Assert.That(definitions["mixRawAfter"].SendRaw, Is.EqualTo(SendRawModes.Raw));
		Assert.That(definitions["mixRawBefore"].SendRaw, Is.EqualTo(SendRawModes.Raw));
	}

	[Test, Category("Hotstring"), NonParallelizable]
	public void HotstringParsing()
	{
		var trigger = "^;";
		var hk = EscapeHotkeyTrigger(trigger);
		Assert.That(hk, Is.EqualTo("^;"));
		//
		trigger = "`;";
		hk = EscapeHotkeyTrigger(trigger);
		Assert.That(hk, Is.EqualTo(";"));
		//
		trigger = ":";
		hk = EscapeHotkeyTrigger(trigger);
		Assert.That(hk, Is.EqualTo(":"));
		//
		trigger = "`";
		hk = EscapeHotkeyTrigger(trigger);
		Assert.That(hk, Is.EqualTo("`"));
		//
		trigger = "``";
		hk = EscapeHotkeyTrigger(trigger);
		Assert.That(hk, Is.EqualTo("`"));
		//
		trigger = "+`";
		hk = EscapeHotkeyTrigger(trigger);
		Assert.That(hk, Is.EqualTo("+`"));
		//
		Assert.IsTrue(TestScript("hotkey-hotstring-parsing", false));

		static string EscapeHotkeyTrigger(ReadOnlySpan<char> s)
		{
			var escaped = false;
			var sb = new StringBuilder(s.Length);
			var ch = (char)0;

			for (var i = 0; i < s.Length; ++i)
			{
				ch = s[i];
				escaped = i == 0 && ch == '`';

				if (!escaped)
					_ = sb.Append(ch);
			}

			if (escaped)
				_ = sb.Append(ch);

			return sb.ToString();
		}
	}

	private static (string Source, string Target, uint FirmwareModifiersLR) LowerRemapCall(string line)
	{
		var (prog, diags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(line);
		Assert.IsEmpty(diags, "unexpected parse diagnostics: " + string.Join("; ", diags));
		var call = new Keysharp.Compilation.Syntax.Lowerer().Build(prog, "Test").Tree().DescendantNodes()
			.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
			.Single(i => i.Expression.ToString() == "global::Keysharp.Runtime.Keyboard.HotkeyDefinition.AddRemap");
		object Argument(int index) => ((Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax)call.ArgumentList.Arguments[index].Expression).Token.Value;
		return ((string)Argument(0), (string)Argument(1), (uint)Argument(2));
	}

	private static RemapDefinition ResolveRemap(string source, string target, uint firmwareSourceModifiersLR = 0) =>
		RemapDefinition.Resolve(Script.TheScript, source, target, firmwareSourceModifiersLR);

	[Test, Category("Hotstring"), Category("Internal")]
	public void RemapTargetParsing()
	{
		foreach (var (source, target, whitespace) in new[]
		{
			(" \tq:: \tWheelDown", "WheelDown", true), ("x::\t^Pause", "^Pause", true),
			("x::vk13", "vk13", false), ("x:: AltTab", "AltTab", true), ("x::`;", "`;", false)
		})
		{
			var lexer = new Lexer(source);
			var token = lexer.Tokenize().Single(t => t.Kind == ScriptTokenKind.RemapTargetKey);
			Assert.IsEmpty(lexer.Diagnostics);
			var offset = source.IndexOf(target, StringComparison.Ordinal);
			Assert.That((token.Text, token.Offset, token.Column, token.Length, token.LeadingWhitespace),
				Is.EqualTo((target, offset, offset + 1, target.Length, whitespace)));
		}

		foreach (var (source, triggers) in new[]
		{
			("x::Pause", "x"), ("x:: \tpAuSe", "x"), ("^!p::\nx::Pause", "^!p,x")
		})
		{
			var (program, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source);
			Assert.IsEmpty(diagnostics);
			var hotkey = program.Body.OfType<Keysharp.Parsing.Syntax.HotkeyDef>().Single();
			Assert.That(string.Join(",", hotkey.Triggers), Is.EqualTo(triggers));
			var generated = new Keysharp.Compilation.Syntax.Lowerer().Build(program, "Test").Tree();
			Assert.That(generated.ToFullString(), Does.Contain("Keysharp.Builtins.Flow.Pause"));
		}

		Assert.That(LowerRemapCall("x::\t^Pause"), Is.EqualTo(("x", "^Pause", 0u)));

		foreach (var source in new[] { "x::AltTab", "x:: AltTab" })
		{
			var (program, diagnostics) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(source);
			Assert.IsEmpty(diagnostics);
			var generated = new Keysharp.Compilation.Syntax.Lowerer().Build(program, "Test").Tree().ToFullString();
			Assert.That(generated, Does.Contain("HotkeyDefinition.AddHotkey").And.Not.Contain("HotkeyDefinition.AddRemap"));
		}

		foreach (var target in new[] { "x::`t", "x::^`t" })
		{
			var (bytes, error, _) = new CompilerHelper().CompileCodeToByteArray("#ErrorStdOut\n#Warn All, StdOut\n" + target, "remap_whitespace");
			Assert.That(bytes, Is.Not.Null, error);
		}
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void HotkeyTrailingText()
	{
		var callback = new KeysharpFunc((Func<object, object>)(_ => 0L));
		// AddHotkey stores the definition without installing native hooks.
		var existing = HotkeyDefinition.AddHotkey(s, callback, 0, "F13 Up");

		foreach (var name in new[] { "F13 Up", "F13 Up ", "F13 Up\t " })
		{
			foreach (var syntaxOnly in new[] { false, true })
				Assert.That(HotkeyDefinition.TextInterpret(name, null, syntaxOnly), Is.EqualTo(ResultType.Ok));
			var noSuppress = 0u;
			var mandatory = false;
			Assert.That(HotkeyDefinition.FindEquivalentHotkey(s, name, ref noSuppress, ref mandatory), Is.SameAs(existing));
		}

		foreach (var name in new[] { "F14 \t", "F15 Up\t ", "F16 & F17 \t", "F18 & F19 Up \t" })
		{
			var hotkey = HotkeyDefinition.AddHotkey(s, callback, 0, name);
			var noSuppress = 0u;
			var mandatory = false;
			Assert.That(HotkeyDefinition.FindEquivalentHotkey(s, name.TrimEnd(), ref noSuppress, ref mandatory), Is.SameAs(hotkey));
		}

		var definitions = s.HotkeyData.shk;
		var original = existing.firstVariant.FindBinding(s.EventScheduler).Callback;

		foreach (var name in new[] { "F13 Upx ", "F13 Up extra\t", "CapsLock extra " })
		{
			foreach (var syntaxOnly in new[] { false, true })
				Assert.That(HotkeyDefinition.TextInterpret(name, null, syntaxOnly), Is.EqualTo(ResultType.ConditionFalse));
			var noSuppress = 0u;
			var mandatory = false;
			Assert.IsNull(HotkeyDefinition.FindEquivalentHotkey(s, name, ref noSuppress, ref mandatory));
			var error = Assert.Throws<KeysharpException>(() =>
				HotkeyDefinition.AddHotkey(s, callback, 0, name)).UserError;
			Assert.IsInstanceOf<ValueError>(error);
			Assert.That(error.Message, Is.EqualTo("Invalid hotkey."));
			Assert.That(s.HotkeyData.shk, Is.SameAs(definitions));
			Assert.That(existing.firstVariant.FindBinding(s.EventScheduler).Callback, Is.SameAs(original));
		}
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void CopilotHotkeyAlias()
	{
		var script = """
			Copilot::MsgBox "direct"
			Copilot Up::MsgBox "up"
			Copilot & x::MsgBox "prefix"
			a & Copilot::MsgBox "suffix"
			MyCopilot::MsgBox "boundary"
			""";
		var (prog, diags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics(script);
		Assert.IsEmpty(diags, "unexpected parse diagnostics: " + string.Join("; ", diags));
		var generated = new Keysharp.Compilation.Syntax.Lowerer().Build(prog, "Test").Tree().ToFullString();
		Assert.IsTrue(generated.Contains("\"<#<+F23\""), generated);
		Assert.IsTrue(generated.Contains("\"<#<+F23 Up\""), generated);
		Assert.IsTrue(generated.Contains("\"<#<+F23 & x\""), generated);
		Assert.IsTrue(generated.Contains("\"a & <#<+F23\""), generated);
		Assert.IsTrue(generated.Contains("\"MyCopilot\""), generated);
		Assert.That(generated.Contains("\"Copilot\""), Is.False, generated);
		Assert.That(Keyboard.GetKeyVK("Copilot"), Is.Zero);
		Assert.That(Keyboard.GetKeySC("Copilot"), Is.Zero);
		Assert.That(Keyboard.GetKeyVK("Office"), Is.Zero);
		Assert.That(Keyboard.GetKeySC("Office"), Is.Zero);

		// Office deliberately has no corresponding declaration/remap alias. Since it is not a real key name,
		// an identifier in the target position remains a one-line hotkey body rather than becoming a remap.
		(prog, diags) = Keysharp.Parsing.Syntax.Parser.ParseWithDiagnostics("a::Office");
		Assert.IsEmpty(diags, "unexpected parse diagnostics: " + string.Join("; ", diags));
		generated = new Keysharp.Compilation.Syntax.Lowerer().Build(prog, "Test").Tree().ToFullString();
		Assert.That(generated.Contains("AddRemap"), Is.False, generated);
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void CopilotRemapAlias()
	{
		// The alias is expanded when the script is compiled, and only the alias tells the running script that the firmware
		// releases the chord's modifiers itself. Resolving the keys is left to the running script.
		Assert.That(LowerRemapCall("Copilot::RCtrl"), Is.EqualTo(("<#<+F23", "RCtrl", MOD_LWIN | MOD_LSHIFT)));
		Assert.That(LowerRemapCall("<#<+F23::RCtrl"), Is.EqualTo(("<#<+F23", "RCtrl", 0u)));
		Assert.That(LowerRemapCall("a::Copilot"), Is.EqualTo(("a", "<#<+F23", 0u)));

		// The firmware releases its synthetic modifiers itself, so they are not pressed again on release.
		var copilot = ResolveRemap("<#<+F23", "RCtrl", MOD_LWIN | MOD_LSHIFT);
		Assert.That(copilot.Source, Is.EqualTo("*<#<+F23"));
		Assert.That(copilot.DownSend, Is.EqualTo("{Blind}{LShift up}{LWin up}{RCtrl DownR}"));
		Assert.That(copilot.UpSend, Is.EqualTo("{Blind}{RCtrl Up}"));
		Assert.That(copilot.RestoredModifiers, Is.Empty);

		// The literal chord retains ordinary generic-chord behavior, including restoring physically-held source
		// modifiers after the remapped modifier is released.
		Assert.That(ResolveRemap("<#<+F23", "RCtrl").RestoredModifiers, Is.EqualTo(new[] { "LShift", "LWin" }));

		// Sided targets are translated into the explicit events Send requires, in both directions.
		var sided = ResolveRemap("<#<+F23", ">^a", MOD_LWIN | MOD_LSHIFT);
		Assert.That(sided.DownSend, Is.EqualTo("{Blind<+<#}{RCtrl down}{a DownR}"));
		Assert.That(sided.DownRelease, Is.EqualTo("{Blind}{RCtrl up}"));

		var target = ResolveRemap("a", "<#<+F23");
		Assert.That(target.DownSend, Is.EqualTo("{Blind}{LShift down}{LWin down}{F23 DownR}"));
		Assert.That(target.DownRelease, Is.EqualTo("{Blind}{LWin up}{LShift up}"));
		Assert.That(target.UpSend, Is.EqualTo("{Blind}{F23 Up}"));
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void RemapCallbacks()
	{
		// A source modifier which the destination modifier would otherwise keep held is released for the whole remap,
		// and pressed again on release while it is still physically down.
		var held = ResolveRemap(">!F13", "RCtrl");
		Assert.That(held.DownSend, Is.EqualTo("{Blind}{RAlt up}{RCtrl DownR}"));
		Assert.That(held.UpSend, Is.EqualTo("{Blind}{RCtrl Up}"));
		Assert.That(held.RestoredModifiers, Is.EqualTo(new[] { "RAlt" }));
		Assert.That(ResolveRemap(">!F13", "b").DownSend, Is.EqualTo("{Blind>!}{b DownR}"));

		// An uppercase source is registered with Shift, which Blind then releases, so A::b types a lowercase b.
		var upper = ResolveRemap("A", "b");
		Assert.That(upper.Source, Is.EqualTo("*+A"));
		Assert.That(upper.DownSend, Is.EqualTo("{Blind<+>+}{b DownR}"));
		Assert.That(ResolveRemap("^A", "b").DownSend, Is.EqualTo("{Blind<^>^<+>+}{b DownR}"));
		Assert.That(ResolveRemap("A ", "b").DownSend, Is.EqualTo(upper.DownSend));

		// A source modifier the destination also names stays down on either side for a neutral modifier, as in
		// AutoHotkey, rather than being released only to be pressed again on the other side.
		Assert.That(ResolveRemap("^j", "^Left").DownSend, Is.EqualTo("{Blind}^{Left DownR}"));
		Assert.That(ResolveRemap(">^j", "^Left").DownSend, Is.EqualTo("{Blind}^{Left DownR}"));
		Assert.That(ResolveRemap("^!a", "^b").DownSend, Is.EqualTo("{Blind<!>!}^{b DownR}"));

		// A wheel has no up event: holding the destination with DownR would leave the modifier stuck down, and turning
		// the wheel again on release would scroll twice. Such a remap keeps the plain press-and-release form and gets no
		// up hotkey, as in AutoHotkey.
		var wheel = ResolveRemap("^WheelUp", "LShift");
		Assert.That(wheel.DownSend, Is.EqualTo("{Blind<^>^}{LShift}"));
		Assert.IsTrue(wheel.IsWheel);
		Assert.IsTrue(ResolveRemap("a", "WheelDown").IsWheel);
		Assert.IsTrue(ResolveRemap("WheelDown ", "b").IsWheel);

		RemapDefinition.Add(s, "F14", "WheelDown", 0, false);
		Assert.That(s.HotkeyData.shk.Select(hotkey => hotkey.Name), Is.EqualTo(new[] { "*F14" }));
		RemapDefinition.Add(s, "F15", "F16", 0, false);
		Assert.That(s.HotkeyData.shk.Select(hotkey => hotkey.Name), Is.EqualTo(new[] { "*F14", "*F15", "*F15 up" }));
		var callbacks = s.HotkeyData.shk.Select(hotkey => (KeysharpFunc)hotkey.firstVariant.FindBinding(s.EventScheduler).Callback).ToArray();
		Assert.That(callbacks[1].Inst, Is.SameAs(callbacks[2].Inst));
		Assert.That(callbacks[0].Inst, Is.Not.SameAs(callbacks[1].Inst));
		Assert.That(callbacks[0].mph, Is.SameAs(callbacks[1].mph));
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void SidedRemapDestination()
	{
		// A remap target is hotkey syntax and may use < and >, but Send has no such prefix and would type them as
		// literal characters. Such a destination is sent as explicit modifier events instead, released immediately after
		// the destination key so that they are scoped to the one keystroke, exactly as Send scopes the neutral ^ ! + #
		// prefixes.
		var sided = ResolveRemap("a", "<#<+F23");
		Assert.That(sided.DownSend, Is.EqualTo("{Blind}{LShift down}{LWin down}{F23 DownR}"));
		Assert.That(sided.DownRelease, Is.EqualTo("{Blind}{LWin up}{LShift up}"));
		Assert.That(sided.UpSend, Is.EqualTo("{Blind}{F23 Up}"));

		// A neutral destination keeps the prefix form, which Send resolves to the left-hand key.
		Assert.That(ResolveRemap("a", "#+F23").DownSend, Is.EqualTo("{Blind}#+{F23 DownR}"));
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void RemapAutoRepeat()
	{
		// macOS marks a physical repeat of the source as one, which only means anything on a down event.
		var remap = ResolveRemap("a", "b");
		Assert.That(remap.DownSendFor(false), Is.EqualTo("{Blind}{b DownR}"));
		Assert.That(remap.DownSendFor(true), Is.EqualTo("{Blind}{b DownR AutoRepeat}"));
		var wheel = ResolveRemap("WheelDown", "b");
		Assert.That(wheel.DownSendFor(true), Is.EqualTo(wheel.DownSend));
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void CompositeModifiers()
	{
		// The modifiers belong to the prefix, not the suffix: the prefix key is still just F23.
		var combo = new HotkeyDefinition(Script.TheScript, 1100, null, (uint)HotkeyTypeEnum.Normal, "<#<+F23 & x", 0);
		Assert.IsTrue(combo.constructedOK);
		Assert.That(combo.modifierVK, Is.EqualTo(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_F23));
		Assert.That(
			combo.prefixModifiersLR,
			Is.EqualTo(Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LWIN | Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LSHIFT));

		// A plain combo on the same prefix key is unconstrained, and is a different hotkey.
		var plain = new HotkeyDefinition(Script.TheScript, 1101, null, (uint)HotkeyTypeEnum.Normal, "F23 & x", 0);
		Assert.IsTrue(plain.constructedOK);
		Assert.That(plain.modifierVK, Is.EqualTo(combo.modifierVK));
		Assert.That(plain.prefixModifiersLR, Is.Zero);

		// The suffix of a composite may carry modifiers too. AutoHotkey rejects these outright, so a
		// combination which used to be spelled with a chord key name has an equivalent again.
		var suffix = new HotkeyDefinition(Script.TheScript, 1103, null, (uint)HotkeyTypeEnum.Normal, "a & <#<+F23", 0);
		Assert.IsTrue(suffix.constructedOK);
		Assert.That(suffix.vk, Is.EqualTo(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_F23));
		Assert.That(
			suffix.suffixModifiersLR,
			Is.EqualTo(Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LWIN | Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LSHIFT));
		Assert.That(suffix.prefixModifiersLR, Is.Zero); // The modifiers belong to the suffix, not the prefix.

		// A composite with no modifiers on either side keeps ignoring the modifier state.
		var bare = new HotkeyDefinition(Script.TheScript, 1104, null, (uint)HotkeyTypeEnum.Normal, "a & F23", 0);
		Assert.IsTrue(bare.constructedOK);
		Assert.That(bare.suffixModifiersLR, Is.Zero);
		Assert.IsTrue(ModifiersSatisfied(0u, bare.suffixModifiers, bare.suffixModifiersLR));

		// A suffix's modifiers are held when the hotkey fires, which is what modifiersConsolidatedLR
		// describes, so they belong there. A prefix's are not: they describe the earlier moment the prefix
		// was pressed and may already have been released, so they must stay out of it.
		Assert.That(
			suffix.modifiersConsolidatedLR & (Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LWIN | Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LSHIFT),
			Is.EqualTo(Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LWIN | Keysharp.Internals.Input.Keyboard.KeyboardUtils.MOD_LSHIFT));
		Assert.That(combo.modifiersConsolidatedLR, Is.Zero);

		// Specificity orders the chain, so a bare combination cannot eclipse a modified one on the same
		// keys regardless of which was declared first.
		Assert.Greater(combo.CompositeSpecificity(), plain.CompositeSpecificity());
		Assert.Greater(suffix.CompositeSpecificity(), bare.CompositeSpecificity());
		Assert.That(bare.CompositeSpecificity(), Is.Zero);

		// A neutral modifier means either side satisfies it; a sided one means that side only.
		var neutral = new HotkeyDefinition(Script.TheScript, 1102, null, (uint)HotkeyTypeEnum.Normal, "^F23 & x", 0);
		Assert.IsTrue(neutral.constructedOK);
		Assert.IsTrue(ModifiersSatisfied(MOD_LCONTROL, neutral.prefixModifiers, neutral.prefixModifiersLR));
		Assert.IsTrue(ModifiersSatisfied(MOD_RCONTROL, neutral.prefixModifiers, neutral.prefixModifiersLR));
		Assert.That(ModifiersSatisfied(MOD_LSHIFT, neutral.prefixModifiers, neutral.prefixModifiersLR), Is.False);
		Assert.IsTrue(ModifiersSatisfied(MOD_LWIN | MOD_LSHIFT, combo.prefixModifiers, combo.prefixModifiersLR));
		Assert.That(ModifiersSatisfied(MOD_RWIN | MOD_RSHIFT, combo.prefixModifiers, combo.prefixModifiersLR), Is.False);
		Assert.IsTrue(ModifiersSatisfied(0u, plain.prefixModifiers, plain.prefixModifiersLR));
	}

	[Test, Category("Hotstring"), Category("Internal")]
	public void CompositePrefixLatch()
	{
		var key = new Keysharp.Internals.Input.Keyboard.KeyType(Keysharp.Internals.Input.Keyboard.VirtualKeys.VK_F23);
		var chord = MOD_LWIN | MOD_LSHIFT;

		// A key no hotkey uses as a modified prefix records nothing, so ordinary keys pay for none of this.
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, true, chord);
		Assert.IsTrue(key.isDown);
		Assert.IsNull(key.downModifiersLR);

		key.samplesPrefixModifiers = true;

		// Pressed with nothing held: the requirement is not met, and zero is a real answer rather than
		// "not yet sampled".
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, false, 0u);
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, true, 0u);
		Assert.That(key.downModifiersLR, Is.Zero);
		Assert.That(ModifiersSatisfied(key.downModifiersLR ?? 0u, 0u, chord), Is.False);

		// Auto-repeat must not revise it, even from that zero.
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, true, chord);
		Assert.That(key.downModifiersLR, Is.Zero, "the sample was revised while the key was still held");

		// Pressed with the modifiers held: armed.
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, false, 0u);
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, true, chord);
		Assert.IsTrue(ModifiersSatisfied(key.downModifiersLR ?? 0u, 0u, chord));

		// Latched: modifiers going away while the key is still held must not disarm it. This is what lets a
		// key whose firmware drops the modifiers immediately still act as a prefix.
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, true, 0u);
		Assert.IsTrue(ModifiersSatisfied(key.downModifiersLR ?? 0u, 0u, chord), "the sample was revised while the key was still held");

		// Released: the press is over, so both halves of it end together.
		Keysharp.Internals.Input.Hooks.HookThread.RecordKeyDownState(key, false, chord);
		Assert.That(key.isDown, Is.False);
		Assert.IsNull(key.downModifiersLR);
	}

#if OSX
	[Test, Category("Hotstring"), Category("Internal")]
	public void MacRemapRepeat()
	{
		// The down hotkey reads this flag to mark a physical repeat (see RemapDefinition.DownSendFor).
		var eventInfo = new Keysharp.Internals.Input.Hooks.HookEventInfo(1, false, true, 0, null).BuildEventInfo();
		Assert.AreEqual(true, Script.GetPropertyValue(eventInfo, "IsAutoRepeat"));
	}
#endif

	[Test, Category("Hotstring"), NonParallelizable]
	public void HotstringParsing2()
	{
		var filename = "hotstring-parsing2";
		_ = TestScript(filename, false);
		//The definitions survive the script that parsed them, but its exit turns them off (they belonged to
		//that Script's scheduler) and MatchHotstring skips a suspended one. Re-enable before querying: this
		//test is about how each line parsed, not about the hotstrings still being live after exit.
		foreach (var hotstring in hsm.Hotstrings)
			hotstring.suspended = 0;

		var hs = MatchHotstring("bitw ");
		Assert.That(hs.Name, Is.EqualTo("::bitw"));
		Assert.That(hs.Replacement, Is.EqualTo("biggest in the world"));
		hs = MatchHotstring("1 ");
		Assert.That(hs.Name, Is.EqualTo("::1"));
		Assert.That(hs.Replacement, Is.EqualTo(":2"));
		hs = MatchHotstring("3 ");
		Assert.That(hs.Name, Is.EqualTo("::3"));
		Assert.That(hs.Replacement, Is.EqualTo("::4"));
		hs = MatchHotstring("5: ");
		Assert.That(hs.Name, Is.EqualTo("::5:"));
		Assert.That(hs.Replacement, Is.EqualTo("6"));
		hs = MatchHotstring("7: ");
		Assert.That(hs.Name, Is.EqualTo("::7:"));
		Assert.That(hs.Replacement, Is.EqualTo(":8"));
		var val = "Any text between the top and bottom parentheses is treated literally.\nBy default" +
				  ", the hard carriage return (Enter) between the previous line and this one is als" +
				  "o preserved.\n    By default, the indentation (tab) to the left of this line is " +
				  "preserved.";
		hs = MatchHotstring("text1 ");
		Assert.That(hs.Name, Is.EqualTo("::text1"));
		Assert.That(hs.Replacement, Is.EqualTo(val));
		hs = MatchHotstring("mf1 ");
		Assert.That(hs.Name, Is.EqualTo(":X:mf1"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf2 ");
		Assert.That(hs.Name, Is.EqualTo(":X:mf2"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf3 ");
		Assert.That(hs.Name, Is.EqualTo(":X:mf3"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf4 ");
		Assert.That(hs.Name, Is.EqualTo("::mf4"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf5 ");
		Assert.That(hs.Name, Is.EqualTo("::mf5"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf6 ");
		Assert.That(hs.Name, Is.EqualTo("::mf6"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf7 ");
		Assert.That(hs.Name, Is.EqualTo(":X:mf7"));
		Assert.That(hs.Replacement, Is.Null);
		hs = MatchHotstring("mf8 ");
		Assert.That(hs.Name, Is.EqualTo("::mf8"));
		Assert.That(hs.Replacement, Is.Null);
		// An abbreviation and its replacement are raw text, so a quote is an ordinary character rather than a
		// string opener, and a ';' is a comment only when whitespace precedes it.
		AssertHotstring("arn't ", "::arn't", "aren't");
		AssertHotstring("i\"m ", "::i\"m", "I'm");
		AssertHotstring("charge d'affaires ", "::charge d'affaires", "charge d'affaires");
		AssertHotstring("let's it ", "::let's it", "lets it");
		AssertHotstring("i\"q", ":*:i\"q", "I \"quote\"");
		AssertHotstring("; btu ", ":?:; btu", "; but");
		AssertHotstring("bt;w ", "::bt;w", "by the; way");
		AssertHotstring("btw ", "::btw", "by the way");
		// A '{' is a block body only when it ends the line, and never in raw/text mode.
		AssertHotstring("sig ", "::sig", "{Enter}Regards");
		AssertHotstring("brace ", ":T:brace", "{");
		// A hotstring inside a plain block (how a #HotIf section is usually grouped) still registers globally.
		AssertHotstring("inblock ", "::inblock", "in a block");
		hsm.ClearHotstrings();

		void AssertHotstring(string typed, string name, string replacement)
		{
			var hs = MatchHotstring(typed);
			Assert.That(hs, Is.Not.Null, $"nothing matched after typing \"{typed}\"");
			Assert.That(hs.Name, Is.EqualTo(name));
			Assert.That(hs.Replacement, Is.EqualTo(replacement));
		}
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void InputHookScanCode()
	{
		const uint VkReturn = 0x0D;
		var ih = new InputHook("V");
		ih.KeyOpt("{Enter}", "E");

		// VK_RETURN is the one VK backed by two scan codes, so MapVkToSc must report a non-zero *secondary*
		// (the NumpadEnter code); that is exactly what lets KeyOpt tell Enter apart from NumpadEnter.
		var secondary = Keysharp.Internals.Input.Keyboard.KeyCodes.MapVkToSc(VkReturn, true);
		Assert.That(secondary, Is.Not.Zero);

		// {Enter} names the MAIN Enter, so its end-key is registered at the primary scan code, not at
		// NumpadEnter's. On Windows the primary is the secondary with its extended bit cleared; evdev/Mac
		// have no such bit relation, so query the primary directly.
#if WINDOWS
		var sc = secondary ^ 0x100u;
#else
		var sc = Keysharp.Internals.Input.Keyboard.KeyCodes.MapVkToSc(VkReturn);
#endif

		Assert.That(ih.input.keySC[sc] & Keysharp.Internals.Input.Hooks.HookThread.END_KEY_ENABLED, Is.EqualTo(Keysharp.Internals.Input.Hooks.HookThread.END_KEY_ENABLED));
		Assert.That(ih.input.keySC[secondary] & Keysharp.Internals.Input.Hooks.HookThread.END_KEY_ENABLED, Is.Zero); // NumpadEnter is a distinct key, not this end-key.

#if LINUX
		const uint EvdevEnter = 28u;
		Assert.AreEqual(EvdevEnter, sc);
#endif
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void ResetInputBuffer()
	{
		var btw = AddHotstringForMatchTest("", "btw");
		Assert.IsNull(TypeHotstringText("asdf").Definition);
		Assert.That(Keyboard.Hotstring("Reset"), Is.EqualTo("asdf"));
		Assert.That(Keyboard.Hotstring("Reset"), Is.Empty);

		// As in AutoHotkey, enough is kept that backspacing over a word leaves the text before it.
		Assert.IsNull(TypeHotstringText(new string('x', 200) + " helloworld").Definition);
		hsm.hsBuf.RemoveRange(hsm.hsBuf.Count - "world".Length, "world".Length);
		Assert.IsNull(TypeHotstringText("btw ").Definition);
		Assert.That(TypeHotstringText(" btw ").Definition, Is.SameAs(btw));
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void FirstDefinedHotstringWins()
	{
		// As in AutoHotkey, the first hotstring defined fires when several match, not the longest one.
		hsm.ClearHotstrings();
		hsm.RestoreDefaults();
		var first = hsm.AddHotstring(":*?:bc", null, "*?", "bc", "Y", false);
		_ = hsm.AddHotstring(":*:abc", null, "*", "abc", "X", false);
		Assert.That(MatchHotstring("abc"), Is.SameAs(first));
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void CriterionChangesOptions()
	{
		string errorMessage = null;
		// Candidates are collected at both positions whatever their options, since a criterion can change them
		// mid-search. This one makes the next hotstring immediate, which then matches the whole text.
		var enabling = AddHotstringForMatchTest("?:", "bc");
		var later = AddHotstringForMatchTest("", "abc ");
		enabling.hotCriterion = new KeysharpFunc((Func<object, object>)(_ =>
		{
			later.ParseOptions("*", ref errorMessage);
			return 0L;
		}));
		Assert.That(MatchHotstring("abc "), Is.SameAs(later));

		// A hotstring is applied by the options it matched with, even when its criterion changes them.
		ResetHotstringMatchState();
		var flipping = AddHotstringForMatchTest("*:", "abc");
		flipping.hotCriterion = new KeysharpFunc((Func<object, object>)(_ =>
		{
			flipping.ParseOptions("*0", ref errorMessage);
			return 1L;
		}));
		var (Definition, CaseMode, EndChar) = TypeHotstringText("abc");
		Assert.That(Definition, Is.SameAs(flipping));
		Assert.That(EndChar, Is.EqualTo('\0'));
	}

	[TestCase(128, true), TestCase(2048, false)]
	[Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void LongAbbreviations(int length, bool immediate)
	{
		var trigger = new string('a', length - 1) + "z";
		var definition = AddHotstringForMatchTest(immediate ? "*:" : "", trigger);
		var ending = immediate ? "" : " ";
		var (Definition, CaseMode, _) = TypeHotstringText(new string('q', length * 3) + " " + trigger.ToUpperInvariant() + ending);
		Assert.That(Definition, Is.SameAs(definition));
		Assert.That(CaseMode, Is.EqualTo(CaseConformModes.AllCaps));
		// The character before the abbreviation is kept, and here it continues a word.
		Assert.IsNull(TypeHotstringText(new string('q', length * 3) + "x" + trigger + ending).Definition);
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void MatchingEquivalence()
	{
		string errorMessage = null;
		// The index only narrows the search, so matching agrees with a scan of every hotstring in order, and MayMatch never rules out a match.
		var random = new Random(71203);
		const string alphabet = "abcXYZIi\u0130\u0131\u03a3\u03c3\u03c2\u00df\u1e9e\u212a., ";
		var definitions = new List<HotstringDefinition>();

		for (var i = 0; i < 480; i++)
		{
			var trigger = i % 7 == 0 && i > 0 ? definitions[random.Next(definitions.Count)].str
				: new string(Enumerable.Range(0, random.Next(1, 13)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
			definitions.Add(AddHotstringForMatchTest((i % 2 == 0 ? "*" : "") + (i % 3 == 0 ? "?" : "") + (i % 5 == 0 ? "C" : "") + ":", trigger));
		}

		// Longest first, so the first-declared match is collected after more candidates than the stack holds.
		for (var length = 40; length > 0; length--)
			definitions.Add(AddHotstringForMatchTest("*?:", new string('q', length)));

		for (var i = 0; i < definitions.Count; i++)
		{
			var definition = definitions[i];

			// The index ignores options, so toggling them, C included, must keep both searches in agreement.
			if (i % 11 == 0)
				definition.SetSuspended(definition.suspended ^ HotstringDefinition.HS_TURNED_OFF);

			if (i % 13 == 0)
				definition.ParseOptions(definition.endCharRequired ? "*" : "*0", ref errorMessage);

			if (i % 17 == 0)
				definition.ParseOptions(definition.caseSensitive ? "C0" : "C", ref errorMessage);

			var text = i % 4 == 0 ? definition.str.ToUpperInvariant() : definition.str;

			foreach (var sample in new[] { text, " " + text + " ", "x" + text + "\t", "prefix " + text + "." })
			{
				var expected = LinearMatch(sample);
				Assert.That(MatchHotstring(sample), Is.SameAs(expected), $"definition {i}, input {sample}");
				Assert.IsTrue(expected == null || hsm.MayMatch(sample), $"MayMatch, definition {i}, input {sample}");
			}
		}
	}

	[Test, Category("Hotstring"), NonParallelizable]
	public void ResetOnMouseClick()
	{
		hsm.RestoreDefaults();
		var newVal = false;
		var origVal = A_DefaultHotstringNoMouse;
		Assert.That(origVal, Is.False);
		var oldVal = Keyboard.Hotstring("MouseReset", newVal);
		Assert.That(A_DefaultHotstringNoMouse, Is.Not.EqualTo(origVal));
		Assert.That(!newVal, Is.EqualTo(A_DefaultHotstringNoMouse));
		Assert.That(!oldVal.Ab(), Is.EqualTo(origVal.Ab()));
		//Reset to what it was for the sake of other tests in this class.
		_ = Keyboard.Hotstring("MouseReset", true);
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void EndCharMatching()
	{
		ResetHotstringMatchState();
		var immediate = AddHotstringForMatchTest("*:", "kssuite");
		Assert.That(MatchHotstring("kssuite"), Is.EqualTo(immediate));

		ResetHotstringMatchState();
		var endChar = AddHotstringForMatchTest("", "ksend");
		Assert.IsNull(MatchHotstring("ksend"));
		Assert.That(MatchHotstring("ksend "), Is.EqualTo(endChar));
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void EndingCharacters()
	{
		ResetHotstringMatchState();
		var periodEndChar = AddHotstringForMatchTest("", "ksdot");
		Assert.That(MatchHotstring("ksdot."), Is.EqualTo(periodEndChar));

		ResetHotstringMatchState();
		var tabEndChar = AddHotstringForMatchTest("", "kstab");
		Assert.That(MatchHotstring("kstab\t"), Is.EqualTo(tabEndChar));
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void InsideWordMatching()
	{
		ResetHotstringMatchState();
		var plain = AddHotstringForMatchTest("", "ksword");
		Assert.IsNull(MatchHotstring("prefixksword "));
		// Punctuation does not continue a word. Letters of any script, those outside the BMP included, and combining
		// marks do.
		Assert.That(MatchHotstring("(ksword "), Is.SameAs(plain));

		foreach (var before in new[] { "\u3042", "\U0001D431", "e\u0301", "\u0915\u093E" })
			Assert.IsNull(MatchHotstring(before + "ksword "), before);

		ResetHotstringMatchState();
		var insideWord = AddHotstringForMatchTest("?:", "ksword");
		Assert.That(MatchHotstring("prefixksword "), Is.EqualTo(insideWord));
	}

	[Test, Category("Hotstring"), Category("Internal"), NonParallelizable]
	public void CaseSensitiveMatching()
	{
		ResetHotstringMatchState();
		var caseSensitive = AddHotstringForMatchTest("C:", "AbC");
		Assert.That(MatchHotstring("AbC "), Is.EqualTo(caseSensitive));

		Assert.IsNull(MatchHotstring("abc "));

		// Hotstring() finds an existing hotstring by the folding matching uses, so final sigma is another letter.
		var sigma = AddHotstringForMatchTest("", "\u03a3x");
		Assert.That(hsm.FindHotstring("\u03c3X", false, false, null), Is.SameAs(sigma));
		Assert.IsNull(hsm.FindHotstring("\u03c2x", false, false, null));
	}

	[SetUp, Category("Hotstring")]
	public void Setup()
	{
		mainContext = UseQueuedMainContext();
		_ = Keyboard.Hotstring("*0");
		_ = Keyboard.Hotstring("C0");
		_ = Keyboard.Hotstring("?0");
		_ = Keyboard.Hotstring("B");
		_ = Keyboard.Hotstring("O0");
		_ = Keyboard.Hotstring("R0");
		_ = Keyboard.Hotstring("T0");
		_ = Keyboard.Hotstring("S0");
		//_ = Keyboard.Hotstring("SI");
		_ = Keyboard.Hotstring("Z0");
		_ = Keyboard.Hotstring("K0");
		_ = Keyboard.Hotstring("P0");
		_ = Keyboard.Hotstring("EndChars", "-()[]{}:;'\"/\\,.?!\r\n \t");
		hsm.RestoreDefaults();
		hsm.ClearHotstrings();
	}

	private void ResetHotstringMatchState()
	{
		_ = Keyboard.Hotstring("Reset");
		hsm.ClearHotstrings();
		hsm.RestoreDefaults();
	}

	private HotstringDefinition AddHotstringForMatchTest(string optionPrefix, string trigger)
	{
		var normalizedPrefix = string.IsNullOrEmpty(optionPrefix) ? ":" : optionPrefix;
		var name = $":{normalizedPrefix}{trigger}";
		var options = $"{normalizedPrefix}{trigger}";
		return (HotstringDefinition)Keysharp.Runtime.Keyboard.HotstringManager.AddHotstring(name, null, options, trigger, trigger.ToUpperInvariant(), false);
	}

	// Every hotstring in declaration order, as AutoHotkey searches.
	private HotstringDefinition LinearMatch(string typed)
	{
		var hasEndChar = typed.Length > 0 && hsm.defEndChars.Contains(typed[^1]);

		foreach (var hs in hsm.Hotstrings)
		{
			var start = typed.Length - hs.str.Length - (hs.endCharRequired ? 1 : 0);

			if (hs.suspended != 0 || (hs.endCharRequired && !hasEndChar) || start < 0)
				continue;

			var abbreviation = typed.Substring(start, hs.str.Length);

			if ((hs.caseSensitive ? abbreviation == hs.str : abbreviation.ToLowerInvariant() == hs.str.ToLowerInvariant())
					&& (hs.detectWhenInsideWord || start == 0 || !HotstringManager.EndsInWord(typed.AsSpan(0, start))))
				return hs;
		}

		return null;
	}

	// Types text into the hook's recognizer one character at a time, returning what the last one matched.
	private (HotstringDefinition Definition, CaseConformModes CaseMode, char EndChar) TypeHotstringText(string text)
	{
		HotstringDefinition definition = null;
		var caseMode = CaseConformModes.None;
		var endChar = '\0';

		foreach (var ch in text)
		{
			definition = null;
			caseMode = CaseConformModes.None;
			endChar = '\0';
			var skipChars = 0;
			_ = s.HookThread.CollectHotstring(0, [ch], 1, 1, new KeyHistoryItem(), ref definition, ref caseMode, ref endChar, ref skipChars);
		}

		return (definition, caseMode, endChar);
	}

	private HotstringDefinition MatchHotstring(string typed) => hsm.MatchHotstring(typed, out _);
}
