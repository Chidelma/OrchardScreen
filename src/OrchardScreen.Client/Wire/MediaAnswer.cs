using System.Buffers;
using System.IO.Compression;

namespace OrchardScreen.Client;

internal sealed record MediaAnswer(uint? VideoSsrc, (int Width, int Height)? CanvasSize)
{
    // The length-prefixed 0x3f2 payload carries an audio plist followed by the video plist.
    // Its metadata is optional. The answer itself still activates media when these fields are absent.
    internal static MediaAnswer? Parse(ReadOnlySpan<byte> payload)
    {
        const int header = 0x12;
        if (payload.Length < header || Wire.U16(payload, 2) != 2) return null;
        int start = header + Wire.U16(payload, 8), length = Wire.U16(payload, 10);
        if (length == 0 || start + length > payload.Length) return null;
        try
        {
            var blob = BinaryPlist.FindData(payload.Slice(start, length), "avcMediaStreamNegotiatorMediaBlob"u8);
            if (blob.IsEmpty) return null;
            using var input = new MemoryStream(blob.ToArray());
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            // Real answers contain a few hundred bytes. Bound expansion of the peer's compressed metadata.
            const int limit = 64 * 1024;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(limit);
            try
            {
                int count = zlib.ReadAtLeast(buffer.AsSpan(0, limit), limit, throwOnEndOfStream: false);
                if (count == limit && zlib.ReadByte() >= 0) return null;
                ReadOnlySpan<byte> media = buffer.AsSpan(0, count);
                while (!media.IsEmpty)
                {
                    if (Field(ref media, out _, out var block) == (5u << 3 | 2u))
                        return Video(block);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (InvalidDataException) { }
        return null;
    }

    private static MediaAnswer Video(ReadOnlySpan<byte> description)
    {
        uint? ssrc = null;
        int width = 0, height = 0;
        while (!description.IsEmpty)
        {
            switch (Field(ref description, out ulong value, out _))
            {
                case 1 << 3 when value <= uint.MaxValue: ssrc = (uint)value; break;
                case 4 << 3 when value <= ushort.MaxValue: width = (int)value; break;
                case 5 << 3 when value <= ushort.MaxValue: height = (int)value; break;
            }
        }
        return new(ssrc, width > 0 && height > 0 ? (width, height) : null);
    }

    // Protobuf wire types used in the media blobs. Only the video description is traversed.
    private static ulong Field(ref ReadOnlySpan<byte> bytes, out ulong number, out ReadOnlySpan<byte> block)
    {
        ulong tag = Varint(ref bytes);
        if (tag < 8 || tag > uint.MaxValue) throw new InvalidDataException("Invalid media protobuf tag.");
        number = 0;
        block = default;
        if ((tag & 7) == 0)
            number = Varint(ref bytes);
        else
        {
            ulong size = (tag & 7) switch
            {
                1 => 8, 2 => Varint(ref bytes), 5 => 4,
                _ => throw new InvalidDataException("Unexpected media protobuf wire type.")
            };
            if (size > (ulong)bytes.Length) throw new InvalidDataException("Truncated media protobuf field.");
            block = bytes[..(int)size];
            bytes = bytes[(int)size..];
        }
        return tag;
    }

    private static ulong Varint(ref ReadOnlySpan<byte> bytes)
    {
        ulong result = 0;
        for (int shift = 0; shift < 64 && !bytes.IsEmpty; shift += 7)
        {
            byte next = bytes[0];
            bytes = bytes[1..];
            if (shift == 63 && next > 1) break;
            result |= (ulong)(next & 127) << shift;
            if (next < 128) return result;
        }
        throw new InvalidDataException("Invalid media protobuf integer.");
    }
}
