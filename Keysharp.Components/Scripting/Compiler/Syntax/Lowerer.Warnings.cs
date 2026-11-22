using System.Linq;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{
		/// <summary>
		/// A module's #Warn settings, each "Off", "On" for the program's default mode, or a mode of its own. A file's first
		/// module starts from <see cref="Default"/>, a module created by #Module from those of the module open before it, and
		/// a reopened module keeps its own, as in AutoHotkey.
		/// </summary>
		private readonly record struct WarnSettings(string VarUnset, string Unreachable, string LocalSameAsGlobal, string NamedArg, string Experimental)
		{
			public static WarnSettings Default => new(WarnOn, WarnOn, WarnOff, WarnOn, WarnOff);
		}

		private const string WarnOn = "On", WarnOff = "Off";

		// What "On" shows as, which is the program's: the last lone `#Warn Mode` loaded sets it.
		private string _warnDefaultMode = "MsgBox";

		private static string WarnModeNamed(ReadOnlySpan<char> text) => text switch
		{
			var s when s.Equals("MsgBox", StringComparison.OrdinalIgnoreCase) => "MsgBox",
			var s when s.Equals("StdOut", StringComparison.OrdinalIgnoreCase) => "StdOut",
			var s when s.Equals("OutputDebug", StringComparison.OrdinalIgnoreCase) => "OutputDebug",
			var s when s.Equals(WarnOn, StringComparison.OrdinalIgnoreCase) => WarnOn,
			var s when s.Equals(WarnOff, StringComparison.OrdinalIgnoreCase) => WarnOff,
			_ => null
		};

		/// <summary>Applies one <c>#Warn [Type], [Mode]</c> to the settings of the module open at it.</summary>
		private void ApplyWarnDirective(DirectiveStmt directive, ModuleInfo module)
		{
			var args = (directive.Args ?? "").AsSpan().Trim();
			var comma = args.IndexOf(',');
			var type = comma < 0 ? args : args[..comma].Trim();
			var modeText = comma < 0 ? ReadOnlySpan<char>.Empty : args[(comma + 1)..].Trim();
			// A mode can stand alone, in place of the type.
			if (comma < 0 && WarnModeNamed(type) != null)
			{
				modeText = type;
				type = default;
			}
			var mode = modeText.IsEmpty ? WarnOn : WarnModeNamed(modeText) ?? "MsgBox";
			var settings = module.Warn ?? WarnSettings.Default;

			if (type.IsEmpty)
			{
				if (mode != WarnOn)
				{
					_warnDefaultMode = mode;
					return;
				}
				settings = modeText.IsEmpty ? WarnSettings.Default : settings with { VarUnset = mode, Unreachable = mode, NamedArg = mode };
			}
			else if (type.Equals("All", StringComparison.OrdinalIgnoreCase))
				settings = new(mode, mode, mode, mode, mode);
			else if (type.Equals("VarUnset", StringComparison.OrdinalIgnoreCase))
				settings = settings with { VarUnset = mode };
			else if (type.Equals("Unreachable", StringComparison.OrdinalIgnoreCase))
				settings = settings with { Unreachable = mode };
			else if (type.Equals("LocalSameAsGlobal", StringComparison.OrdinalIgnoreCase))
				settings = settings with { LocalSameAsGlobal = mode };
			else if (type.Equals("NamedArg", StringComparison.OrdinalIgnoreCase))
				settings = settings with { NamedArg = mode };
			else if (type.Equals("Experimental", StringComparison.OrdinalIgnoreCase))
				settings = settings with { Experimental = mode };
			else
			{
				ActivateErrorStdOutBefore(module.FirstErrorStdOutSourceOrder, directive.SourceOrder);
				Diag($"#Warn: unrecognized warning type '{type}'");
				return;
			}
			module.Warn = settings;
		}

		private static WarnSettings WarningsOf(ModuleInfo module) => module.Warn ?? module.Group.Root?.Warn ?? WarnSettings.Default;

		// A module's settings travel with its instance, for a Module.Import that reopens it.
		private void RecordWarningSettings(ModuleInfo module)
		{
			if (WarningsOf(module) is var settings && settings != WarnSettings.Default)
				_warningSettings.Add(new SourceWarningSettings
				{
					TypeName = Keywords.MainNamespaceName + ".Program+" + module.CodeName.Replace('.', '+'),
					VarUnset = settings.VarUnset, Unreachable = settings.Unreachable, LocalSameAsGlobal = settings.LocalSameAsGlobal,
					NamedArg = settings.NamedArg, Experimental = settings.Experimental,
				});
		}

		private static WarnSettings RecordedWarnings(SourceMetadata source, string typeName) =>
			source.WarningSettings.FirstOrDefault(entry => entry.TypeName == typeName) is { } entry
				? new(entry.VarUnset, entry.Unreachable, entry.LocalSameAsGlobal, entry.NamedArg, entry.Experimental)
				: WarnSettings.Default;
	}
}
