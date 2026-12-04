namespace Keysharp.Tests;

public partial class ModuleTests
{
	[Test, Category("Module"), Category("Internal")]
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
		var (bytes, code, disabled) = new CompilerHelper().CompileCodeToByteArray(source, "module-warning-defaults", emitCode: true);
		Assert.That(bytes, Is.Not.Null, code);
		Assert.That(disabled.SourceMetadata.Warnings.Select(warning => warning.Message), Has.None.Contains("appears to never be assigned"));
		var (enabled, warningCode, warned) = new CompilerHelper().CompileCodeToByteArray(
			"#ErrorStdOut\n#Warn StdOut\n#Module Other\nRead() => missingValue\n", "module-warning-mode", emitCode: true);
		Assert.That(enabled, Is.Not.Null, warningCode);
		Assert.That(warned.SourceMetadata.Warnings.Select(warning => warning.Message), Has.Some.Contains("appears to never be assigned"));
		Assert.That(warned.CompiledGraph.Application.WarningMode, Is.EqualTo("StdOut"));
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
		var (bytes, diagnostics, compilation) = compiler.CompileCodeToByteArray(source, "module-declaration-registration");
		Assert.That(bytes, Is.Not.Null, diagnostics);
		ScriptExecutionState.Assembly = CompiledUnitLoader.Load(compilation.CompiledGraph, isCompiled: false);
		var program = CompiledUnitLoader.EntryProgram(ScriptExecutionState.Assembly);
		InvokeCompiledScript(() =>
		{
			_ = new Script(program);
			var units = CompiledUnitLoader.ForProgram(program);
			foreach (var section in compilation.CompiledGraph.Schedule.Declarations)
			{
				var instance = units.LoadedInstances[section.InstanceIndex];
				var index = System.Array.FindIndex(instance.Descriptor.Modules.ToArray(), module => module.Address.ModuleSlot == section.ModuleSlot);
				var module = instance.ModuleTypes[index];
				if (module.GetMethod("RegisterDeclarations") is { } register)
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
