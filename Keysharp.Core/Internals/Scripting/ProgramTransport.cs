using Keysharp.Components.Scripting;

namespace Keysharp.Internals.Scripting;

internal sealed record ProgramLaunchContext(string SourcePath, string IncludeDirectory, string[] Defines)
{
	internal static ProgramLaunchContext From(ScriptCompileRequest request) => new(
		request.ScriptPath == null ? null : Path.GetFullPath(request.ScriptPath),
		Path.GetFullPath(request.IncludeDirectory ?? (request.ScriptPath == null ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(Path.GetFullPath(request.ScriptPath)))),
		[.. request.Defines ?? []]);
}

/// <summary>A single compiled assembly, framed so the rest of stdin remains the script's input.</summary>
internal static class ProgramTransport
{
	private static ReadOnlySpan<byte> Magic => "KSPE"u8;
	private const int Version = 1;

	internal static byte[] Pack(byte[] assembly, ProgramLaunchContext context)
	{
		ArgumentNullException.ThrowIfNull(assembly);
		using var output = new MemoryStream();
		using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		writer.Write(assembly.Length);
		writer.Write(context.SourcePath ?? "");
		writer.Write(context.IncludeDirectory ?? "");
		writer.Write(context.Defines.Length);
		foreach (var define in context.Defines) writer.Write(define);
		writer.Write(assembly);
		return output.ToArray();
	}

	internal static byte[] Read(Stream input, out ProgramLaunchContext context)
	{
		Span<byte> head = stackalloc byte[4];
		var read = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
		context = null;
		if (!head[..read].SequenceEqual(Magic))
		{
			using var legacy = new MemoryStream();
			legacy.Write(head[..read]);
			input.CopyTo(legacy);
			return legacy.ToArray();
		}
		using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
		if (reader.ReadInt32() != Version)
			throw new InvalidDataException("The compiled program transport version is not supported.");
		var length = reader.ReadInt32();
		if (length <= 0 || length > System.Array.MaxLength)
			throw new InvalidDataException("The compiled program has an invalid assembly length.");
		var source = reader.ReadString();
		var includes = reader.ReadString();
		var count = reader.ReadInt32();
		if (count < 0 || count > 65536)
			throw new InvalidDataException("The compiled program has an invalid define count.");
		var defines = new string[count];
		for (var i = 0; i < count; i++) defines[i] = reader.ReadString();
		var assembly = new byte[length];
		input.ReadExactly(assembly);
		context = new(source.Length == 0 ? null : source, includes.Length == 0 ? null : includes, defines);
		return assembly;
	}
}
