using System.Runtime.Loader;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Keysharp.Components.Scripting;
using Keysharp.Components.Scripting.Compiler;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Tests;

[TestFixture, Category("Internal"), Category("Module")]
public class UnitLoadContextTests : TestRunner
{
	[Test]
	public void BodyEditsKeepAssemblyIdentityWhileSignaturesChangeIt()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unit-interface-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var file = Path.Combine(directory, "Counter.ahk");
			File.WriteAllText(file, "#ErrorStdOut\n#Warn All, StdOut\nValue() => 11\nclass Box {\n}\n");
			var first = CompileUnit(file);
			File.WriteAllText(file, "#ErrorStdOut\n#Warn All, StdOut\nValue() => 29\nclass Box {\n}\n");
			var changedBody = CompileUnit(file);
			Assert.Multiple(() =>
			{
				Assert.That(changedBody.Descriptor.CodeId, Is.Not.EqualTo(first.Descriptor.CodeId));
				Assert.That(changedBody.CodeImage, Is.Not.EqualTo(first.CodeImage));
				Assert.That(ImageIdentity(changedBody).Mvid, Is.Not.EqualTo(ImageIdentity(first).Mvid));
				Assert.That(changedBody.Descriptor.NameId, Is.EqualTo(first.Descriptor.NameId));
				Assert.That(changedBody.Descriptor.InterfaceId, Is.EqualTo(first.Descriptor.InterfaceId));
				Assert.That(ImageIdentity(changedBody).Name, Is.EqualTo(ImageIdentity(first).Name));
				Assert.That(ImageIdentity(first).Name, Is.EqualTo(CompiledUnitIdentity.CanonicalName(first.Descriptor.NameId)));
			});
			File.WriteAllText(file, "#ErrorStdOut\n#Warn All, StdOut\nValue(Input) => Input + 29\nclass Box {\n}\n");
			var changedSignature = CompileUnit(file);
			Assert.That(changedSignature.Descriptor.NameId, Is.Not.EqualTo(changedBody.Descriptor.NameId));
			Assert.That(changedSignature.Descriptor.InterfaceId, Is.Not.EqualTo(changedBody.Descriptor.InterfaceId));
			Assert.That(ImageIdentity(changedSignature).Name, Is.Not.EqualTo(ImageIdentity(changedBody).Name));
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[Test]
	public void ExternalAssemblyWithUnitPrefixKeepsHostIdentity()
	{
		var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
			.Where(path => Path.GetFileNameWithoutExtension(path) is "System.Private.CoreLib" or "System.Runtime")
			.Select(path => MetadataReference.CreateFromFile(path));
		var compilation = CSharpCompilation.Create("KSU_Helper",
			[CSharpSyntaxTree.ParseText("public static class ExternalCounter { public static int Count; public static int Next() => ++Count; }")],
			framework, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		using var image = new MemoryStream();
		var emitted = compilation.Emit(image);
		Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
		var external = Assembly.Load(image.ToArray());
		var context = new UnitAssemblyLoadContext("external unit-prefix contract", name =>
			name.Name == external.GetName().Name ? external : AssemblyLoadContext.Default.LoadFromAssemblyName(name));
		context.Connect();
		var shared = context.LoadFromAssemblyName(external.GetName());
		Assert.That(shared, Is.SameAs(external));
		var counter = shared.GetType("ExternalCounter", throwOnError: true);
		Assert.That(counter.GetMethod("Next").Invoke(null, null), Is.EqualTo(1));
		Assert.That(external.GetType("ExternalCounter").GetField("Count").GetValue(null), Is.EqualTo(1));
	}

	[Test]
	public void CanonicalCopiesAndRepeatedLoadsKeepExactTypes()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-unit-context-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			const string library = "#ErrorStdOut\n#Warn All, StdOut\nclass Box {\n}\n";
			File.WriteAllText(Path.Combine(directory, "Left.ahk"), library);
			File.WriteAllText(Path.Combine(directory, "Right.ahk"), library);
			var main = Path.Combine(directory, "main.ahk");
			File.WriteAllText(main, "#ErrorStdOut\n#Warn All, StdOut\n#Warn StdOut\n#NoTrayIcon\n#Import \"Left.ahk\" as Left\n#Import \"Right.ahk\" as Right\n");
			var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = main, Output = ScriptCompilationOutput.InMemory });
			Assert.That(result.Success, Is.True, result.ErrorText);
			var graph = result.CompiledGraph;
			var first = LoadBoxes(graph);
			var second = LoadBoxes(graph);
			Assert.That(first, Has.Length.EqualTo(2));
			Assert.That(second, Has.Length.EqualTo(2));
			Assert.Multiple(() =>
			{
				Assert.That(first[0], Is.Not.EqualTo(first[1]));
				Assert.That(first[0].Assembly, Is.Not.SameAs(first[1].Assembly));
				Assert.That(first[0].FullName, Is.EqualTo(first[1].FullName));
				Assert.That(first[0].AssemblyQualifiedName, Is.EqualTo(first[1].AssemblyQualifiedName));
				Assert.That(first[0].Module.ModuleVersionId, Is.EqualTo(first[1].Module.ModuleVersionId));
				Assert.That(AssemblyLoadContext.GetLoadContext(first[0].Assembly), Is.Not.SameAs(AssemblyLoadContext.GetLoadContext(first[1].Assembly)));
				Assert.That(AssemblyLoadContext.GetLoadContext(first[0].Assembly).IsCollectible, Is.False);
				Assert.That(first[0], Is.Not.EqualTo(second[0]));
			});
			foreach (var type in first.Concat(second).Reverse())
			{
				Assert.That(Keysharp.Builtins.TypeResolver.Resolve(type.FullName, [type.Assembly]), Is.SameAs(type));
				Assert.That(Keysharp.Builtins.TypeResolver.Resolve(type.AssemblyQualifiedName, [type.Assembly]), Is.SameAs(type));
				var qualifiedArray = type.MakeArrayType();
				Assert.That(Keysharp.Builtins.TypeResolver.Resolve(qualifiedArray.AssemblyQualifiedName, [type.Assembly]), Is.SameAs(qualifiedArray));
			}
			Assert.That(Keysharp.Builtins.TypeResolver.Resolve(first[0].FullName, [first[0].Assembly, first[1].Assembly]), Is.Null);
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	private static Type[] LoadBoxes(CompiledUnitGraph graph)
	{
		var entry = CompiledUnitLoader.Load(graph);
		var units = CompiledUnitLoader.ForProgram(entry.GetType(graph.EntryUnit.Descriptor.ProgramTypeName, throwOnError: true));
		Assert.That(AssemblyLoadContext.GetLoadContext(entry).IsCollectible, Is.False);
		return units.ModuleTypes.Select(type => type.GetNestedType("Box")).Where(type => type != null).ToArray();
	}

	private static CompiledUnit CompileUnit(string file)
	{
		var result = new CompilerComponent().Compile(new ScriptCompileRequest { ScriptPath = file, Output = ScriptCompilationOutput.InMemory });
		Assert.That(result.Success, Is.True, result.ErrorText);
		return result.CompiledGraph.EntryUnit;
	}

	private static (string Name, Guid Mvid) ImageIdentity(CompiledUnit unit)
	{
		using var pe = new PEReader(new MemoryStream(unit.CodeImage, writable: false));
		var metadata = pe.GetMetadataReader();
		return (metadata.GetString(metadata.GetAssemblyDefinition().Name), metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
	}
}
