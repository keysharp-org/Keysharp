namespace Keysharp.Internals.Scripting;

/// <summary>A compiled program payload, framed so the rest of stdin remains the script's input.</summary>
internal static class ProgramTransport
{
	private static ReadOnlySpan<byte> Magic => "KSPE"u8;
	private const int Version = 2;

	internal static byte[] Pack(Action<Stream> writeProgram)
	{
		ArgumentNullException.ThrowIfNull(writeProgram);
		using var output = new MemoryStream();
		using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		writer.Write(0);
		writeProgram(output);
		output.Position = Magic.Length + sizeof(int);
		writer.Write(checked((int)output.Length - Magic.Length - 2 * sizeof(int)));
		return output.ToArray();
	}

	internal static byte[] Read(Stream input)
	{
		Span<byte> head = stackalloc byte[4];
		var read = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
		if (!head[..read].SequenceEqual(Magic))
		{
			const int limit = CompiledUnitFormat.MaximumArtifactBytes;
			if (input.CanSeek && input.Length - input.Position > limit - read)
				throw new InvalidDataException("The compiled program exceeds the artifact size limit.");
			using var legacy = new MemoryStream();
			legacy.Write(head[..read]);
			var buffer = new byte[81920];
			int count;
			while ((count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, limit + 1L - legacy.Length))) != 0)
			{
				legacy.Write(buffer, 0, count);
				if (legacy.Length > limit) throw new InvalidDataException("The compiled program exceeds the artifact size limit.");
			}
			return legacy.ToArray();
		}
		using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
		if (reader.ReadInt32() != Version)
			throw new InvalidDataException("The compiled program transport version is not supported.");
		var length = reader.ReadInt32();
		if (length <= 0 || length > CompiledUnitFormat.MaximumArtifactBytes)
			throw new InvalidDataException("The compiled program has an invalid assembly length.");
		var assembly = new byte[length];
		input.ReadExactly(assembly);
		return assembly;
	}
}
