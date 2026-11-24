namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module")]
	public void WarnModuleDefaults()
	{
		const string source = """
			#ErrorStdOut
			#Warn StdOut
			#Warn VarUnset, Off
			#Module Parent:Child
			#Module __Main
			#Warn VarUnset, On
			#Module Parent
			ReadParent() => parentUnset
			#Module Parent:Child
			ReadChild() => childUnset
			#Module Fresh
			ReadFresh() => freshUnset
			""";
		var (bytes, code, _) = new CompilerHelper().CompileCodeToByteArray(source, "module-warning-defaults", null, false, true);
		Assert.That(bytes, Is.Not.Null, code);
		Assert.That(code, Does.Not.Contain("appears to never be assigned"));
		var (enabled, warningCode, _) = new CompilerHelper().CompileCodeToByteArray(
			"#ErrorStdOut\n#Warn StdOut\n#Module Other\nRead() => missingValue\n", "module-warning-mode", null, false, true);
		Assert.That(enabled, Is.Not.Null, warningCode);
		Assert.That(warningCode, Does.Contain("Warning:"));
		Assert.That(warningCode, Does.Not.Contain("Errors.ShowWarning"));
	}

	// These registration fields cannot be observed safely from a script without sending keyboard input.
	[Test, Category("Module"), Category("Internal")]
	public void DeclarationRegistrationDefaults()
	{
		const string source = """
			#ErrorStdOut
			#Warn StdOut
			#Warn All, StdOut
			#InputLevel 5
			#UseHook
			#MaxThreadsPerHotkey 7
			#MaxThreadsBuffer
			#SuspendExempt
			F1::return
			#Module Other
			F2::return
			#InputLevel 9
			#MaxThreadsPerHotkey 11
			F3::return
			#Module __Main
			F4::return
			""";
		var compiler = new CompilerHelper();
		var (bytes, diagnostics, _) = compiler.CompileCodeToByteArray(source, "module-declaration-registration");
		Assert.That(bytes, Is.Not.Null, diagnostics);
		ScriptExecutionState.Assembly = Assembly.Load(bytes);
		var program = ScriptExecutionState.Assembly.GetType("Keysharp.CompiledMain.Program");
		InvokeCompiledScript(() =>
		{
			_ = program.GetField("MainScript", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
			foreach (var name in new[] { "__Main", "Other" })
			{
				var module = program.GetNestedType(name);
				var register = module.GetMethod("RegisterDeclarations");
				CallStack.RunModuleDeclarations(module, () => register.Invoke(null, null));
			}
		});
		var hotkeys = s.HotkeyData.shk.ToDictionary(hotkey => hotkey.Name);
		foreach (var name in new[] { "F1", "F4" })
		{
			var hotkey = hotkeys[name];
			Assert.That(hotkey.firstVariant.inputLevel, Is.EqualTo(5), name);
			Assert.That(hotkey.firstVariant.maxThreads, Is.EqualTo(7), name);
			Assert.IsTrue(hotkey.firstVariant.maxThreadsBuffer, name);
			Assert.IsTrue(hotkey.firstVariant.suspendExempt, name);
			Assert.IsTrue(hotkey.keybdHookMandatory, name);
		}
		Assert.That(hotkeys["F2"].firstVariant.inputLevel, Is.Zero);
		Assert.That(hotkeys["F2"].firstVariant.maxThreads, Is.EqualTo(1));
		Assert.IsFalse(hotkeys["F2"].firstVariant.maxThreadsBuffer);
		Assert.IsFalse(hotkeys["F2"].firstVariant.suspendExempt);
		Assert.IsFalse(hotkeys["F2"].keybdHookMandatory);
		Assert.That(hotkeys["F3"].firstVariant.inputLevel, Is.EqualTo(9));
		Assert.That(hotkeys["F3"].firstVariant.maxThreads, Is.EqualTo(11));
	}
}
