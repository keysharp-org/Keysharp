using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Keysharp.Internals.Input.Keyboard;
using Keysharp.Internals.Input.Mouse;
using Keysharp.Internals.Interop;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{

		// ---- application startup directives ----

		private void PrescanManifestDirectives(List<Stmt> body)
		{
			_scratchManifestDirectives.Clear();

			foreach (var stmt in body ?? emptyStmts)
				CollectStatements(stmt, _scratchManifestDirectives);

			ApplyManifestDirectives(_scratchManifestDirectives);
		}

		private void ApplyManifestDirectives(List<DirectiveStmt> directives)
		{
			var active = _errorStdOutActive;

			foreach (var directive in InSourceOrder(directives))
				if (StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "ErrorStdOut"))
					_errorStdOutActive = true;
				else if (IsCanonicalManifestDirective(directive))
					ApplyManifestDirectiveOnce(directive);

			_errorStdOutActive = active;
		}

		// A stable sort by source order of the few directives of a module, which spares a first compile in a process the JIT of
		// LINQ's ordering over a long key.
		private static List<DirectiveStmt> InSourceOrder(List<DirectiveStmt> directives)
		{
			var ordered = new List<DirectiveStmt>(directives.Count);
			foreach (var directive in directives)
			{
				var at = ordered.Count;
				while (at > 0 && ordered[at - 1].SourceOrder > directive.SourceOrder) at--;
				ordered.Insert(at, directive);
			}
			return ordered;
		}

		// An #ErrorStdOut at any depth applies to what follows it in source order.
		private void ActivateErrorStdOutBefore(long firstErrorStdOut, long sourceOrder) =>
			_errorStdOutActive |= firstErrorStdOut < sourceOrder;

		private static long FirstErrorStdOut(List<Stmt> body)
		{
			var directives = new List<DirectiveStmt>();
			foreach (var stmt in body ?? emptyStmts)
				CollectStatements(stmt, directives);
			var first = long.MaxValue;
			foreach (var directive in directives)
				if (StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "ErrorStdOut")) first = Math.Min(first, directive.SourceOrder);
			return first;
		}

		private static bool IsCanonicalManifestDirective(DirectiveStmt directive) =>
			StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "NoTrayIcon")
			|| StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "TrayIcon")
			|| StringComparer.OrdinalIgnoreCase.Equals(directive.Name, "SingleInstance");

		private void ApplyManifestDirectiveOnce(DirectiveStmt directive)
		{
			if (!_manifestDirectivesSeen.Add(directive)) return;

			var args = (directive.Args ?? "").Trim();
			var anchor = NodeAnchor(directive);

			switch (System.Text.Ascii.IsValid(directive.Name) ? directive.Name.ToLowerInvariant() : directive.Name)
			{
				case "notrayicon":
					if (args.Length > 0) Diag($"{anchor}#NoTrayIcon accepts no arguments");
					else SetManifest(_manifest.SetTrayIconSuppressed);
					break;
				case "trayicon":
					ApplyTrayIconDirective(directive, args);
					break;
				case "singleinstance":
				{
					var mode = args.Length == 0 ? "Force" : args.ToUpperInvariant() switch
					{
						"FORCE" => "Force", "IGNORE" => "Ignore", "PROMPT" => "Prompt", "OFF" => "Off",
						_ => null
					};
					if (mode == null) Diag($"{anchor}#SingleInstance: unrecognized option '{args}'");
					else SetManifest(() => _manifest.SingleInstance = mode);
					break;
				}
			}
		}

		private void SetManifest(System.Action write)
		{
			_manifestTouched = true;
			write();
		}

		private void ApplyTrayIconDirective(DirectiveStmt d, string args)
		{
			var anchor = NodeAnchor(d);

			if (args.Length == 0)
			{
				SetManifest(_manifest.SetTrayIconDefault);
				return;
			}

			var separator = FindUnquotedComma(args);
			var rawPath = (separator < 0 ? args : args.Substring(0, separator)).Trim();
			var rawSelector = separator < 0 ? null : args.Substring(separator + 1).Trim();

			if (rawPath.Length == 0)
			{
				Diag($"{anchor}#TrayIcon requires a file name before the selector");
				return;
			}

			if (rawSelector != null && (rawSelector.Length == 0 || FindUnquotedComma(rawSelector) >= 0))
			{
				Diag($"{anchor}#TrayIcon accepts FileName and one optional IconNumber selector");
				return;
			}

			var path = IsQuotedDirectiveValue(rawPath) ? DecodeString(rawPath) : rawPath;

			if (path == "*")
			{
				Diag($"{anchor}#TrayIcon * is invalid; use bare #TrayIcon to restore the default icon");
				return;
			}

			var logical = Keysharp.Internals.Scripting.AppResourcePath.Normalize(path);

			if (logical == null)
			{
				Diag($"{anchor}#TrayIcon FileName must be a non-empty path relative to the main program root");
				return;
			}

			if (ResolveAppPath(logical) is not string physical)
			{
				Diag($"{anchor}#TrayIcon FileName cannot be resolved without a main program root");
				return;
			}

			if (!CompileInputs.FileExists(physical))
			{
				Diag($"{anchor}#TrayIcon file not found: {physical}");
				return;
			}

			// The manifest reads the icon itself, so its bytes are recorded before.
			CompileInputs.Content(physical);

			object selector = null;

			if (rawSelector != null)
			{
				if (IsQuotedDirectiveValue(rawSelector))
					selector = DecodeString(rawSelector);
				else if (long.TryParse(rawSelector, System.Globalization.NumberStyles.Integer,
						System.Globalization.CultureInfo.InvariantCulture, out var number) && number != 0)
					selector = number;
				else
				{
					Diag($"{anchor}#TrayIcon IconNumber must be a non-zero integer or a quoted managed-resource name");
					return;
				}
			}

			if (!_manifest.TrySetTrayIcon(logical, physical, selector, out var error))
			{
				Diag($"{anchor}#TrayIcon: {error}");
				return;
			}

			_manifestTouched = true;
		}

		private static int FindUnquotedComma(string text)
		{
			var quote = '\0';

			for (var i = 0; i < text.Length; i++)
			{
				var c = text[i];

				if (quote != '\0')
				{
					if (c == '`' && i + 1 < text.Length) i++;
					else if (c == quote) quote = '\0';
				}
				else if (c is '\'' or '"') quote = c;
				else if (c == ',') return i;
			}

			return -1;
		}

		private static bool IsQuotedDirectiveValue(string text) =>
			text.Length >= 2 && text[0] == text[^1] && text[0] is '\'' or '"';

		// Accepts #App blocks from the main module's top level (before any #Module) and evaluates them in source
		// order. Runs before lowering so the application metadata sees the final values.
		private void PrescanAppDirectives(List<Stmt> body)
		{
			var afterModule = false;
			var active = _errorStdOutActive;
			var firstErrorStdOut = FirstErrorStdOut(body);

			foreach (var s in body)
			{
				if (s is AppDirective app)
				{
					ActivateErrorStdOutBefore(firstErrorStdOut, app.SourceOrder);

					if (afterModule)
						Diag($"{NodeAnchor(app)}#App must appear in the main module, before any #Module");
					else
						EvaluateAppDirective(app);
				}
				else if (s is DirectiveStmt d && StringComparer.OrdinalIgnoreCase.Equals(d.Name, "Module"))
					afterModule = true;
			}

			_errorStdOutActive = active;
		}

		private void EvaluateAppDirective(AppDirective app)
		{
			var anchor = NodeAnchor(app);

			foreach (var e in app.Value.Entries)
			{
				var key = e.Key switch
				{
					NameExpr n => n.Name,
					LiteralExpr { Kind: LiteralKind.String } l => DecodeString(l.Raw),
					_ => null
				};

				if (string.IsNullOrWhiteSpace(key))
				{
					Diag($"{anchor}#App keys must be plain names");
					continue;
				}

				var canonicalKey = CanonicalAppKey(key);

				if (canonicalKey == null)
				{
					Diag($"{anchor}unknown #App key '{key}'");
					continue;
				}

				if (!TryEvalAppConst(e.Value, out var val))
				{
					Diag($"{anchor}#App '{key}' must be a compile-time constant (a literal, `.` concatenation, or an array of them)");
					continue;
				}

				ApplyAppKey(app, canonicalKey, val);
			}
		}

		private static string CanonicalAppKey(string key) => key.ToUpperInvariant() switch
		{
			"NAME" => "Name", "TITLE" => "Title", "DESCRIPTION" => "Description", "CONFIGURATION" => "Configuration",
			"COMPANY" => "Company", "PRODUCT" => "Product", "COPYRIGHT" => "Copyright", "TRADEMARK" => "Trademark",
			"VERSION" => "Version", "ICON" => "Icon", "GUITHEME" => "GuiTheme", "CONSOLEAPP" => "ConsoleApp",
			"HOOKMUTEXNAME" => "HookMutexName", "APPLICATIONID" => "ApplicationId", "FILES" => "Files", _ => null
		};

		private void ApplyAppKey(AppDirective app, string canon, object val)
		{
			var anchor = NodeAnchor(app);

			string AsString()
			{
				if (val is string s && s.Length > 0) return s;
				Diag(canon == "GuiTheme"
					? $"{anchor}#App: Unknown GuiTheme \"{Keysharp.Builtins.Errors.Describe(val)}\". Expected Classic, System or Dark."
					: $"{anchor}#App '{canon}' must be a non-empty string");
				return null;
			}
			bool? AsBool() => val switch
			{
				bool b => b,
				"0" => false,
				"1" => true,
				_ => ((System.Func<bool?>)(() => { Diag($"{anchor}#App '{canon}' must be true or false"); return null; }))()
			};
			// The application icon doubles as a win32 icon resource, so it must be a relative .ico file.
			string ValidateIconPath(string p, string keyName, out string logical)
			{
				logical = Keysharp.Internals.Scripting.AppResourcePath.Normalize(p);

				if (logical == null)
				{ Diag($"{anchor}#App '{keyName}' must be a relative path"); return null; }

				if (!logical.EndsWith(".ico", System.StringComparison.OrdinalIgnoreCase))
				{ Diag($"{anchor}#App '{keyName}' must be a .ico file (it is embedded in the compiled script)"); return null; }

				if (ResolveAppPath(p) is not string full)
				{ Diag($"{anchor}#App '{keyName}' path cannot be resolved without a source or include directory"); return null; }

				if (!CompileInputs.FileExists(full))
				{ Diag($"{anchor}#App '{keyName}' file not found: {full}"); return null; }

				return full;
			}

			_manifestTouched = true;

			switch (canon)
			{
				case "Name": _manifest.Name = AsString(); break;
				case "Title": _manifest.Title = AsString(); break;
				case "Description": _manifest.Description = AsString(); break;
				case "Configuration": _manifest.Configuration = AsString(); break;
				case "Company": _manifest.Company = AsString(); break;
				case "Product": _manifest.Product = AsString(); break;
				case "Copyright": _manifest.Copyright = AsString(); break;
				case "Trademark": _manifest.Trademark = AsString(); break;
				case "Version":
					if (AsString() is string ver)
					{
						// AssemblyVersionAttribute wants major.minor[.build[.revision]]; catching a bad one here
						// beats a cryptic Roslyn CS7034 later.
						if (Keysharp.Internals.Scripting.AppManifest.IsValidAssemblyVersion(ver)) _manifest.Version = ver;
						else Diag($"{anchor}#App 'Version' must contain 2 to 4 decimal components from 0 to 65534; got \"{ver}\"");
					}
					break;
				case "Icon":
					if (AsString() is string icon && ValidateIconPath(icon, "Icon", out var iconLogical) is string iconFull)
					{
						_manifest.Icon = iconLogical;
						_manifest.IconSourcePath = iconFull;
					}
					break;
				case "GuiTheme":
					if (AsString() is string theme)
					{
						var t = theme.Trim().ToUpperInvariant() switch
						{ "CLASSIC" => "Classic", "SYSTEM" => "System", "DARK" => "Dark", _ => null };
						if (t == null) Diag($"{anchor}#App: Unknown GuiTheme \"{theme}\". Expected Classic, System or Dark.");
						else _manifest.GuiTheme = t;
					}
					break;
				case "ConsoleApp": _manifest.ConsoleApp = AsBool(); break;
				case "HookMutexName": _manifest.HookMutexName = AsString(); break;
				case "ApplicationId":
					if (AsString() is string applicationId)
					{
						if (Keysharp.Internals.Scripting.AppManifest.IsValidApplicationId(applicationId)) _manifest.ApplicationId = applicationId;
						else Diag($"{anchor}{Keysharp.Internals.Scripting.AppManifest.ApplicationIdRule("#App 'ApplicationId'")}; got \"{applicationId}\"");
					}
					break;
				case "Files":
					_manifest.Files.Clear();
					_manifest.FileSources.Clear();

					if (val is not List<object> entries || entries.Any(x => x is not string))
						Diag($"{anchor}#App 'Files' must be an array of path strings");
					else
						foreach (var entry in entries.Cast<string>())
							AddAppFile(anchor, entry);
					break;
			}
		}

		// Adds one `Files:` entry: a literal script-relative path, or a `*`/`?` pattern in its file segment
		// (expanded non-recursively). Every match is retained logically; artifact builds also attach its payload.
		private void AddAppFile(string anchor, string entry)
		{
			var relativePattern = Keysharp.Internals.Scripting.AppResourcePath.Normalize(entry);

			if (relativePattern == null)
			{
				Diag($"{anchor}#App 'Files' entries must be relative paths: {entry}");
				return;
			}

			var slash = relativePattern.LastIndexOf('/');
			var relDir = slash < 0 ? "" : relativePattern.Substring(0, slash);

			if (relDir.IndexOfAny(['*', '?']) >= 0)
			{
				Diag($"{anchor}#App 'Files': wildcards are only supported in the file name, not a directory: {entry}");
				return;
			}

			var physicalEntry = Keysharp.Internals.Scripting.AppResourcePath.ToFileSystemPath(entry);
			var physicalDirectory = System.IO.Path.GetDirectoryName(physicalEntry);
			var file = System.IO.Path.GetFileName(physicalEntry);

			if (ResolveAppPath(string.IsNullOrEmpty(physicalDirectory) ? "." : physicalDirectory) is not string dir)
			{
				Diag($"{anchor}#App 'Files' path cannot be resolved without a source or include directory");
				return;
			}

			var full = System.IO.Path.Combine(dir, file);

			void Add(string path)
			{
				var rel = Keysharp.Internals.Scripting.AppResourcePath.Normalize(
					(relDir.Length > 0 ? relDir + "/" : "") + System.IO.Path.GetFileName(path));

				if (_manifest.Files.Contains(rel, System.StringComparer.OrdinalIgnoreCase))
					Diag($"{anchor}#App 'Files': duplicate embedded path: {rel}");
				else
				{
					_manifest.Files.Add(rel);

					if (_output != ScriptCompilationOutput.InMemory)
						_manifest.FileSources.Add((rel, path));
				}
			}

			if (file.IndexOfAny(['*', '?']) >= 0)
			{
				var matches = CompileInputs.DirectoryExists(dir) ? CompileInputs.GetFiles(dir, file) : System.Array.Empty<string>();

				if (matches.Length == 0)
					Diag($"{anchor}#App 'Files' pattern matches no files: {entry}");
				else
					foreach (var m in matches.OrderBy(p => p, System.StringComparer.OrdinalIgnoreCase))
						Add(m);
			}
			else if (!CompileInputs.FileExists(full))
				Diag($"{anchor}#App 'Files' file not found: {full}");
			else
				Add(full);
		}

		// Every #App asset key is program-relative, matching FileInstall's source fallback against A_ScriptDir.
		// Null only when a from-string compilation supplied neither an include root nor a main script path.
		private string ResolveAppPath(string path)
		{
			path = Keysharp.Internals.Scripting.AppResourcePath.ToFileSystemPath(path);

			if (System.IO.Path.IsPathRooted(path))
				return System.IO.Path.GetFullPath(path);

			var baseDir = _includeDir;

			if (baseDir == null && _scriptPath is { Length: > 0 } && _scriptPath != "*")
				baseDir = System.IO.Path.GetDirectoryName(_scriptPath);

			return baseDir == null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, path));
		}

		// The #App constant subset: literals, true/false, numeric unary minus, scalar `.` concatenation, and arrays.
		// Numbers stay raw text because each consuming key validates its own syntax.
		private static bool TryEvalAppConst(Expr e, out object val)
		{
			val = null;

			switch (e)
			{
				case LiteralExpr l:
					val = l.Kind == LiteralKind.String ? DecodeString(l.Raw) : l.Raw;
					return true;
				case NameExpr n when StringComparer.OrdinalIgnoreCase.Equals(n.Name, "true"):
					val = true;
					return true;
				case NameExpr n when StringComparer.OrdinalIgnoreCase.Equals(n.Name, "false"):
					val = false;
					return true;
				case UnaryExpr { Op: "-", Postfix: false } u when TryGetAppNumber(u.Operand, out var num):
					val = "-" + num;
					return true;
				case GroupExpr g:
					return TryEvalAppConst(g.Inner, out val);
				case BinaryExpr { Op: "." } b when TryEvalAppConst(b.Left, out var lv)
					&& TryEvalAppConst(b.Right, out var rv)
					&& TryFormatAppScalar(lv, out var left)
					&& TryFormatAppScalar(rv, out var right):
					val = left + right;
					return true;
				case ArrayExpr a:
				{
					var list = new List<object>();

					foreach (var el in a.Elements)
					{
						if (el.Spread || el.Value == null || !TryEvalAppConst(el.Value, out var ev))
							return false;

						list.Add(ev);
					}

					val = list;
					return true;
				}
				default:
					return false;
			}
		}

		private static bool TryGetAppNumber(Expr expression, out string number)
		{
			if (Unparen(expression) is LiteralExpr { Kind: LiteralKind.Number } literal)
			{
				number = literal.Raw;
				return true;
			}

			number = null;
			return false;
		}

		private static bool TryFormatAppScalar(object value, out string text)
		{
			if (value is string str)
			{
				text = str;
				return true;
			}

			if (value is bool boolean)
			{
				text = boolean ? "1" : "0";
				return true;
			}

			text = null;
			return false;
		}
	}
}
