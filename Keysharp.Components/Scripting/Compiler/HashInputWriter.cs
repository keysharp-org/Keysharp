namespace Keysharp.Compilation;

internal static class HashInputWriter
{
	internal static string Hash(Action<BinaryWriter> write)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		using (var writer = new BinaryWriter(new BufferedStream(new Sink(hash), 1 << 16), Encoding.UTF8))
			write(writer);
		return Convert.ToHexString(hash.GetHashAndReset());
	}

	internal static void Text(BinaryWriter writer, string text)
	{
		writer.Write(text?.Length ?? -1);
		if (text == null) return;
		if (BitConverter.IsLittleEndian)
			writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
		else
			foreach (var character in text) writer.Write((ushort)character);
	}

	private sealed class Sink(IncrementalHash hash) : Stream
	{
		public override bool CanRead => false;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
		public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
	}
}
