using System.IO.Compression;

namespace RfbDesk.Protocol;

// Each rectangle supplies a bounded piece of the same Z_SYNC_FLUSH stream.
// Keep the inflater (and its 32 KiB history) while replacing its input window.
internal sealed class SessionInflater : IDisposable
{
    private readonly MemoryStream input = new();
    private readonly ZLibStream inflater;

    internal SessionInflater() => inflater = new(input, CompressionMode.Decompress, leaveOpen: true);

    internal byte[] Decode(byte[] compressed, int expected)
    {
        input.Position = 0;
        input.SetLength(0);
        input.Write(compressed);
        input.Position = 0;
        byte[] result = new byte[expected];
        inflater.ReadExactly(result);
        // Drain the flush marker, detect surplus pixels, and leave no stale input.
        if (inflater.ReadByte() != -1 || input.Position != input.Length)
            throw new InvalidDataException("Excess zlib rectangle data.");
        return result;
    }

    public void Dispose()
    {
        inflater.Dispose();
        input.Dispose();
    }
}
