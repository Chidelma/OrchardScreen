using System.Buffers.Binary;
using System.IO.Compression;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class Png
{
    internal static void Save(string path, Framebuffer frame)
    {
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = Path.Combine(directory.FullName, Path.GetRandomFileName());
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file) Write(file, frame);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static void Write(Stream output, Framebuffer frame)
    {
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, frame.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), frame.Height);
        header[8] = 8;
        header[9] = 2; // opaque RGB
        Chunk(output, "IHDR"u8, header);

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true))
        {
            byte[] scanline = new byte[1 + 3 * frame.Width]; // filter 0
            for (int y = 0; y < frame.Height; y++)
            {
                var source = frame.Bgra.Span.Slice(y * frame.Width * 4, frame.Width * 4);
                for (int x = 0; x < frame.Width; x++)
                {
                    scanline[1 + x * 3] = source[x * 4 + 2];
                    scanline[2 + x * 3] = source[x * 4 + 1];
                    scanline[3 + x * 3] = source[x * 4];
                }
                z.Write(scanline);
            }
        }
        Chunk(output, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(output, "IEND"u8, []);
    }

    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        output.Write(word);
        output.Write(type);
        output.Write(data);
        uint crc = UpdateCrc(UpdateCrc(uint.MaxValue, type), data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        output.Write(word);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) * 0xedb88320u);
        }
        return crc;
    }
}
