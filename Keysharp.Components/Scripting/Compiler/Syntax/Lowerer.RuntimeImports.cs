using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation.Syntax;

internal sealed partial class Lowerer
{
	internal ScriptImportRequest Import { get; init; }
	private string ProgramNamespace => Import?.Namespace ?? "Keysharp.CompiledMain";
	private readonly Dictionary<Type, Dictionary<string, MemberInfo>> runtimeMembers = [];
	private readonly Dictionary<string, ModInfo> runtimeModules = new(StringComparer.OrdinalIgnoreCase);
	private const string ProgramPathAnnotation = "Keysharp.ProgramPath";
	private Type loadedAhk;
	private bool searchedAhk;
	private Type LoadedAhk
	{
		get
		{
			if (!searchedAhk)
			{
				searchedAhk = true;
				loadedAhk = Import?.Assemblies.SelectMany(item => item.Assembly.GetTypes()).FirstOrDefault(type =>
					type.Name == "AHK" && Script.IsModule(type) && !type.IsDefined(typeof(ModuleExtensionAttribute), false));
			}
			return loadedAhk;
		}
	}

	private static T ProgramPath<T>(T node, string path) where T : Microsoft.CodeAnalysis.SyntaxNode =>
		path.StartsWith("Program.", StringComparison.Ordinal) || path.StartsWith("MainScript.", StringComparison.Ordinal)
			? node.WithAdditionalAnnotations(new Microsoft.CodeAnalysis.SyntaxAnnotation(ProgramPathAnnotation, path)) : node;

	private sealed class ImportNamespaceRewriter(string name) : CSharpSyntaxRewriter
	{
		public override Microsoft.CodeAnalysis.SyntaxNode Visit(Microsoft.CodeAnalysis.SyntaxNode node)
		{
			if (node?.GetAnnotations(ProgramPathAnnotation).FirstOrDefault()?.Data is { } path)
			{
				path = "global::" + name + (path.StartsWith("Program.", StringComparison.Ordinal) ? "." : ".Program.") + path;
				return node is NameSyntax ? SyntaxFactory.ParseName(path) : SyntaxFactory.ParseExpression(path);
			}
			return base.Visit(node);
		}
	}

	private Dictionary<string, MemberInfo> RuntimeMembers(Type type)
	{
		if (runtimeMembers.TryGetValue(type, out var found)) return found;
		var members = runtimeMembers[type] = new(StringComparer.OrdinalIgnoreCase);
		var parts = new[] { type }.Concat(Import.Assemblies.SelectMany(item => item.Assembly.GetTypes())
			.Where(candidate => candidate.GetCustomAttribute<ModuleExtensionAttribute>()?.Module == type));
		const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
		foreach (var part in parts)
		{
			foreach (var method in part.GetMethods(flags).Where(method => !method.IsSpecialName
				&& !method.IsDefined(typeof(PublicHiddenFromUser), false)
				&& (method.IsDefined(typeof(UserDeclaredNameAttribute), false) || method.IsDefined(typeof(InlineCSharpAttribute), false))))
				members.TryAdd(Script.GetUserDeclaredName(method) ?? method.Name, method);
			foreach (var nested in part.GetNestedTypes(BindingFlags.Public).Where(nested => typeof(Keysharp.Builtins.Any).IsAssignableFrom(nested)
				&& !nested.IsDefined(typeof(PublicHiddenFromUser), false)))
				members.TryAdd(Script.GetUserDeclaredName(nested) ?? nested.Name, nested);
			foreach (var (name, holder) in Variables.GatherTypeVariables(part))
				members.TryAdd(name, (MemberInfo)holder.fi ?? holder.pi);
			foreach (var binding in part.GetCustomAttributes<ModuleBindingsAttribute>())
				for (var index = 0; index < binding.NameMemberPairs.Length; index += 2)
				{
					var name = binding.NameMemberPairs[index];
					var physical = binding.NameMemberPairs[index + 1];
					MemberInfo member = binding.Kind is ModuleBindingKind.Class or ModuleBindingKind.Module ? binding.Owner
						: binding.Owner.GetField(physical, flags) ?? (MemberInfo)binding.Owner.GetProperty(physical, flags)
						?? binding.Owner.GetMethods(flags).FirstOrDefault(method => method.Name == physical);
					if (member != null) members[name] = member;
				}
		}
		return members;
	}

	private Type RuntimeNested(Type parent, string name)
	{
		var owner = parent == Import?.MainModule ? parent.DeclaringType : parent;
		return (owner?.GetNestedTypes(BindingFlags.Public) ?? []).Concat(RuntimeMembers(parent).Values.OfType<Type>())
			.FirstOrDefault(type => Script.IsModule(type)
			&& StringComparer.OrdinalIgnoreCase.Equals(Script.GetUserDeclaredName(type) ?? type.Name, name));
	}

	private ModInfo RuntimeExtension(DirectiveStmt directive, string[] segments, ModuleGroup group, List<ModInfo> modules)
	{
		if (Import == null) return null;
		var target = segments[0].Equals("__Main", StringComparison.OrdinalIgnoreCase) ? Import.MainModule
			: segments[0].Equals("AHK", StringComparison.OrdinalIgnoreCase) ? LoadedAhk : null;
		if (target == null) return null;
		ModInfo module = null;
		for (var index = 0; index < segments.Length; index++)
		{
			if (segments[index].Length == 0 || ModuleNameError(segments[index]) != null) return null;
			if (index > 0) target = target == null ? null : RuntimeNested(target, segments[index]);
			var name = string.Join(":", segments.Take(index + 1));
			if (!runtimeModules.TryGetValue(name, out var child))
			{
				child = new ModInfo { Name = name, ClassName = "__KSModuleExtension_" + modules.Count,
					Group = group, Dir = _includeDir, Extension = target, Enclosing = module,
					MainInclusion = directive.Inclusion, Compat = Script.DefaultCompatibilityVersion,
					IsAhk = index == 0 && segments[0].Equals("AHK", StringComparison.OrdinalIgnoreCase) };
				runtimeModules[name] = child;
				module?.Nested.TryAdd(segments[index], child);
				modules.Add(child);
			}
			group.Names[name] = child;
			module = child;
		}
		if (module.IsAhk) _ahkModule = module;
		return module;
	}

	private void BindRuntimeExtensions(List<ModInfo> modules)
	{
		foreach (var module in modules.Where(module => module.Extension != null))
			foreach (var (name, member) in RuntimeMembers(module.Extension))
			{
				if (module.Exports.TryGetValue(name, out var declared) && declared != ExportK.Variable)
					Diag($"Module.Import: '{name}' is already declared in {module.Name}.");
				module.Bindings[name] = BuiltinBindingTarget(member);
				module.ExportNames.Add(name);
			}
	}
}
