using Keysharp.Builtins;
using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;

namespace Keysharp.Runtime;

/// <summary>
/// Run-time imports into a running script. An import is compiled against what the script has loaded, by the compile
/// daemon when one answers and by the compiler component otherwise; only its new instances are loaded, and they start
/// in the importing thread. An import is remembered by the file that asked for it and the name it asked for.
/// </summary>
internal sealed class ModuleImports(ScriptUnits units)
{
	private readonly Lock sync = new();
	// Each import by the module and the file that asked for it and the name it asked for, which is often a path.
	private readonly Dictionary<(Type Caller, string Key), Type> imported = new(EqualityComparer<(Type Caller, string Key)>.Create(
		(a, b) => a.Caller == b.Caller && ModulePaths.Comparer.Equals(a.Key, b.Key), key => HashCode.Combine(key.Caller, ModulePaths.Comparer.GetHashCode(key.Key))));
	// The canonical graph of everything the script has loaded, entering its entry module, once there is one.
	private CompiledUnitGraph program;

	/// <summary>
	/// The module object of <paramref name="name"/>, resolved as an #Import of it in the calling code's file would be,
	/// which is loaded and started first unless the script has it already. A module that is starting, or whose start
	/// failed, is returned as it is.
	/// </summary>
	internal object Import(string name)
	{
		var script = Script.TheScript;
		var (caller, importer) = Caller(script);
		var key = (caller, importer + "\n" + name);
		// Script code, such as a module's initializer or an OnError callback, runs only once the lock is released.
		Type module;
		ScriptUnits.Added added = null;
		string failure = null;
		while (true)
		{
			lock (sync)
				if (imported.TryGetValue(key, out module))
					break;
			// The loaded modules are published as a whole, so they are searched without the lock.
			if ((module = LoadedModule(script, name, importer, caller)) != null)
			{
				lock (sync)
					imported.TryAdd(key, module);
				break;
			}
			ScriptCompileRequest request;
			int loaded;
			lock (sync)
			{
				request = CreateRequest(name, importer);
				loaded = units.LoadedInstances.Length;
			}
			if (request == null)
				return Errors.ErrorOccurred("Module.Import needs the running script's source or its compiled file.");
			var (graph, error, warnings) = Compile(request);
			if (!string.IsNullOrEmpty(warnings))
				Console.Error.WriteLine(warnings);
			if (graph == null)
				return Errors.ErrorOccurred(error ?? $"Module.Import could not import {name}.");

			lock (sync)
			{
				if (imported.TryGetValue(key, out module))
					break;
				// Another import loaded modules while this one compiled, which its graph does not hold.
				if (units.LoadedInstances.Length != loaded)
					continue;
				if ((added = CompiledUnitLoader.LoadImport(units, graph, out failure)) != null)
				{
					program = graph with { Schedule = graph.Schedule with { Entry = units.EntryReference } };
					// Remembered before it starts, so an import its start leads back to finds it as it is.
					imported[key] = module = added.Entry;
				}
				break;
			}
		}
		if (failure != null)
			return Errors.ErrorOccurred(failure);
		if (added != null)
			units.Start(added);
		// A run-time import can introduce the application's custom AHK after the built-in name was resolved.
		return module == typeof(Ahk) ? script.Vars.AhkObject(script.Vars.CapturedAhk(caller))
			: Variables.IsCustomAhk(module) ? script.Vars.AhkObject(module) : script.Vars.ModuleObject(module);
	}

	// Loaded files stand for their existing modules even if their source has changed or disappeared. Checking this
	// metadata before compiling also lets a built-in or already-loaded module work without the compiler installed.
	private Type LoadedModule(Script script, string name, string importer, Type caller)
	{
		var files = new Dictionary<string, Type>(ModulePaths.Comparer);
		var scriptPath = ScriptPath;
		if (scriptPath != null) files.TryAdd(Path.GetFullPath(scriptPath), units.EntryModuleType);
		var modules = units.ModuleTypes;
		foreach (var instance in units.LoadedInstances)
			foreach (var (group, file) in ModulePaths.GroupFiles(instance.Source, ScriptDirectory))
				if (instance.ModuleTypes.FirstOrDefault(type => type.DeclaringType == instance.Program && type.Name == ModulePaths.FileModuleName(group)) is { } root)
					files.TryAdd(file, root);

		while (caller?.DeclaringType is { } parent && Script.IsModule(parent)) caller = parent;
		var rootModule = caller?.Name.StartsWith(ModulePaths.FileModulePrefix, StringComparison.Ordinal) == true ? caller
			: importer != null && files.TryGetValue(importer, out var owningFile) ? owningFile : units.EntryModuleType;
		var (head, segments) = ModulePaths.SplitSpecifier(name);
		var named = head.Equals("__Main", StringComparison.OrdinalIgnoreCase) ? units.EntryModuleType
			: head.Length == 0 || head.Equals("__Init", StringComparison.OrdinalIgnoreCase) ? rootModule
			: head.Equals("AHK", StringComparison.OrdinalIgnoreCase) ? script.Vars.CapturedAhk(caller) ?? typeof(Ahk)
			: Child(rootModule, head);
		if (named != null)
		{
			if (Descendant(named) is { } found) return found;
		}
		else
		{
			foreach (var type in Reflections.BuiltinModules)
				if (StringComparer.OrdinalIgnoreCase.Equals(Module.QualifiedName(type), name)) return type;
		}

		var moduleFile = files.FirstOrDefault(entry => entry.Value == rootModule).Key ?? importer;
		var directories = ModulePaths.SearchDirectories(false, ScriptDirectory, moduleFile, scriptPath);
		if (importer != null && Path.GetDirectoryName(importer) is { Length: > 0 } local) directories.Insert(0, local);
		head = ModulePaths.NormalizeSeparators(head);
		if (head.Length == 0) return null;
		foreach (var candidateName in head.EndsWith(".cks", StringComparison.OrdinalIgnoreCase) ? new[] { head } : new[] { head, head + ".cks" })
			foreach (var directory in directories)
			{
				string[] candidates;
				try { candidates = [.. ModulePaths.FileCandidates(directory, candidateName).Select(Path.GetFullPath)]; }
				catch { continue; }
				foreach (var candidate in candidates)
				{
					if (files.TryGetValue(candidate, out var file)) return Descendant(file);
					// A file earlier in the search path must still win over a loaded file found later.
					if (File.Exists(candidate)) return null;
				}
			}
		return null;

		Type Child(Type parent, string child) => modules.FirstOrDefault(type => type.DeclaringType == parent
			&& string.Equals((Script.GetUserDeclaredName(type) ?? type.Name).Split(':')[^1], child, StringComparison.OrdinalIgnoreCase));
		Type Descendant(Type parent)
		{
			foreach (var segment in segments)
				if ((parent = Child(parent, segment)) == null) return null;
			return parent;
		}
	}

	// The defining module keeps separate closed artifacts distinct even when an executable gives all their files the
	// same displayed path. The physical file still determines relative path lookup, including calls from an include.
	private (Type Module, string File) Caller(Script script)
	{
		var stack = CallStack.Current;
		var frame = stack.ScriptFrame(stack.Depth - 1, inline: true);
		var file = frame is { Location: > 0 } && units.GetSourceFile(frame.Location) is { Length: > 0 } path && path != "*" ? path : null;
		return (frame?.Function?.moduleType ?? script.CurrentModuleType ?? units.EntryModuleType, file);
	}

	/// <summary>
	/// The request that compiles <paramref name="name"/> into the script as loaded now: against the canonical graph of
	/// everything it loaded, or, for a script the daemon compiled from source that has imported nothing, against the
	/// request it was compiled from. Null when it has neither.
	/// </summary>
	private ScriptCompileRequest CreateRequest(string name, string importer)
	{
		var application = ScriptExecutionState.CompileRequest;
		program ??= units.ReadLaunchGraph();
		if (program == null && application == null)
			return null;
		return new()
		{
			RuntimeDirectory = application != null ? application.RuntimeDirectory : Path.GetDirectoryName(typeof(Script).Assembly.Location) is { Length: > 0 } core ? core : null,
			IncludeDirectory = ScriptDirectory,
			Defines = application?.Defines ?? [],
			Output = ScriptCompilationOutput.InMemory,
			ReuseUnchangedUnits = true,
			Import = new()
			{
				ModuleName = name,
				Importer = importer,
				ScriptPath = ScriptPath,
				Ahk = units.ApplicationAhkReference,
				Host = program,
				Application = program == null ? application : null,
			},
		};
	}

	// A_ScriptFullPath, or null for a script read from stdin.
	private string ScriptPath => units.ScriptFullPath is { Length: > 0 } path && path != "*" ? path : null;

	private string ScriptDirectory => Path.GetDirectoryName(ScriptPath) ?? ScriptExecutionState.CompileRequest?.IncludeDirectory ?? Directory.GetCurrentDirectory();

	private static (CompiledUnitGraph Graph, string Error, string Warnings) Compile(ScriptCompileRequest request)
	{
		// Waiting pumps as RunWait does, so the script stays responsive while the import compiles.
		var compiling = Task.Run<(CompiledUnitGraph, string, string)>(() =>
		{
			if (CompileDaemonClient.Enabled && CompileDaemonClient.TryCompile(request) is var reply
				&& !CompileDaemonClient.ShouldRetryLocally(reply, request.AllowPackageRestore))
				return (reply.ImportGraph, reply.ErrorText, reply.WarningText);
			if (!ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var failure))
				return (null, failure, null);
			var result = compiler.Compile(request);
			return (result.CompiledGraph, result.ErrorText, result.WarningText);
		});
		_ = Keysharp.Internals.Flow.WaitForCompletion(compiling, -1);
		return compiling.Result;
	}
}
