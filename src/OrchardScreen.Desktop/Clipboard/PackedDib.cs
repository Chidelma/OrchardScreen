using System.Buffers.Binary;

namespace OrchardScreen.Desktop.Clipboard;

// CF_DIB and CF_DIBV5 omit the 14-byte BMP file header. The decoder needs
// bfOffBits to skip the palette and (for BITMAPINFOHEADER) the external masks.
internal static class PackedDib
{
    internal static byte[]? AsBmp(byte[] dib)
    {
        if (dib.Length < 12) return null;
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (header > dib.Length) return null;
        long offset = header;
        if (header == 12) // BITMAPCOREHEADER: RGBTRIPLE palette
        {
            ushort depth = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(10));
            if (depth <= 8) offset += (1 << depth) * 3;
        }
        else if (header >= 40)
        {
            ushort depth = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
            uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
            uint colors = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32));
            if (colors == 0 && depth is > 0 and <= 8) colors = 1u << depth;
            if (header == 40 && compression == 3) offset += 12; // BI_BITFIELDS
            offset += colors * 4L;
        }
        else return null;
        if (offset >= dib.Length || dib.Length > Array.MaxLength - 14) return null;

        byte[] bmp = new byte[dib.Length + 14];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), (int)offset + 14);
        dib.CopyTo(bmp, 14);
        return bmp;
    }

    // A V5 header explicitly identifies straight-alpha BGRA. A negative height
    // keeps WIC's top-down scan lines in order, with no row padding at 32 bpp.
    internal static byte[] FromBgra(int width, int height, byte[] pixels)
    {
        const int header = 124;
        var dib = new byte[checked(header + pixels.Length)];
        void Word(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(at), value);
        Word(0, header);
        Word(4, (uint)width);
        Word(8, unchecked((uint)-height));
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 32);
        Word(16, 3); // BI_BITFIELDS
        Word(20, (uint)pixels.Length);
        Word(40, 0x00ff0000);
        Word(44, 0x0000ff00);
        Word(48, 0x000000ff);
        Word(52, 0xff000000);
        Word(56, 0x73524742); // LCS_sRGB
        Word(108, 4); // LCS_GM_IMAGES
        pixels.CopyTo(dib, header);
        return dib;
    }
}
