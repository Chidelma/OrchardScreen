using System.Buffers.Binary;

namespace OrchardScreen.Client;

internal static class Messages
{
    internal static byte[] Banner => "RFB 003.889\n"u8.ToArray();
    internal static byte[] ClientInit => [0xc1];

    /// <summary>macOS puts a binary block before the UTF-8 computer name in the ServerInit
    /// name field (seen live: 21 bytes ending in NULs), so the name is the text after the last NUL.</summary>
    internal static string DesktopName(ReadOnlySpan<byte> field) =>
        System.Text.Encoding.UTF8.GetString(field[(field.LastIndexOf((byte)0) + 1)..]);
    internal static byte[] Encryption1 => [0x12, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 1];
    internal static byte[] Encryption2 => [0x12, 0, 0, 2, 0, 1, 0, 0];

    internal readonly record struct Mode(int RenderWidth, int RenderHeight, int LogicalWidth, int LogicalHeight)
    {
        internal void Validate()
        {
            if (LogicalWidth is < 1 or > 65535 || LogicalHeight is < 1 or > 65535 ||
                RenderWidth is < 1 or > 65535 || RenderHeight is < 1 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(Mode), "Logical and render dimensions must be in 1..65535.");
        }
    }

    internal static byte[] DynamicDisplayConfiguration(Mode mode, uint rotations = 0)
    {
        byte[] message = DisplayConfiguration(mode);
        var descriptor = message.AsSpan(12);
        Wire.Put32(descriptor, 0x7a, 1);
        Wire.Put32(descriptor, 0x7e, 4);
        Wire.Put32(descriptor, 0x8a, (uint)Math.Max(3840, mode.RenderWidth));
        Wire.Put32(descriptor, 0x8e, (uint)Math.Max(2160, mode.RenderHeight));
        Wire.Put32(descriptor, 0x96, rotations);
        return message;
    }

    internal static byte[] SetDisplay(bool combine, uint displayId)
    {
        byte[] b = new byte[8];
        b[0] = 0x0d;
        b[1] = combine ? (byte)1 : (byte)0;
        Wire.Put32(b, 4, displayId);
        return b;
    }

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
        "OrchardScreen"u8.CopyTo(descriptor[2..]);
        BinaryPrimitives.WriteSingleBigEndian(descriptor[0x82..], modes[0].LogicalWidth * (369.45f / 1920));
        BinaryPrimitives.WriteSingleBigEndian(descriptor[0x86..], modes[0].LogicalHeight * (207.82f / 1080));
        Wire.Put32(descriptor, 0x8a, (uint)modes.Max(m => m.RenderWidth));
        Wire.Put32(descriptor, 0x8e, (uint)modes.Max(m => m.RenderHeight));
        Wire.Put16(descriptor, 0x9a, modes.Length);
        var entry = descriptor[0x9c..];
        foreach (var mode in modes)
        {
            mode.Validate();
            Wire.Put32(entry, 0, (uint)mode.RenderWidth);
            Wire.Put32(entry, 4, (uint)mode.RenderHeight);
            Wire.Put32(entry, 8, (uint)mode.LogicalWidth);
            Wire.Put32(entry, 12, (uint)mode.LogicalHeight);
            BinaryPrimitives.WriteDoubleBigEndian(entry[16..], 60);
            entry = entry[28..];
        }
        return b;
    }

    // RFC 6143 §7.5.2: in order of preference.
    // This Mac sends AppleDisplayLayout only when both 0x44d and 0x451 are advertised.
    internal static readonly int[] Encodings = [1, 6, 0, 0x44d, 0x44f, 0x450, 0x451, 0x453, 0x455, 0x456];

    internal static byte[] SetEncodings(int[]? replacement = null)
    {
        int[] encodings = replacement ?? Encodings;
        byte[] b = new byte[4 + 4 * encodings.Length];
        b[0] = 2;
        Wire.Put16(b, 2, encodings.Length);
        for (int i = 0; i < encodings.Length; i++) Wire.Put32(b, 4 + 4 * i, (uint)encodings[i]);
        return b;
    }

    internal static byte[] KeyEvent(uint keysym, bool down)
    {
        byte[] message = [4, down ? (byte)1 : (byte)0, 0, 0, 0, 0, 0, 0];
        Wire.Put32(message, 4, keysym);
        return message;
    }

    internal static byte[] PointerEvent(int x, int y, PointerButtons buttons)
    {
        byte[] message = [5, 0, 0, 0, 0, 0];
        WritePointer(message.AsSpan(1), x, y, buttons);
        return message;
    }

    // Both 0x05 and the 0x10 mouse block carry mask, backing-pixel x, backing-pixel y.
    internal static void WritePointer(Span<byte> fields, int x, int y, PointerButtons buttons)
    {
        if ((buttons & ~(PointerButtons.Left | PointerButtons.Right | PointerButtons.Middle)) != 0)
            throw new ArgumentOutOfRangeException(nameof(buttons));
        fields[0] = (byte)buttons;
        Wire.Put16(fields, 1, x);
        Wire.Put16(fields, 3, y);
    }

    // Screen Sharing.app sends Quartz scroll deltas in integer lines, 16.16 lines and points.
    internal static byte[] ScrollEvent(int x, int y, int deltaX, int deltaY, bool pixels, bool continuous = false)
    {
        byte[] message = new byte[58];
        message[0] = 0x17;
        Wire.Put16(message, 2, message.Length - 4);
        Wire.Put16(message, 4, 1);
        Wire.Put16(message, 6, 0x0b);
        WriteAxis(0, deltaX, nameof(deltaX));
        WriteAxis(1, deltaY, nameof(deltaY));
        Wire.Put16(message, 52, pixels || continuous ? 2 : 0);
        Wire.Put16(message, 54, x);
        Wire.Put16(message, 56, y);
        return message;

        void WriteAxis(int axis, int delta, string paramName)
        {
            const int pointsPerLine = 10;
            long points = pixels ? delta : (long)delta * pointsPerLine;
            long fixedLines = points * 65536 / pointsPerLine;
            if (fixedLines is < int.MinValue or > int.MaxValue)
                throw new ArgumentOutOfRangeException(paramName, delta, "Scroll delta exceeds the signed 16.16 line field.");
            int lines = (int)(points / pointsPerLine);
            // Even a sub-line pixel movement carries a signed unit in the integer field.
            if (lines == 0) lines = Math.Sign(delta);
            BinaryPrimitives.WriteInt16BigEndian(message.AsSpan(8 + 2 * axis), (short)lines);
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(14 + 4 * axis), (int)fixedLines);
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(26 + 4 * axis), (int)points);
        }
    }

    // Live Mac: exactly 8 bytes. A shorter or longer fetch desynchronizes its message parser.
    internal static byte[] ClipboardFetch(bool promises, uint id)
    {
        byte[] message = [0x0b, (byte)(promises ? 1 : 0), 0, 0, 0, 0, 0, 0];
        Wire.Put32(message, 4, id);
        return message;
    }

    internal static byte[] AutoPasteboard(bool enabled) => [0x15, 0, 0, (byte)(enabled ? 1 : 2), 0, 0, 0, 0];

    internal static byte[] ViewerInfo()
    {
        byte[] message = new byte[66];
        message[0] = 0x21;
        Wire.Put16(message, 2, 62);
        Wire.Put16(message, 4, 1);
        message[34 + 20 / 8] = 0x80 >> (20 % 8);
        return message;
    }

    internal static byte[] FrameRequest(int width, int height, bool incremental = false)
    {
        byte[] b = new byte[10];
        b[0] = 3;
        b[1] = incremental ? (byte)1 : (byte)0;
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
    // Little-endian RGB 5-6-5.
    internal static byte[] SetPixelFormat565 => [0, 0, 0, 0, 16, 16, 0, 1, 0, 31, 0, 63, 0, 31, 11, 5, 0, 0, 0, 0];
}
