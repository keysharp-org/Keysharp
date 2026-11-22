using System.Buffers.Binary;

namespace Keysharp.Internals.Scripting
{
	/// <summary>
	/// The application startup handoff built from a script's `#App { … }` blocks and standalone startup directives.
	/// This shared storage does not define source syntax: #App contributes declarative final application data, while
	/// standalone directives contribute resolved compiler or execution-control state needed during startup.
	/// Built by the lowerer, carried by the compiled graph in the form <see cref="WriteBinary"/> writes, and read back by
	/// the Script constructor before any chrome (tray icon, main window, dialogs) exists, so every key here binds earlier
	/// than the auto-exec section could. Compiler-facing keys (Name, the assembly attributes, Icon, ConsoleApp) are
	/// additionally applied while the assembly is built.
	/// </summary>
	internal sealed class AppManifest
	{
		internal const string IconResourceName = "Keysharp.App.ico";
		internal const string TrayIconResourceName = "Keysharp.App.Tray.ico";
		internal const string FileResourcePrefix = "Keysharp.App.Files/";
		/// <summary>The #App Name value used as the assembly identity returned by Assembly.GetName().Name.</summary>
		public string Name { get; set; }
		public string Title { get; set; }
		public string Description { get; set; }
		public string Configuration { get; set; }
		public string Company { get; set; }
		public string Product { get; set; }
		public string Copyright { get; set; }
		public string Trademark { get; set; }
		/// <summary>Assembly + file version ("major.minor[.build[.revision]]").</summary>
		public string Version { get; set; }
		/// <summary>Script-relative .ico path: the script's default icon (windows, dialogs, tray unless
		/// <see cref="TrayIcon"/> overrides it), and the exe's win32 icon when compiled.</summary>
		public string Icon { get; set; }
		/// <summary>The tray's own icon: null = the script icon, otherwise a canonical script-relative source.</summary>
		public string TrayIcon { get; set; }
		/// <summary>True when startup tray creation is suppressed.</summary>
		public bool? NoTrayIcon { get; set; }
		/// <summary>The user-facing selector for <see cref="TrayIcon"/>. A positive number is a one-based icon
		/// group, a negative number is a native resource ID, and <see cref="TrayIconResource"/> names a managed
		/// resource instead. Both are null for the first icon.</summary>
		public long? TrayIconNumber { get; set; }
		public string TrayIconResource { get; set; }
		/// <summary>Initial A_GuiTheme (Classic/System/Dark), applied before runtime windows or dialogs are created.</summary>
		public string GuiTheme { get; set; }
		/// <summary>Single-instance mode (Force/Ignore/Prompt/Off), null when the script never asked.</summary>
		public string SingleInstance { get; set; }
		public bool? ConsoleApp { get; set; }
		public string HookMutexName { get; set; }
		/// <summary>The application's identity: on Linux its desktop file ID without the .desktop suffix, each Wayland
		/// window's app_id and the Taskbar target; on macOS the bundle identifier of the .app --compile:exe builds.</summary>
		public string ApplicationId { get; set; }
		/// <summary>Script-relative, '/'-separated paths embedded for FileInstall.</summary>
		public List<string> Files { get; set; } = [];

		// Compiler-side only: physical build-machine locations never enter the serialized manifest.
		internal string IconSourcePath { get; set; }
		internal byte[] TrayIconBytes { get; private set; }
		internal List<(string Relative, string Source)> FileSources { get; } = [];

		internal bool TrayIconSuppressed => NoTrayIcon == true;
		internal bool HasCustomTrayIcon => TrayIcon != null && !TrayIconSuppressed;
		internal void SetTrayIconDefault()
		{
			TrayIcon = null;
			NoTrayIcon = null;
			TrayIconNumber = null;
			TrayIconResource = null;
			TrayIconBytes = null;
		}

		internal void SetTrayIconSuppressed()
		{
			SetTrayIconDefault();
			NoTrayIcon = true;
		}

		internal bool TrySetTrayIcon(string logicalPath, string sourcePath, object selector, out string error)
		{
			error = null;

			if (logicalPath == null
				|| !string.Equals(logicalPath, AppResourcePath.Normalize(logicalPath), StringComparison.Ordinal))
			{
				error = "the tray icon source must be a canonical relative path";
				return false;
			}

			if (!TryNormalizeTrayIconSelector(selector, out var number, out var resource, out error))
				return false;

			var bytes = Keysharp.Internals.Images.ImageHelper.LoadIconSetBytes(sourcePath, resource ?? (object)number);

			if (bytes == null || bytes.Length == 0)
			{
				error = $"could not load the selected tray icon from {sourcePath}";
				return false;
			}

			TrayIcon = logicalPath;
			NoTrayIcon = null;
			TrayIconNumber = number;
			TrayIconResource = resource;
			TrayIconBytes = bytes;
			return true;
		}

		private static bool TryNormalizeTrayIconSelector(object selector, out long? number, out string resource, out string error)
		{
			number = null;
			resource = null;
			error = null;

			if (selector == null)
				return true;

			if (selector is string text)
			{
				if (long.TryParse(text, System.Globalization.NumberStyles.Integer,
					System.Globalization.CultureInfo.InvariantCulture, out var parsed))
					selector = parsed;
				else if (!string.IsNullOrWhiteSpace(text))
				{
					resource = text;
					return true;
				}
			}

			if (selector is sbyte or byte or short or ushort or int or uint or long)
			{
				number = Convert.ToInt64(selector, System.Globalization.CultureInfo.InvariantCulture);

				if (number != 0)
					return true;
			}

			error = "the tray icon selector must be a non-zero integer or a non-empty managed resource name";
			return false;
		}

		internal static string FileResourceName(string relative) =>
			FileResourcePrefix + relative.Replace('\\', '/');

		internal static bool IsValidAssemblyVersion(string value)
		{
			var components = value?.Split('.');

			if (components == null || components.Length is < 2 or > 4)
				return false;

			foreach (var component in components)
				if (component.Length == 0
					|| component.Any(c => !char.IsAsciiDigit(c))
					|| !int.TryParse(component, System.Globalization.NumberStyles.None,
						System.Globalization.CultureInfo.InvariantCulture, out var number)
					|| number > 65534)
					return false;

			return true;
		}

		/// <summary>
		/// Whether <paramref name="value"/> is an application identifier: period-separated components of ASCII letters,
		/// digits, hyphens and underscores, none empty, and at most 255 characters, which every desktop file ID and bundle
		/// identifier in reverse-DNS form satisfies. A desktop file ID adds the .desktop suffix itself, so a value carrying
		/// it would name a different file.
		/// </summary>
		internal static bool IsValidApplicationId(string value) =>
			value is { Length: > 0 and <= 255 }
			&& value.Split('.').All(component => component.Length != 0 && component.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
			&& !value.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase);

		internal static string ApplicationIdRule(string key) => $"{key} must be an application identifier such as com.example.MyTool: "
			+ "letters, digits, hyphens and underscores in components separated by single periods, at most 255 characters, "
			+ "without a .desktop suffix";

		private static string ignoredApplicationId;

		/// <summary>
		/// The identifier an application announces where the environment can name one: <paramref name="declaredValue"/>,
		/// else <paramref name="environmentValue"/> when it is a valid identifier, which lets a packager or launcher give an
		/// installed script that declares none its identity without rebuilding it, else Keysharp's own.
		/// </summary>
		internal static string ResolveApplicationId(string environmentValue, string declaredValue)
		{
			if (declaredValue != null)
				return declaredValue;

			var value = environmentValue?.Trim();

			if (IsValidApplicationId(value))
				return value;

			// Callers resolve the identity for every window and taskbar update, so a value is reported once.
			if (!string.IsNullOrEmpty(value) && Interlocked.Exchange(ref ignoredApplicationId, value) != value)
				_ = Keysharp.Internals.Diagnostics.Debug.WriteLine($"Ignoring the application identifier '{value}' from the environment: "
					+ ApplicationIdRule("it"));

			return "keysharp";
		}

		/// <summary>The form of the manifest a compiled graph carries, which <see cref="FromBinary"/> reads.</summary>
		internal byte[] WriteBinary()
		{
			using var stream = new MemoryStream();
			using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
			{
				foreach (var text in (string[])[Name, Title, Description, Configuration, Company, Product, Copyright, Trademark, Version,
					Icon, TrayIcon, TrayIconResource, GuiTheme, SingleInstance, HookMutexName, ApplicationId])
					CompiledUnitFormat.WriteText(writer, text);

				writer.Write(NoTrayIcon.HasValue);
				if (NoTrayIcon is { } noTrayIcon)
					writer.Write(noTrayIcon);
				writer.Write(ConsoleApp.HasValue);
				if (ConsoleApp is { } consoleApp)
					writer.Write(consoleApp);
				writer.Write(TrayIconNumber.HasValue);
				if (TrayIconNumber is { } trayIconNumber)
					writer.Write(trayIconNumber);
				CompiledUnitFormat.WriteList(writer, Files, CompiledUnitFormat.WriteText);
			}

			return stream.ToArray();
		}

		/// <summary>
		/// The manifest a compiled graph carries, validated with the icons it names, or null when there is none. It is not
		/// JSON, as starting System.Text.Json costs about 8 ms of a launch.
		/// </summary>
		internal static AppManifest FromBinary(byte[] bytes, Func<string, Stream> open, string context)
		{
			if (bytes == null)
				return null;

			try
			{
				using var reader = CompiledUnitFormat.BlockReader(bytes);
				string Text() => CompiledUnitFormat.ReadText(reader);
				var manifest = new AppManifest
				{
					Name = Text(), Title = Text(), Description = Text(), Configuration = Text(), Company = Text(), Product = Text(),
					Copyright = Text(), Trademark = Text(), Version = Text(), Icon = Text(), TrayIcon = Text(), TrayIconResource = Text(),
					GuiTheme = Text(), SingleInstance = Text(), HookMutexName = Text(), ApplicationId = Text(),
					NoTrayIcon = reader.ReadBoolean() ? reader.ReadBoolean() : null,
					ConsoleApp = reader.ReadBoolean() ? reader.ReadBoolean() : null,
					TrayIconNumber = reader.ReadBoolean() ? reader.ReadInt64() : null,
					Files = [.. CompiledUnitFormat.ReadList(reader, CompiledUnitFormat.ReadText) ?? throw new InvalidDataException("it has no file list")],
				};
				CompiledUnitFormat.EndBlock(reader, "manifest's last key");

				manifest.ValidateStructure();
				ValidateIcons(manifest, open, context);
				return manifest;
			}
			catch (Exception ex)
			{
				throw new InvalidDataException($"{context} is invalid: {ex.Message}", ex);
			}
		}

		private static void ValidateIcons(AppManifest manifest, Func<string, Stream> open, string context)
		{
			if (manifest.Icon != null)
				ValidateEmbeddedIcon(open, IconResourceName, "application icon", context);

			if (manifest.HasCustomTrayIcon)
				ValidateEmbeddedIcon(open, TrayIconResourceName, "custom tray icon", context);
		}

		private static void ValidateEmbeddedIcon(Func<string, Stream> open, string resourceName, string description, string context)
		{
			using var stream = open(resourceName);

			if (stream == null)
				throw new InvalidDataException($"{context} names {description} but its embedded payload is missing");

			using var buffer = new MemoryStream();
			stream.CopyTo(buffer);
			var bytes = buffer.ToArray();

			if (!IsStructurallyValidIcon(bytes))
				throw new InvalidDataException($"{context} names {description} but its embedded payload is not a structurally valid ICO file");
		}

		private static bool IsStructurallyValidIcon(ReadOnlySpan<byte> bytes)
		{
			if (bytes.Length < 6
				|| BinaryPrimitives.ReadUInt16LittleEndian(bytes) != 0
				|| BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]) != 1)
				return false;

			var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
			var directoryEnd = 6L + (16L * count);

			if (count == 0 || directoryEnd > bytes.Length)
				return false;

			for (var index = 0; index < count; index++)
			{
				var entry = bytes.Slice(6 + (16 * index), 16);
				var size = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
				var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);

				if (size == 0 || offset < directoryEnd || (ulong)offset + size > (ulong)bytes.Length)
					return false;
			}

			return true;
		}

		private void ValidateStructure()
		{
			foreach (var (name, value) in new[]
			{
				("name", Name), ("title", Title), ("description", Description), ("configuration", Configuration),
				("company", Company), ("product", Product), ("copyright", Copyright), ("trademark", Trademark),
				("version", Version), ("icon", Icon), ("trayIcon", TrayIcon), ("trayIconResource", TrayIconResource), ("guiTheme", GuiTheme),
				("singleInstance", SingleInstance), ("hookMutexName", HookMutexName), ("applicationId", ApplicationId)
			})
				if (value is { Length: 0 })
					throw new InvalidDataException(name switch
					{
						"guiTheme" => "Unknown guiTheme \"\". Expected Classic, System or Dark.",
						"singleInstance" => "Unknown singleInstance \"\". Expected Force, Ignore, Prompt or Off.",
						_ => $"'{name}' must not be empty"
					});

			if (Version != null && !IsValidAssemblyVersion(Version))
				throw new InvalidDataException("'version' must contain 2 to 4 decimal components from 0 to 65534");

			if (ApplicationId != null && !IsValidApplicationId(ApplicationId))
				throw new InvalidDataException(ApplicationIdRule("'applicationId'"));

			void ValidateCanonicalPath(string name, string value)
			{
				if (value == null)
					return;

				if (!string.Equals(value, AppResourcePath.Normalize(value), StringComparison.Ordinal))
					throw new InvalidDataException($"'{name}' must be a canonical relative path");
			}

			void ValidateIconPath(string name, string value)
			{
				ValidateCanonicalPath(name, value);

				if (value != null && !value.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException($"'{name}' must be a .ico path");
			}

			ValidateIconPath("icon", Icon);

			if (HasCustomTrayIcon)
				ValidateCanonicalPath("trayIcon", TrayIcon);

			if (TrayIconSuppressed && TrayIcon != null)
				throw new InvalidDataException("'noTrayIcon' cannot be true with a custom 'trayIcon' source");

			if (TrayIconNumber == 0)
				throw new InvalidDataException("'trayIconNumber' must be positive or negative");

			if (TrayIconNumber != null && TrayIconResource != null)
				throw new InvalidDataException("'trayIconNumber' and 'trayIconResource' are mutually exclusive");

			if (TrayIconResource != null && string.IsNullOrWhiteSpace(TrayIconResource))
				throw new InvalidDataException("'trayIconResource' must be a non-empty managed resource name");

			if (!HasCustomTrayIcon && (TrayIconNumber != null || TrayIconResource != null))
				throw new InvalidDataException("a tray icon selector requires a custom 'trayIcon' source");

			if (GuiTheme != null && !Keysharp.Runtime.Script.TryNormalizeGuiTheme(GuiTheme, out _))
				throw new InvalidDataException($"Unknown guiTheme \"{GuiTheme}\". Expected Classic, System or Dark.");

			if (SingleInstance != null && !new[] { "Force", "Ignore", "Prompt", "Off" }.Contains(SingleInstance, StringComparer.OrdinalIgnoreCase))
				throw new InvalidDataException($"Unknown singleInstance \"{SingleInstance}\". Expected Force, Ignore, Prompt or Off.");

			if (Files == null)
				throw new InvalidDataException("'files' must be an array");

			var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var file in Files)
			{
				if (string.IsNullOrEmpty(file))
					throw new InvalidDataException("'files' entries must be non-empty strings");

				if (!string.Equals(file, AppResourcePath.Normalize(file), StringComparison.Ordinal))
					throw new InvalidDataException($"'files' entry '{file}' must be a canonical relative path");

				if (file.IndexOfAny(['*', '?']) >= 0)
					throw new InvalidDataException($"'files' entry '{file}' must not contain wildcards");

				if (!files.Add(file))
					throw new InvalidDataException($"'files' contains duplicate path '{file}'");
			}
		}
	}
}
