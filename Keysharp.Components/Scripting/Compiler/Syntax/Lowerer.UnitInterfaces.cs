using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		// Set by the build once module bindings are final, and the bases LowerClass resolved.
		private List<ModuleInfo> _boundModules;
		private readonly Dictionary<ClassDecl, NameTarget> _classBases = new(ReferenceEqualityComparer.Instance);
		private readonly Dictionary<ClassMethod, string> _classMethodImplementations = new(ReferenceEqualityComparer.Instance);


		/// <summary>
		/// Describes the script-visible interface of each of the bound <paramref name="modules"/>, in order, from the final
		/// bindings of a successful <see cref="Build"/>. <paramref name="address"/> gives a module's address by its code
		/// name; owners in other units are described through their addresses.
		/// </summary>
		internal ImmutableArray<CompiledModuleInterface> DescribeBoundModules(IReadOnlyList<string> modules, Func<string, CompiledModuleAddress> address)
		{
			ArgumentNullException.ThrowIfNull(modules);
			ArgumentNullException.ThrowIfNull(address);
			if (_boundModules == null || Diagnostics.Count != 0)
				throw new InvalidOperationException("Module interfaces describe a successful build.");
			var bound = _boundModules.ToDictionary(module => module.CodeName, StringComparer.Ordinal);
			var describer = new InterfaceDescriber(this, address);
			return [.. modules.Select(module => describer.Describe(bound[module]))];
		}

		private sealed class InterfaceDescriber(Lowerer lowerer, Func<string, CompiledModuleAddress> address)
		{
			// Longest first, as a nested module's owner extends its enclosing module's.
			private readonly (string Owner, ModuleInfo Module)[] owners = [.. lowerer._boundModules.Concat(lowerer._sealedModules)
				.Select(module => (ModuleOwner(module), module)).OrderByDescending(entry => entry.Item1.Length)];

			internal CompiledModuleInterface Describe(ModuleInfo module)
			{
				var names = new List<CompiledModuleName>(module.Bindings.Count);
				foreach (var (name, target) in module.Bindings)
				{
					var own = module.OwnBindings.GetValueOrDefault(name);
					var provenance = own != null ? own.Synthetic ? CompiledNameProvenance.Synthetic : own.Inline ? CompiledNameProvenance.Inline : CompiledNameProvenance.Declared
						: module.NamedBindings.ContainsKey(name) ? CompiledNameProvenance.Imported : CompiledNameProvenance.Wildcard;
					var declares = own == target && !target.Synthetic;
					names.Add(new CompiledModuleName
					{
						Name = name,
						Provenance = provenance,
						// The module exports underscore names too; a wildcard import is what leaves them out.
						IsWildcardExport = module.Exports.ContainsKey(name) && !name.StartsWith('_'),
						Kind = Kind(target.Kind),
						Storage = target.Storage.ToString(),
						ReadOnlyKind = target.Constant,
						CanReference = target.Constant == null && target.Kind == ExportK.Variable,
						Target = Target(target),
						ModuleValue = target.Kind == ExportK.Module ? ModuleValue(target.ImportedModule) : null,
						Callable = declares ? FunctionShape(target) : null,
						Class = declares ? ClassShape(target) : null,
					});
				}
				names.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
				var compatibility = module.Compat ?? module.Group.Root.Compat
					?? throw new InvalidOperationException($"Module {module.CodeName} has no compatibility mode.");
				return new CompiledModuleInterface
				{
					Address = address(module.CodeName),
					// A file's initial module is named by its role, which belongs to source metadata.
					Name = module == module.Group.Root ? null : module.Name,
					Compatibility = compatibility.ToString(),
					HasStartup = lowerer._startupModules.Contains(module.CodeName),
					Extends = module.Extends == null ? null : address(module.Extends.CodeName),
					HotstringOptions = lowerer.FinalHotstringOptions(module),
					Names = [.. names],
				};
			}

			private static string Kind(ExportK kind) => kind switch
			{
				ExportK.Function => CompiledNameKind.Function,
				ExportK.Type => CompiledNameKind.Class,
				ExportK.Module => CompiledNameKind.Module,
				_ => CompiledNameKind.Variable
			};

			private CompiledBindingTarget Target(MemberBinding target) => target.Builtin != null
				? External(target.Builtin is Type type ? type : target.Builtin.DeclaringType, target.Builtin is Type ? null : target.Builtin.Name)
				: Script(target.Owner, target.Member, target.Name);

			private CompiledBindingTarget ModuleValue(ModuleSource source) => BuiltinModuleType(source) is { } type ? External(type, null)
				: source?.Script is { } module ? Script(ModuleOwner(module), null, null)
				: throw new InvalidOperationException("A module-valued binding has no module.");

			private static CompiledBindingTarget External(Type type, string member) =>
				new() { External = new(type.Assembly.GetName().FullName, type.FullName, member) };

			// Owner strings are the lowerer's C# paths: Program, a module's code name, then any nested types. A module class
			// never shares its name with a class its enclosing module declares, so the longest module prefix is the owner.
			private CompiledBindingTarget Script(string owner, string member, string name)
			{
				foreach (var (prefix, module) in owners)
					if (owner == prefix || owner.StartsWith(prefix + ".", StringComparison.Ordinal))
					{
						var place = address(module.CodeName);
						var path = owner.Length == prefix.Length ? "" : string.Join('+', owner[(prefix.Length + 1)..].Split('.').Select(Metadata));
						return new() { Script = new(place.UnitSlot, place.ModuleSlot, path, member == null ? null : Metadata(member), name) };
					}
				throw new InvalidOperationException($"'{owner}' is not owned by a bound module.");
			}

			private static string Metadata(string identifier) => NameMangler.MetadataName(identifier);

			private CompiledCallable FunctionShape(MemberBinding target) => target switch
			{
				{ Declaration: FunctionDecl function } => Callable(function.Params, NameMangler.FunctionMethod(function.Name)),
				{ InlineDeclaration: MethodDeclarationSyntax method } => InlineCallable(method),
				_ => null
			};

			private CompiledClass ClassShape(MemberBinding target) => target switch
			{
				{ Declaration: ClassDecl type } => ClassShape(type, NameMangler.ClassType(type.Name)),
				{ InlineDeclaration: TypeDeclarationSyntax type } => InlineClassShape(type),
				_ => null
			};

			private CompiledClass ClassShape(ClassDecl type, string path)
			{
				var members = new List<CompiledClassMember>();
				foreach (var method in type.Methods.Where(method => !method.IsOperator))
					members.Add(new() { Name = method.Name, IsStatic = method.Static,
						Call = Callable(method.Params, MethodImplementation(method)) });
				foreach (var property in type.Properties)
					members.Add(new()
					{
						Name = property.Name,
						IsStatic = property.Static,
						Get = property.HasGet ? Callable(property.Params, property.Static ? NameMangler.StaticGetter(property.Name) : NameMangler.Getter(property.Name)) : null,
						Set = property.HasSet ? Setter(property) : null,
					});
				var constructor = type.Methods.FirstOrDefault(method => !method.Static && StringComparer.OrdinalIgnoreCase.Equals(method.Name, "__New"));
				return new CompiledClass
				{
					Name = type.Name,
					TypePath = path,
					IsStruct = type.IsStruct,
					Base = type.Base == null ? null : BaseTarget(type),
					Constructor = constructor == null ? null : Callable(constructor.Params, MethodImplementation(constructor)),
					Members = [.. members],
					NestedClasses = [.. type.Nested.Select(nested => ClassShape(nested, path + "+" + NameMangler.ClassType(nested.Name)))],
				};
			}

			private string MethodImplementation(ClassMethod method) => lowerer._classMethodImplementations.TryGetValue(method, out var implementation)
				? implementation : throw new InvalidOperationException($"Method {method.Name} has no emitted implementation.");

			private static CompiledCallable Setter(ClassProperty property)
			{
				var callable = Callable(property.Params, property.Static ? NameMangler.StaticSetter(property.Name) : NameMangler.Setter(property.Name));
				return callable with { Parameters = callable.Parameters.Add(new CompiledParameter("value")) };
			}

			private CompiledBindingTarget BaseTarget(ClassDecl type)
			{
				if (!lowerer._classBases.TryGetValue(type, out var resolved) || resolved == null)
					throw new InvalidOperationException($"The base of class {type.Name} was not resolved.");
				return resolved.Builtin is Type builtin ? External(builtin, null)
					: Script(resolved.Type, null, resolved.Decl is ClassDecl declaration ? declaration.Name : null);
			}

			// What inline C# declares is read from the compilation that emits it, so its members and nested classes are unset here.
			private CompiledClass InlineClassShape(TypeDeclarationSyntax type)
			{
				var facts = lowerer.InlineFacts(type);
				return new CompiledClass
				{
					Name = lowerer.InlineDeclaredName(type, type.Identifier.ValueText),
					TypePath = Metadata(type.Identifier.Text),
					IsStruct = facts.StructClass,
					IsInlineCSharp = true,
				};
			}

			private static CompiledCallable Callable(List<Param> parameters, string implementation) => new()
			{
				Parameters = [.. parameters.Select(parameter => new CompiledParameter(parameter.Anonymous ? null : parameter.Name,
					parameter.Optional || parameter.Default != null, parameter.ByRef, parameter.Variadic))],
				ImplementationMethodName = implementation,
			};

			private CompiledCallable InlineCallable(MethodDeclarationSyntax method) => new() { ImplementationMethodName = method.Identifier.ValueText };
		}
	}
}
