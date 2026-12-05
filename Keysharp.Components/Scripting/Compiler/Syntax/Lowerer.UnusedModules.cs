using System.Collections.Generic;
using System.Linq;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		private void WarnUnusedModules(IReadOnlyList<ModuleInfo> modules)
		{
			// A compiled artifact can look up source modules from its startup code or exported members.
			if (_sealedArtifacts.Values.Any(artifact => !artifact.IsCachedSource)) return;
			var candidates = new List<(ModuleInfo Importer, ImportDirective Import, ModuleInfo Target, string Mode)>();
			var seen = new HashSet<ModuleInfo>(ReferenceEqualityComparer.Instance);
			foreach (var importer in modules)
			{
				var mode = WarningsOf(importer).Unreachable;
				if (mode == WarnOff) continue;
				foreach (var import in importer.AllImports.OrderBy(Order))
					if (ImportSource(import)?.Script is { Sealed: null } target && seen.Add(target)
						&& !StartsAtLaunch(target) && target.Body.Any(HasModuleBody)) candidates.Add((importer, import, target, mode));
			}
			if (candidates.Count == 0)
			{
				if (_projectSnapshot == null) ProjectSettings = ProjectCompilationCache.WithoutReferences(ProjectSettings);
				return;
			}

			var fileModules = modules.Select(module => module.UnitGroup).Distinct()
				.ToDictionary(group => _sourceFiles.IndexOf(group.Path ?? _scriptPath), group => group.Root);
			var referenced = new HashSet<ModuleInfo>(ReferenceEqualityComparer.Instance);
			void Reference(ModuleInfo module)
			{
				if (module != null) referenced.Add(module);
			}
			foreach (var module in modules)
			{
				var importedNames = new Dictionary<string, List<ModuleInfo>>(StringComparer.OrdinalIgnoreCase);
				var opaqueNames = DynamicModuleAliases(module);
				foreach (var import in module.AllImports)
				{
					if (ImportSource(import)?.Script is not { } target) continue;
					if (import.ReExport && target != module) Reference(target);
					void Add(string name)
					{
						if (name == null) return;
						if (!importedNames.TryGetValue(name, out var targets)) importedNames[name] = targets = [];
						targets.Add(target);
					}
					Add(import.BindingName);
					foreach (var (name, alias) in NamedImports(import.Named))
						if (name != "*") Add(alias);
				}
				ModuleSource Identity(MemberBinding binding, Node site) => binding?.Builtin switch
				{
					Type type when type == typeof(Keysharp.Runtime.Module) => new(BuiltinType: type),
					System.Reflection.PropertyInfo { DeclaringType: var owner, Name: var name } when owner == typeof(Keysharp.Builtins.Accessors)
						=> name == nameof(Keysharp.Builtins.Accessors.A_ThisModule) ? new(module)
							: name == nameof(Keysharp.Builtins.Accessors.A_FileModule) ? new(fileModules[_sourceFileModules[SiteOf(site)]]) : null,
					_ => null,
				};
				IEnumerable<ModuleSource> Objects(Expr expression)
				{
					if (expression is GroupExpr group)
					{
						foreach (var target in Objects(group.Inner)) yield return target;
					}
					else if (expression is NameExpr name)
					{
						var bound = module.Bindings.GetValueOrDefault(name.Name) ?? ResolveMemberBinding(AhkSource, name.Name);
						if ((bound?.ImportedModule ?? Identity(bound, expression)) is { } source) yield return source;
						foreach (var import in module.AllImports)
						{
							if (ImportSource(import) is not { } importedSource) continue;
							if (StringComparer.OrdinalIgnoreCase.Equals(import.BindingName, name.Name)) yield return importedSource;
							foreach (var (importedMember, alias) in NamedImports(import.Named))
								if (StringComparer.OrdinalIgnoreCase.Equals(alias, name.Name))
								{
									var importedBinding = ResolveMemberBinding(importedSource, importedMember);
									if ((importedBinding?.ImportedModule ?? Identity(importedBinding, expression)) is { } imported) yield return imported;
								}
						}
					}
					else if (expression is MemberExpr member)
						foreach (var owner in Objects(member.Target))
						{
							var binding = ResolveMemberBinding(owner, member.Name);
							if ((NestedChild(owner, member.Name) ?? binding?.ImportedModule ?? Identity(binding, expression)) is { } nestedModule) yield return nestedModule;
						}
				}
				bool OwnCall(Expr expression) => expression is GroupExpr group ? OwnCall(group.Inner)
					: expression is NameExpr name && module.Bindings.GetValueOrDefault(name.Name) is
						{ Kind: ExportKind.Function or ExportKind.Type, Module: var owner } && owner == module;
				bool ModuleControl(Expr expression, string name) => expression is GroupExpr group ? ModuleControl(group.Inner, name)
					: expression is MemberExpr member && Objects(member.Target).Any(owner =>
						ResolveMemberBinding(owner, member.Name)?.Builtin is System.Reflection.MethodInfo method
						&& method.DeclaringType == typeof(Keysharp.Runtime.Module)
						&& method.Name == name);
				bool Visit(Node node, Node parent = null, bool bootstrapCode = false)
				{
					bootstrapCode |= node is StartupDirective or FunctionDecl or ClassDecl;
					// These paths can find a module without a statically visible script name.
					if (HasDynamicModuleReference(node, opaqueNames)) return false;
					// A module object handed to other code can later reach any of its children.
					if (node is Expr expression && parent is not MemberExpr and not GroupExpr)
						foreach (var target in Objects(expression))
							if (parent is CallExpr query && ModuleControl(query.Callee, nameof(Keysharp.Runtime.Module.HasStarted))) return true;
							else if (parent is CallExpr control && ModuleControl(control.Callee, nameof(Keysharp.Runtime.Module.Start))) Reference(target.Script);
							else return false;
					// shortcut: startup may reach any function; trace its calls if warning precision needs to improve.
					if (bootstrapCode && _startupModules.Contains(module.CodeName)
						&& (node is CallExpr call && !OwnCall(call.Callee) && !ModuleControl(call.Callee, nameof(Keysharp.Runtime.Module.HasStarted))
							&& call.Args.Any(argument => argument.Value is not null and not LiteralExpr)
							|| node is AssignExpr { Target: MemberExpr or IndexExpr, Value: not LiteralExpr })) Reference(module);
					if (node is ClassDecl type && _classBases.GetValueOrDefault(type) is { } baseClass
						&& (baseClass.Module ?? OwnerModule(baseClass.Type)) is { } baseOwner && baseOwner != module) Reference(baseOwner);
					if (node is NameExpr name)
					{
						if (importedNames.TryGetValue(name.Name, out var targets))
							foreach (var target in targets)
								if (target != module) Reference(target);
						if (module.Bindings.TryGetValue(name.Name, out var binding))
						{
							var target = binding.ImportedModule?.Script ?? binding.Module;
							if (target != module) Reference(target);
						}
					}
					if (node is MemberExpr member)
					{
						foreach (var owner in Objects(member.Target))
						{
							var binding = ResolveMemberBinding(owner, member.Name);
							var nested = NestedChild(owner, member.Name);
							// Prototype methods can return a child module through a name supplied at runtime.
							if (binding == null && nested == null) return false;
							var target = binding?.ImportedModule?.Script ?? binding?.Module ?? nested?.Script;
							if (target != module) Reference(target);
						}
					}
					foreach (var child in AstChildren.Of(node))
						if (!Visit(child, node, bootstrapCode)) return false;
					return true;
				}
				if (module.Body.Any(statement => !Visit(statement))) return;
			}

			foreach (var (importer, import, target, mode) in candidates)
			{
				if (referenced.Contains(target)) continue;
				_warnings.Add(new SourceWarning
				{
					Mode = mode, Site = SiteOf(import), GraphDependent = true,
					Message = $"Module '{import.Module}' is imported but never referenced; its body will not run.",
				});
				var top = importer;
				while (top.Enclosing is { } enclosing) top = enclosing;
				_warningScopes.Add(top.CodeName);
			}
		}

		private HashSet<string> DynamicModuleAliases(ModuleInfo module)
		{
			var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var import in module.AllImports)
			{
				var source = ImportSource(import);
				var (head, _) = SplitModuleSpecifier(import.Module);
				var ks = source?.BuiltinType == typeof(Keysharp.Builtins.Ks) || source == null && head.Equals("Ks", StringComparison.OrdinalIgnoreCase);
				foreach (var (name, alias) in NamedImports(import.Named))
					if (ks && (name.Equals("A_Modules", StringComparison.OrdinalIgnoreCase)
						|| name.Equals("Clr", StringComparison.OrdinalIgnoreCase))) aliases.Add(alias);
			}
			foreach (var (name, binding) in module.Bindings)
				if (binding.Builtin == typeof(Keysharp.Builtins.Ks.Clr)
					|| binding.Builtin is System.Reflection.PropertyInfo { DeclaringType: var owner, Name: nameof(Keysharp.Builtins.Ks.A_Modules) }
					&& owner == typeof(Keysharp.Builtins.Ks)) aliases.Add(name);
			return aliases;
		}

		private static bool HasDynamicModuleReference(Node node, IReadOnlySet<string> aliases)
		{
			var spelling = node switch { NameExpr variable => variable.Name, MemberExpr member => member.Name, _ => null };
			return node is DerefExpr or DynMemberExpr or CSharpDirective
				|| spelling != null && (spelling.Equals("A_Modules", StringComparison.OrdinalIgnoreCase)
					|| spelling.Equals("Clr", StringComparison.OrdinalIgnoreCase) || node is NameExpr && aliases.Contains(spelling))
				|| node is MemberExpr { Name: var name } && name.Equals("Import", StringComparison.OrdinalIgnoreCase);
		}

		private bool StartsAtLaunch(ModuleInfo module) => module == _mainGroup.Root || module == _importedModule
			|| module.IsAhk || module.Extends != null
			|| module.Body.Any(HasLaunchDeclaration);

		private static bool HasLaunchDeclaration(Node node)
		{
			if (node is HotkeyDef or HotstringDef or RemapDef) return true;
			if (node is DirectiveStmt directive && (directive.Name.Equals("ErrorStdOut", StringComparison.OrdinalIgnoreCase)
				|| IsLoadTimeDirective(directive.Name.ToLowerInvariant()))) return true;
			foreach (var child in AstChildren.Of(node))
				if (HasLaunchDeclaration(child)) return true;
			return false;
		}

		private bool HasModuleBody(Stmt statement) => statement switch
		{
			DirectiveStmt or FunctionDecl or HotkeyDef or HotstringDef or RemapDef or LabelStmt => false,
			ClassDecl type => !type.InitializesAtSite && HasClassInitialization(type),
			DeclarationSite { Declaration: ClassDecl type } => HasClassInitialization(type),
			DeclarationSite => false,
			DeclStmt declaration => declaration.Items.Any(item => item is not NameExpr),
			Block block => block.Body.Any(HasModuleBody),
			_ => true,
		};

		private bool HasClassInitialization(ClassDecl type)
		{
			var seen = new HashSet<ClassDecl>();
			for (; type != null && seen.Add(type); type = _classBases.GetValueOrDefault(type)?.Decl)
				if (type.Fields.Any(field => field.Static && field.Init != null || field.TypeExpr != null) || type.StaticInit.Count != 0
					|| type.Methods.Any(method => method.Static && method.Name.Equals("__New", StringComparison.OrdinalIgnoreCase))) return true;
			return false;
		}
	}
}
