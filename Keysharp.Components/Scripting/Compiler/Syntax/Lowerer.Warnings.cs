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
		private void ApplyWarnDirective(DirectiveStmt directive, ModInfo module)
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

		private static WarnSettings WarningsOf(ModInfo module) => module.Warn ?? module.Group.Root?.Warn ?? WarnSettings.Default;

		private void SetWarningModes(ModInfo module)
		{
			string Mode(string value) => value == WarnOn ? _warnDefaultMode == WarnOff ? null : _warnDefaultMode : value == WarnOff ? null : value;
			var settings = WarningsOf(module);
			_warnVarUnset = Mode(settings.VarUnset);
			_warnUnreachable = Mode(settings.Unreachable);
			_warnLocalSameAsGlobal = Mode(settings.LocalSameAsGlobal);
			_warnNamedArg = Mode(settings.NamedArg);
			_warnExperimental = Mode(settings.Experimental);
		}
	}
}
