using System.IO.Compression;

namespace OrchardScreen.Client;

// Each rectangle supplies a bounded piece of the same Z_SYNC_FLUSH stream.
// Keep the inflater (and its 32 KiB history) while replacing its input window.
internal sealed class SessionInflater : IDisposable
{
    private readonly SliceStream input = new();
    private readonly ZLibStream inflater;

    internal SessionInflater() => inflater = new(input, CompressionMode.Decompress, leaveOpen: true);

    internal byte[] Decode(byte[] compressed, int expected)
    {
        byte[] result = new byte[expected];
        Begin(compressed, 0, compressed.Length);
        try
        {
            Read(result);
            Finish();
        }
        finally { Clear(); }
        return result;
    }

    internal void Begin(byte[] compressed, int offset, int count) => input.Reset(compressed, offset, count);

    internal void Read(Span<byte> destination) => inflater.ReadExactly(destination);

    internal void Finish()
    {
        // Drain the flush marker, detect surplus pixels, and leave no stale input.
        if (inflater.ReadByte() != -1 || !input.AtEnd)
            throw new InvalidDataException("Excess zlib rectangle data.");
    }

    internal void Clear() => input.Reset([], 0, 0);

    public void Dispose()
    {
        inflater.Dispose();
        input.Dispose();
    }

    private sealed class SliceStream : Stream
    {
        private byte[] buffer = [];
        private int offset, end;

        internal bool AtEnd => offset == end;

        internal void Reset(byte[] data, int start, int count) => (buffer, offset, end) = (data, start, start + count);

        public override int Read(byte[] dest, int destOffset, int count) => Read(dest.AsSpan(destOffset, count));

        public override int Read(Span<byte> destination)
        {
            int n = Math.Min(destination.Length, end - offset);
            if (n > 0)
            {
                buffer.AsSpan(offset, n).CopyTo(destination);
                offset += n;
            }
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
