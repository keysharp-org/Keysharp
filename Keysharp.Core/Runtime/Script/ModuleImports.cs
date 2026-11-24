using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Keysharp.Builtins;
using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;

namespace Keysharp.Runtime;

internal sealed class ModuleImports
{
	private readonly Script script;
	private readonly Lock gate = new();
	private readonly Dictionary<string, Type> files = new(ModulePaths.Comparer);
	private readonly List<(Assembly Assembly, byte[] Image)> assemblies = [];
	private readonly ConcurrentDictionary<Type, Type> extensions = new();
	private Type[] programs;
	private Type[] modules;
	private int generation;
	private bool loading;

	internal ModuleImports(Script script)
	{
		this.script = script;
		programs = script.ProgramType == null ? [] : [script.ProgramType];
		modules = programs.SelectMany(FindModules).ToArray();
		if (programs.Length == 0) return;
		var assembly = script.ProgramType.Assembly;
		assemblies.Add((assembly, ScriptExecutionState.Assembly == assembly ? ScriptExecutionState.AssemblyImage : null));
		RecordFiles(modules);
		if (ScriptPath is { } path && MainModule is { } main) files[path] = main;
	}

	internal Type[] ProgramTypes => programs;
	internal Type[] ModuleTypes => modules;
	internal Type MainModule => script.ProgramType?.GetNestedType(Keywords.MainModuleName) ?? modules.FirstOrDefault();
	internal Type Canonical(Type module) => module != null && extensions.TryGetValue(module, out var owner) ? owner : module;
	internal bool Owns(Type type) => type != null && programs.Any(program => program.Assembly == type.Assembly);
	private string ScriptPath => (ScriptExecutionState.SourcePath ?? Accessors.A_ScriptFullPath) is { Length: > 0 } path && path != "*"
		? Path.GetFullPath(path) : null;
	private string ScriptDirectory => Path.GetDirectoryName(ScriptPath) ?? ScriptExecutionState.LaunchContext?.IncludeDirectory ?? Environment.CurrentDirectory;

	internal object Import(string name)
	{
		var head = ModulePaths.SplitSpecifier(name).Head;
		if (head.EndsWith(".cks", StringComparison.OrdinalIgnoreCase) || head.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
			return Fail("compiled module imports are unavailable; import the module's source instead.");
		var frame = CallStack.Current.ScriptFrame(CallStack.Current.Depth - 1, inline: true);
		var caller = frame?.Function?.moduleType ?? script.CurrentModuleType ?? MainModule;
		var sourceIndex = (frame?.Location ?? 0) >>> 20;
		var callerFile = sourceIndex < script.SourcePaths.Length ? script.SourcePaths[sourceIndex] : ScriptPath;
		if (!string.IsNullOrEmpty(callerFile) && callerFile != "*") callerFile = Path.GetFullPath(callerFile, ScriptDirectory);
		while (true)
		{
			ScriptCompileRequest request = null;
			string file = null, requestFailure = null;
			string[] segments = [];
			int version = 0;
			Type existing = null;
			lock (gate)
			{
				try
				{
					var (loaded, target, nested) = Resolve(name, caller, callerFile);
					existing = loaded;
					(file, segments, version) = (target, nested, generation);
					if (loaded == null && target != null) request = new()
					{
						ScriptPath = file,
						CompilationName = "KeysharpImport" + generation,
						RuntimeDirectory = AppContext.BaseDirectory,
						IncludeDirectory = ScriptDirectory,
						Defines = ScriptExecutionState.LaunchContext?.Defines ?? [],
						Output = ScriptCompilationOutput.InMemory,
						DebugInstrumentation = Debugging.DebugSession.IsInstrumented(script),
						Import = new()
						{
							MainModule = MainModule,
							LoadedFiles = new Dictionary<string, Type>(files, ModulePaths.Comparer),
							Assemblies = OriginalAssemblies(),
							SourceFileOffset = script.SourceFiles.Length,
							Namespace = "Keysharp.Imported" + generation,
						},
					};
				}
				catch (Exception error) { requestFailure = error.Message; }
			}
			if (existing != null) return script.Vars.ModuleObject(Canonical(existing));
			if (requestFailure != null) return Fail(requestFailure);
			if (request == null)
			{
				var error = new TargetError($"Module.Import: module not found: {name}");
				return Errors.ErrorOccurred(error) ? throw error : Script.DefaultObject;
			}
			if (!ScriptingComponentRegistry.TryGetCompiler(out var compiler, out var failure)) return Fail(failure);
			IScriptCompilationResult result;
			try
			{
				var compiling = Task.Run(() => compiler.Compile(request));
				_ = Keysharp.Internals.Flow.WaitForCompletion(compiling, -1);
				result = compiling.GetAwaiter().GetResult();
			}
			catch (Exception error) { return Fail(error.Message); }
			if (!string.IsNullOrEmpty(result.WarningText)) Console.Error.WriteLine(result.WarningText);
			if (result.AssemblyBytes == null) return Fail(result.ErrorText);
			lock (gate)
			{
				if (version != generation) continue;
				if (loading) requestFailure = "another module is being loaded; wait until its dependencies have loaded.";
				else loading = true;
			}
			if (requestFailure != null) return Fail(requestFailure);
			Type program, entry;
			try
			{
				var assembly = Assembly.Load(result.AssemblyBytes);
				var dependencies = request.Import.Assemblies.Select(item => item.Assembly).ToArray();
				AssemblyLoadContext.GetLoadContext(assembly).Resolving += (_, requested) =>
					dependencies.FirstOrDefault(dependency => AssemblyName.ReferenceMatchesDefinition(requested, dependency.GetName()));
				program = assembly.GetType(request.Import.Namespace + "." + Keywords.MainClassName, throwOnError: true);
				if (assembly.GetManifestResourceInfo(Keysharp.Internals.Os.PackageManifest.ResourceName) != null
					&& !Keysharp.Internals.Os.NuGetPackageLoader.Load(assembly, ErrorMode.Return)) return Script.DefaultObject;
				lock (gate)
				{
					var added = FindModules(program).ToArray();
					foreach (var type in added)
						if (type.GetCustomAttribute<ModuleExtensionAttribute>() is { } extension)
							extensions[type] = Canonical(extension.Module);
					assemblies.Add((assembly, result.AssemblyBytes));
					programs = [.. programs, program];
					modules = [.. modules, .. added];
					script.AppendSources(program);
					RecordFiles(added);
					script.Vars.AddImportedModules(added);
					generation++;
					if (!files.TryGetValue(file, out entry)) throw new InvalidDataException("The imported program has no entry module.");
					entry = Descendant(entry, segments);
				}
			}
			finally { lock (gate) loading = false; }
			try { program.GetMethod(Keywords.AutoExecSectionName).Invoke(null, null); }
			catch (TargetInvocationException error) when (error.InnerException != null)
			{
				ExceptionDispatchInfo.Capture(error.InnerException).Throw();
			}
			return entry == null ? Fail($"module not found: {name}") : script.Vars.ModuleObject(Canonical(entry));
		}
	}

	private (Type Loaded, string File, string[] Segments) Resolve(string name, Type caller, string callerFile)
	{
		var (head, segments) = ModulePaths.SplitSpecifier(name);
		var root = files.GetValueOrDefault(callerFile ?? "") ?? caller;
		while (root?.DeclaringType is { } parent && Script.IsModule(parent)) root = parent;
		var named = head.Equals("__Main", StringComparison.OrdinalIgnoreCase) ? MainModule
			: head.Length == 0 || head.Equals("__Init", StringComparison.OrdinalIgnoreCase) ? root
			: head.Equals("AHK", StringComparison.OrdinalIgnoreCase) ? modules.FirstOrDefault(type => type.Name == "AHK") ?? typeof(Ahk)
			: Child(root, head) ?? Reflections.BuiltinModules.FirstOrDefault(type => Module.QualifiedName(type).Equals(head, StringComparison.OrdinalIgnoreCase));
		if (named != null) return (Descendant(named, segments), null, segments);
		head = ModulePaths.NormalizeSeparators(head);
		if (head.EndsWith(".cks", StringComparison.OrdinalIgnoreCase) || head.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
			return (null, null, segments);
		foreach (var directory in ModulePaths.SearchDirectories(false, ScriptDirectory, callerFile, ScriptPath))
			foreach (var candidate in ModulePaths.FileCandidates(directory, head))
			{
				var file = Path.GetFullPath(candidate);
				if (files.TryGetValue(file, out var loaded)) return (Descendant(loaded, segments), null, segments);
				if (File.Exists(file)) return (null, file, segments);
			}
		return (null, null, segments);
	}

	private Type Child(Type parent, string name) => parent == null ? null : modules.Concat(Reflections.BuiltinModules)
		.FirstOrDefault(type => (Canonical(type.DeclaringType) == Canonical(parent)
			|| Canonical(parent) == MainModule && type.DeclaringType == script.ProgramType && !type.IsDefined(typeof(ModuleFileAttribute), false))
			&& (Script.GetUserDeclaredName(type) ?? type.Name).Split(':')[^1].Equals(name, StringComparison.OrdinalIgnoreCase));

	private Type Descendant(Type parent, string[] segments)
	{
		foreach (var segment in segments) if ((parent = Child(parent, segment)) == null) break;
		return parent;
	}

	private void RecordFiles(IEnumerable<Type> added)
	{
		foreach (var type in added)
			if (type.GetCustomAttribute<ModuleFileAttribute>() is { Path.Length: > 0 } file)
				files.TryAdd(Path.GetFullPath(Path.Combine(ScriptDirectory, file.Path)), type);
	}

	private static IEnumerable<Type> FindModules(Type program)
	{
		foreach (var type in program.GetNestedTypes(BindingFlags.Public))
			if (Script.IsModule(type))
			{
				yield return type;
				foreach (var nested in FindModules(type)) yield return nested;
			}
	}

	private (Assembly Assembly, byte[] Image)[] OriginalAssemblies()
	{
		for (var i = 0; i < assemblies.Count; i++)
		{
			var (assembly, image) = assemblies[i];
			if (image != null) continue;
			image = string.IsNullOrEmpty(assembly.Location) ? Keysharp.Internals.Os.DeploymentPaths.CarriedProgram(assembly)
				: File.ReadAllBytes(assembly.Location);
			if (image == null) throw new InvalidDataException($"The original image of {assembly.GetName().Name} is unavailable.");
			using var pe = new PEReader(new MemoryStream(image));
			var metadata = pe.GetMetadataReader();
			if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != assembly.ManifestModule.ModuleVersionId)
				throw new InvalidDataException($"{assembly.GetName().Name} is no longer the program that runs.");
			assemblies[i] = (assembly, image);
		}
		return assemblies.ToArray();
	}

	private static object Fail(string message) => Errors.ErrorOccurred(message?.StartsWith("Module.Import:", StringComparison.Ordinal) == true
		? message : "Module.Import: " + message);
}
