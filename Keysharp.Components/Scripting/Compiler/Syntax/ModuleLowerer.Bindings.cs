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
		private static ExpressionSyntax BindingOwner(MemberBinding target) => SyntaxFactory.TypeOfExpression(Ty(target.Owner));

		private ExpressionSyntax MemberRead(MemberBinding target) => target.Storage == ModuleBindingKind.Class ? TypeSingleton(target.Owner) : target.Inline
			? MemberGet(target)
			: IsBuiltinConstant(target) ? BuiltinFieldRef(target.Builtin)
			: target.Builtin != null ? BindMember(target.Builtin) : Access(target.Owner + "." + target.Member);

		private static ExpressionSyntax MemberGet(MemberBinding target) =>
			Inv(Access("Keysharp.Builtins.Misc.MemberGet"), BindingOwner(target), target.Member == null ? Null : MemberLit(target.Member), BindingKind(target.Storage));

		private static bool IsBuiltinConstant(MemberBinding target) =>
			target is { Builtin: not null, Storage: ModuleBindingKind.Function or ModuleBindingKind.Module };

		// What only a wildcard or inline C# reaches is read without a field, as one for each such member would cost them all
		// at startup, read or not. A script's reference by name reads the field, through MemberRead.
		private ExpressionSyntax FieldlessMemberRead(MemberBinding target)
		{
			if (!IsBuiltinConstant(target)) return MemberRead(target);
			TrackRuntimeComponent(target.Builtin as System.Reflection.MethodInfo);
			return MemberGet(target);
		}

		private ExpressionSyntax MemberWrite(MemberBinding target, ExpressionSyntax value) => target.Inline
			? Inv(Access("Keysharp.Builtins.Misc.MemberSet"), BindingOwner(target), target.Member == null ? Null : MemberLit(target.Member), BindingKind(target.Storage), value)
			: Assign(MemberRead(target), value);

		private ExpressionSyntax MemberReference(MemberBinding target)
		{
			var reference = Inv(Access("Keysharp.Builtins.Misc.MemberRef"), BindingOwner(target), target.Member == null ? Null : MemberLit(target.Member),
				BindingKind(target.Storage));
			return reference;   // which the variable's declared name already names
		}

		private void TrackBinding(MemberBinding target)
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
			foreach (var import in _own.NamedImports)
				if (import.Member == null && BuiltinModuleType(Source(import.Source)) is { } type && NameMangler.Global(import.Name) is var field and not "@this"
					&& _fields.TryAdd(BuiltinFieldKey(type), field))
					_functionFields.Add(field);
			var bridges = new List<MemberDeclarationSyntax>();
			foreach (var (name, isOwn, surfaceTarget) in _own.Bindings)
			{
				if (isOwn) continue;
				var target = Bound(surfaceTarget);
				var direct = _namedImports.GetValueOrDefault(name);
				if (direct != null) TrackBinding(target);
				var bound = direct != null ? new ImportRef(Source(direct.Source), direct.Member, target.Constant, direct.Name)
					: new ImportRef(target.Module == null ? AhkSource : new(target.Module), target.Name, target.Constant, name, _number);
				_importMembers[name] = bound;
				var id = _fields[name] = NameMangler.Global(name);
				if (direct is { Member: null })
				{
					var source = Source(direct.Source);
					// A built-in module's comes first, as BuiltinField's does.
					_fieldDecls.Insert(BuiltinModuleType(source) != null ? 0 : _fieldDecls.Count, Declared(ConstantField(id, ModuleObjectExpr(source)), name));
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

		private ImportBinding ResolvedImportBinding(ModuleSource module, string member, string alias, ImportDirective directive = null)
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

		private MemberBinding ResolvedReferenceTarget(string name, NameBinding binding) => binding.Kind == NameKind.ScopedImport
			? binding.Import.Target : binding.Kind == NameKind.BuiltinProperty ? BuiltinBindingTarget(binding.Builtin)
			: binding.Kind == NameKind.ModuleField || binding is { Kind: NameKind.ScopeVariable, Variable.Storage: VarStorage.Global }
				? ImportedTarget(name) : null;
	}
}
