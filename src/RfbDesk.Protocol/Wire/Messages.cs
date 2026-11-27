using System.Buffers.Binary;

namespace RfbDesk.Protocol;

internal static class Messages
{
    internal static byte[] Banner => "RFB 003.889\n"u8.ToArray();
    internal static byte[] ClientInit => [0xc1];
    internal static byte[] Encryption1 => [0x12, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 1];
    internal static byte[] Encryption2 => [0x12, 0, 0, 2, 0, 1, 0, 0];

    internal static byte[] ViewerInfo()
    {
        // §5.5 does not specify the version-string encoding. Use empty strings
        // (two zero lengths) and leave the capability bitmap at the end.
        byte[] b = new byte[44];
        b[0] = 0x21;
        Wire.Put16(b, 2, b.Length - 4);
        Wire.Put16(b, 4, 1);
        foreach (int bit in new[] { 0, 2, 3, 20, 30, 31, 32, 35, 81 })
            b[12 + bit / 8] |= (byte)(0x80 >> (bit % 8));
        return b;
    }

    internal readonly record struct Mode(int RenderWidth, int RenderHeight, int LogicalWidth, int LogicalHeight);

    internal static byte[] DisplayConfiguration(params Mode[] modes)
    {
        if (modes.Length == 0) throw new ArgumentException("At least one mode is required.");
        byte[] b = new byte[checked(12 + 0x9c + modes.Length * 28)];
        b[0] = 0x1d;
        Wire.Put16(b, 2, b.Length - 4);
        Wire.Put16(b, 4, 1);
        Wire.Put16(b, 6, 1);
        var descriptor = b.AsSpan(12);
        Wire.Put16(descriptor, 0, descriptor.Length);
        "RfbDesk"u8.CopyTo(descriptor[2..]);
        BinaryPrimitives.WriteSingleBigEndian(descriptor[0x82..], modes[0].LogicalWidth * (369.45f / 1920));
        BinaryPrimitives.WriteSingleBigEndian(descriptor[0x86..], modes[0].LogicalHeight * (207.82f / 1080));
        Wire.Put32(descriptor, 0x8a, (uint)modes.Max(m => m.RenderWidth));
        Wire.Put32(descriptor, 0x8e, (uint)modes.Max(m => m.RenderHeight));
        Wire.Put16(descriptor, 0x9a, modes.Length);
        var entry = descriptor[0x9c..];
        foreach (var mode in modes)
        {
            Wire.Put32(entry, 0, (uint)mode.RenderWidth);
            Wire.Put32(entry, 4, (uint)mode.RenderHeight);
            Wire.Put32(entry, 8, (uint)mode.LogicalWidth);
            Wire.Put32(entry, 12, (uint)mode.LogicalHeight);
            BinaryPrimitives.WriteDoubleBigEndian(entry[16..], 60);
            entry = entry[28..];
        }
        return b;
    }

    internal static byte[] SetEncodings()
    {
        int[] encodings = [6, 0, 0x44f, 0x450, 0x451, 0x453, 0x455, 0x456];
        byte[] b = new byte[4 + 4 * encodings.Length];
        b[0] = 2;
        Wire.Put16(b, 2, encodings.Length);
        for (int i = 0; i < encodings.Length; i++) Wire.Put32(b, 4 + 4 * i, (uint)encodings[i]);
        return b;
    }

    internal static byte[] FrameRequest(int width, int height)
    {
        byte[] b = new byte[10];
        b[0] = 3;
        Wire.Put16(b, 6, width);
        Wire.Put16(b, 8, height);
        return b;
    }

    internal static byte[] AutoUpdate(int width, int height)
    {
        byte[] b = new byte[16];
        b[0] = 9;
        Wire.Put16(b, 2, 1);
        Wire.Put32(b, 4, uint.MaxValue);
        Wire.Put16(b, 12, width);
        Wire.Put16(b, 14, height);
        return b;
    }

    internal static byte[] SetPixelFormat => [0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0];
}
