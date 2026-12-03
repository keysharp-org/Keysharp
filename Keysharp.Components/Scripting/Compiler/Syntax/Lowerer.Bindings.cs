using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		private sealed record MemberBinding(string Owner, string Member, ModuleBindingKind Storage, ExportKind Kind,
			string Name, string Constant = null, ModuleInfo Module = null, Stmt Declaration = null,
			System.Reflection.MemberInfo Builtin = null, bool Inline = false, bool Synthetic = false, ModuleSource ImportedModule = null,
			MemberDeclarationSyntax InlineDeclaration = null, CompiledClass SealedClass = null, string SealedClassType = null,
			CompiledCallable SealedCallable = null);

		// A member of a module, or the module object when Member is null, as an import binds it.
		private readonly record struct ImportRef(ModuleSource Source, string Member, string Constant, string Name = null);

		private sealed record ModuleImport(ImportRef Bound, ImportDirective Directive);
		private static Type BuiltinModuleType(ModuleSource source) => source.IsAhk ? typeof(Ahk) : source.BuiltinType;

		private bool _bindingsSealed;
		private bool _bindingsComplete;

		private static string ModuleOwner(ModuleInfo module) => Keywords.MainClassName + "." + module.CodeName;
		// What a `{ * }` import of the module can supply.
		private IEnumerable<string> ExportNames(ModuleSource source) => source.Script is { } module
			? source.IsAhk ? module.ExportNames.Concat(AhkMemberNames().Where(name => ExportsMember(module, name))) : module.ExportNames
			: (source.BuiltinType == typeof(Ahk) ? AhkMemberNames() : BuiltinMemberNames(source.BuiltinType)).Where(name => BuiltinWildcardSupplies(source.BuiltinType, name));
		private static bool ExportsMember(ModuleInfo module, string name) => module.ExportNames.Contains(name)
			|| module.IsAhk && !module.OwnBindings.ContainsKey(name) && !module.NamedBindings.ContainsKey(name)
				&& AhkMember(name) != null;
		private static bool WildcardSupplies(ModuleSource source, string name) =>
			!name.StartsWith('_') && (source.Script is { } script ? ExportsMember(script, name) : BuiltinWildcardSupplies(source.BuiltinType, name));


		private static MemberBinding BuiltinBindingTarget(System.Reflection.MemberInfo member)
		{
			var built = DescribeBuiltinBinding(member);
			return new(built.Owner, built.Member, built.Storage, built.Kind, built.Name, built.Constant, Builtin: member,
				ImportedModule: built.Module != null ? new(BuiltinType: built.Module) : null);
		}

		private void ValidateModuleImports(List<ModuleInfo> modules)
		{
			foreach (var module in modules)
			foreach (var import in module.AllImports.OrderBy(Order))
			{
				if (import.IsNameless) continue;
				ActivateErrorStdOutBefore(module.FirstErrorStdOutSourceOrder, Order(import));
				var source = ImportSource(import);
				if (source == null && _unusableImports.Contains(import)) continue;
				if (source == null)
					Diag($"{NodeAnchor(import)}#Import: module not found: {import.Module}");
				else if (source.Script == module && NamedImports(import.Named).Any(item => item.Name == "*"))
					Diag($"{NodeAnchor(import)}#Import: Invalid import: *");
				else if (source.Script is { Sealed: not null } compiled)
					foreach (var (name, _) in NamedImports(import.Named))
					{
						if (name != "*" && !compiled.Bindings.ContainsKey(name) && !(compiled.IsAhk && AhkMember(name) != null))
							Diag($"{NodeAnchor(import)}#Import: compiled module '{import.Module}' has no exported member named '{name}'");
					}
				else if (source.Script == null && !source.IsAhk)
					foreach (var (name, _) in NamedImports(import.Named))
						if (name != "*" && FindModuleMember(source.BuiltinType, name) == null)
							Diag($"{NodeAnchor(import)}#Import: module '{import.Module}' has no exported member named '{name}'");
			}
		}

		private void BindModules(List<ModuleInfo> modules)
		{
			// Unknown named AHK imports introduce storage in that module, as ordinary script-module imports do.
			if (_ahkModule == null && modules.SelectMany(m => m.AllImports).Any(import =>
				ImportSource(import)?.IsAhk == true
				&& NamedImports(import.Named).Any(item => item.Name != "*" && AhkMember(item.Name) == null)))
			{
				_ahkModule = new ModuleInfo { Name = "AHK", ClassName = "AHK", Dir = _includeDir, Group = _mainGroup, IsAhk = true };
				modules.Add(_ahkModule);
				_mainGroup.Names["AHK"] = _ahkModule;
			}
			foreach (var import in _importModules.Keys.ToArray())
				if (_importModules[import]?.IsAhk == true && !_reopenImports.Contains(import)) _importModules[import] = AhkSource;

			foreach (var module in modules)
			{
				var declarations = module.Body.Concat(module.NamedArrowFunctions).ToList();
				var namedDeclarations = new Dictionary<string, Stmt>(StringComparer.OrdinalIgnoreCase);
				foreach (var statement in declarations)
				{
					var name = statement switch { FunctionDecl function => function.Name, ClassDecl type => type.Name, _ => null };
					if (name != null) namedDeclarations.TryAdd(name, statement);
				}
				var locals = CollectLocalDeclNames(declarations);
				foreach (var import in module.ModuleBindings.OrderBy(Order))
				{
					if (import.IsNameless) continue;
					void Add(string name, string member)
					{
						// In a reopened module a global declaration names the module's own variable, which the import binds.
						if (locals.Contains(name) || module.GlobalDeclarations.Contains(name) && !_reopenImports.Contains(import)
							|| module.InlineMembers?.ContainsKey(name) == true)
						{
							Diag($"{NodeAnchor(import)}This import declaration conflicts with an existing {(module.GlobalDeclarations.Contains(name) ? "global variable" : "declaration")}: {name}");
							return;
						}
						var binding = new ModuleImport(new(ImportSource(import), member, null, name), import);
						if (module.NamedBindings.TryGetValue(name, out var existing))
						{
							if (!SameImport(existing.Bound, binding.Bound))
								Diag($"{NodeAnchor(import)}This import declaration conflicts with an existing import: {name}");
							else module.NamedBindings[name] = binding;
							return;
						}
						module.NamedBindings.Add(name, binding);
					}
					if (import.BindingName != null) Add(import.BindingName, null);
					foreach (var (name, alias) in NamedImports(import.Named))
						if (name != "*") Add(alias, name);
				}
				foreach (var (name, kind) in module.Exports)
				{
					if (module.NamedBindings.ContainsKey(name)) continue;
					namedDeclarations.TryGetValue(name, out var declaration);
					module.OwnBindings[name] = new(ModuleOwner(module), NameMangler.Global(name),
						kind == ExportKind.Type ? ModuleBindingKind.Property : ModuleBindingKind.Field, kind, name,
						ConstantOf(kind), module, declaration);
					module.ExportNames.Add(name);
				}
				foreach (var (name, binding) in module.InlineMembers ?? [])
				{
					if (binding == null) continue;
					module.OwnBindings.TryGetValue(name, out var existing);
					if (existing?.Declaration is FunctionDecl && binding.Kind == ExportKind.Function)
						Diag(module, binding.Declaration, $"{NodeAnchor(binding.Declaration)}'{name}' is declared both as a script function and as a public method in a #CSharp block; rename one of them");
					else if (existing?.Declaration != null)
						Diag(module, binding.Declaration, $"{NodeAnchor(binding.Declaration)}#CSharp: '{name}' collides with a variable or function the script declares; rename one of them");
					else module.OwnBindings[name] = binding;
				}
				foreach (var (name, binding) in module.NamedBindings)
					if (binding.Directive.ReExport) module.ExportNames.Add(name);
			}
			var declaredExports = modules.ToDictionary(module => module,
				module => new HashSet<string>(module.ExportNames, StringComparer.OrdinalIgnoreCase));

			bool CanExportWildcard(ModuleInfo module, string name)
			{
				if (name.StartsWith('_')) return false;
				if (module.NamedBindings.TryGetValue(name, out var imported)) return imported.Directive.ReExport;
				if (module.OwnBindings.TryGetValue(name, out var own)) return own.Synthetic || declaredExports[module].Contains(name);
				return !module.Bindings.ContainsKey(name) || declaredExports[module].Contains(name);
			}
			void CloseExports()
			{
				bool changed;
				do
				{
					changed = false;
					foreach (var module in modules)
					{
						// A wildcard export enables all wildcard lookup; a declared import keeps its own export flag.
						if (!module.ModuleBindings.Any(im => im.ReExport && NamedImports(im.Named).Any(item => item.Name == "*"))) continue;
						foreach (var import in module.ModuleBindings.Where(im => NamedImports(im.Named).Any(item => item.Name == "*")))
							foreach (var name in ExportNames(ImportSource(import)).ToArray())
								if (CanExportWildcard(module, name)) changed |= module.ExportNames.Add(name);
					}
				} while (changed);
			}
			// Collect every undeclared source name before resolving wildcard bindings.
			foreach (var module in modules)
				foreach (var import in module.AllImports)
					if (ImportSource(import)?.Script is { } source && source.Sealed == null)
						foreach (var (name, _) in NamedImports(import.Named))
							if (name != "*" && !source.OwnBindings.ContainsKey(name) && !source.NamedBindings.ContainsKey(name)
								&& !(source.IsAhk && AhkMember(name) != null))
							{
								source.OwnBindings[name] = new(ModuleOwner(source), NameMangler.Global(name), ModuleBindingKind.Field,
									ExportKind.Variable, name, Module: source, Synthetic: true);
								source.ExportNames.Add(name);
							}
			var candidates = modules.ToDictionary(module => module,
				module => module.OwnBindings.Where(item => item.Value.Synthetic).ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase));
			void RebuildExports()
			{
				foreach (var module in modules)
				{
					module.ExportNames.Clear();
					module.ExportNames.UnionWith(declaredExports[module]);
					foreach (var (name, _) in module.OwnBindings.Where(item => item.Value.Synthetic)) module.ExportNames.Add(name);
				}
				CloseExports();
			}
			RebuildExports();
			// An indirect import retains its target when a later import changes that target's export visibility.
			var anchors = new HashSet<MemberBinding>();
			foreach (var module in modules)
			{
				foreach (var (name, original) in candidates[module])
				{
					if (anchors.Contains(original)) continue;
					ImportDirective selected = null;
					var target = ResolveMemberBinding(new(module), name, selectedWildcard: import => selected = import);
					if (target == null || target == original) continue;
					if (target.Synthetic)
					{
						anchors.Add(target);
						target.Module.Bindings[target.Name] = target;
					}
					module.Bindings[name] = target;
					module.OwnBindings.Remove(name);
					if (selected?.ReExport == true) declaredExports[module].Add(name);
					RebuildExports();
				}
			}
			foreach (var module in modules)
				foreach (var import in module.AllImports)
					foreach (var (name, _) in NamedImports(import.Named))
						if (name != "*") ResolveMemberBinding(ImportSource(import), name, at: import);
			_bindingsSealed = true;

			foreach (var module in modules)
			{
				var names = new HashSet<string>(module.OwnBindings.Keys, StringComparer.OrdinalIgnoreCase);
				names.UnionWith(module.NamedBindings.Keys);
				foreach (var import in module.ModuleBindings.Where(im => NamedImports(im.Named).Any(item => item.Name == "*")))
					names.UnionWith(ExportNames(ImportSource(import)).Where(name => !name.StartsWith('_')));
				foreach (var name in names)
					if (ResolveMemberBinding(new(module), name) is { } binding)
					{
						module.Bindings[name] = binding;
						if (module.OwnBindings.TryGetValue(name, out var original) && original.Synthetic && original != binding)
							module.OwnBindings.Remove(name);
						else if (original?.Synthetic == true) module.DirectVariables.Add(name);
					}
				module.Exports.Clear();
				foreach (var name in module.ExportNames)
					if (module.Bindings.TryGetValue(name, out var binding)) module.Exports[name] = binding.Kind;
			}
			// Every storage an import creates exists before a surface is built from the bindings, which then stay as they are.
			foreach (var module in modules)
				foreach (var import in module.AllImports)
					foreach (var (name, _) in NamedImports(import.Named))
						if (name != "*") ResolveMemberBinding(ImportSource(import), name, create: true, at: import);
			_bindingsComplete = true;
		}

		private bool SameImport(ImportRef left, ImportRef right)
		{
			// `#Import Ks { DotNet }` binds the one module `#Import Ks:DotNet` does.
			ImportRef Whole(ImportRef import) => import.Source?.BuiltinType != null && import.Member != null
				&& NestedChild(import.Source, import.Member) is { } child ? import with { Source = child, Member = null } : import;

			(left, right) = (Whole(left), Whole(right));
			return left.Source == right.Source && StringComparer.OrdinalIgnoreCase.Equals(left.Member, right.Member);
		}

		private MemberBinding ResolveMemberBinding(ModuleSource source, string name, bool create = false, ImportDirective at = null,
			List<(ModuleInfo, string)> visiting = null, bool wildcard = false, Action<ImportDirective> selectedWildcard = null)
		{
			if (source == null) return null;
			if (source.Script is not { } module)
				return BuiltinMember(source.BuiltinType, name) is { } builtin
					? BuiltinBindingTarget(builtin) : null;
			if (module.Bindings.TryGetValue(name, out var cached)) return cached;
			if (module.Sealed != null) return source.IsAhk && AhkMember(name) is { } ahkMember ? BuiltinBindingTarget(ahkMember) : null;
			if (module.OwnBindings.TryGetValue(name, out var own) && !own.Synthetic) return own;
			visiting ??= new();
			var key = (module, name);
			if (visiting.Any(item => item.Item1 == module && StringComparer.OrdinalIgnoreCase.Equals(item.Item2, name)))
			{
				if (!wildcard) Diag($"{NodeAnchor(at)}This import declaration conflicts with an existing import: {name}");
				return null;
			}
			visiting.Add(key);
			try
			{
				if (module.NamedBindings.TryGetValue(name, out var imported))
				{
					if (imported.Bound.Member == null)
						return Remember(new(ModuleOwner(module), NameMangler.Global(imported.Bound.Name), ModuleBindingKind.Field,
							ExportKind.Module, imported.Bound.Name, "Module", module, ImportedModule: imported.Bound.Source));
					var target = ResolveMemberBinding(imported.Bound.Source, imported.Bound.Member, create: true,
						at: imported.Directive, visiting: visiting);
					if (target != null) Remember(target);
					return target;
				}
				if (!name.StartsWith('_') && !module.DirectVariables.Contains(name))
					foreach (var import in module.WildcardBindings)
					{
						var importedSource = ImportSource(import);
						if (!WildcardSupplies(importedSource, name)) continue;
						if (ResolveMemberBinding(importedSource, name, visiting: visiting, wildcard: true) is { } target)
						{
							selectedWildcard?.Invoke(import);
							return Remember(target);
						}
					}
				if (source.IsAhk && AhkMember(name) is { } ahk)
					return BuiltinBindingTarget(ahk);
				if (own != null) return own;
				if (!create || !_bindingsSealed || _bindingsComplete) return null;
				var field = new MemberBinding(ModuleOwner(module), NameMangler.Global(name), ModuleBindingKind.Field, ExportKind.Variable, name, Module: module);
				module.OwnBindings[name] = field;
				module.ExportNames.Add(name);
				return field;
			}
			finally { visiting.Remove(key); }
			MemberBinding Remember(MemberBinding target)
			{
				if (_bindingsSealed && !_bindingsComplete) module.Bindings[name] = target;
				return target;
			}
		}

		/// <summary>What a module binds a name to and whether its wildcard export supplies it, once binding is complete.</summary>
		private (MemberBinding Target, bool Supplies) Settled(ModuleInfo module, string name) => _bindingsComplete
			? (ResolveMemberBinding(new(module), name), WildcardSupplies(new(module), name))
			: throw new InvalidOperationException("Bindings are read before they are complete.");

		private readonly Dictionary<ModuleInfo, HashSet<string>> _bindable = new(ReferenceEqualityComparer.Instance);

		/// <summary>
		/// Every name <see cref="Settled"/> can find a target or a wildcard supply for, or null where that can be any name: in
		/// the AHK module, or through a <c>{ * }</c> import of a built-in module or the AHK module. A surface asks no other
		/// name, since most of what a unit mentions no source has. A new way for ResolveMemberBinding to bind a name has to
		/// be added here.
		/// </summary>
		private HashSet<string> Bindable(ModuleInfo module)
		{
			if (_bindable.TryGetValue(module, out var names) || module.IsAhk) return names;
			names = new(module.Bindings.Keys, StringComparer.OrdinalIgnoreCase);
			names.UnionWith(module.OwnBindings.Keys);
			names.UnionWith(module.NamedBindings.Keys);
			names.UnionWith(module.ExportNames);
			foreach (var import in module.WildcardBindings)
				if (ImportSource(import)?.Script is { IsAhk: false } source) names.UnionWith(source.ExportNames);
				else return _bindable[module] = null;
			return _bindable[module] = names;
		}

		/// <summary>The parameter names, as declared, of the function or class constructor a binding names.</summary>
		private string[] SpelledParameters(MemberBinding target) => target switch
		{
			{ SealedCallable: { } compiled } => compiled.NamedParameters?.Select(name => name ?? "").ToArray(),
			{ SealedClass: { } compiled } => compiled.Constructor?.NamedParameters?.Select(name => name ?? "").ToArray(),
			{ InlineDeclaration: MethodDeclarationSyntax method } => InlineParameterNames(method, false)?.ToArray(),
			{ InlineDeclaration: TypeDeclarationSyntax type } => InlineConstructor(type) is { } constructor ? InlineParameterNames(constructor, true)?.ToArray() : null,
			{ Declaration: FunctionDecl function } => [.. function.Params.Select(parameter => parameter.Name)],
			{ Declaration: ClassDecl type } => type.Methods.FirstOrDefault(method => !method.Static
				&& StringComparer.OrdinalIgnoreCase.Equals(method.Name, "__New"))?.Params.Select(parameter => parameter.Name).ToArray(),
			_ => null,
		};

		private void RegisterInlineModuleMembers(ModuleInfo module)
		{
			foreach (var (name, path, directive) in _inlineBlocks ?? [])
			{
				if (name != module.CodeName || path != null) continue;
				foreach (var member in Parsed(directive).Members)
				{
					var facts = InlineFacts(member);
					if (!IsScriptVisible(member) || facts.Hidden) continue;
					foreach (var physical in DeclaredNames(member))
						if (member is MethodDeclarationSyntax && member.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword))
							|| member is FieldDeclarationSyntax or PropertyDeclarationSyntax || facts.ScriptClass)
							(module.InlineMembers ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(InlineDeclaredName(member, physical), null);
					if (member is TypeDeclarationSyntax type && facts.ScriptClass)
					{
						var visible = InlineDeclaredName(type, type.Identifier.ValueText);
						AddBinding(visible, new(ModuleOwner(module) + "." + type.Identifier.Text, null,
							ModuleBindingKind.Class, ExportKind.Type, visible, "Class", module, directive, Inline: true, InlineDeclaration: type));
						continue;
					}
					if (!member.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword) || token.IsKind(SyntaxKind.ConstKeyword))) continue;
					if (member is MethodDeclarationSyntax method)
					{
						var visible = InlineDeclaredName(method, method.Identifier.ValueText);
						if (facts.Exported) module.Exports[visible] = ExportKind.Function;
						AddBinding(visible, new(ModuleOwner(module), method.Identifier.ValueText,
							ModuleBindingKind.Function, ExportKind.Function, visible, "Func", module, directive, Inline: true, InlineDeclaration: method));
					}
					else if (member is FieldDeclarationSyntax field)
						foreach (var variable in field.Declaration.Variables)
							Add(variable.Identifier.ValueText, ModuleBindingKind.Field,
								field.Modifiers.Any(token => token.IsKind(SyntaxKind.ReadOnlyKeyword) || token.IsKind(SyntaxKind.ConstKeyword)));
					else if (member is PropertyDeclarationSyntax property)
						Add(property.Identifier.ValueText, ModuleBindingKind.Property,
							property.AccessorList?.Accessors.Any(accessor => accessor.IsKind(SyntaxKind.SetAccessorDeclaration)
								&& !accessor.Modifiers.Any(token => token.IsKind(SyntaxKind.PrivateKeyword) || token.IsKind(SyntaxKind.ProtectedKeyword)
									|| token.IsKind(SyntaxKind.InternalKeyword))) != true);
					void Add(string physical, ModuleBindingKind kind, bool readOnly)
					{
						var visible = InlineDeclaredName(member, physical);
						AddBinding(visible, new(ModuleOwner(module), physical, kind, ExportKind.Variable, visible,
							readOnly ? "built-in variable" : null, module, directive, Inline: true));
					}
					void AddBinding(string visible, MemberBinding binding)
					{
						if (module.InlineMembers.TryGetValue(visible, out var existing) && existing != null)
							Diag(module, directive, $"{NodeAnchor(directive)}#CSharp: '{visible}' conflicts with another declaration in module '{module.Name}'");
						else module.InlineMembers[visible] = binding;
					}
				}
			}
		}
	}
}
