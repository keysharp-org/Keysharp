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
		/// A compiled artifact an import selected: its pinned graph and its instances. The artifact is closed, so its
		/// modules are bound from their interfaces and never lowered, and its instances join the request's graph unchanged.
		/// </summary>
		internal sealed class SealedArtifact
		{
			public string Path;
			public string DisplayName;
			public CompiledUnitGraph Graph;
			public SealedInstance[] Instances;
			// The files the artifact's own code installs, which the artifact embedded, and its pinned package manifest.
			public IReadOnlyDictionary<string, byte[]> Files;
			public Keysharp.Internals.Os.PackageManifest Packages;
		}

		/// <summary>An imported artifact's package manifest, which joins the application's packages, and where it was read.</summary>
		internal IEnumerable<(string Artifact, Keysharp.Internals.Os.PackageManifest Packages)> SealedPackages =>
			_sealedArtifacts.Values.Where(artifact => artifact.Packages != null).Select(artifact => (artifact.Path, artifact.Packages));

		/// <summary>
		/// One instance of a sealed artifact, as the request's graph takes it: the code names this request gives its modules,
		/// in descriptor order, its source metadata as an importer presents it, and the embedded files its code installs,
		/// those of the artifact that compiled it.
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
		}

		private const string CompiledArtifactExtension = ".cks";
		private const string ProgramTypePrefix = Keywords.MainNamespaceName + ".Program+";

		private readonly Dictionary<string, SealedArtifact> _sealedArtifacts = new(SourcePathComparer);
		private readonly List<ModuleInfo> _sealedModules = [];
		// Each sealed instance's modules, in descriptor order.
		private readonly Dictionary<SealedInstance, ModuleInfo[]> _sealedInstanceModules = new(ReferenceEqualityComparer.Instance);
		private int _sealedTopNumber;
		// Imports whose selected artifact was reported unusable, which are not reported again as missing.
		private readonly HashSet<ImportDirective> _unusableArtifactImports = [];

		private static bool IsCompiledArtifact(string file) => file.EndsWith(CompiledArtifactExtension, StringComparison.OrdinalIgnoreCase);

		/// <summary>
		/// The root module of the artifact at <paramref name="file"/>, read without loading or running any of it. A
		/// selected artifact that cannot be used is an error: it is never rebuilt from neighboring source.
		/// </summary>
		private ModuleInfo LoadSealedArtifact(string file, string specifier, ImportDirective import)
		{
			if (_sealedArtifacts.TryGetValue(file, out var loaded)) return SealedRoot(loaded);
			// Its code exists only as an image compiled against its canonical identity, which a project can neither
			// reference nor rebuild.
			if (_output == ScriptCompilationOutput.CSharpProject)
			{
				Diag($"{NodeAnchor(import)}#Import: a C# project cannot be exported from a script that imports a compiled module "
					+ $"('{specifier}', {System.IO.Path.GetFileName(file)}). Import the module's source instead.");
				_unusableArtifactImports.Add(import);
				return null;
			}
			var artifact = new SealedArtifact { Path = file, DisplayName = System.IO.Path.GetFileNameWithoutExtension(file) };
			try
			{
				var payload = CompiledArtifactReader.Read(file, CompiledUnitFormat.MaximumArtifactBytes, CompiledUnitFormat.MaximumArtifactBytes, name =>
						name.StartsWith(AppManifest.FileResourcePrefix, StringComparison.Ordinal) || name == Keysharp.Internals.Os.PackageManifest.ResourceName)
					?? throw new System.IO.InvalidDataException("the file is not a compiled Keysharp artifact.");
				var graph = CompiledUnitFormat.Unpack(payload.Payload);
				artifact.Graph = graph;
				artifact.Files = payload.Resources.Where(resource => resource.Key != Keysharp.Internals.Os.PackageManifest.ResourceName)
					.ToDictionary(StringComparer.Ordinal);
				if (payload.Resources.TryGetValue(Keysharp.Internals.Os.PackageManifest.ResourceName, out var packages))
					artifact.Packages = Keysharp.Internals.Os.PackageManifest.Read(System.Text.Encoding.UTF8.GetString(packages))
						?? throw new System.IO.InvalidDataException("its package manifest is invalid.");
				artifact.Instances = [.. graph.Instances.Select((_, index) => new SealedInstance { Artifact = artifact, Index = index })];
				foreach (var instance in artifact.Instances)
				{
					instance.Source = ImportedSource(instance);
					CreateSealedModules(instance);
				}
			}
			catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException
				or ArgumentException or NotSupportedException or OverflowException or FormatException or BadImageFormatException)
			{
				Diag($"{NodeAnchor(import)}#Import: cannot use compiled module '{specifier}' ({System.IO.Path.GetFileName(file)}): {error.Message}");
				_unusableArtifactImports.Add(import);
				return null;
			}
			_sealedArtifacts.Add(file, artifact);
			foreach (var instance in artifact.Instances)
				foreach (var module in _sealedInstanceModules[instance])
					BindSealedModule(instance, module);
			return SealedRoot(artifact);
		}

		// The artifact's entry module, which an import of the file names.
		private ModuleInfo SealedRoot(SealedArtifact artifact) => SealedModule(artifact, artifact.Graph.Schedule.Entry);

		// A module of the artifact's graph, addressed as its own schedule addresses it.
		private ModuleInfo SealedModule(SealedArtifact artifact, GraphModuleReference module) =>
			SealedModuleAt(artifact.Instances[module.InstanceIndex], -1, module.ModuleSlot);

		/// <summary>
		/// An instance's source metadata as an importer presents it, which this request records once for the instance: its
		/// files beside the artifact and recorded as this request records its own, and the artifact's entry module named
		/// after the artifact, which is a library here and not the application.
		/// </summary>
		private SourceMetadata ImportedSource(SealedInstance instance)
		{
			var source = instance.Instance.Source;
			var names = source.ModuleNames;
			var entry = instance.Artifact.Graph.Schedule.Entry;
			if (entry.InstanceIndex == instance.Index)
			{
				var type = instance.Unit.Descriptor.Modules.First(module => module.Address.ModuleSlot == entry.ModuleSlot).Address.TypeName;
				names = [.. names.Where(name => name.TypeName != type), new ModuleSourceName { TypeName = type, Name = instance.Artifact.DisplayName }];
			}
			return source with { Files = SealedFiles(instance.Artifact.Path, source.Files), ModuleNames = names };
		}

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
				};
				if (cut < 0)
				{
					module.ClassName = "__KSSealed_" + _sealedTopNumber++;
					module.Group = new ModuleGroup { Path = instance.Artifact.Path, Sealed = instance, Root = module };
				}
				else
				{
					module.Enclosing = byType.GetValueOrDefault(typeName[..(ProgramTypePrefix.Length + cut)])
						?? throw new System.IO.InvalidDataException($"Module type '{typeName}' has no enclosing module.");
					module.Group = module.Enclosing.Group;
					module.ClassName = Escape(path[(cut + 1)..]);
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

		// A metadata name as the identifier the lowerer writes for it, which binds that same name.
		private static string Escape(string identifier) => NameMangler.Escape(identifier);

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
				CompiledNameKind.Function => ExportK.Function,
				CompiledNameKind.Class => ExportK.Type,
				CompiledNameKind.Module => ExportK.Module,
				_ => ExportK.Variable
			};
			var moduleValue = name.ModuleValue == null ? null
				: name.ModuleValue.External is { } externalModule ? (ExternalMember(externalModule) is Type type ? new ModuleSource(BuiltinType: type) : null)
				: new ModuleSource(SealedModuleAt(instance, name.ModuleValue.Script.UnitSlot, name.ModuleValue.Script.ModuleSlot));
			if (name.Target.External is { } external)
			{
				if (ExternalMember(external) is not { } member) return null;
				return BuiltinBindingTarget(member) with { ImportedModule = moduleValue ?? BuiltinBindingTarget(member).ImportedModule };
			}
			var target = name.Target.Script;
			var owner = SealedModuleAt(instance, target.UnitSlot, target.ModuleSlot);
			var ownerPath = ModuleOwner(owner) + (target.TypePath.Length == 0 ? "" : "." + string.Join('.', target.TypePath.Split('+').Select(Escape)));
			// An alias reaches its final owner, which describes the declaration itself.
			var declared = target.Name != null && owner.Sealed.TryFind(target.Name, out var found) ? found : null;
			// The descriptor's shapes include what inline C# adds, recorded from the compilation that emitted the image.
			var shape = name.Class ?? declared?.Class;
			var callable = kind == ExportK.Function ? name.Callable ?? declared?.Callable : null;
			return new MemberBinding(ownerPath, target.MemberName == null ? null : Escape(target.MemberName),
				Enum.Parse<ModuleBindingKind>(name.Storage), kind, target.Name ?? name.Name, name.ReadOnlyKind, owner,
				Inline: (declared ?? name).Provenance == CompiledNameProvenance.Inline, ImportedModule: moduleValue,
				SealedClass: shape, SealedClassType: shape == null ? null
					: ModuleOwner(owner) + "." + string.Join('.', shape.TypePath.Split('+').Select(Escape)),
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
		internal IReadOnlyDictionary<string, ClassDeclarationSyntax> BuildImport(CompiledUnitGraph host, GraphModuleReference ahk, string moduleName, string importer, string scriptPath, string includeDir, IEnumerable<string> defines)
		{
			var rendering = t_rendering;
			t_rendering = this;
			try
			{
				_scriptPath = scriptPath ?? "*";
				_output = ScriptCompilationOutput.InMemory;
				_defines = defines;
				_inlineDefines = [.. defines ?? []];
				_staticFieldSink = _fieldDecls;
				_includeDir = includeDir;
				_declarationContext = new ModuleDeclarationContext(MainScriptPath);
				LoadHost(host, ahk);

				// The import resolves as a directive of the importing file would, so what is reached from there is reused.
				var importerFile = string.IsNullOrEmpty(importer) || importer == "*" ? null : System.IO.Path.GetFullPath(importer);
				var importerModule = importerFile != null && _hostFiles.TryGetValue(importerFile, out var loaded) ? loaded : null;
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
			finally
			{
				t_rendering = rendering;
			}
		}

		/// <summary>
		/// Binds every module of the application's graph, which leads this request's graph unchanged so its instances keep
		/// the places the application loaded them at. A group's root file identifies its module, and the application's own
		/// file its entry module.
		/// </summary>
		private void LoadHost(CompiledUnitGraph graph, GraphModuleReference ahk)
		{
			var artifact = new SealedArtifact { Path = MainScriptPath ?? "*", Graph = graph, Files = graph.Application.Resources };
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
			// A module an earlier import reopened has that import's declarations among its names.
			foreach (var instance in artifact.Instances)
				foreach (var module in _sealedInstanceModules[instance].Where(module => module.Sealed.Extends != null))
				{
					var extends = module.Sealed.Extends;
					var reopened = module.Extends = SealedModuleAt(instance, extends.UnitSlot, extends.ModuleSlot);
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
			IdentifyFiles(artifact, root);
			// A section reopening a module reads its hotstrings as that module's code would after its last section.
			foreach (var module in _sealedModules.Where(module => module.Group.Sealed.Artifact == artifact))
				_declarationContext.ResumeHotstringOptions(DeclarationKey(module), module.Sealed.HotstringOptions);
		}

		private void IdentifyFiles(SealedArtifact artifact, string root)
		{
			void Identify(ModuleInfo module, string file)
			{
				module.Group.Path = file;
				foreach (var member in _sealedModules.Where(member => member.Group == module.Group))
					member.Dir = System.IO.Path.GetDirectoryName(file);
				_hostFiles.TryAdd(file, module);
			}
			if (MainScriptPath != null) Identify(_hostEntry, System.IO.Path.GetFullPath(MainScriptPath));
			foreach (var instance in artifact.Instances)
			{
				foreach (var (group, path) in ModulePaths.GroupFiles(instance.Instance.Source, root))
					if (_sealedInstanceModules[instance].FirstOrDefault(module => module.Sealed.Address.TypeName == ProgramTypePrefix + ModulePaths.FileModuleName(group)) is { } file)
						Identify(file, path);
			}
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
			reopened = _reopened[compiled] = new ModuleInfo
			{
				Name = compiled.Name, Extends = compiled, IsAhk = compiled.IsAhk, Enclosing = group.Root, Group = group,
				// Unlike a module's own name, which classes nested in one parent never share, this one can repeat a sibling's.
				ClassName = "__KSReopened_" + _reopened.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
				Dir = System.IO.Path.GetDirectoryName(group.Path) ?? _includeDir, Compat = compiled.Compat, CompatSet = true,
			};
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

		/// <summary>
		/// The parse context's key for <paramref name="module"/>'s declaration state, which sections reopening it share.
		/// AHK's and the application file's modules are keyed by that file, any other by its own.
		/// </summary>
		private ModuleDeclarationKey DeclarationKey(ModuleInfo module)
		{
			if (module.Extends != null) return DeclarationKey(module.Extends);
			static string File(string path) => string.IsNullOrEmpty(path) || path == "*" ? "*" : System.IO.Path.GetFullPath(path);
			if (module.IsAhk) return new(File(MainScriptPath), "AHK");
			var mainFile = module.Group == (IsImport ? _hostEntry?.Group : _mainGroup);
			return new(File(mainFile ? MainScriptPath : module.Group.Path), module == module.Group.Root ? "" : module.Name);
		}

		/// <summary>The #Hotstring options <paramref name="module"/>'s code ends with, as its interface records them.</summary>
		private string FinalHotstringOptions(ModuleInfo module) => _declarationContext?.RecordHotstringOptions(DeclarationKey(module));

		/// <summary>The application's module that a resolved file is, or null. An import finds it whether or not the file is
		/// still on disk.</summary>
		private ModuleInfo HostModule(string file) => IsImport ? _hostFiles.GetValueOrDefault(file) : null;
	}
}
