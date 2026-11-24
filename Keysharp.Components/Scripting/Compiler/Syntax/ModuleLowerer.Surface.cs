using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	// Code generation's whole view of modules, imports and bindings, which is the surface. These types and lookups have
	// the names of the binder's, and none of its data.
	internal sealed partial class ModuleLowerer
	{
		private sealed class ModuleRef(int number, SurfaceModule module)
		{
			public readonly int Number = number;
			public readonly string CodeName = module.Path;
			public readonly bool IsAhk = module.IsAhk;
		}

		private sealed record ModuleSource(ModuleRef Script = null, Type BuiltinType = null)
		{
			public bool IsAhk => Script?.IsAhk ?? BuiltinType == typeof(Ahk);
		}

		private sealed record MemberBinding(string Owner, string Member, ModuleBindingKind Storage, ExportK Kind,
			string Name, string Constant = null, ModuleRef Module = null, System.Reflection.MemberInfo Builtin = null, bool Inline = false,
			ModuleSource ImportedModule = null, SurfaceFunction Function = null, SurfaceClass Class = null);

		// What a name resolves to across modules: a script module, a declaration of this module's own, another's as the
		// surface has its shape, or a built-in member (a Type for a class or a built-in module, typeof(Ahk) for the AHK
		// module). Type is the C# type of a class. InlineDeclaration is a class of this module's own inline C#.
		private sealed record NameTarget(ModuleRef Module = null, Stmt Decl = null, System.Reflection.MemberInfo Builtin = null, string Type = null,
			TypeDeclarationSyntax InlineDeclaration = null, SurfaceFunction Function = null, SurfaceClass Class = null, string Name = null);

		// A member of a module, or the module object when Member is null. Constant is what a read-only error calls what it
		// binds (Func, Class, Module or built-in variable), decided when it is bound, or null for a variable a write reaches.
		// Name is the spelling the import gives the name, which that error names it by. SpelledBy is the module whose
		// spelling of Name that is, where it is not the unit's own.
		private readonly record struct ImportRef(ModuleSource Source, string Member, string Constant, string Name = null, int SpelledBy = -1);

		private readonly SurfaceView _view;
		private readonly SurfaceOwnModule _own;
		private readonly ModuleRef _module;
		private readonly ModuleRef[] _modules;
		private readonly ModuleRef _ahkModule;
		private readonly Dictionary<ImportDirective, ModuleSource> _importSources = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<string, MemberBinding> _bindings = new(StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> _ownNames = new(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, SurfaceImport> _namedImports = new(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<SurfaceTarget, MemberBinding> _targets = new(ReferenceEqualityComparer.Instance);

		private void ReadSurface(IEnumerable<Node> nodes)
		{
			var directives = nodes.OfType<ImportDirective>().ToArray();
			if (directives.Length != _own.Imports.Length)
				throw new InvalidOperationException("A module's imports don't match its surface.");
			for (var i = 0; i < directives.Length; i++)
				_importSources.Add(directives[i], Source(_own.Imports[i]));
			foreach (var binding in _own.Bindings)
			{
				_bindings.Add(binding.Name, Bound(binding.Target));
				if (binding.IsOwn) _ownNames.Add(binding.Name);
			}
			foreach (var import in _own.NamedImports)
				_namedImports[import.Name] = import;
		}

		private ModuleSource Source(SurfaceSource source) => source.IsNone ? null
			: source.Module >= 0 ? new(_modules[source.Module]) : new(BuiltinType: source.Builtin);

		private MemberBinding Bound(SurfaceTarget target)
		{
			if (target == null) return null;
			if (!_targets.TryGetValue(target, out var binding))
				_targets.Add(target, binding = new(target.Owner, target.Member, target.Storage, target.Kind, target.Name, target.Constant,
					target.Module < 0 ? null : _modules[target.Module], target.Builtin, target.IsInline, Source(target.ImportedModule),
					target.Function, target.Class));
			return binding;
		}

		private static string ModuleOwner(ModuleRef module) => Keywords.MainClassName + "." + module.CodeName;

		private static Type BuiltinModuleType(ModuleSource source) => source.IsAhk ? typeof(Ahk) : source.BuiltinType;

		private ModuleSource AhkSource => new(_ahkModule, _ahkModule == null ? typeof(Ahk) : null);

		private ModuleSource ImportSource(ImportDirective directive) => _importSources.TryGetValue(directive, out var source) ? source
			: throw new InvalidOperationException("An import is not in the module's surface.");

		private MemberBinding ResolveMemberBinding(ModuleSource source, string name)
		{
			if (source == null) return null;
			if (source.Script is { } module) return Bound(_view.Find(module.Number, name)?.Target);
			return BuiltinMember(source.BuiltinType, name) is { } builtin ? BuiltinBindingTarget(builtin) : null;
		}

		private bool WildcardSupplies(ModuleSource source, string name) => source.Script is { } module
			? _view.Supplies(module.Number, name) : BuiltinWildcardSupplies(source.BuiltinType, name);

		// What a `{ * }` import of the module can supply, which only code that lists names asks (see EnumeratesNames).
		private IEnumerable<string> ExportNames(ModuleSource source) => source.Script is { } module ? _view.Exports(module.Number)
			: (source.BuiltinType == typeof(Ahk) ? AhkMemberNames() : BuiltinMemberNames(source.BuiltinType))
				.Where(name => BuiltinWildcardSupplies(source.BuiltinType, name));

		// Those of the unit's names that a `{ * }` import of the module supplies to this module.
		private IEnumerable<string> MentionedExports(ModuleSource source) =>
			_view.Vocabulary.Where(name => CanWildcardImport(name) && WildcardSupplies(source, name));

		private static MemberBinding BuiltinBindingTarget(System.Reflection.MemberInfo member)
		{
			var built = DescribeBuiltinBinding(member);
			return new(built.Owner, built.Member, built.Storage, built.Kind, built.Name, built.Constant, Builtin: member,
				ImportedModule: built.Module != null ? new(BuiltinType: built.Module) : null);
		}

		private bool OwnsBinding(string name) => _ownNames.Contains(name);

		private MemberBinding ImportedTarget(string name)
		{
			if (_bindings.TryGetValue(name, out var target)) return target;
			_view.RequireMentioned(name);
			if (_moduleOwnVars.Contains(name) || _userFuncByLower.ContainsKey(name) || _userClassDeclByLower.ContainsKey(name))
				return null;
			return _view.IsBoundInAhk(name) ? Bound(_view.Find(_ahkModule.Number, name)?.Target) : null;
		}

		// How a read-only error names an import: by the module's own text, or by a declaration's spelling, which the link
		// step writes, as the unit's code and key don't hold it (D16).
		private static string Declared(ImportRef bound) => bound.SpelledBy >= 0 ? MarkSpelling(bound.SpelledBy, bound.Name) : bound.Name;

		private static bool SameImport(ImportRef left, ImportRef right)
		{
			// `#Import Ks { DotNet }` binds the one module `#Import Ks:DotNet` does.
			static ImportRef Whole(ImportRef import) => import.Source?.BuiltinType is { } module && import.Member != null
				&& FindModuleMember(module, import.Member) is Type nested && Script.IsModule(nested)
				? import with { Source = new(BuiltinType: nested), Member = null } : import;

			(left, right) = (Whole(left), Whole(right));
			return left.Source == right.Source && StringComparer.OrdinalIgnoreCase.Equals(left.Member, right.Member);
		}
	}
}
