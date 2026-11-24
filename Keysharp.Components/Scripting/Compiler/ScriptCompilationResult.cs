using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Keysharp.Compilation
{
	internal sealed record InlineCSharpSource(string Module, CompilationUnitSyntax Unit);

	/// <summary>Outputs and diagnostics for one script compilation.</summary>
	public sealed class ScriptCompilationResult
	{
		private string inlineCode;
		internal Keysharp.Components.Scripting.ScriptImportRequest Import { get; set; }

		/// <summary>The lowered tree, or null on failure.</summary>
		public CompilationUnitSyntax Unit { get; internal set; }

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

		/// <summary>The text of each source file by file index, which a compile that is about to run embeds; null otherwise.</summary>
		internal IReadOnlyList<string> SourceTexts { get; set; }

		/// <summary>Formatted script and inline-C# warnings.</summary>
		public string Warnings { get; internal set; }

		internal void AppendWarnings(string more)
		{
			if (!string.IsNullOrEmpty(more))
				Warnings = string.IsNullOrEmpty(Warnings) ? more.Trim() : Warnings + "\n" + more.Trim();
		}
	}
}
