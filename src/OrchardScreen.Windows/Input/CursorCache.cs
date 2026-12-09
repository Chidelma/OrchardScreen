using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using OrchardScreen.Client;
using WinRT;

namespace OrchardScreen.Windows.Input;

internal sealed class CursorCache : IDisposable
{
    private readonly Dictionary<uint, (CursorShape Shape, InputCursor Cursor)> entries = [];

    public InputCursor Get(CursorShape shape)
    {
        if (entries.TryGetValue(shape.Id, out var entry) && ReferenceEquals(entry.Shape, shape))
            return entry.Cursor;
        var cursor = Create(shape);
        entries[shape.Id] = (shape, cursor);
        entry.Cursor?.Dispose();
        return cursor;
    }

    private static unsafe InputCursor Create(CursorShape shape)
    {
        // Empty images use a transparent native cursor. A null ProtectedCursor
        // can inherit the arrow from an ancestor.
        var r = shape.Geometry;
        bool empty = shape.Bgra.IsEmpty;
        int w = empty ? 1 : r.Width, h = empty ? 1 : r.Height;
        BitmapHeader header = new() { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
        nint color = CreateDIBSection(0, ref header, 0, out var bits, 0, 0);
        if (color == 0) throw new Win32Exception();
        nint mask = 0, cursor = 0;
        try
        {
            var dest = new Span<byte>((void*)bits, checked(w * h * 4));
            int stride = ((w + 15) / 16) * 2;
            var andMask = new byte[stride * h];
            // §8.3 sends colour and alpha as separate planes; this treats the colour as
            // straight (not premultiplied) alpha, which is unverified until a live cursor
            // is checked for colour > alpha. Win32 32-bit cursors expect premultiplied BGRA.
            var src = shape.Bgra.Span;
            for (int i = 0; i < w * h; i++)
            {
                int p = i * 4;
                int alpha = empty ? 0 : src[p + 3];
                dest[p] = Premultiply(src, p, alpha, empty);
                dest[p + 1] = Premultiply(src, p + 1, alpha, empty);
                dest[p + 2] = Premultiply(src, p + 2, alpha, empty);
                dest[p + 3] = (byte)alpha;
                if (alpha == 0) andMask[i / w * stride + i % w / 8] |= (byte)(0x80 >> i % w % 8);
            }
            mask = CreateBitmap(w, h, 1, 1, andMask);
            if (mask == 0) throw new Win32Exception();
            IconInfo info = new() { X = (uint)Math.Clamp(r.X, 0, w - 1), Y = (uint)Math.Clamp(r.Y, 0, h - 1),
                Mask = mask, Color = color };
            cursor = CreateIconIndirect(ref info);
            if (cursor == 0) throw new Win32Exception();
            using var factory = ActivationFactory.Get("Microsoft.UI.Input.InputCursor",
                new Guid("ac6f5065-90c4-46ce-beb7-05e138e54117"));
            nint self = factory.ThisPtr;
            // IInputCursorStaticsInterop inherits IInspectable (six ABI slots).
            var create = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)self)[6];
            nint result = 0;
            Marshal.ThrowExceptionForHR(create(self, cursor, &result));
            try { return MarshalInspectable<InputCursor>.FromAbi(result); }
            finally { Marshal.Release(result); }
        }
        finally
        {
            if (cursor != 0) DestroyCursor(cursor); // CreateFromHCursor copies custom cursors
            if (mask != 0) DeleteObject(mask);
            DeleteObject(color);
        }
    }

    internal static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap Overlay(CursorShape shape)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(shape.Geometry.Width, shape.Geometry.Height);
        using var pixels = bitmap.PixelBuffer.AsStream();
        var bgra = shape.Bgra.ToArray();
        for (int i = 0; i < bgra.Length; i += 4)
            for (int channel = 0; channel < 3; channel++)
                bgra[i + channel] = Premultiply(bgra, i + channel, bgra[i + 3], false);
        pixels.Write(bgra);
        bitmap.Invalidate();
        return bitmap;
    }

    private static byte Premultiply(ReadOnlySpan<byte> src, int index, int alpha, bool empty) =>
        empty ? (byte)0 : (byte)((src[index] * alpha + 127) / 255);

    public void Dispose()
    {
        foreach (var entry in entries.Values) entry.Cursor.Dispose();
        entries.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPels, YPels;
        public uint Colors, Important;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public int IsIcon; public uint X, Y; public nint Mask, Color; }
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, byte[] data);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32", SetLastError = true)] private static extern nint CreateIconIndirect(ref IconInfo info);
    [DllImport("user32")] private static extern bool DestroyCursor(nint cursor);
}
