using Keysharp.Builtins;
using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;

namespace Keysharp.Runtime;

/// <summary>
/// Run-time imports into a running script. An import is compiled against what the script has loaded, by the compile
/// daemon when one answers and by the compiler component otherwise; only its new instances are loaded, and their
/// bootstrap runs in the importing thread. An import is remembered by the file that asked for it and its requested name.
/// </summary>
internal sealed class ModuleImports(ScriptUnits units)
{
	private readonly Lock sync = new();
	// Each import by the module and the file that asked for it and the name it asked for, which is often a path.
	private readonly Dictionary<(Type Caller, string Importer, string Name), Type> imported = new(EqualityComparer<(Type Caller, string Importer, string Name)>.Create(
		(a, b) => a.Caller == b.Caller && ModulePaths.Comparer.Equals(a.Importer, b.Importer) && ModulePaths.Comparer.Equals(a.Name, b.Name),
		key => HashCode.Combine(key.Caller, ModulePaths.Comparer.GetHashCode(key.Importer ?? ""), ModulePaths.Comparer.GetHashCode(key.Name))));
	// The canonical graph of everything the script has loaded, entering its entry module, once there is one.
	private CompiledUnitGraph program;

	/// <summary>
	/// The module object of <paramref name="name"/>, resolved in the calling module's context with relative files searched
	/// from the calling source file's directory first. New modules run bootstrap, and the named module is started before
	/// it is returned. Body requests made during bootstrap wait for the enclosing startup phase to finish.
	/// </summary>
	internal object Import(string name)
	{
		var script = Script.TheScript;
		var (caller, importer) = Caller(script);
		var key = (caller, importer, name);
		// Script code, such as a module's initializer or an OnError callback, runs only once the lock is released.
		Type module = null;
		ScriptUnits.Added added = null;
		string failure = null;
		string warnings = null;
		var refreshStore = false;
		while (true)
		{
			lock (sync)
				if (imported.TryGetValue(key, out module))
					break;
			// The loaded modules are published as a whole, so they are searched without the lock.
			bool fileExists;
			try
			{
				module = LoadedModule(script, name, importer, caller, out fileExists);
			}
			catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException
				or InvalidOperationException or BadImageFormatException or TypeLoadException)
			{
				failure = error.Message;
				break;
			}
			if (module != null)
			{
				lock (sync)
					imported.TryAdd(key, module);
				break;
			}
			if (!fileExists)
				return Errors.TargetErrorOccurred($"Module.Import: module not found: {name}");
			ScriptCompileRequest request = null;
			int loaded;
			lock (sync)
			{
				try
				{
					request = CreateRequest(name, importer, caller, refreshStore);
				}
				catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException
					or InvalidOperationException or BadImageFormatException or TypeLoadException)
				{
					failure = error.Message;
				}
				loaded = units.LoadedInstances.Length;
			}
			if (failure != null) break;
			CompileOutcome compilation;
			try
			{
				compilation = Compile(request);
			}
			catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException
				or InvalidOperationException or BadImageFormatException or TypeLoadException)
			{
				failure = error.Message;
				break;
			}
			warnings = compilation.WarningText;
			var graph = compilation.Graph;
			if (graph == null)
			{
				failure = compilation.ErrorText ?? $"could not import {name}.";
				break;
			}

			lock (sync)
			{
				if (imported.TryGetValue(key, out module))
					break;
				// Another import loaded modules while this one compiled, which its graph does not hold.
				if (units.LoadedInstances.Length != loaded)
					continue;
				if ((added = CompiledUnitLoader.LoadImport(units, graph, out failure, out var retry)) != null)
				{
					program = graph with { Schedule = graph.Schedule with { Entry = units.EntryReference } };
					// Remembered before it starts, so an import its start leads back to finds it as it is.
					imported[key] = module = added.Entry;
				}
				else if (!refreshStore && retry)
				{
					refreshStore = true;
					failure = null;
					continue;
				}
				break;
			}
		}
		if (!string.IsNullOrEmpty(warnings)) Console.Error.WriteLine(warnings);
		if (failure != null)
			return Errors.ErrorOccurred(failure.StartsWith("Module.Import:", StringComparison.Ordinal) ? failure : "Module.Import: " + failure);
		if (module == null) return Script.DefaultObject;
		if (added != null)
			units.Start(added);
		if (!units.HasSetupFailed(module)) units.UseModule(module, force: true, reportErrors: false);
		// A run-time import can introduce the application's custom AHK after the built-in name was resolved.
		return module == typeof(Ahk) ? script.Vars.AhkObjectOf(caller) : script.Vars.ModuleObject(module);
	}

	// Loaded files stand for their existing modules even if their source has changed or disappeared. Checking this
	// metadata before compiling also lets a built-in or already-loaded module work without the compiler installed.
	private Type LoadedModule(Script script, string name, string importer, Type caller, out bool fileExists)
	{
		fileExists = false;
		var scriptPath = ScriptPath;
		var scriptFile = scriptPath == null ? null : Path.GetFullPath(scriptPath);
		// Another import can publish between the two reads. State only grows, so reading the modules second keeps every
		// loaded file's modules among them.
		var loaded = units.LoadedInstances;
		var modules = units.ModuleTypes;
		var callerReference = units.ModuleReference(caller);
		var callerInstance = callerReference == null ? null : loaded[callerReference.InstanceIndex];
		// A closed artifact and source imported from it see its dependency copies; other callers see only its entry path.
		var scoped = new List<ScriptUnits.Instance>();
		var visible = new HashSet<ScriptUnits.Instance>();
		var scopeIndex = callerInstance?.ImportScope ?? -1;
		if (scopeIndex < 0 && callerInstance is { InheritsAhk: false }) scopeIndex = callerReference.InstanceIndex;
		if (scopeIndex >= 0)
		{
			scoped.Add(loaded[scopeIndex]);
			visible.Add(loaded[scopeIndex]);
		}
		for (var index = 0; index < scoped.Count; index++)
			foreach (var binding in scoped[index].Bindings)
				if (loaded[binding] is { InheritsAhk: false } bound && visible.Add(bound)) scoped.Add(bound);
		var scope = scoped.Concat(loaded.Where(instance => instance.InheritsAhk))
			.Concat(loaded.Where(instance => !instance.InheritsAhk && !visible.Contains(instance)));
		foreach (var instance in loaded)
			if (instance.FileRoots.Length != instance.Source.GroupFiles.Length && !string.IsNullOrEmpty(instance.Descriptor.CreatorVersion))
				throw new InvalidDataException("The loaded module's source groups do not match its file roots.");

		while (caller?.DeclaringType is { } parent && Script.IsModule(parent)) caller = parent;
		Type rootModule = null;
		if (caller != null && callerInstance != null)
			foreach (var root in callerInstance.FileRoots)
				if (root.Module == caller) { rootModule = caller; break; }
		rootModule ??= importer != null ? FindFile(importer) : null;
		rootModule ??= units.EntryModuleType;
		var (head, segments) = ModulePaths.SplitSpecifier(name);
		var named = head.Equals("__Main", StringComparison.OrdinalIgnoreCase) ? units.EntryModuleType
			: head.Length == 0 || head.Equals("__Init", StringComparison.OrdinalIgnoreCase) ? rootModule
			: head.Equals("AHK", StringComparison.OrdinalIgnoreCase) ? script.Vars.AhkTypeOf(caller) ?? typeof(Ahk)
			: Child(rootModule, head);
		if (named != null)
			return Descendant(named);
		foreach (var type in Reflections.BuiltinModules)
			if (StringComparer.OrdinalIgnoreCase.Equals(Module.QualifiedName(type), name)) return type;

		// A shadowed file must not supply this module's import directory.
		var moduleFile = LoadedFiles().FirstOrDefault(entry => entry.Module == rootModule && FindFile(entry.File) == rootModule).File ?? importer;
		var directories = ModulePaths.SearchDirectories(false, ScriptDirectory, moduleFile, scriptPath);
		if (importer != null && Path.GetDirectoryName(importer) is { Length: > 0 } local) directories.Insert(0, local);
		head = ModulePaths.NormalizeSeparators(head);
		if (head.Length == 0) return null;
		foreach (var lookup in ModulePaths.ImportNames(head))
			foreach (var directory in directories)
			{
				string[] candidates;
				try { candidates = [.. ModulePaths.FileCandidates(directory, lookup).Select(Path.GetFullPath)]; }
				catch { continue; }
				foreach (var candidate in candidates)
				{
					if (FindFile(candidate) is { } file) return Descendant(file);
					// A file earlier in the search path must still win over a loaded file found later.
					if (File.Exists(candidate))
					{
						fileExists = true;
						return null;
					}
				}
			}
		return null;

		IEnumerable<(string File, Type Module)> LoadedFiles()
		{
			foreach (var instance in scope)
			{
				var allFiles = instance.InheritsAhk || visible.Contains(instance);
				foreach (var root in instance.FileRoots)
					if (root.File != null && (allFiles || ModulePaths.IsCompiledArtifact(root.File)))
						yield return root;
			}
			if (scriptFile != null) yield return (scriptFile, units.EntryModuleType);
		}
		Type FindFile(string file)
		{
			foreach (var root in LoadedFiles())
				if (ModulePaths.Comparer.Equals(root.File, file)) return root.Module;
			return null;
		}
		Type Child(Type parent, string child) => modules.FirstOrDefault(type => units.CanonicalModule(type.DeclaringType) == units.CanonicalModule(parent)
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
		var frame = stack.ImportFrame();
		var file = frame is { Location: > 0 } && units.GetSourcePath(frame.Location) is { Length: > 0 } path && path != "*" ? path : null;
		return (frame?.ModuleType ?? frame?.Function?.moduleType ?? script.CurrentModuleType ?? units.EntryModuleType, file);
	}

	/// <summary>
	/// The request that compiles <paramref name="name"/> into the script as loaded now: against the canonical graph of
	/// everything it loaded. Source changes after launch do not alter that graph.
	/// </summary>
	private ScriptCompileRequest CreateRequest(string name, string importer, Type caller, bool refreshStore)
	{
		var application = ScriptExecutionState.CompileRequest;
		program ??= units.ReadLaunchGraph();
		return new()
		{
			RuntimeDirectory = application != null ? application.RuntimeDirectory : Keysharp.Internals.Os.DeploymentPaths.RuntimeDirectory,
			IncludeDirectory = ScriptDirectory,
			Defines = [.. (application?.Defines ?? []).Concat(program.Application.Defines).Distinct(StringComparer.OrdinalIgnoreCase)],
			AllowPackageRestore = application?.AllowPackageRestore ?? true,
			Output = ScriptCompilationOutput.InMemory,
			RefreshStore = refreshStore,
			DebugInstrumentation = Debugging.DebugSession.IsInstrumented(Script.TheScript),
			Import = new()
			{
				ModuleName = name,
				Importer = importer,
				ScriptPath = ScriptPath,
				Ahk = units.ApplicationAhkReference,
				Caller = units.ModuleReference(caller),
				Host = program,
			},
		};
	}

	// A_ScriptFullPath, or null for a script read from stdin.
	private string ScriptPath => units.ScriptFullPath is { Length: > 0 } path && path != "*" ? path : null;

	private string ScriptDirectory => Path.GetDirectoryName(ScriptPath) ?? ScriptExecutionState.CompileRequest?.IncludeDirectory ?? Directory.GetCurrentDirectory();

	private static CompileOutcome Compile(ScriptCompileRequest request)
	{
		// Waiting pumps as RunWait does, so the script stays responsive while the import compiles.
		var compiling = Task.Run(() => CompileService.Compile(request, mayStartDaemon: false));
		_ = Keysharp.Internals.Flow.WaitForCompletion(compiling, -1);
		return compiling.GetAwaiter().GetResult();
	}
}
