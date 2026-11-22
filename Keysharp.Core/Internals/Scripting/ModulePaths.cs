namespace Keysharp.Internals.Scripting;

/// <summary>The path and specifier rules shared by directive imports and loaded-module lookup.</summary>
internal static class ModulePaths
{
	internal static readonly StringComparer Comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
		? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

	internal const string FileModulePrefix = "__KSFile_";

	/// <summary>The class name of a compiled unit's initial module of its source group <paramref name="group"/>.</summary>
	internal static string FileModuleName(int group) => FileModulePrefix + group.ToString(System.Globalization.CultureInfo.InvariantCulture);

	/// <summary>
	/// The file each source group of a compiled instance was loaded from, as a full path. A relative one is under
	/// <paramref name="scriptDirectory"/>, and is left out without it. The script's own file, and every file of an
	/// executable, records no path and is left out too.
	/// </summary>
	internal static IEnumerable<(int Group, string File)> GroupFiles(Keysharp.Components.Scripting.SourceMetadata source, string scriptDirectory)
	{
		for (var group = 0; group < source.GroupFiles.Length; group++)
			if (source.Files[source.GroupFiles[group]].LineFile is { Length: > 0 } lineFile && (scriptDirectory != null || Path.IsPathRooted(lineFile)))
				yield return (group, Path.GetFullPath(Path.Combine(scriptDirectory ?? "", lineFile)));
	}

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
				if (!path.IsNamedPipe() && Directory.Exists(path) && !dirs.Contains(path, Comparer)) dirs.Add(path);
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

	// The variables are those of the script being compiled, whatever script is running; one without a value, such as the
	// file name of a script compiled from text, stays literal.
	internal static string Expand(string text, string scriptDir, string lineFile, string mainScriptPath) =>
		PathVariables.Expand(text, name => name.ToUpperInvariant() switch
		{
			"A_SCRIPTDIR" => scriptDir ?? "%" + name + "%",
			"A_LINEFILE" => lineFile ?? "%" + name + "%",
			"A_SCRIPTFULLPATH" => mainScriptPath ?? "%" + name + "%",
			"A_SCRIPTNAME" => Path.GetFileName(mainScriptPath) ?? "%" + name + "%",
			_ => null,
		});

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

/// <summary>
/// Expands the built-in variables AutoHotkey permits in a directive path, for #Include, #Import and #CSharp at
/// compile time and #DllLoad at load time.
/// </summary>
internal static partial class PathVariables
{
	// Restricting expansion to this set keeps it from invoking accessors with side effects or runtime-only state.
	private static readonly FrozenSet<string> names = new[]
	{
		"A_AhkPath", "A_AppData", "A_AppDataCommon", "A_ComputerName", "A_ComSpec", "A_Desktop", "A_DesktopCommon",
		"A_IsCompiled", "A_LineFile", "A_MyDocuments", "A_ProgramFiles", "A_Programs", "A_ProgramsCommon",
		"A_ScriptDir", "A_ScriptFullPath", "A_ScriptName", "A_Space", "A_StartMenu", "A_StartMenuCommon",
		"A_Startup", "A_StartupCommon", "A_Tab", "A_Temp", "A_UserName", "A_WinDir"
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Replaces each permitted %Name% in <paramref name="text"/>. An unknown name, or one that cannot be resolved, stays
	/// literal, as AutoHotkey interprets it.
	/// </summary>
	/// <param name="scriptValue">Returns the replacement for a name the caller resolves itself, "%Name%" to keep it
	/// literal, or null when the name is not the caller's, which then resolves as a system variable.</param>
	internal static string Expand(string text, Func<string, string> scriptValue)
	{
		if (string.IsNullOrEmpty(text) || text.IndexOf('%') < 0)
			return text;

		return PathVariableRegex().Replace(text, match =>
		{
			var name = match.Groups[1].Value;

			if (!names.Contains(name))
				return match.Value;

			if (scriptValue(name) is { } value)
				return value;

			try
			{
				return SystemValue(name) ?? match.Value;
			}
			catch
			{
				return match.Value;
			}
		});
	}

	private static string SystemValue(string name) => name.ToUpperInvariant() switch
	{
		"A_AHKPATH" => Keysharp.Builtins.Accessors.A_AhkPath,
		"A_APPDATA" => Keysharp.Builtins.Accessors.A_AppData,
		"A_APPDATACOMMON" => Keysharp.Builtins.Accessors.A_AppDataCommon,
		"A_COMPUTERNAME" => Keysharp.Builtins.Accessors.A_ComputerName,
		"A_DESKTOP" => Keysharp.Builtins.Accessors.A_Desktop,
		"A_DESKTOPCOMMON" => Keysharp.Builtins.Accessors.A_DesktopCommon,
		"A_ISCOMPILED" => Keysharp.Builtins.Accessors.A_IsCompiled.ToString(),
		"A_MYDOCUMENTS" => Keysharp.Builtins.Accessors.A_MyDocuments,
		"A_PROGRAMFILES" => Keysharp.Builtins.Accessors.A_ProgramFiles,
		"A_PROGRAMS" => Keysharp.Builtins.Accessors.A_Programs,
		"A_PROGRAMSCOMMON" => Keysharp.Builtins.Accessors.A_ProgramsCommon,
		"A_SPACE" => Keysharp.Builtins.Accessors.A_Space,
		"A_STARTMENU" => Keysharp.Builtins.Accessors.A_StartMenu,
		"A_STARTMENUCOMMON" => Keysharp.Builtins.Accessors.A_StartMenuCommon,
		"A_STARTUP" => Keysharp.Builtins.Accessors.A_Startup,
		"A_STARTUPCOMMON" => Keysharp.Builtins.Accessors.A_StartupCommon,
		"A_TAB" => Keysharp.Builtins.Accessors.A_Tab,
		"A_TEMP" => Keysharp.Builtins.Accessors.A_Temp,
		"A_USERNAME" => Keysharp.Builtins.Accessors.A_UserName,
#if WINDOWS
		"A_COMSPEC" => Keysharp.Builtins.Accessors.A_ComSpec,
		"A_WINDIR" => Keysharp.Builtins.Accessors.A_WinDir,
#endif
		_ => null,
	};

	[GeneratedRegex("%([A-Za-z_][A-Za-z0-9_]*)%")]
	private static partial System.Text.RegularExpressions.Regex PathVariableRegex();
}
