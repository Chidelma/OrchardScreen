using System.Buffers.Binary;
using System.Text;

namespace OrchardScreen.Client;

// The offer uses a single dictionary of ASCII strings, nonnegative integers and data.
internal static class BinaryPlist
{
    internal static byte[] Dictionary(params (string Key, object Value)[] entries)
    {
        using var stream = new MemoryStream();
        stream.Write("bplist00"u8);

        // Object 0 is the dictionary, followed by its keys, then its values.
        var offsets = new int[1 + 2 * entries.Length];
        int referenceWidth = Width(offsets.Length - 1);
        offsets[0] = (int)stream.Position;
        WriteCount(stream, 0xd0, entries.Length);
        for (int i = 1; i < offsets.Length; i++) WriteNumber(stream, i, referenceWidth);

        int index = 1;
        void Object(object value)
        {
            offsets[index++] = (int)stream.Position;
            switch (value)
            {
                case string s when s.All(char.IsAscii):
                    WriteCount(stream, 0x50, s.Length);
                    stream.Write(Encoding.ASCII.GetBytes(s));
                    break;
                case byte[] data:
                    WriteCount(stream, 0x40, data.Length);
                    stream.Write(data);
                    break;
                case int number when number >= 0:
                    WriteInteger(stream, number);
                    break;
                default:
                    throw new ArgumentException("Unsupported binary plist value.", nameof(entries));
            }
        }
        foreach (var entry in entries) Object(entry.Key);
        foreach (var entry in entries) Object(entry.Value);

        int table = (int)stream.Position;
        int offsetWidth = Width(table);
        foreach (int offset in offsets) WriteNumber(stream, offset, offsetWidth);

        var trailer = new byte[32];
        trailer[6] = (byte)offsetWidth;
        trailer[7] = (byte)referenceWidth;
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(8), (ulong)offsets.Length);
        // Top object index at +16 is zero.
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(24), (ulong)table);
        stream.Write(trailer);
        return stream.ToArray();
    }

    private static int Width(int value) => value <= byte.MaxValue ? 1 : value <= ushort.MaxValue ? 2 : 4;

    private static void WriteCount(Stream stream, int marker, int count)
    {
        stream.WriteByte((byte)(marker | Math.Min(count, 15)));
        if (count >= 15) WriteInteger(stream, count);
    }

    private static void WriteInteger(Stream stream, int value)
    {
        int width = Width(value);
        stream.WriteByte((byte)(0x10 | (width >> 1)));
        WriteNumber(stream, value, width);
    }

    private static void WriteNumber(Stream stream, int value, int width)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes[^width..]);
    }
}
