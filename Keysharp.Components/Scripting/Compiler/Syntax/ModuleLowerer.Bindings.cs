using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{
		private static ExpressionSyntax BindingKind(ModuleBindingKind kind) => Access("Keysharp.Runtime.ModuleBindingKind." + kind);
		private static ExpressionSyntax BindingOwner(SurfaceTarget target) => SyntaxFactory.TypeOfExpression(Ty(target.Owner));

		private ExpressionSyntax MemberRead(SurfaceTarget target)
		{
			var value = target.Storage == ModuleBindingKind.Class ? TypeSingleton(target.Owner) : target.IsInline
				? target.Storage == ModuleBindingKind.Function ? InlineFunctionField(target) : MemberGet(target)
				: IsBuiltinConstant(target) ? BuiltinFieldRef(target.Builtin)
				: target.Builtin != null ? BindMember(target.Builtin)
				: target.Storage == ModuleBindingKind.Field && target.Kind is ExportKind.Variable or ExportKind.Function
					? ModuleStorage(target.Module, Access(target.Owner + "." + target.Member), target.Kind == ExportKind.Function)
					: Access(target.Owner + "." + target.Member);
			return target.Kind == ExportKind.Module && target.Builtin == null ? ReadModule(value) : value;
		}

		private static ExpressionSyntax ReadModule(ExpressionSyntax value) => Inv(Access("Keysharp.Runtime.Script.ReadModule"), value);

		// Pass the storage itself so initialization finishes before its value is read or written.
		private ExpressionSyntax ModuleStorage(int module, ExpressionSyntax storage, bool readOnly = false) => module < 0 || module == _number ? storage
			: SyntaxFactory.InvocationExpression(Access("Keysharp.Runtime.Script." + (readOnly ? "ModuleValue" : "ModuleField")),
				SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(new[]
				{
					Arg(SyntaxFactory.TypeOfExpression(Ty(ModuleOwner(module)))),
					Arg(storage).WithRefKindKeyword(SyntaxFactory.Token(readOnly ? SyntaxKind.InKeyword : SyntaxKind.RefKeyword))
				})));

		private static ExpressionSyntax MemberGet(SurfaceTarget target) =>
			Inv(Access("Keysharp.Builtins.Misc.MemberGet"), BindingOwner(target), target.Member == null ? Null : MemberLit(target.Member), BindingKind(target.Storage));

		// A #CSharp function never changes, so its first read keeps what a lookup by name would find again on every call.
		private ExpressionSyntax InlineFunctionField(SurfaceTarget target)
		{
			var key = "#" + target.Owner + "." + target.Member;
			if (!_fields.TryGetValue(key, out var id))
			{
				_fields[key] = id = Keywords.InternalPrefix + "Module_" + NewTemp(false);
				_fieldDecls.Add(ObjField(id, Null).WithModifiers(SyntaxFactory.TokenList(PrivateTok, StaticTok)));
			}
			return SyntaxFactory.ParenthesizedExpression(SyntaxFactory.AssignmentExpression(SyntaxKind.CoalesceAssignmentExpression,
				ModuleField(id), MemberGet(target)));
		}

		private static bool IsBuiltinConstant(SurfaceTarget target) =>
			target is { Builtin: not null, Storage: ModuleBindingKind.Function or ModuleBindingKind.Module };

		// What only a wildcard or inline C# reaches is read without a field, as one for each such member would cost them all
		// at startup, read or not. A script's reference by name reads the field, through MemberRead.
		private ExpressionSyntax FieldlessMemberRead(SurfaceTarget target)
		{
			if (!IsBuiltinConstant(target)) return MemberRead(target);
			TrackRuntimeComponent(target.Builtin as System.Reflection.MethodInfo);
			var value = MemberGet(target);
			return target.Storage == ModuleBindingKind.Module ? ReadModule(value) : value;
		}

		private ExpressionSyntax MemberWrite(SurfaceTarget target, ExpressionSyntax value) => target.IsInline
			? Inv(Access("Keysharp.Builtins.Misc.MemberSet"), BindingOwner(target), target.Member == null ? Null : MemberLit(target.Member), BindingKind(target.Storage), value)
			: Assign(MemberRead(target), value);

		// The variable's declared name already names the reference.
		private ExpressionSyntax MemberReference(SurfaceTarget target) => Inv(Access("Keysharp.Builtins.Misc.MemberRef"), BindingOwner(target),
			target.Member == null ? Null : MemberLit(target.Member), BindingKind(target.Storage));

		private void TrackBinding(SurfaceTarget target)
		{
			if (target.Builtin is Type type && type.IsDefined(typeof(ExperimentalAttribute), false))
				_experimentalTypes.Add(type);
			else if (target.Builtin is System.Reflection.MethodInfo method)
				TrackRuntimeComponent(method);
		}

		private List<MemberDeclarationSyntax> EmitBoundImports()
		{
			foreach (var import in _moduleBindingImports) RecordModuleImport(import);
			foreach (var import in _own.ReopenedNames) _moduleExplicitImports.Add(import.Name);
			// Every reference to a built-in module reads a whole-module import's field where the module has one, except `@this`,
			// which would be read as a method's receiver.
			foreach (var import in _own.NamedImports.Values)
				if (import.Member == null && BuiltinModuleType(import.Source) is { } type && NameMangler.Global(import.Name) is var field and not "@this"
					&& _fields.TryAdd(BuiltinFieldKey(type), field))
					_functionFields.Add(field);
			var bridges = new List<MemberDeclarationSyntax>();
			foreach (var (name, binding) in _own.Bindings)
			{
				if (binding.IsOwn) continue;
				var target = binding.Target;
				var direct = _own.NamedImports.GetValueOrDefault(name);
				if (direct != null) TrackBinding(target);
				var bound = direct != null ? new ImportRef(direct.Source, direct.Member, target.Constant, direct.Name)
					: new ImportRef(target.Module < 0 ? AhkSource : new(target.Module, null), target.Name, target.Constant, name, _number);
				_importMembers[name] = bound;
				var id = _fields[name] = NameMangler.Global(name);
				if (direct is { Member: null })
				{
					// A built-in module's comes first, as BuiltinField's does.
					_fieldDecls.Insert(BuiltinModuleType(direct.Source) != null ? 0 : _fieldDecls.Count,
						Declared(ConstantField(id, ModuleObjectExpr(direct.Source)), name).AddAttributeLists(Attr("Keysharp.Runtime.ModuleIdentity")));
					continue;
				}
				if (_inlineBlocks.Count != 0)
				{
					var property = ObjArrowProp(id, FieldlessMemberRead(target));
					if (target.Constant == null)
						property = property.WithExpressionBody(null).WithSemicolonToken(default)
							.WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.List(new[]
							{
								SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration).WithExpressionBody(SyntaxFactory.ArrowExpressionClause(MemberRead(target))).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)),
								SyntaxFactory.AccessorDeclaration(SyntaxKind.SetAccessorDeclaration).WithExpressionBody(SyntaxFactory.ArrowExpressionClause(MemberWrite(target, Id("value")))).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken))
							})));
					bridges.Add(property.AddAttributeLists(Attr("Keysharp.Runtime.PublicHiddenFromUser")));
				}
				// The name belongs to the import, as a conflicting declaration in the module is an error, so it can name the
				// field. `@this` would be read as a method's receiver, and in a module with #CSharp blocks the bridge above has it.
				else if (IsBuiltinConstant(target) && id != "@this")
					_fields.TryAdd(BuiltinFieldKey(target.Builtin), id);
			}
			return bridges;
		}

		private ImportBinding ResolvedImportBinding(SurfaceSource module, string member, string alias, ImportDirective directive = null)
		{
			var target = ResolveMemberBinding(module, member);
			if (target != null) TrackBinding(target);
			return target == null ? null : new ImportBinding
			{
				Read = () => MemberRead(target),
				Write = value => MemberWrite(target, value),
				Target = target,
				Bound = new(module, member, target.Constant, alias),
				Directive = directive
			};
		}

		private SurfaceTarget ResolvedReferenceTarget(string name, NameBinding binding) => binding.Kind == NameKind.ScopedImport
			? binding.Import.Target : binding.Kind == NameKind.BuiltinProperty ? BuiltinBindingTarget(binding.Builtin)
			: binding.Kind == NameKind.ModuleField || binding is { Kind: NameKind.ScopeVariable, Variable.Storage: VarStorage.Global }
				? ImportedTarget(name) : null;

		// What a name resolves to across modules: a script module, a declaration of this module's own, another's as the
		// surface has its shape, or a built-in member (a Type for a class or a built-in module, typeof(Ahk) for the AHK
		// module). Type is the C# type of a class. InlineDeclaration is a class of this module's own inline C#.
		private sealed record NameTarget(int Module = -1, Stmt Decl = null, System.Reflection.MemberInfo Builtin = null, string Type = null,
			TypeDeclarationSyntax InlineDeclaration = null, SurfaceFunction Function = null, SurfaceClass Class = null, string Name = null);

		// A member of a module, or the module object when Member is null. Constant is what a read-only error calls what it
		// binds (Func, Class, Module or built-in variable), decided when it is bound, or null for a variable a write reaches.
		// Name is the spelling the import gives the name, which that error names it by. SpelledBy is the module whose
		// spelling of Name that is, where it is not the unit's own.
		private readonly record struct ImportRef(SurfaceSource Source, string Member, string Constant, string Name = null, int SpelledBy = -1);

		private readonly UnitSurface _surface;
		private readonly SurfaceOwnModule _own;
		private readonly Dictionary<ImportDirective, SurfaceSource> _importSources = new(ReferenceEqualityComparer.Instance);

		private string CodeName(int module) => _surface.Modules[module].Path;

		private string ModuleOwner(int module) => Keywords.MainClassName + "." + CodeName(module);

		private bool IsAhk(SurfaceSource source) => source.Module >= 0 ? _surface.Modules[source.Module].IsAhk : source.Builtin == typeof(Ahk);

		private Type BuiltinModuleType(SurfaceSource source) => IsAhk(source) ? typeof(Ahk) : source.Builtin;

		private SurfaceSource AhkSource => new(_surface.Ahk, _surface.Ahk < 0 ? typeof(Ahk) : null);

		private SurfaceSource ImportSource(ImportDirective directive) => _importSources.TryGetValue(directive, out var source) ? source
			: throw new InvalidOperationException("An import is not in the module's surface.");

		private SurfaceTarget ResolveMemberBinding(SurfaceSource source, string name)
		{
			if (source.IsNone) return null;
			if (source.Module >= 0) return _surface.Find(source.Module, name)?.Target;
			return BuiltinMember(source.Builtin, name) is { } builtin ? BuiltinBindingTarget(builtin) : null;
		}

		private bool WildcardSupplies(SurfaceSource source, string name) => source.Module >= 0
			? _surface.Supplies(source.Module, name) : BuiltinWildcardSupplies(source.Builtin, name);

		// What a `{ * }` import of the module can supply, which only code that lists names asks (see EnumeratesNames).
		private IEnumerable<string> ExportNames(SurfaceSource source) => source.Module >= 0 ? _surface.Exports(source.Module)
			: (source.Builtin == typeof(Ahk) ? AhkMemberNames() : BuiltinMemberNames(source.Builtin))
				.Where(name => BuiltinWildcardSupplies(source.Builtin, name));

		// Those of the unit's names that a `{ * }` import of the module supplies to this module.
		private IEnumerable<string> MentionedExports(SurfaceSource source) =>
			_surface.Vocabulary.Where(name => CanWildcardImport(name) && WildcardSupplies(source, name));

		private static SurfaceTarget BuiltinBindingTarget(System.Reflection.MemberInfo member)
		{
			var built = DescribeBuiltinBinding(member);
			return new(built.Owner, built.Member, built.Storage, built.Kind, built.Name, built.Constant, -1, member, false,
				built.Module != null ? new(-1, built.Module) : SurfaceSource.None, null, null);
		}

		private bool OwnsBinding(string name) => _own.Bindings.GetValueOrDefault(name)?.IsOwn == true;

		private SurfaceTarget ImportedTarget(string name)
		{
			if (_own.Bindings.TryGetValue(name, out var binding)) return binding.Target;
			_surface.RequireMentioned(name);
			if (_moduleOwnVars.Contains(name) || ModuleFunctionName(name) != null || _userClasses.ContainsKey(name))
				return null;
			return _surface.IsBoundInAhk(name) ? _surface.Find(_surface.Ahk, name)?.Target : null;
		}

		// How a read-only error names an import: by the module's own text, or by a declaration's spelling, which the link
		// step writes, as the unit's code and key don't hold it.
		private static string Declared(ImportRef bound) => bound.SpelledBy >= 0 ? MarkSpelling(bound.SpelledBy, bound.Name) : bound.Name;

		private static bool SameImport(ImportRef left, ImportRef right)
		{
			static ImportRef Whole(ImportRef import) => import.Source.Builtin is { } module && import.Member != null
				&& NestedModule(module, import.Member) is { } nested ? import with { Source = new(-1, nested), Member = null } : import;

			(left, right) = (Whole(left), Whole(right));
			return left.Source == right.Source && StringComparer.OrdinalIgnoreCase.Equals(left.Member, right.Member);
		}
	}
}
