using Keysharp.Builtins;

namespace Keysharp.Runtime.Debugging
{
	internal sealed partial class DebugSession
	{
		private sealed class Breakpoint
		{
			internal int Id, File, Line;
			internal bool Enabled = true, Temporary, Exception;
		}

		// Every breakpoint by id, guarded by the gate, and the ones a checkpoint tests, replaced whole on each change.
		private readonly Dictionary<int, Breakpoint> breakpoints = [];
		private volatile Dictionary<(int File, int Line), Breakpoint> armed = [];
		// The enabled exception breakpoint, of which there is at most one, as in AutoHotkey.
		private volatile Breakpoint exceptionBreakpoint;
		private int nextBreakpointId = 1;

		// Checkpoint lines from the loaded programs, replaced whole as run-time imports add programs.
		private volatile CodeLines codeLines = new(-1, []);

		private sealed record CodeLines(int Programs, Dictionary<int, SortedSet<int>> Lines);

		private bool HasBreakpoints => armed.Count != 0;

		private (int File, int Line, int Column) Site(int location, int column = 0) =>
			location != 0 && (uint)(location >>> CallStack.LineBits) < (uint)script.SourceFiles.Length
				? (location >>> CallStack.LineBits, location & ((1 << CallStack.LineBits) - 1), column) : (-1, 0, 0);

		private bool TakeBreakpoint(int file, int line)
		{
			if (!armed.TryGetValue((file, line), out var breakpoint))
				return false;

			if (breakpoint.Temporary)
				lock (gate)
				{
					_ = breakpoints.Remove(breakpoint.Id);
					Rearm();
				}

			return true;
		}

		// Caller holds the gate.
		private void Rearm()
		{
			armed = breakpoints.Values.Where(b => b.Enabled && !b.Exception).ToDictionary(b => (b.File, b.Line));
			exceptionBreakpoint = breakpoints.Values.FirstOrDefault(b => b.Enabled && b.Exception);
		}

		private int FileIndex(string path)
		{
			if (string.IsNullOrEmpty(path))
				return -1;

			var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			var files = script.SourceFiles;
			var full = Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;

			for (var i = 0; i < files.Length; i++)
				if (string.Equals(files[i], path, comparison)
					|| Path.IsPathRooted(files[i]) && string.Equals(Path.GetFullPath(files[i]), full, comparison))
					return i;

			return -1;
		}

		// The first line at or after the one asked for that has a statement, in the file, as AutoHotkey places a breakpoint.
		private int CodeLine(int file, int line)
		{
			var programs = script.Imports.ProgramTypes;
			var table = codeLines;

			if (table.Programs != programs.Length)
			{
				const BindingFlags any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
				var lines = new Dictionary<int, SortedSet<int>>();

				foreach (var type in programs)
					if (type.GetNestedType(Keywords.CheckpointsClassName, any)?.GetField(Keywords.CheckpointsFieldName, any)?.GetValue(null) is int[] locations)
						foreach (var location in locations)
							if (Site(location) is { File: >= 0 } site)
								_ = lines.GetOrAdd(site.File).Add(site.Line);

				codeLines = table = new(programs.Length, lines);
			}

			return table.Lines.TryGetValue(file, out var fileLines) && fileLines.GetViewBetween(line, int.MaxValue) is { Count: > 0 } after ? after.Min : 0;
		}

		private string BreakpointXml(Breakpoint b)
		{
			var state = b.Enabled ? "enabled" : "disabled";
			var temporary = b.Temporary ? " temporary=\"1\"" : "";
			return b.Exception
				? $"<breakpoint id=\"{b.Id}\" type=\"exception\" state=\"{state}\" exception=\"Any\"{temporary}/>"
				: $"<breakpoint id=\"{b.Id}\" type=\"line\" state=\"{state}\" filename=\"{Dbgp.Escape(Dbgp.FileUri(script.SourceFiles[b.File]))}\""
					+ $" lineno=\"{b.Line}\"{temporary}/>";
		}

		/// <summary>Commands that touch no frame of the script, which either thread may serve. False for an unknown command.</summary>
		private bool HandleCommon(DbgpCommand command)
		{
			var tid = Dbgp.Escape(command.TransactionId);

			switch (command.Name)
			{
				case "feature_get":
					FeatureGet(command);
					return true;

				case "feature_set":
					FeatureSet(command);
					return true;

				case "typemap_get":
					Send($"<response command=\"typemap_get\" transaction_id=\"{tid}\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">"
						+ "<map name=\"string\" type=\"string\" xsi:type=\"xsd:string\"/><map name=\"integer\" type=\"int\" xsi:type=\"xsd:long\"/>"
						+ "<map name=\"float\" type=\"float\" xsi:type=\"xsd:double\"/><map name=\"object\" type=\"object\"/><map name=\"undefined\" type=\"null\"/></response>");
					return true;

				case "context_names":
					Send($"<response command=\"context_names\" transaction_id=\"{tid}\"><context name=\"Local\" id=\"0\"/><context name=\"Global\" id=\"1\"/></response>");
					return true;

				case "stdout":
				case "stderr":
					if (!command.TryInt('c', out var mode) || mode is < 0 or > 2)
					{
						SendError(command, DbgpError.InvalidOptions);
						return true;
					}

					// Standard output already reaches the process's own stdout, which an IDE that launched the script reads.
					var supported = command.Name == "stderr";

					if (supported)
						stderrMode = mode;

					Send($"<response command=\"{command.Name}\" success=\"{(supported ? 1 : 0)}\" transaction_id=\"{tid}\"/>");
					return true;

				case "property_set":
					// The one assignment an IDE makes on connecting. Script variables change only while the script is stopped.
					if (string.Equals(command.Arg('n'), "A_DebuggerName", StringComparison.OrdinalIgnoreCase))
					{
						ideName = command.Data ?? "";
						Send($"<response command=\"property_set\" success=\"1\" transaction_id=\"{tid}\"/>");
					}
					else
						SendError(command, DbgpError.Unavailable);

					return true;

				case "source":
					Source(command);
					return true;

				case "breakpoint_set":
					BreakpointSet(command);
					return true;

				case "breakpoint_get":
				case "breakpoint_remove":
				case "breakpoint_update":
					BreakpointById(command);
					return true;

				case "breakpoint_list":
					lock (gate)
						Send($"<response command=\"breakpoint_list\" transaction_id=\"{tid}\">{string.Concat(breakpoints.Values.OrderBy(b => b.Id).Select(BreakpointXml))}</response>");

					return true;
			}

			return false;
		}

		private static readonly string[] commandNames =
		[
			"status", "feature_get", "feature_set", "run", "step_into", "step_over", "step_out", "stop", "detach", "break",
			"breakpoint_set", "breakpoint_get", "breakpoint_update", "breakpoint_remove", "breakpoint_list", "stack_depth",
			"stack_get", "context_names", "context_get", "typemap_get", "property_get", "property_value", "property_set",
			"source", "stdout", "stderr",
		];

		private void FeatureGet(DbgpCommand command)
		{
			var name = command.Arg('n');

			if (name == null)
			{
				SendError(command, DbgpError.InvalidOptions);
				return;
			}

			var value = name switch
			{
				"language_supports_threads" => "0",
				"language_name" => "AutoHotkey",
				// The AutoHotkey language level the runtime implements, which an IDE parses as an AutoHotkey version.
				// Keysharp's own version is in the init packet's engine element.
				"language_version" => Accessors.A_AhkVersion,
				"encoding" => "UTF-8",
				"protocol_version" => "1",
				"supports_async" => "1",
				"data_encoding" => "base64",
				"breakpoint_languages" => "AutoHotkey",
				"breakpoint_types" => "line exception",
				"multiple_sessions" => "0",
				"supports_postmortem" => "0",
				"max_data" => maxData.ToString(CultureInfo.InvariantCulture),
				"max_children" => maxChildren.ToString(CultureInfo.InvariantCulture),
				"max_depth" => maxDepth.ToString(CultureInfo.InvariantCulture),
				_ => null,
			};
			var supported = value != null || commandNames.Contains(name);
			Send($"<response command=\"feature_get\" feature_name=\"{Dbgp.Escape(name)}\" supported=\"{(supported ? 1 : 0)}\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\">{Dbgp.Escape(value ?? "")}</response>");
		}

		private void FeatureSet(DbgpCommand command)
		{
			var name = command.Arg('n');

			if (name == null || command.Arg('v') == null)
			{
				SendError(command, DbgpError.InvalidOptions);
				return;
			}

			var success = command.TryInt('v', out var value) && value >= 0;

			if (success)
				switch (name)
				{
					// As AutoHotkey, 0 lifts the limit, which at least one IDE relies on.
					case "max_data": maxData = value == 0 ? int.MaxValue : value; break;
					case "max_children": maxChildren = value; break;
					case "max_depth": maxDepth = value; break;
					default: success = false; break;
				}

			Send($"<response command=\"feature_set\" feature=\"{Dbgp.Escape(name)}\" success=\"{(success ? 1 : 0)}\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\"/>");
		}

		private void Source(DbgpCommand command)
		{
			var path = command.Arg('f') is { } uri ? Dbgp.PathFromUri(uri) : script.scriptPath;
			string[] lines = null;
			var file = FileIndex(path);

			if (file >= 0 && script.SourceLines is { } all && file < all.Length)
				lines = all[file];

			if (lines == null)
			{
				try
				{
					lines = File.ReadAllLines(path);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
				{
					SendError(command, DbgpError.CannotOpenFile);
					return;
				}
			}

			var begin = command.TryInt('b', out var b) ? Math.Max(1, b) : 1;
			var end = command.TryInt('e', out var e) ? Math.Min(lines.Length, e) : lines.Length;
			var text = begin > end ? "" : string.Join("\n", lines[(begin - 1)..end]);
			Send($"<response command=\"source\" success=\"1\" encoding=\"base64\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\">{Dbgp.Base64(text)}</response>");
		}

		private void BreakpointSet(DbgpCommand command)
		{
			var type = command.Arg('t') ?? "line";
			var enabled = true;
			var temporary = false;

			foreach (var (name, value) in command.Args)
				switch (name)
				{
					case 't' or 'f' or 'n':
						break;

					case 's' when value is "enabled" or "disabled":
						enabled = value == "enabled";
						break;

					case 's':
						SendError(command, DbgpError.BreakpointState);
						return;

					case 'r':
						temporary = value != "0";
						break;

					// As AutoHotkey, an exception breakpoint stops for any error.
					case 'x' when value == "Any":
						break;

					// A hit count, a condition or a function: not supported.
					default:
						SendError(command, DbgpError.InvalidOptions);
						return;
				}

			if (type == "exception" && command.Arg('f') == null && command.Arg('n') == null && command.Data == null)
			{
				Breakpoint exception;

				lock (gate)
				{
					exception = breakpoints.Values.FirstOrDefault(b => b.Exception);

					if (exception == null)
						breakpoints.Add(nextBreakpointId, exception = new Breakpoint { Id = nextBreakpointId++, Exception = true, File = -1 });

					exception.Enabled = enabled;
					exception.Temporary = temporary;
					Rearm();
				}

				Send($"<response command=\"breakpoint_set\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\" state=\"{(enabled ? "enabled" : "disabled")}\" id=\"{exception.Id}\"/>");
				return;
			}

			if (type != "line" || command.Data != null || command.Arg('x') != null)
			{
				SendError(command, DbgpError.BreakpointType);
				return;
			}

			var path = command.Arg('f') is { } uri ? Dbgp.PathFromUri(uri) : script.scriptPath;
			var file = FileIndex(path);

			var line = command.TryInt('n', out var requested) && requested >= 1 && file >= 0 ? CodeLine(file, requested) : 0;

			if (line == 0)
			{
				SendError(command, DbgpError.BreakpointInvalid);
				return;
			}

			Breakpoint breakpoint;

			lock (gate)
			{
				breakpoint = breakpoints.Values.FirstOrDefault(b => b.File == file && b.Line == line);

				if (breakpoint == null)
					breakpoints.Add(nextBreakpointId, breakpoint = new Breakpoint { Id = nextBreakpointId++, File = file, Line = line });

				breakpoint.Enabled = enabled;
				breakpoint.Temporary = temporary;
				Rearm();
			}

			Send($"<response command=\"breakpoint_set\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\" state=\"{(enabled ? "enabled" : "disabled")}\" id=\"{breakpoint.Id}\"/>");
		}

		private void BreakpointById(DbgpCommand command)
		{
			if (!command.TryInt('d', out var id))
			{
				SendError(command, DbgpError.InvalidOptions);
				return;
			}

			var tid = Dbgp.Escape(command.TransactionId);

			lock (gate)
			{
				if (!breakpoints.TryGetValue(id, out var breakpoint))
				{
					SendError(command, DbgpError.BreakpointNotFound);
					return;
				}

				switch (command.Name)
				{
					case "breakpoint_get":
						Send($"<response command=\"breakpoint_get\" transaction_id=\"{tid}\">{BreakpointXml(breakpoint)}</response>");
						return;

					case "breakpoint_remove":
						_ = breakpoints.Remove(id);
						Rearm();
						Send($"<response command=\"breakpoint_remove\" transaction_id=\"{tid}\"/>");
						return;
				}

				var state = command.Arg('s');

				if (state is not (null or "enabled" or "disabled"))
				{
					SendError(command, DbgpError.BreakpointState);
					return;
				}

				if (command.Args.Keys.Any(key => key is not ('d' or 's' or 'n')))
				{
					SendError(command, DbgpError.InvalidOptions);
					return;
				}

				if (command.Arg('n') != null)
				{
					if (breakpoint.Exception || !command.TryInt('n', out var requested) || requested < 1)
					{
						SendError(command, DbgpError.InvalidOptions);
						return;
					}

					var line = CodeLine(breakpoint.File, requested);

					if (line == 0)
					{
						SendError(command, DbgpError.BreakpointInvalid);
						return;
					}
					if (breakpoints.Values.Any(other => other.Id != id && !other.Exception && other.File == breakpoint.File && other.Line == line))
					{
						SendError(command, DbgpError.BreakpointInvalid);
						return;
					}

					breakpoint.Line = line;
				}

				if (state != null)
					breakpoint.Enabled = state == "enabled";

				Rearm();
				Send($"<response command=\"breakpoint_update\" transaction_id=\"{tid}\"/>");
			}
		}

		// ---- frames and variables, read on the script thread only ----

		private readonly record struct ScriptFrame(CallStack.Frame Frame, string Where);

		/// <summary>
		/// The script frames of the call stack, innermost first, as stack_get numbers them. A builtin's frame is not shown;
		/// a section of a module, which has no name of its own, is named by the thread it runs, as AutoHotkey names it.
		/// </summary>
		private List<ScriptFrame> ScriptFrames()
		{
			var stack = CallStack.Current;
			var frames = new List<ScriptFrame>();
			string thread = null;

			for (var i = 0; i < stack.Depth - hiddenFrames; i++)
			{
				var frame = stack.FrameAt(i);

				if (frame.Function == null)
				{
					thread = frame.Description;
					continue;
				}

				if (!frame.Function.IsScript || frame.Location == 0)
					continue;

				var name = frame.Scope?.Name is { Length: > 0 } scoped ? scoped : frame.Function.QualifiedName;
				frames.Add(new(frame, name.Length != 0 ? name + "()"
					: frame.Function.mi?.Name.StartsWith('<') == true ? "(anonymous)()" : (thread ?? "Auto-execute") + " thread"));
			}

			frames.Reverse();
			return frames;
		}

		private void StackGet(DbgpCommand command)
		{
			var frames = ScriptFrames();
			var only = -1;

			if (command.Arg('d') != null && (!command.TryInt('d', out only) || only < 0 || only >= frames.Count))
			{
				SendError(command, DbgpError.StackDepth);
				return;
			}

			var sb = new StringBuilder($"<response command=\"stack_get\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\">");

			for (var level = 0; level < frames.Count; level++)
			{
				if (only >= 0 && level != only)
					continue;

				var site = Site(frames[level].Frame.Location);
				var file = site.File < 0 ? "" : script.SourceFiles[site.File];
				var line = site.Line;
				_ = sb.Append($"<stack level=\"{level}\" type=\"file\" filename=\"{Dbgp.Escape(Dbgp.FileUri(file))}\" lineno=\"{line}\" where=\"{Dbgp.Escape(frames[level].Where)}\"/>");
			}

			Send(sb.Append("</response>").ToString());
		}

		// The frame a -d option names, which may be 0 when there are none, or false after answering with an error.
		private bool TryFrame(DbgpCommand command, List<ScriptFrame> frames, out ScriptFrame? frame)
		{
			frame = null;
			var depth = 0;

			if (command.Arg('d') != null && !command.TryInt('d', out depth) || depth < 0 || depth > 0 && depth >= frames.Count)
			{
				SendError(command, DbgpError.StackDepth);
				return false;
			}

			if (depth < frames.Count)
				frame = frames[depth];

			return true;
		}

		private Type ModuleOf(ScriptFrame? frame) => frame?.Frame.Function?.moduleType ?? script.Vars.DefaultModuleType;

		private void ContextGet(DbgpCommand command)
		{
			var context = command.TryInt('c', out var c) ? c : 0;

			if (context is not (0 or 1))
			{
				SendError(command, DbgpError.Context);
				return;
			}

			if (!TryFrame(command, ScriptFrames(), out var frame))
				return;

			var sb = new StringBuilder($"<response command=\"context_get\" context=\"{context}\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\">");
			var writer = new PropertyWriter(sb, maxData, maxChildren, maxDepth);

			if (context == 0)
			{
				if (frame?.Frame.Scope is { } scope)
					foreach (var (name, value) in scope.Enumerate())
						writer.Write(name, name, value, 0, scope.TryGetDeclaration(name, out var declaration) && declaration.Kind is VarKind.Static or VarKind.ImplicitStatic ? "Static" : "");
			}
			else
			{
				foreach (var (name, value) in script.Vars.ModuleVariableValues(ModuleOf(frame)))
					writer.Write(name, name, value, 0);

				// As AutoHotkey, the global context lists built-in variables too, which IDEs show apart by this facet.
				foreach (var name in listedBuiltins)
					if (TryReadBuiltin(name, out var value))
						writer.Write(name, name, value, 0, "Builtin");
			}

			Send(sb.Append("</response>").ToString());
		}

		// The built-in variables a context lists: those describing the script, its thread and its settings, which are cheap
		// to read and change nothing. Any other is read only when asked for by name.
		private static readonly string[] listedBuiltins =
		[
			"A_Args", "A_Index", "A_LoopField", "A_LoopFileName", "A_LoopFilePath", "A_LoopReadLine", "A_LoopRegName",
			"A_ThisFunc", "A_ThisHotkey", "A_PriorHotkey", "A_PriorKey", "A_TimeSinceThisHotkey", "A_TimeSincePriorHotkey",
			"A_EndChar", "A_EventInfo", "A_LastError", "A_ScriptName", "A_ScriptDir", "A_ScriptFullPath", "A_WorkingDir",
			"A_InitialWorkingDir", "A_IsCompiled", "A_IsSuspended", "A_IsPaused", "A_IsCritical", "A_AhkVersion", "A_AhkPath",
			"A_DebuggerName", "A_TickCount", "A_Now", "A_NowUTC", "A_TitleMatchMode", "A_TitleMatchModeSpeed",
			"A_DetectHiddenWindows", "A_DetectHiddenText", "A_SendMode", "A_SendLevel", "A_KeyDelay", "A_KeyDuration",
			"A_MouseDelay", "A_WinDelay", "A_ControlDelay", "A_DefaultMouseSpeed", "A_CoordModeToolTip", "A_CoordModePixel",
			"A_CoordModeMouse", "A_CoordModeCaret", "A_CoordModeMenu", "A_StringCaseSense", "A_FileEncoding", "A_RegView",
			"A_StoreCapsLockMode", "A_ComputerName", "A_UserName", "A_OSVersion", "A_Is64bitOS", "A_PtrSize", "A_Language",
			"A_ScreenWidth", "A_ScreenHeight", "A_ScreenDPI",
		];

		// A built-in variable's value. An error its accessor raises, such as a loop variable read outside its loop, is
		// neither reported to the script nor shown.
		private bool TryReadBuiltin(string name, out object value)
		{
			value = null;

			if (!script.Vars.TryGetBuiltinVar(name, out var variable))
				return false;

			try
			{
				using (new Errors.SuppressErrors())
					value = variable.Get();

				return true;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private void PropertyGet(DbgpCommand command, bool valueOnly)
		{
			var name = command.Arg('n');
			var context = command.TryInt('c', out var c) ? c : 0;

			if (name == null || context is not (0 or 1))
			{
				SendError(command, name == null ? DbgpError.InvalidOptions : DbgpError.Context);
				return;
			}

			if (!TryFrame(command, ScriptFrames(), out var frame))
				return;

			var limit = command.TryInt('m', out var m) ? (m == 0 ? int.MaxValue : m) : maxData;
			var page = command.TryInt('p', out var p) ? Math.Max(0, p) : 0;
			object value = null;
			var found = PropertyPath.TryParse(name, out var root, out var path) && TryRoot(root, context, frame, out value);
			value = found ? PropertyPath.Navigate(value, path, out found) : null;

			var tid = Dbgp.Escape(command.TransactionId);

			if (valueOnly)
			{
				// As AutoHotkey, property_value is not cut to max_data unless -m asks for it.
				var (data, size) = PropertyWriter.Data(PropertyWriter.Text(value), command.Arg('m') == null ? int.MaxValue : limit);
				Send($"<response command=\"property_value\" transaction_id=\"{tid}\" encoding=\"base64\" size=\"{size}\">{data}</response>");
				return;
			}

			var sb = new StringBuilder($"<response command=\"property_get\" transaction_id=\"{tid}\">");
			new PropertyWriter(sb, limit, maxChildren, maxDepth).Write(name, name, value, page);
			Send(sb.Append("</response>").ToString());
		}

		// A local of the frame, else a global of its module, else a built-in variable. Context 1 skips the locals.
		private bool TryRoot(string name, int context, ScriptFrame? frame, out object value)
		{
			if (context == 0 && frame?.Frame.Scope is { } scope && scope.TryGetValue(name, out value))
				return true;

			return script.Vars.TryReadModuleVariable(ModuleOf(frame), name, out value)
				|| name.StartsWith("A_", StringComparison.OrdinalIgnoreCase) && TryReadBuiltin(name, out value);
		}

		/// <summary>
		/// Assigns a variable, element or stored property, as an IDE edits a value shown to it: <c>-t</c> names the type of the
		/// data, which is the value itself rather than an expression. Nothing that would run script code, such as a setter or
		/// __Item, is used, and nothing is created: only a value already stored there is replaced.
		/// </summary>
		private void PropertySet(DbgpCommand command)
		{
			var name = command.Arg('n');

			if (string.Equals(name, "A_DebuggerName", StringComparison.OrdinalIgnoreCase) || name == null)
			{
				HandleCommon(command);
				return;
			}

			var context = command.TryInt('c', out var c) ? c : 0;

			if (context is not (0 or 1))
			{
				SendError(command, DbgpError.Context);
				return;
			}

			if (!TryFrame(command, ScriptFrames(), out var frame))
				return;

			if (!TryConvert(command.Arg('t'), command.Data ?? "", out var value))
			{
				SendError(command, DbgpError.InvalidOptions);
				return;
			}

			var success = PropertyPath.TryParse(name, out var root, out var steps)
				&& (steps.Count == 0 ? TrySetRoot(root, context, frame, value)
					: TryRoot(root, context, frame, out var rootValue) && PropertyPath.Navigate(rootValue, steps.GetRange(0, steps.Count - 1), out var found) is var parent
						&& found && PropertyPath.TrySet(parent, steps[^1], value));
			Send($"<response command=\"property_set\" success=\"{(success ? 1 : 0)}\" transaction_id=\"{Dbgp.Escape(command.TransactionId)}\"/>");
		}

		private static bool TryConvert(string type, string data, out object value)
		{
			value = null;

			switch (type?.ToLowerInvariant())
			{
				case null or "string":
					value = data;
					return true;

				case "integer" or "int":
					if (!long.TryParse(data.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
						return false;

					value = integer;
					return true;

				case "float" or "double":
					if (!double.TryParse(data.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
						return false;

					value = real;
					return true;

				case "bool":
					value = data.Trim() is "1" or "true" ? 1L : 0L;
					return true;

				case "undefined" or "null":
					return true;
			}

			return false;
		}

		// A local of the frame, unless the function holds the name only as a nested function, else a global of its module.
		private bool TrySetRoot(string name, int context, ScriptFrame? frame, object value)
		{
			if (context == 0 && frame?.Frame.Scope is { } scope)
			{
				if (scope.TryGetDeclaration(name, out var declaration) && declaration.Kind == VarKind.Constant)
					return false;

				if (scope.Write is { } write && FuncScope.IsOwn(write(name, value)))
					return true;
			}

			return script.Vars.TryWriteModuleVariable(ModuleOf(frame), name, value);
		}
	}
}
