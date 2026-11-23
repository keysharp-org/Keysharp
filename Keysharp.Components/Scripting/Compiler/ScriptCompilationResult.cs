using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation
{
	/// <summary>A module's inline C#, with the symbols it defines, the name of its file, which [CallerFilePath] gives (D12),
	/// and the path its diagnostics name it by as generated C#.</summary>
	internal sealed record InlineCSharpSource(string Module, CompilationUnitSyntax Unit, IReadOnlyList<string> Symbols, string FileName, string TreePath);

	/// <summary>What a project export needs beside a lowered unit's tree: its inline C# as it is compiled with the unit and
	/// the source file of each tree, and each scope's unit-local class name and source file in the order of the tree's
	/// members. A source file is null for source text.</summary>
	internal sealed record UnitSourceParts(Microsoft.CodeAnalysis.SyntaxTree[] Inline, string[] InlineFiles, (string ClassName, string SourceFile)[] Scopes);

	/// <summary>Outputs and diagnostics for one script compilation.</summary>
	public sealed class ScriptCompilationResult
	{
		private string inlineCode;


		/// <summary>The compiled units and instances of a successful compilation, in dependency order, with its schedule.</summary>
		public CompiledUnitGraph CompiledGraph { get; internal set; }
		/// <summary>Roslyn's warnings about the script's inline C#, formatted, from the emission of the unit holding it or the
		/// entry kept of that emission.</summary>
		internal string[] InlineWarnings { get; set; }
		/// <summary>Whether this compile takes units an earlier compile kept and keeps its own: a run, a validation or a run-time
		/// import whose caller wants no generated C# and no Roslyn diagnostics, which a kept unit does not have.</summary>
		internal bool ReusesUnits { get; set; }
		/// <summary>The request's units as the link step places them, with their keys and the entries kept of them.</summary>
		internal CompilerHelper.UnitLinks Links { get; set; }
		/// <summary>The application's launch data and error routing, which the compiled graph carries beside its units.</summary>
		internal ApplicationMetadata Application { get; set; } = new();
		/// <summary>The #App assembly attributes, which an artifact's bootstrap carries.</summary>
		internal IReadOnlyList<(string Attr, string Value)> ApplicationAttributes { get; set; } = [];
		/// <summary>The C# of each unit this compile emitted, in graph order: a unit taken from the store has none.</summary>
		internal IReadOnlyList<CompilationUnitSyntax> UnitTrees { get; set; }
		internal IReadOnlyList<string> UnitCodeHeaders { get; set; }
		/// <summary>The request is a <see cref="ScriptCompilationOutput.CSharpProject"/>, which needs <see cref="UnitParts"/>.</summary>
		internal bool ExportsProject { get; set; }
		/// <summary>The request is a <see cref="ScriptCompilationOutput.Assembly"/>, whose only icon is #App's.</summary>
		internal bool OmitsDefaultIcon { get; set; }
		/// <summary>Parallel to <see cref="UnitTrees"/> when <see cref="ExportsProject"/>; otherwise null.</summary>
		internal IReadOnlyList<UnitSourceParts> UnitParts { get; set; }
		/// <summary>Describes the given bound modules, in order, with the address of each module by code name; set by a
		/// successful lowering.</summary>
		internal Func<IReadOnlyList<string>, Func<string, CompiledModuleAddress>, ImmutableArray<CompiledModuleInterface>> DescribeModules { get; set; }
		/// <summary>The program-wide source metadata each unit's instance takes its part of.</summary>
		public SourceMetadata SourceMetadata { get; internal set; }
		/// <summary>The lowered top-level module classes by code name, or null when lowering failed.</summary>
		internal IReadOnlyDictionary<string, ClassDeclarationSyntax> ModuleClasses { get; set; }
		/// <summary>Collects every diagnostic Roslyn reports while emitting this compilation's units, when a caller asks for them.</summary>
		internal List<Microsoft.CodeAnalysis.Diagnostic> DiagnosticSink { get; set; }
		/// <summary>The program-wide sites each top-level module class addresses, in its own order.</summary>
		internal IReadOnlyDictionary<string, int[]> ScopeSites { get; set; }
		/// <summary>The top-level module class each alias of a top-level module class stands for, by alias number.</summary>
		internal IReadOnlyDictionary<string, string[]> ScopeAliases { get; set; }
		/// <summary>The top-level module class each warning of <see cref="SourceMetadata"/> was found in, or null.</summary>
		internal IReadOnlyList<string> WarningScopes { get; set; }
		internal Syntax.SourceUnitPlan UnitPlan { get; set; }
		/// <summary>Each file's inputs to lowering, which stubs of other units are made from.</summary>
		internal IReadOnlyList<Syntax.LoweringInput> LoweringInputs { get; set; }
		/// <summary>The assembly of a .cks, .dll or executable: its program's own unit, with the others inside it.</summary>
		internal byte[] ProgramImage { get; set; }
		/// <summary>The unit reuse report, when the request asked for one and compilation succeeded.</summary>
		internal UnitReuseReport UnitReuseReport { get; set; }
		internal IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference> ReferenceSnapshot { get; set; }
		internal IReadOnlyDictionary<string, byte[]> ResourceSnapshot { get; set; }

		internal string ScriptPath { get; set; }

		/// <summary>Parse and lower diagnostics.</summary>
		public CompilerErrorCollection Errors { get; } = new();

		/// <summary>The generated inline C# tree source, if any.</summary>
		public string InlineCode => inlineCode ??= InlineSources.Count == 0 ? null
			: string.Join(System.Environment.NewLine + System.Environment.NewLine, InlineSources.Select(source => source.Unit.ToFullString()));

		internal IReadOnlyList<InlineCSharpSource> InlineSources { get; set; } = [];

		internal IReadOnlyCollection<string> InlineDefines { get; set; } = [];

		internal IReadOnlyCollection<string> RequiredProviders { get; set; } = [];

		internal IReadOnlyCollection<string> RequiredComponents { get; set; } = [];

		/// <summary>The resolved application startup handoff, or null when the script declares no application data or
		/// startup controls. Embedded in the assembly for the runtime to read.</summary>
		internal Keysharp.Internals.Scripting.AppManifest Manifest { get; set; }

		internal bool ErrorStdOut { get; set; }

		internal PackageManifest Packages { get; set; }

		/// <summary>A required #Package failed to resolve in a compile which was not allowed to restore packages.</summary>
		internal bool PackageRestoreNeeded { get; set; }

		/// <summary>The lowered C#, when the compile was asked for it, also when the C# failed to compile.</summary>
		internal string GeneratedCode { get; set; }

		/// <summary>Formatted script and inline-C# warnings.</summary>
		public string Warnings { get; internal set; }

		internal void AppendWarnings(string more)
		{
			if (!string.IsNullOrEmpty(more))
				Warnings = string.IsNullOrEmpty(Warnings) ? more.Trim() : Warnings + "\n" + more.Trim();
		}
	}
}
