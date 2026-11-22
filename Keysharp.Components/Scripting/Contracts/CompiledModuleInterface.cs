using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;

namespace Keysharp.Components.Scripting;

/// <summary>
/// Where a logical module lives: unit slot -1 for the describing unit, otherwise one of its dependency slots, a
/// unit-local module slot and the module class's CLR metadata name. Never a path or a process-wide ordinal.
/// </summary>
public sealed record CompiledModuleAddress(int UnitSlot, int ModuleSlot, string TypeName);

/// <summary>
/// The script-visible surface of one compiled logical module, enough for an importer to bind against it without
/// its source, syntax tree or CLR types. <see cref="Names"/> is sorted by
/// <see cref="StringComparer.OrdinalIgnoreCase"/>, the rule scripts look names up by.
/// </summary>
public sealed record CompiledModuleInterface
{
	public CompiledModuleAddress Address { get; init; }
	/// <summary>An explicit <c>#Module</c> name. Null for a file's initial module, whose display name depends on whether
	/// the file is the application or an import and belongs to source metadata.</summary>
	public string Name { get; init; }
	/// <summary>The compatibility line of the module's code, such as <c>2.0.0</c>.</summary>
	public string Compatibility { get; init; }
	/// <summary>The module has a <c>#Startup</c> section, which a schedule runs before declarations.</summary>
	public bool HasStartup { get; init; }
	/// <summary>
	/// The compiled module this one reopens, or null. A module imported at run time can reopen a module the application
	/// has loaded: its code is a module of its own, whose declarations are added to the reopened module's names.
	/// </summary>
	public CompiledModuleAddress Extends { get; init; }
	/// <summary>
	/// The #Hotstring options the module's code ends with which decide how a hotstring body is read (X, R and T), as
	/// option letters, or null for the defaults. A run-time import's sections reopening the module continue from them.
	/// </summary>
	public string HotstringOptions { get; init; }
	public ImmutableArray<CompiledModuleName> Names { get; init; } = [];

	/// <summary>The binding of <paramref name="name"/>, which an explicit named import may take.</summary>
	public bool TryFind(string name, out CompiledModuleName binding)
	{
		binding = null;
		if (name == null || Names.IsDefault) return false;
		int low = 0, high = Names.Length - 1;
		while (low <= high)
		{
			var middle = (low + high) >>> 1;
			var order = StringComparer.OrdinalIgnoreCase.Compare(Names[middle].Name, name);
			if (order == 0)
			{
				binding = Names[middle];
				return true;
			}
			if (order < 0) low = middle + 1;
			else high = middle - 1;
		}
		return false;
	}

	/// <summary>As <see cref="TryFind"/>; a sealed module has no member it did not compile, so absence is an error.</summary>
	public CompiledModuleName Find(string name) => TryFind(name, out var binding) ? binding
		: throw new KeyNotFoundException($"module '{Name ?? Address?.TypeName}' has no exported member named '{name}'");

	/// <summary>What a <c>{ * }</c> import of the module supplies.</summary>
	[JsonIgnore]
	public IEnumerable<CompiledModuleName> WildcardNames => Names.Where(binding => binding.IsWildcardExport);
}

/// <summary>One script-visible name of a module and what it is bound to.</summary>
public sealed record CompiledModuleName
{
	public string Name { get; init; } = "";
	/// <summary>One of <see cref="CompiledNameProvenance"/>.</summary>
	public string Provenance { get; init; } = "";
	/// <summary>A <c>{ * }</c> import of the module supplies this name. Every listed name may be imported explicitly.</summary>
	public bool IsWildcardExport { get; init; }
	/// <summary>One of <see cref="CompiledNameKind"/>.</summary>
	public string Kind { get; init; } = "";
	/// <summary>One of <see cref="CompiledBindingStorage"/>: how the target holds the value.</summary>
	public string Storage { get; init; } = "";
	/// <summary>What a read-only error calls the name (<c>Func</c>, <c>Class</c>, <c>Module</c>, <c>built-in variable</c>), or null when it can be assigned.</summary>
	public string ReadOnlyKind { get; init; }
	/// <summary>The name can be passed by reference.</summary>
	public bool CanReference { get; init; }
	/// <summary>The member holding the value. An alias names its final owner, through any re-export chain.</summary>
	public CompiledBindingTarget Target { get; init; }
	/// <summary>The module a module-valued name refers to: a target whose member is null.</summary>
	public CompiledBindingTarget ModuleValue { get; init; }
	/// <summary>The parameters and implementation of a function this module declares.</summary>
	public CompiledCallable Callable { get; init; }
	/// <summary>The shape of a class this module declares.</summary>
	public CompiledClass Class { get; init; }

	[JsonIgnore]
	public bool IsWritable => ReadOnlyKind == null;
}

/// <summary>
/// A bound member: a member of generated script code, or of an ordinary CLR assembly such as Keysharp.Core or a
/// package. Exactly one is set.
/// </summary>
public sealed record CompiledBindingTarget
{
	public CompiledScriptMember Script { get; init; }
	public CompiledExternalMember External { get; init; }
}

/// <summary>
/// A member of generated code: the module at (<paramref name="UnitSlot"/>, <paramref name="ModuleSlot"/>), the
/// nested type path below its module class (empty for the class itself, nested types joined by <c>+</c>), the CLR
/// member, null for a type, and the script name the owning module declares it under.
/// </summary>
public sealed record CompiledScriptMember(int UnitSlot, int ModuleSlot, string TypePath, string MemberName, string Name);

/// <summary>A member of an ordinary CLR assembly: its full assembly name, metadata type name and member, null for a type.</summary>
public sealed record CompiledExternalMember(string AssemblyName, string TypeName, string MemberName);

/// <summary>A callable's parameters, in order, and the CLR method implementing it on its owner type.</summary>
public sealed record CompiledCallable
{
	/// <summary>Script parameters, excluding the receiver. A signature inline C# declares is unset until the compilation
	/// that emits it is read, and a unit is valid only once every one is set.</summary>
	public ImmutableArray<CompiledParameter> Parameters { get; init; }
	public string ImplementationMethodName { get; init; } = "";

	/// <summary>The names a call can bind by name, or null where a variadic parameter takes any name.</summary>
	[JsonIgnore]
	public IReadOnlyList<string> NamedParameters => Parameters.IsDefault ? throw new InvalidOperationException("The callable's signature is unresolved.")
		: Parameters.Any(parameter => parameter.IsVariadic) ? null
		: [.. Parameters.Select(parameter => parameter.Name)];
}

/// <summary>A parameter. A default is evaluated by the compiled callee, so only its existence is recorded.</summary>
public sealed record CompiledParameter(string Name, bool IsOptional = false, bool IsByRef = false, bool IsVariadic = false);

/// <summary>A class a module declares, as name resolution, base classes and named-argument checks see it.</summary>
public sealed record CompiledClass
{
	public string Name { get; init; } = "";
	/// <summary>The class's nested type path below its module class.</summary>
	public string TypePath { get; init; } = "";
	public bool IsStruct { get; init; }
	/// <summary>The class itself is declared by inline C#.</summary>
	public bool IsInlineCSharp { get; init; }
	/// <summary>The source declaration's resolved base, or null for an implicit base or one supplied by CLR metadata.</summary>
	public CompiledBindingTarget Base { get; init; }
	/// <summary>The class's own instance <c>__New</c>, or null where it inherits one.</summary>
	public CompiledCallable Constructor { get; init; }
	/// <summary>Its members and nested classes, what inline C# adds included. A class inline C# declares has them unset
	/// until the compilation that emits it is read, and a unit is valid only once both are set.</summary>
	public ImmutableArray<CompiledClassMember> Members { get; init; }
	public ImmutableArray<CompiledClass> NestedClasses { get; init; }
}

/// <summary>A method (<see cref="Call"/>) or property (<see cref="Get"/>/<see cref="Set"/>, with index parameters) of a class.</summary>
public sealed record CompiledClassMember
{
	public string Name { get; init; } = "";
	public bool IsStatic { get; init; }
	public CompiledCallable Call { get; init; }
	public CompiledCallable Get { get; init; }
	public CompiledCallable Set { get; init; }
}

public static class CompiledNameProvenance
{
	/// <summary>Declared by the module's script code.</summary>
	public const string Declared = "Declared";
	/// <summary>Declared by the module's inline C#.</summary>
	public const string Inline = "Inline";
	/// <summary>Storage the module gained because a source importer named it.</summary>
	public const string Synthetic = "Synthetic";
	/// <summary>A named or whole-module import.</summary>
	public const string Imported = "Imported";
	/// <summary>Reached through a <c>{ * }</c> import.</summary>
	public const string Wildcard = "Wildcard";
}

public static class CompiledNameKind
{
	public const string Variable = "Variable";
	public const string Function = "Function";
	public const string Class = "Class";
	public const string Module = "Module";
}

/// <summary>The storage names of <c>Keysharp.Runtime.ModuleBindingKind</c>.</summary>
public static class CompiledBindingStorage
{
	public const string Field = "Field";
	public const string Property = "Property";
	public const string BuiltinVariable = "BuiltinVariable";
	public const string Function = "Function";
	public const string Class = "Class";
	public const string Module = "Module";
}
