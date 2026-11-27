using System.Buffers.Binary;

namespace RfbDesk.Protocol;

internal readonly record struct PixelFormat(byte Bits, bool TrueColour, bool BigEndian,
    ushort RedMax, ushort GreenMax, ushort BlueMax, byte RedShift, byte GreenShift, byte BlueShift)
{
    internal bool Supported => Bits is 16 or 32 && TrueColour;
    internal int BytesPerPixel => Bits / 8;
    /// <summary>Little-endian RGB 5-6-5.</summary>
    internal bool IsRgb565 => Bits == 16 && TrueColour && !BigEndian && (RedMax, GreenMax, BlueMax) == (31, 63, 31) &&
        (RedShift, GreenShift, BlueShift) == (11, 5, 0);
    /// <summary>Little-endian B, G, R, X bytes: the live Mac's native format and the framebuffer's own.</summary>
    internal bool IsBgrx => Supported && !BigEndian && (RedMax, GreenMax, BlueMax) == (255, 255, 255) &&
        (RedShift, GreenShift, BlueShift) == (16, 8, 0);
    internal static PixelFormat Parse(ReadOnlySpan<byte> b) =>
        new(b[0], b[3] != 0, b[2] != 0, Wire.U16(b, 4), Wire.U16(b, 6), Wire.U16(b, 8), b[10], b[11], b[12]);

    internal void Validate()
    {
        int bits = Bits;
        bool Valid(ushort max, byte shift) => max > 0 && (max & (max + 1)) == 0 &&
            shift < 32 && ((ulong)max << shift) < 1UL << bits;
        if (!Valid(RedMax, RedShift) || !Valid(GreenMax, GreenShift) || !Valid(BlueMax, BlueShift))
            throw new InvalidDataException($"Invalid {Bits}-bit true-colour channel masks.");
    }

    internal void Convert(ReadOnlySpan<byte> source, Span<byte> bgra)
    {
        uint pixel = Bits == 16
            ? BigEndian ? Wire.U16(source) : BinaryPrimitives.ReadUInt16LittleEndian(source)
            : BigEndian ? Wire.U32(source) : BinaryPrimitives.ReadUInt32LittleEndian(source);
        bgra[0] = (byte)(((pixel >> BlueShift) & BlueMax) * 255 / BlueMax);
        bgra[1] = (byte)(((pixel >> GreenShift) & GreenMax) * 255 / GreenMax);
        bgra[2] = (byte)(((pixel >> RedShift) & RedMax) * 255 / RedMax);
        bgra[3] = 255;
    }
}

internal static class Metadata
{
    internal static Rectangle Bounds(ReadOnlySpan<byte> b) => new(Wire.U16(b), Wire.U16(b, 2), Wire.U16(b, 4), Wire.U16(b, 6));

    internal static DisplayLayout Layout(ReadOnlySpan<byte> b, Rectangle header)
    {
        // Input excludes the length prefix. §8.4 describes two geometry leaders.
        if (b.Length < 10) throw new InvalidDataException("Short display layout.");
        var fields = new Fields(b);
        ushort version = fields.Word();
        if (version != 5) throw new InvalidDataException($"Unsupported display layout version {version}.");
        int lw = Wire.U16(b, 2), lh = Wire.U16(b, 4), bw = Wire.U16(b, 6), bh = Wire.U16(b, 8);
        // Compact live layout has four consecutive dimensions. In the provider
        // layout these bytes are current_display and flags and can be sentinels.
        if (lw is > 0 and < 65535 && lh is > 0 and < 65535 && bw >= lw && bh >= lh)
            return new(lw, lh, bw, bh, uint.MaxValue, 0, []);

        uint current = fields.Dword(), flags = fields.Dword();
        _ = fields.Word();
        var displays = new List<DisplayInfo>();
        var records = b[12..];
        while (records.Length >= 56)
        {
            displays.Add(new(Wire.U32(records, 16), Bounds(records[20..]), Bounds(records[28..]), Wire.U32(records, 36)));
            records = records[56..];
        }
        if (displays.Count == 0) throw new InvalidDataException("Display layout has no complete display records.");
        var main = displays.Find(d => d.Id == current) ?? displays.Find(d => (d.Flags & 1) != 0) ?? displays[0];
        var logical = main.GlobalBounds;
        var backing = main.ScaledBounds;
        // The update rectangle describes the framebuffer when the server supplies it
        // (including combined displays). Otherwise use the selected display's bounds.
        return new(logical.Width, logical.Height, header.Width > 0 ? header.Width : backing.Width,
            header.Height > 0 ? header.Height : backing.Height, current, flags, displays.AsReadOnly());
    }

    internal static uint[] Keysyms(byte[] payload)
    {
        var f = new Fields(payload);
        _ = f.Word();
        int count = f.Word();
        var keys = new uint[count];
        for (int i = 0; i < count; i++) keys[i] = f.Dword();
        return keys;
    }

    internal static string InputSource(byte[] payload)
    {
        var f = new Fields(payload);
        _ = f.Word();
        _ = f.Dword();
        return f.Text();
    }
}
