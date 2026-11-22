using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Keysharp.Parsing.Syntax
{
	internal sealed partial class Parser
	{
		// The expanded tokens record the path, conditional and lexer decisions already made for this parse.
		private string CreateParseWitness()
		{
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			using (var writer = new BinaryWriter(new BufferedStream(new ParseWitnessStream(hash), 1 << 16), Encoding.UTF8))
			{
				var files = new Dictionary<string, int>(StringComparer.Ordinal);
				string lastFile = null;
				var lastFileIndex = 0;
				writer.Write(_t.Count);
				foreach (var token in _t)
				{
					writer.Write((int)token.Kind);
					WriteWitnessString(writer, token.Text);
					writer.Write(token.Line);
					writer.Write(token.Column);
					writer.Write(token.Offset);
					writer.Write(token.Length);
					writer.Write(token.LeadingWhitespace);
					if (ReferenceEquals(token.File, lastFile))
						writer.Write(lastFileIndex);
					else
					{
						lastFile = token.File;
						if (token.File == null) writer.Write(lastFileIndex = 0);
						else if (files.TryGetValue(token.File, out lastFileIndex)) writer.Write(lastFileIndex);
						else
						{
							files.Add(token.File, lastFileIndex = files.Count + 1);
							writer.Write(-lastFileIndex);
							WriteWitnessString(writer, token.File);
						}
					}
					writer.Write(token.Inclusion);
				}
				writer.Write(_includeParents.Count);
				foreach (var parent in _includeParents) writer.Write(parent);
				writer.Write(_defines.Count);
				foreach (var define in _defines.Order(StringComparer.Ordinal)) WriteWitnessString(writer, define);
			}
			return Convert.ToHexString(hash.GetHashAndReset());
		}

		private static void WriteWitnessString(BinaryWriter writer, string text)
		{
			writer.Write(text?.Length ?? -1);
			if (text == null) return;
			if (BitConverter.IsLittleEndian)
				writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
			else
				foreach (var character in text) writer.Write((ushort)character);
		}

		private sealed class ParseWitnessStream(IncrementalHash hash) : Stream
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
}
