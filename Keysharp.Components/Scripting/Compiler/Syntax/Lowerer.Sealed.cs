using System.Collections.Generic;
using System.Linq;
using Keysharp.Components.Scripting;
using Keysharp.Internals.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		/// <summary>
		/// A compiled artifact, loaded host or cached source graph, bound from its interfaces without lowering its code.
		/// </summary>
		internal sealed class SealedArtifact
		{
			public string Path;
			public CompiledUnitGraph Graph;
			public SealedInstance[] Instances;
			public IReadOnlyDictionary<string, byte[]> Files;
			// The package manifest the artifact was compiled with.
			public Keysharp.Internals.Os.PackageManifest Packages;
			// The running program a run-time import is compiled into, whose own unit keeps the name its file has.
			public bool IsRunning;
			public bool IsCachedSource;
		}

		/// <summary>An imported artifact's package manifest, which joins the application's packages, and where it was read.</summary>
		internal IEnumerable<(string Artifact, Keysharp.Internals.Os.PackageManifest Packages)> SealedPackages =>
			_sealedArtifacts.Values.Where(artifact => artifact.Packages != null).Select(artifact => (artifact.Path, artifact.Packages));

		/// <summary>
		/// One instance of a sealed artifact, as the request's graph takes it: the code names this request gives its modules,
		/// in descriptor order, and its source metadata as an importer presents it.
		/// </summary>
		internal sealed class SealedInstance
		{
			public SealedArtifact Artifact;
			public int Index;
			public string[] ModuleNames;
			public SourceMetadata Source;
			public UnitInstance Instance => Artifact.Graph.Instances[Index];
			public CompiledUnit Unit => Artifact.Graph.GetUnit(Instance.CodeId);
			public IReadOnlyDictionary<string, byte[]> Assets => Instance.AssetScope < 0 ? Artifact.Files : Artifact.Graph.AssetScopes[Instance.AssetScope];
			/// <summary>The merged image holding the instance's code, which a class compiled against it is compiled against, or null.</summary>
			public MergedImage Merged => Artifact.Graph.Merged.FirstOrDefault(image => image.Instances.Contains(Index));
			private string imageHash;
			/// <summary>What the image's content is, by which a class compiled against it keys that base: no claim of the file's.
			/// A merged image's is its content and the instance's place in it.</summary>
			public string ImageHash => imageHash ??= Merged is { } merged
				? Hash(merged.CodeImage) + ":" + Array.IndexOf(merged.Instances, Index).ToString(CultureInfo.InvariantCulture)
				: Hash(Unit.CodeImage) + ":" + Unit.GapOffset.ToString(CultureInfo.InvariantCulture) + ":" + Unit.GapLength.ToString(CultureInfo.InvariantCulture);
			// One merged image holds many instances, so its hash is computed once.
			private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string> hashes = new();
			private static string Hash(byte[] image) => hashes.GetValue(image, static bytes => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
		}

		private const string ProgramTypePrefix = Keywords.MainClassName + "+";

		private readonly Dictionary<string, SealedArtifact> _sealedArtifacts = new(SourcePathComparer);
		private readonly List<ModuleInfo> _sealedModules = [];
		// Each sealed instance's modules, in descriptor order.
		private readonly Dictionary<SealedInstance, ModuleInfo[]> _sealedInstanceModules = new(ReferenceEqualityComparer.Instance);
		private int _sealedTopNumber;
		// Rejected imports are not reported again as missing.
		private readonly HashSet<ImportDirective> _unusableImports = [];

		private ModuleInfo LoadSealedArtifact(string file, string specifier, ImportDirective import)
		{
			if (_sealedArtifacts.TryGetValue(file, out var loaded)) return SealedRoot(loaded);
			if (_output == ScriptCompilationOutput.CSharpProject)
			{
				Diag($"{NodeAnchor(import)}#Import: a script that imports a compiled module ('{specifier}', {System.IO.Path.GetFileName(file)}) "
					+ "cannot be transpiled to a C# project. Import the module's source instead.");
				_unusableImports.Add(import);
				return null;
			}
			var artifact = new SealedArtifact { Path = file };
			try
			{
				if (new FileInfo(file).Length > CompiledUnitFormat.MaximumArtifactBytes)
					throw new InvalidDataException("the compiled artifact exceeds the size limit.");
				var bytes = CompileInputs.ReadAllBytes(file);
				if (bytes.Length > CompiledUnitFormat.MaximumArtifactBytes)
					throw new InvalidDataException("the compiled artifact exceeds the size limit.");
				var payload = CompiledArtifactReader.Read(bytes, file, name =>
					name.StartsWith(AppManifest.FileResourcePrefix, StringComparison.Ordinal) || name == PackageManifest.ResourceName)
					?? throw new InvalidDataException("the file is not a compiled Keysharp artifact.");
				var graph = CompiledUnitFormat.Unpack(payload.Payload);
				if (graph.Units.Any(unit => unit.Descriptor.Modules.Any(module => module.Names.IsDefault)))
					throw new InvalidDataException("the file is not a compiled Keysharp artifact.");
				// The carrying program's image omits resource data already held by the graph and its file tables.
				artifact.Graph = CompiledUnitFormat.Validate(graph with
				{
					Units = [.. graph.Units.Select(unit => unit.IsCarrier ? payload.Unit with { Descriptor = unit.Descriptor } : unit)],
				});
				artifact.Files = payload.Resources.Where(resource => resource.Key != PackageManifest.ResourceName).ToDictionary(StringComparer.Ordinal);
				if (payload.Resources.TryGetValue(PackageManifest.ResourceName, out var packages))
					artifact.Packages = PackageManifest.Read(System.Text.Encoding.UTF8.GetString(packages))
						?? throw new InvalidDataException("its package manifest is invalid.");
				artifact.Instances = [.. graph.Instances.Select((_, index) => new SealedInstance { Artifact = artifact, Index = index })];
				foreach (var instance in artifact.Instances)
				{
					instance.Source = ImportedSource(instance);
					CreateSealedModules(instance);
				}
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
				or ArgumentException or NotSupportedException or OverflowException or FormatException or BadImageFormatException)
			{
				Diag($"{NodeAnchor(import)}#Import: cannot use compiled module '{specifier}' ({System.IO.Path.GetFileName(file)}): {error.Message}");
				_unusableImports.Add(import);
				return null;
			}
			_sealedArtifacts.Add(file, artifact);
			foreach (var instance in artifact.Instances)
				foreach (var module in _sealedInstanceModules[instance])
					BindSealedModule(instance, module);
			return SealedRoot(artifact);
		}

		private SourceMetadata ImportedSource(SealedInstance instance)
		{
			var artifact = instance.Artifact;
			var source = instance.Instance.Source;
			var names = source.ModuleNames;
			var entry = artifact.Graph.Schedule.Entry;
			var entryFile = -1;
			if (entry.InstanceIndex == instance.Index)
			{
				var type = instance.Unit.Descriptor.Modules.First(module => module.Address.ModuleSlot == entry.ModuleSlot).Address.TypeName;
				names = [.. names.Where(name => name.TypeName != type), new ModuleSourceName { TypeName = type, Name = System.IO.Path.GetFileNameWithoutExtension(artifact.Path) }];
				var roots = instance.Unit.Descriptor.Modules.Where(module => module.Name == null && !module.Address.TypeName.AsSpan(ProgramTypePrefix.Length).Contains('+')).ToArray();
				var group = Array.FindIndex(roots, module => type == module.Address.TypeName || type.StartsWith(module.Address.TypeName + "+", StringComparison.Ordinal));
				if (group >= 0) entryFile = source.GroupFiles[group];
			}
			var directory = System.IO.Path.GetDirectoryName(artifact.Path);
			var outputDirectory = _outputDirectory ?? _includeDir;
			return source with
			{
				ModuleNames = names,
				Warnings = [.. source.Warnings.Where(warning => !warning.GraphDependent)],
				Files = [.. source.Files.Select((file, index) =>
				{
					var physical = index == entryFile || file.LineFile.Length == 0 ? artifact.Path : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.LineFile));
					var lookup = index == entryFile || file.LookupPath.Length == 0 ? physical : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.LookupPath));
					return file with
					{
						LineFile = OutputLineFile(physical) ?? System.IO.Path.GetFileName(physical),
						LookupPath = _output == ScriptCompilationOutput.InMemory || string.IsNullOrEmpty(outputDirectory) ? lookup
							: System.IO.Path.GetRelativePath(outputDirectory, lookup).Replace('\\', '/'),
					};
				})],
			};
		}

		// The artifact's entry module, which an import of the file names.
		private ModuleInfo SealedRoot(SealedArtifact artifact) => SealedModule(artifact, artifact.Graph.Schedule.Entry);

		// A module of the artifact's graph, addressed as its own schedule addresses it.
		private ModuleInfo SealedModule(SealedArtifact artifact, GraphModuleReference module) =>
			SealedModuleAt(artifact.Instances[module.InstanceIndex], -1, module.ModuleSlot);

		/// <summary>
		/// Rebuilds an instance's modules as their source declared them. Each top-level module class is a file's initial
		/// module and the root of its own group: an instance of a cycle holds several. A module declared directly in a
		/// group's root is one of that group's names, however it was declared; a deeper one is found only through its parent.
		/// </summary>
		private void CreateSealedModules(SealedInstance instance)
		{
			var descriptor = instance.Unit.Descriptor;
			var modules = _sealedInstanceModules[instance] = new ModuleInfo[descriptor.Modules.Length];
			var byType = new Dictionary<string, ModuleInfo>(StringComparer.Ordinal);
			var dir = System.IO.Path.GetDirectoryName(instance.Artifact.Path);
			// Enclosing modules first, so a nested module finds its parent.
			foreach (var (iface, index) in descriptor.Modules.Select((iface, index) => (iface, index))
				.OrderBy(entry => entry.iface.Address.TypeName.Count(c => c == '+')))
			{
				var typeName = iface.Address.TypeName;
				if (!typeName.StartsWith(ProgramTypePrefix, StringComparison.Ordinal))
					throw new System.IO.InvalidDataException($"Module type '{typeName}' is not a generated module.");
				var path = typeName[ProgramTypePrefix.Length..];
				var cut = path.LastIndexOf('+');
				var module = new ModuleInfo
				{
					Dir = dir,
					Sealed = iface,
					Compat = Semver.SemVersion.Parse(iface.Compatibility, Semver.SemVersionStyles.Any),
					Warn = RecordedWarnings(instance.Source, typeName),
				};
				if (cut < 0)
				{
					module.ClassName = Keywords.InternalPrefix + "Sealed_" + _sealedTopNumber++;
					module.Group = new ModuleGroup { Path = instance.Artifact.Path, Sealed = instance, Root = module };
				}
				else
				{
					module.Enclosing = byType.GetValueOrDefault(typeName[..(ProgramTypePrefix.Length + cut)])
						?? throw new System.IO.InvalidDataException($"Module type '{typeName}' has no enclosing module.");
					module.Group = module.Enclosing.Group;
					module.ClassName = NameMangler.Escape(path[(cut + 1)..]);
					var leaf = LeafName(iface.Name ?? path[(cut + 1)..]);
					var siblings = module.Enclosing == module.Group.Root ? module.Group.Names : module.Enclosing.Nested;
					// Sections reopening another module are found through that module, never by a name of their own.
					if (iface.Extends == null && !siblings.TryAdd(leaf, module))
						throw new System.IO.InvalidDataException($"Compiled module '{iface.Name}' repeats a name of its parent.");
				}
				module.Name = iface.Name ?? instance.Source.ModuleNames.FirstOrDefault(name => name.TypeName == typeName)?.Name ?? path;
				byType[typeName] = module;
				modules[index] = module;
				_sealedModules.Add(module);
			}
			instance.ModuleNames = [.. modules.Select(module => module.CodeName)];
		}

		private static string LeafName(string name) => name[(name.LastIndexOf(':') + 1)..];

		private ModuleInfo SealedModuleAt(SealedInstance instance, int unitSlot, int moduleSlot)
		{
			var owner = unitSlot == -1 ? instance : instance.Artifact.Instances[instance.Instance.Bindings[unitSlot]];
			var descriptor = owner.Unit.Descriptor;
			for (var index = 0; index < descriptor.Modules.Length; index++)
				if (descriptor.Modules[index].Address.ModuleSlot == moduleSlot) return _sealedInstanceModules[owner][index];
			throw new System.IO.InvalidDataException($"Compiled module slot {moduleSlot} of unit slot {unitSlot} does not exist.");
		}

		// Every name the compiled module has is bound already; an importer can neither add one nor change a binding.
		private void BindSealedModule(SealedInstance instance, ModuleInfo module)
		{
			foreach (var name in module.Sealed.Names)
			{
				if (SealedBinding(instance, name) is not { } binding)
				{
					Diag($"#Import: compiled module '{module.Name}' binds '{name.Name}' to a member this runtime does not have.");
					continue;
				}
				module.Bindings[name.Name] = binding;
				if (name.IsWildcardExport)
				{
					module.ExportNames.Add(name.Name);
					module.Exports[name.Name] = binding.Kind;
				}
			}
		}

		private MemberBinding SealedBinding(SealedInstance instance, CompiledModuleName name)
		{
			var kind = name.Kind switch
			{
				CompiledNameKind.Function => ExportKind.Function,
				CompiledNameKind.Class => ExportKind.Type,
				CompiledNameKind.Module => ExportKind.Module,
				_ => ExportKind.Variable
			};
			var moduleValue = name.ModuleValue == null ? null
				: name.ModuleValue.External is { } externalModule ? (ExternalMember(externalModule) is Type type ? new ModuleSource(BuiltinType: type) : null)
				: new ModuleSource(SealedModuleAt(instance, name.ModuleValue.Script.UnitSlot, name.ModuleValue.Script.ModuleSlot));
			if (name.Target.External is { } external)
			{
				if (ExternalMember(external) is not { } member) return null;
				var binding = BuiltinBindingTarget(member);
				return moduleValue == null ? binding : binding with { ImportedModule = moduleValue };
			}
			var target = name.Target.Script;
			var owner = SealedModuleAt(instance, target.UnitSlot, target.ModuleSlot);
			var ownerPath = ModuleOwner(owner) + (target.TypePath.Length == 0 ? "" : "." + string.Join('.', target.TypePath.Split('+').Select(NameMangler.Escape)));
			// An alias reaches its final owner, which describes the declaration itself.
			var declared = target.Name != null && owner.Sealed.TryFind(target.Name, out var found) ? found : null;
			// The descriptor's shapes include what inline C# adds, recorded from the compilation that emitted the image.
			var shape = name.Class ?? declared?.Class;
			var callable = kind == ExportKind.Function ? name.Callable ?? declared?.Callable : null;
			return new MemberBinding(ownerPath, target.MemberName == null ? null : NameMangler.Escape(target.MemberName),
				Enum.Parse<ModuleBindingKind>(name.Storage), kind, target.Name ?? name.Name, name.ReadOnlyKind, owner,
				Inline: (declared ?? name).Provenance == CompiledNameProvenance.Inline, ImportedModule: moduleValue,
				SealedClass: shape, SealedClassType: shape == null ? null
					: ModuleOwner(owner) + "." + string.Join('.', shape.TypePath.Split('+').Select(NameMangler.Escape)),
				SealedCallable: callable);
		}


		// A Keysharp or framework member a compiled module re-exports, found in this process.
		private static System.Reflection.MemberInfo ExternalMember(CompiledExternalMember external)
		{
			var type = Type.GetType(external.TypeName + ", " + external.AssemblyName, throwOnError: false);
			if (type == null || external.MemberName == null) return type;
			return Script.IsModule(type) ? FindModuleMember(type, external.MemberName)
				: type.GetMember(external.MemberName, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).FirstOrDefault();
		}

		/// <summary>
		/// Adds the selected artifacts' startup and declaration schedules to this request's, rebased to its modules. The
		/// capabilities, persistence and operators of their units are in their descriptors.
		/// </summary>
		private IEnumerable<string> ApplySealedSchedules()
		{
			var declarations = new List<string>();
			foreach (var artifact in _sealedArtifacts.Values)
			{
				var schedule = artifact.Graph.Schedule;
				foreach (var module in schedule.Startup)
					_startupModules.Add(SealedModule(artifact, module).CodeName);
				declarations.AddRange(schedule.Declarations.Select(module => SealedModule(artifact, module).CodeName));
			}
			return declarations;
		}

		// The running application a run-time import is compiled into. Its modules are bound from their interfaces as a
		// compiled artifact's are, a loaded file stands for its module, and __Main is the application's entry module.
		private ModuleInfo _hostEntry;
		private readonly Dictionary<string, ModuleInfo> _hostFiles = new(SourcePathComparer);
		private ModuleInfo _importedModule;

		private bool IsImport => _hostEntry != null;

		/// <summary>
		/// Lowers the modules <paramref name="moduleName"/> brings into the running application <paramref name="host"/>,
		/// resolved as an <c>#Import</c> in <paramref name="importer"/> would be, or returns null when it has errors. The
		/// application's modules are not lowered again; an import that names one of them lowers nothing.
		/// </summary>
		internal IReadOnlyDictionary<string, ClassDeclarationSyntax> BuildImport(CompiledUnitGraph host, GraphModuleReference ahk, GraphModuleReference caller, string moduleName, string importer, string scriptPath, string includeDir, IEnumerable<string> defines)
		{
			_scriptPath = scriptPath ?? "*";
			_output = ScriptCompilationOutput.InMemory;
			_defines = defines;
			_inlineDefines = [.. defines ?? []];
			_includeDir = includeDir;
			var callerModule = LoadHost(host, ahk, caller);

			// Runtime imports use the caller's module context, starting file lookup in the calling source file's directory.
			var importerFile = string.IsNullOrEmpty(importer) || importer == "*" ? null : System.IO.Path.GetFullPath(importer);
			var importerModule = callerModule ?? (importerFile != null && _hostFiles.TryGetValue(importerFile, out var loaded) ? loaded : null);
			var directive = new ImportDirective("\"" + moduleName + "\"", moduleName, null, null, quoted: true, reExport: false);
			var requester = new ModuleInfo
			{
				Name = "", Group = importerModule?.Group ?? new ModuleGroup { Path = importerFile },
				Dir = System.IO.Path.GetDirectoryName(importerFile) ?? _includeDir,
			};
			requester.AllImports.Add(directive);
			var mods = new List<ModuleInfo>();
			LoadFileModules(mods, [requester]);
			if (Diagnostics.Count > 0) return null;
			var source = ImportSource(directive);
			_importedModule = source?.Script;
			if (_importedModule == null)
			{
				Diag(source?.BuiltinType != null || source?.IsAhk == true ? $"Module.Import: '{moduleName}' is a built-in module."
					: $"Module.Import: module not found: {moduleName}");
				return null;
			}
			// The imported file holds the request's own code, so it is planned as an application's file is.
			_mainGroup = _importedModule.Group.Sealed == null ? _importedModule.Group : null;
			return LowerModules(mods);
		}

		/// <summary>
		/// Binds every module of the application's graph, which leads this request's graph unchanged so its instances keep
		/// the places the application loaded them at. A group's root file identifies its module, and the application's own
		/// file its entry module.
		/// </summary>
		private ModuleInfo LoadHost(CompiledUnitGraph graph, GraphModuleReference ahk, GraphModuleReference caller)
		{
			var artifact = new SealedArtifact
			{
				Path = MainScriptPath ?? "*", Graph = graph, IsRunning = true,
				Files = graph.Application.Resources.Where(resource => resource.Key.StartsWith(AppManifest.FileResourcePrefix, StringComparison.Ordinal))
					.ToDictionary(StringComparer.Ordinal),
			};
			if (graph.Application.Resources.TryGetValue(Keysharp.Internals.Os.PackageManifest.ResourceName, out var packages))
				artifact.Packages = Keysharp.Internals.Os.PackageManifest.Read(System.Text.Encoding.UTF8.GetString(packages))
					?? throw new System.IO.InvalidDataException("The running script's package manifest is invalid.");
			artifact.Instances = [.. graph.Instances.Select((instance, index) => new SealedInstance { Artifact = artifact, Index = index, Source = instance.Source })];
			foreach (var instance in artifact.Instances)
				CreateSealedModules(instance);
			_sealedArtifacts.Add(artifact.Path, artifact);
			foreach (var instance in artifact.Instances)
				foreach (var module in _sealedInstanceModules[instance])
					BindSealedModule(instance, module);

			_hostEntry = SealedRoot(artifact);
			_warnDefaultMode = graph.Application.WarningMode;
			// A module an earlier import reopened has that import's declarations among its names.
			foreach (var instance in artifact.Instances)
				foreach (var module in _sealedInstanceModules[instance].Where(module => module.Sealed.Extends != null))
				{
					var extends = module.Sealed.Extends;
					var reopened = module.Extends = SealedModuleAt(instance, extends.UnitSlot, extends.ModuleSlot);
					reopened.Warn = module.Warn;   // the settings the earlier import left it with
					foreach (var (name, child) in module.Nested) reopened.Nested.TryAdd(name, child);
					foreach (var name in module.Sealed.Names.Where(name => name.Provenance is CompiledNameProvenance.Declared
						or CompiledNameProvenance.Inline or CompiledNameProvenance.Synthetic))
						if (module.Bindings.TryGetValue(name.Name, out var binding) && reopened.Bindings.TryAdd(name.Name, binding) && name.IsWildcardExport)
						{
							reopened.ExportNames.Add(name.Name);
							reopened.Exports[name.Name] = binding.Kind;
						}
				}
			// Code imported into the application falls back to the application's AHK module, as the application's own does.
			if (ahk != null)
				(_ahkModule = SealedModule(artifact, ahk)).IsAhk = true;
			var root = System.IO.Path.GetDirectoryName(MainScriptPath) ?? _includeDir;
			IdentifyFiles(artifact, root, caller);
			return caller == null ? null : SealedModule(artifact, caller);
		}

		private void IdentifyFiles(SealedArtifact artifact, string root, GraphModuleReference caller)
		{
			void Identify(ModuleInfo module, string file, bool visible)
			{
				module.Group.Path = file;
				foreach (var member in _sealedModules.Where(member => member.Group == module.Group))
					member.Dir = System.IO.Path.GetDirectoryName(file);
				if (visible) _hostFiles.TryAdd(file, module);
			}
			var closed = new HashSet<int>();
			var preferred = new List<int>();
			var scope = caller == null ? -1 : artifact.Instances[caller.InstanceIndex].Instance.ImportScope;
			if (scope < 0 && caller != null && !artifact.Instances[caller.InstanceIndex].Instance.InheritsAhk) scope = caller.InstanceIndex;
			if (scope >= 0)
			{
				closed.Add(scope);
				preferred.Add(scope);
				for (var index = 0; index < preferred.Count; index++)
					foreach (var bound in artifact.Instances[preferred[index]].Instance.Bindings)
						if (!artifact.Instances[bound].Instance.InheritsAhk && closed.Add(bound)) preferred.Add(bound);
			}
			foreach (var index in preferred.Concat(artifact.Instances.Where(instance => instance.Instance.InheritsAhk).Select(instance => instance.Index))
				.Concat(artifact.Instances.Where(instance => !instance.Instance.InheritsAhk && !closed.Contains(instance.Index)).Select(instance => instance.Index)))
			{
				var instance = artifact.Instances[index];
				var roots = _sealedInstanceModules[instance].Where(module => module.Enclosing == null && module.Sealed.Name == null).ToArray();
				foreach (var (group, path) in ModulePaths.GroupFiles(instance.Instance.Source, root))
				{
					if (group >= roots.Length) throw new InvalidDataException("The loaded program's source group has no initial module.");
					Identify(roots[group], path, instance.Instance.InheritsAhk || closed.Contains(index) || ModulePaths.IsCompiledArtifact(path));
				}
			}
			if (MainScriptPath != null) _hostFiles.TryAdd(System.IO.Path.GetFullPath(MainScriptPath), _hostEntry);
		}

		// The module holding the reopened sections of each compiled module, and the import that gives each its names.
		private readonly Dictionary<ModuleInfo, ModuleInfo> _reopened = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<ImportDirective> _reopenImports = [];

		/// <summary>
		/// The module holding this request's sections of the compiled module <paramref name="compiled"/>. A compiled class
		/// cannot change, so they are a module of their own, whose declarations join the compiled module's names at load.
		/// </summary>
		private ModuleInfo Reopen(ModuleInfo compiled, ModuleGroup group, List<ModuleInfo> mods)
		{
			if (_reopened.TryGetValue(compiled, out var reopened)) return reopened;
			reopened = new ModuleInfo
			{
				Name = compiled.Name, Extends = compiled, IsAhk = compiled.IsAhk, Enclosing = group.Root, Group = group,
				// Unlike a module's own name, which classes nested in one parent never share, this one can repeat a sibling's.
				ClassName = Keywords.InternalPrefix + "Reopened_" + _reopened.Values.Count(module => module.Group == group).ToString(System.Globalization.CultureInfo.InvariantCulture),
				Dir = System.IO.Path.GetDirectoryName(group.Path) ?? _includeDir, Compat = compiled.Compat, CompatSet = true, Warn = compiled.Warn,
			};
			_reopened[compiled] = reopened;
			if (compiled.IsAhk) _ahkModule = reopened;
			mods.Add(reopened);
			return reopened;
		}

		/// <summary>
		/// Imports every name of a reopened compiled module into the module holding its sections, so their code uses them as
		/// the module's own code does; redeclaring one is a duplicate declaration.
		/// </summary>
		private void ImportReopenedNames(IEnumerable<ModuleInfo> modules)
		{
			foreach (var module in modules.Where(module => module.Extends != null))
			{
				var declared = CollectLocalDeclNames(module.Body);
				var names = new List<string>();
				foreach (var name in module.Extends.Bindings.Keys.Order(StringComparer.OrdinalIgnoreCase))
				{
					if (!declared.Contains(name))
						names.Add(name);
					else if (module.Body.FirstOrDefault(statement => statement is FunctionDecl function && StringComparer.OrdinalIgnoreCase.Equals(function.Name, name)
						|| statement is ClassDecl type && StringComparer.OrdinalIgnoreCase.Equals(type.Name, name)) is { } duplicate)
						Diag($"{NodeAnchor(duplicate)}Duplicate declaration: {name} is already declared by the compiled module {module.Name}.");
				}
				if (names.Count == 0) continue;
				var import = new ImportDirective("", module.Extends.Name, null, string.Join(", ", names), quoted: true, reExport: false);
				_importModules[import] = new ModuleSource(module.Extends);
				_reopenImports.Add(import);
				module.ModuleBindings.Add(import);
				module.AllImports.Add(import);
			}
		}


		/// <summary>The application's module that a resolved file is, or null. An import finds it whether or not the file is
		/// still on disk.</summary>
		private ModuleInfo HostModule(string file) => IsImport ? _hostFiles.GetValueOrDefault(file) : null;
	}
}
