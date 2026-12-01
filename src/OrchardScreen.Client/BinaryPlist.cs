using System.Buffers.Binary;
using System.Text;

namespace OrchardScreen.Client;

// The offer uses a single dictionary of ASCII strings, nonnegative integers and data.
internal static class BinaryPlist
{
    // The answer contains a top-level dictionary. Follow only the requested data value,
    // leaving the endpoint metadata and any additional objects uninterpreted.
    internal static ReadOnlySpan<byte> FindData(ReadOnlySpan<byte> plist, ReadOnlySpan<byte> key)
    {
        if (plist.Length < 40 || !plist.StartsWith("bplist00"u8))
            throw new InvalidDataException("Missing binary plist header.");
        var trailer = plist[^32..];
        int offsetWidth = trailer[6], refWidth = trailer[7];
        int count = Number(trailer.Slice(8, 8)), root = Number(trailer.Slice(16, 8)), table = Number(trailer[24..]);
        if (offsetWidth is < 1 or > 8 || refWidth is < 1 or > 8 || table < 8 ||
            table + (long)count * offsetWidth != plist.Length - 32)
            throw new InvalidDataException("Invalid binary plist offset table.");
        var objects = plist[..table];
        var offsets = plist.Slice(table, count * offsetWidth);
        var dictionary = Object(objects, offsets, offsetWidth, root);
        int entries = ObjectCount(ref dictionary, 0xd0);
        if ((long)entries * 2 * refWidth > dictionary.Length)
            throw new InvalidDataException("Truncated binary plist dictionary.");
        for (int i = 0; i < entries; i++)
        {
            int keyIndex = Number(dictionary.Slice(i * refWidth, refWidth));
            var name = Object(objects, offsets, offsetWidth, keyIndex);
            if ((name[0] & 0xf0) != 0x50) continue;
            int length = ObjectCount(ref name, 0x50);
            if (length != key.Length || !name.StartsWith(key)) continue;
            int valueIndex = Number(dictionary.Slice((entries + i) * refWidth, refWidth));
            var value = Object(objects, offsets, offsetWidth, valueIndex);
            int size = ObjectCount(ref value, 0x40);
            if (size > value.Length) throw new InvalidDataException("Truncated binary plist data.");
            return value[..size];
        }
        return default;
    }

    private static ReadOnlySpan<byte> Object(ReadOnlySpan<byte> objects, ReadOnlySpan<byte> offsets,
        int width, int index)
    {
        if (index >= offsets.Length / width) throw new InvalidDataException("Unknown binary plist object.");
        int pos = Number(offsets.Slice(index * width, width));
        if (pos < 8 || pos >= objects.Length) throw new InvalidDataException("Invalid binary plist object offset.");
        return objects[pos..];
    }

    private static int ObjectCount(ref ReadOnlySpan<byte> data, int kind)
    {
        int marker = data[0];
        if ((marker & 0xf0) != kind) throw new InvalidDataException("Unexpected binary plist object type.");
        data = data[1..];
        int count = marker & 15;
        if (count < 15) return count;
        if (data.IsEmpty || data[0] is < 0x10 or > 0x13)
            throw new InvalidDataException("Invalid binary plist count.");
        int width = 1 << (data[0] & 15);
        if (data.Length <= width) throw new InvalidDataException("Truncated binary plist count.");
        count = Number(data.Slice(1, width));
        data = data[(1 + width)..];
        return count;
    }

    private static int Number(ReadOnlySpan<byte> data)
    {
        ulong value = 0;
        foreach (byte b in data) value = (value << 8) | b;
        return value <= int.MaxValue ? (int)value : throw new InvalidDataException("Binary plist index out of range.");
    }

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
