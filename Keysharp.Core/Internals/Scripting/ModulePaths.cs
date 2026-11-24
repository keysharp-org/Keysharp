namespace Keysharp.Internals.Scripting;

/// <summary>The path and specifier rules shared by directive imports and loaded-module lookup.</summary>
internal static class ModulePaths
{
	internal static readonly StringComparer Comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
		? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	// The Lib folders searched after the script's own. Compiled output names a file in one by its marker, not its path.
	internal static IEnumerable<(string Dir, string Marker)> SharedLibraryDirectories()
	{
		string docs = null, exeDir = null;
		try { docs = Keysharp.Builtins.Accessors.A_MyDocuments; } catch { }
		try { exeDir = Path.GetDirectoryName(Environment.ProcessPath); } catch { }
		if (!string.IsNullOrEmpty(docs))
		{
			yield return (Path.Combine(docs, "Keysharp", "Lib"), "<UserLib>/");
			yield return (Path.Combine(docs, "AutoHotkey", "Lib"), "<UserLib>/");
		}
		if (!string.IsNullOrEmpty(exeDir)) yield return (Path.Combine(exeDir, "Lib"), "<StdLib>/");
	}

	internal static List<string> SearchDirectories(bool include, string scriptDir, string moduleFile, string mainScriptPath)
	{
		if (moduleFile == "*") moduleFile = null;
		var moduleDir = Path.GetDirectoryName(moduleFile);
		if (string.IsNullOrEmpty(moduleDir)) moduleDir = scriptDir ?? Directory.GetCurrentDirectory();
		var dirs = new List<string>();
		void Add(string path)
		{
			try
			{
				path = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(moduleDir, path));
				if (!path.IsNamedPipe() && !dirs.Contains(path, Comparer)) dirs.Add(path);
			}
			catch { }
		}
		Add(include ? Path.Combine(moduleDir, "Lib") : moduleDir);
		if (!string.IsNullOrEmpty(scriptDir)) Add(include ? Path.Combine(scriptDir, "Lib") : scriptDir);
		var spec = Environment.GetEnvironmentVariable("AhkLibPath");
		if (string.IsNullOrEmpty(spec))
			foreach (var library in SharedLibraryDirectories()) Add(library.Dir);
		else
			foreach (var path in Expand(spec, scriptDir, moduleFile, mainScriptPath).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
				Add(NormalizeSeparators(path));
		return dirs;
	}

	private static readonly HashSet<string> includePathVars = new(System.StringComparer.OrdinalIgnoreCase)
	{
		"A_AhkPath", "A_AppData", "A_AppDataCommon", "A_ComputerName", "A_ComSpec", "A_Desktop", "A_DesktopCommon",
		"A_IsCompiled", "A_LineFile", "A_MyDocuments", "A_ProgramFiles", "A_Programs", "A_ProgramsCommon",
		"A_ScriptDir", "A_ScriptFullPath", "A_ScriptName", "A_Space", "A_StartMenu", "A_StartMenuCommon",
		"A_Startup", "A_StartupCommon", "A_Tab", "A_Temp", "A_UserName", "A_WinDir"
	};

	// Expands %BuiltInVar% references in a path string. The script's own variables come from the caller (the parse
	// context), which is the script being compiled, whatever script is running; the rest come from the Accessors
	// built-ins (restricted to includePathVars). An unrecognized %name% (or one that can't be resolved, such as the
	// file name of a script compiled from text) is left verbatim, matching AutoHotkey's "interpreted literally" rule.
	internal static string Expand(string s, string scriptDir, string lineFile, string mainScriptPath)
	{
		if (string.IsNullOrEmpty(s) || s.IndexOf('%') < 0) return s;
		return Regex.Replace(s, @"%([A-Za-z_][A-Za-z0-9_]*)%", m =>
		{
			var name = m.Groups[1].Value;
			if (!includePathVars.Contains(name)) return m.Value;
			if (name.Equals("A_ScriptDir", System.StringComparison.OrdinalIgnoreCase)) return scriptDir ?? m.Value;
			if (name.Equals("A_LineFile", System.StringComparison.OrdinalIgnoreCase)) return lineFile ?? m.Value;
			if (name.Equals("A_ScriptFullPath", System.StringComparison.OrdinalIgnoreCase)) return mainScriptPath ?? m.Value;
			if (name.Equals("A_ScriptName", System.StringComparison.OrdinalIgnoreCase)) return System.IO.Path.GetFileName(mainScriptPath) ?? m.Value;
			try
			{
				var prop = typeof(Keysharp.Builtins.Accessors).GetProperty(name,
					System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.IgnoreCase);
				return prop?.GetValue(null)?.ToString() ?? m.Value;
			}
			catch { return m.Value; }
		});
	}

	/// <summary>
	/// Maps the separators of a directive path onto the host's. A directive path is a literal the script author wrote,
	/// so '\' and '/' both separate components on every platform; otherwise an AHK library's <c>#Include Lib\Thing.ahk</c>
	/// would name, on Unix, one file whose name contains a backslash. Such a file then cannot be named by a directive,
	/// which is the better trade. <paramref name="separator"/> defaults to the host's and keeps the Unix mapping
	/// testable on Windows.
	/// </summary>
	internal static string NormalizeSeparators(string path, char separator = '\0')
	{
		if (separator == '\0') separator = Path.DirectorySeparatorChar;
		return separator == '\\' || string.IsNullOrEmpty(path) || path.IndexOf('\\') < 0 ? path : path.Replace('\\', separator);
	}

	internal static IEnumerable<string> FileCandidates(string directory, string name)
	{
		var exact = Path.Combine(directory, name);
		yield return exact;
		// Directory modules use __Init before extension fallback.
		yield return Path.Combine(exact, "__Init.ks");
		yield return Path.Combine(exact, "__Init.ahk");
		yield return exact + ".ks";
		yield return exact + ".ahk";
	}

	internal static (string Head, string[] Segments) SplitSpecifier(string specifier)
	{
		var head = specifier.Length;
		for (var colon = specifier.LastIndexOf(':'); colon >= 0; colon = colon > 0 ? specifier.LastIndexOf(':', colon - 1) : -1)
		{
			var text = specifier.AsSpan(colon + 1, head - colon - 1);
			if (text.IsEmpty ? head != specifier.Length : HasNonIdentifier(text)) break;
			head = colon;
		}
		return head == specifier.Length ? (specifier, []) : (specifier[..head], specifier[(head + 1)..].Split(':'));
	}

	private static bool HasNonIdentifier(ReadOnlySpan<char> text)
	{
		foreach (var c in text)
			if (!(c == '_' || c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || c >= 0x80)) return true;
		return false;
	}
}
