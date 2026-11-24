using Keysharp.Internals.Os;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

namespace Keysharp.Main;

/// <summary>Builds a macOS application bundle around a GUI script's single-file executable.</summary>
internal static class MacAppBundle
{
	/// <summary>The #App manifest of an executable's compiled <paramref name="image"/> and its icon, each null without one.</summary>
	internal static (AppManifest Manifest, byte[] Icon) ReadApplication(byte[] image, string name)
	{
		using var pe = new PEReader(System.Collections.Immutable.ImmutableArray.Create(image));
		var metadata = pe.GetMetadataReader();
		var resources = pe.GetSectionData(pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress).GetContent();
		AppManifest manifest = null;
		byte[] icon = null;
		foreach (var handle in metadata.ManifestResources)
		{
			var resource = metadata.GetManifestResource(handle);
			if (!resource.Implementation.IsNil) continue;
			var resourceName = metadata.GetString(resource.Name);
			if (resourceName is not (AppManifest.ResourceName or AppManifest.IconResourceName)) continue;
			var offset = checked((int)resource.Offset);
			var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(resources.AsSpan(offset, 4));
			var content = resources.AsSpan(offset + 4, count);
			if (resourceName == AppManifest.ResourceName) manifest = AppManifest.Read(Encoding.UTF8.GetString(content));
			else icon = content.ToArray();
		}
		return (manifest, icon);
	}
	/// <summary>
	/// Writes <paramref name="appPath"/> as an application bundle around the single-file executable
	/// <paramref name="name"/>, built from <paramref name="host"/> and <paramref name="files"/>: the executable in
	/// Contents/MacOS, an Info.plist from the script's #App manifest, read back from <paramref name="image"/>, and its icon
	/// converted to .icns in Contents/Resources. It is built in the staging folder that holds the host, on the
	/// destination's volume, and replaces an earlier bundle only when complete and signed, so a failed build keeps that
	/// one. Returns an error, or null.
	/// </summary>
	internal static string Build(SdkHost sdk, string host, string name, string appPath, byte[] image, IEnumerable<ScriptSupportFile> files)
	{
		var staging = Path.GetDirectoryName(host);

		if (Directory.Exists(appPath) && !File.Exists(Path.Combine(appPath, "Contents", "Info.plist")) && Directory.EnumerateFileSystemEntries(appPath).Any())
			return $"{appPath} exists and is not an application bundle, so it was left alone.";

		var (manifest, icon) = ReadApplication(image, name);
		var building = Path.Combine(staging, Path.GetFileName(appPath));
		var contents = Path.Combine(building, "Contents");
		sdk.Bundle(host, name, name, Directory.CreateDirectory(Path.Combine(contents, "MacOS")).FullName, files);
		string iconFile = null;

		if (icon != null)
		{
			iconFile = name + ".icns";

			if (WriteIcns(icon, Directory.CreateDirectory(Path.Combine(staging, "icon")).FullName, Path.Combine(Directory.CreateDirectory(Path.Combine(contents, "Resources")).FullName, iconFile)) is { } iconError)
				return iconError;
		}

		InfoPlist(manifest, name, iconFile).Save(Path.Combine(contents, "Info.plist"));

		// The bundle is signed as a whole, which seals Info.plist and the icon and signs the main executable with the
		// bundle's identifier. It holds no other code, so there is nothing to sign first from the inside out.
		if (RunTool("/usr/bin/codesign", "--force", "--sign", "-", building) is { } signError)
			return signError;

		// Beside the bundle rather than in the staging folder, which the caller deletes, so a failed restore keeps it.
		var previous = $"{appPath}.previous-{Guid.NewGuid():N}";
		var replaces = Directory.Exists(appPath);

		if (replaces)
			Directory.Move(appPath, previous);

		try { Directory.Move(building, appPath); }
		catch when (replaces)
		{
			Directory.Move(previous, appPath);
			throw;
		}

		if (replaces)
		{
			try { Directory.Delete(previous, true); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Console.Error.WriteLine($"The previous bundle {previous} could not be removed: {ex.Message}");
			}
		}

		return null;
	}

	/// <summary>
	/// The identifier of an application named <paramref name="name"/> that declares none, so that it never shares
	/// Keysharp's own: org.keysharp.script. and the name, with each character a bundle identifier cannot hold, periods
	/// and underscores included, replaced by a hyphen, and none at either end. A name that is not ASCII adds a hash of
	/// itself, as it would otherwise share its identifier, and so its permissions, with every other such name.
	/// </summary>
	internal static string DefaultApplicationId(string name)
	{
		// Normalized, as a file name and the same text in #App can differ in composition.
		name = (name ?? "").Normalize();
		var component = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Trim('-');

		if (component.Length == 0)
			component = "app";

		if (!name.All(char.IsAscii))
			component += "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 4).ToLowerInvariant();

		return "org.keysharp.script." + component;
	}

	/// <summary>The Info.plist of the bundle for the executable <paramref name="name"/>.</summary>
	internal static XDocument InfoPlist(AppManifest manifest, string name, string iconFile)
	{
		var displayName = manifest?.Name ?? name;
		var entries = new List<(string Key, object Value)>
		{
			("CFBundleDevelopmentRegion", "en"),
			("CFBundleDisplayName", displayName),
			("CFBundleExecutable", name),
			// A bundle identifier holds no underscores, which a desktop file ID may.
			("CFBundleIdentifier", manifest?.DesktopEntry?.Replace('_', '-') ?? DefaultApplicationId(displayName)),
			("CFBundleInfoDictionaryVersion", "6.0"),
			("CFBundleName", displayName),
			("CFBundlePackageType", "APPL"),
			("NSHighResolutionCapable", true),
			("NSAppleEventsUsageDescription", "This application can use WinHide/WinShow/WinActivate and similar commands to control other applications, which requires sending them Apple Events."),
		};

		if (manifest?.Version is { } version)
		{
			// Both take three integers at most, so a fourth #App Version component is left out.
			var threePart = string.Join('.', version.Split('.').Concat(["0"]).Take(3));
			entries.Add(("CFBundleShortVersionString", threePart));
			entries.Add(("CFBundleVersion", threePart));
		}

		if (manifest?.Copyright is { } copyright)
			entries.Add(("NSHumanReadableCopyright", copyright));

		if (iconFile != null)
			entries.Add(("CFBundleIconFile", iconFile));

		return new XDocument(
			new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
			new XElement("plist", new XAttribute("version", "1.0"),
				new XElement("dict", entries.SelectMany(entry => new[]
				{
					new XElement("key", entry.Key),
					entry.Value is bool flag ? new XElement(flag ? "true" : "false") : new XElement("string", entry.Value),
				}))));
	}

	/// <summary>An .ico file holding only the largest image of <paramref name="ico"/>, since sips reads only the first.</summary>
	internal static byte[] LargestIcon(byte[] ico)
	{
		// A width byte of 0 means 256 pixels. Of one width, the deepest color is taken.
		var largest = Enumerable.Range(0, BitConverter.ToUInt16(ico, 4))
			.MaxBy(i => (ico[6 + 16 * i] == 0 ? 256 : ico[6 + 16 * i], BitConverter.ToUInt16(ico, 12 + 16 * i)));
		var entry = 6 + 16 * largest;
		var length = BitConverter.ToInt32(ico, entry + 8);
		var single = new byte[22 + length];
		ico.AsSpan(0, 4).CopyTo(single);
		single[4] = 1;
		ico.AsSpan(entry, 12).CopyTo(single.AsSpan(6));
		BitConverter.TryWriteBytes(single.AsSpan(18), 22);
		ico.AsSpan(BitConverter.ToInt32(ico, entry + 12), length).CopyTo(single.AsSpan(22));
		return single;
	}

	/// <summary>
	/// Converts the largest image of an .ico file to <paramref name="target"/>, scaled to every size an .icns holds,
	/// with sips and iconutil, which are part of the base system, using the folder <paramref name="work"/>.
	/// </summary>
	private static string WriteIcns(byte[] ico, string work, string target)
	{
		try
		{
			var single = Path.Combine(work, "source.ico");
			var source = Path.Combine(work, "source.png");
			File.WriteAllBytes(single, LargestIcon(ico));

			if (RunTool("/usr/bin/sips", "-s", "format", "png", single, "--out", source) is { } convertError)
				return convertError;

			var iconset = Directory.CreateDirectory(Path.Combine(work, "icon.iconset")).FullName;

			foreach (var size in new[] { 16, 32, 128, 256, 512 })
				foreach (var scale in new[] { 1, 2 })
				{
					var pixels = (size * scale).ToString();
					var file = Path.Combine(iconset, scale == 1 ? $"icon_{size}x{size}.png" : $"icon_{size}x{size}@2x.png");

					if (RunTool("/usr/bin/sips", "-z", pixels, pixels, source, "--out", file) is { } scaleError)
						return scaleError;
				}

			return RunTool("/usr/bin/iconutil", "-c", "icns", iconset, "-o", target);
		}
		catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException or IOException)
		{
			return $"The #App Icon could not be converted to {Path.GetFileName(target)}: {ex.Message}";
		}
	}

	/// <summary>Runs a base-system tool to completion, returning its error output on failure, or null.</summary>
	private static string RunTool(string tool, params string[] arguments)
	{
		try
		{
			var start = new ProcessStartInfo(tool)
			{
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				UseShellExecute = false,
			};

			foreach (var argument in arguments)
				start.ArgumentList.Add(argument);

			using var proc = Process.Start(start);

			if (proc == null)
				return $"Could not start {tool}.";

			var stdout = proc.StandardOutput.ReadToEndAsync();
			var stderr = proc.StandardError.ReadToEnd();
			_ = stdout.Result;
			proc.WaitForExit();
			return proc.ExitCode == 0 ? null : $"{Path.GetFileName(tool)} {string.Join(' ', arguments)} exited with {proc.ExitCode}. {stderr.Trim()}";
		}
		catch (Exception ex)
		{
			return $"Running {tool} failed: {ex.Message}";
		}
	}
}
