using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Keysharp.Compilation;

public partial class CompilerHelper
{
	/// <summary>
	/// Keeps the launch record of a successful compile of a script file for a run or validation (stage K): what it read, as
	/// <paramref name="inputs"/> recorded it, the build that compiled it and the references it compiled against. None is
	/// kept for a compile that read a pipe, which cannot be read again, or that resolved packages, which their provider
	/// resolves from sources the record cannot check, nor for an assembly with modules beyond its manifest's.
	/// </summary>
	private static void KeepLaunchRecord(ScriptCompilationResult compilation, CompileInputs inputs, string nameNoExt, IEnumerable<string> defines,
		int codePage, string includeFile)
	{
		if (!inputs.IsComplete || compilation.Packages != null || !IsFile(compilation.ScriptPath) || compilation.CompiledGraph is not { } graph
			|| compilation.ReferenceSnapshot == null)
			return;
		// The curated references are those beside Core, which a launch from another installation would compile against.
		_ = CompileInputs.Variable(CompileInputs.CoreDirectory);
		var build = new List<(CompileInputs.Kind, string, string)>();
		foreach (var assembly in new[] { typeof(Keysharp.Parsing.Syntax.Parser).Assembly, typeof(CompilerHelper).Assembly,
			typeof(Microsoft.CodeAnalysis.Compilation).Assembly, typeof(CSharpCompilation).Assembly })
		{
			if (string.IsNullOrEmpty(assembly.Location)) return;
			build.Add((CompileInputs.Kind.Assembly, assembly.Location, assembly.ManifestModule.ModuleVersionId.ToString()));
		}
		foreach (var reference in compilation.ReferenceSnapshot)
		{
			if (reference is not PortableExecutableReference { FilePath: { Length: > 0 } path } pe || recordedMetadata.GetValue(pe.GetMetadata(), MetadataHash) is not { } hash)
				return;
			build.Add((CompileInputs.Kind.Metadata, path, hash));
		}
		LaunchRecord.Keep(LaunchRecord.KeyOf(compilation.ScriptPath, nameNoExt, defines, codePage, includeFile), [.. inputs.Entries, .. build],
			graph, compilation.UnitPlan.Sealed.Length, compilation.Warnings, inputs.Texts);
	}

	private static readonly ConditionalWeakTable<Metadata, string> recordedMetadata = new();

	// The metadata Roslyn read, hashed as a launch hashes the file's: one module's, or null for an assembly of several.
	private static unsafe string MetadataHash(Metadata metadata)
	{
		var modules = metadata is AssemblyMetadata assembly ? assembly.GetModules() : [(ModuleMetadata)metadata];
		if (modules.Length != 1) return null;
		var reader = modules[0].GetMetadataReader();
		return CompileInputs.Hash(new ReadOnlySpan<byte>(reader.MetadataPointer, reader.MetadataLength));
	}
}
