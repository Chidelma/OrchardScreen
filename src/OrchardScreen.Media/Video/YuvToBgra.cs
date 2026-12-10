namespace OrchardScreen.Media.Video;

/// <summary>Converts the Mac's full-range BT.709 YUV 4:4:4 pictures to opaque BGRA on the CPU, for platforms that
/// draw video as a bitmap. The coefficients match the Windows shader; fixed point keeps each row exact and fast.</summary>
internal static unsafe class YuvToBgra
{
    private const int Shift = 16, Half = 1 << (Shift - 1);
    // 1.5748, 0.187324, 0.468124 and 1.8556 in 16.16 fixed point.
    private const int CrToR = 103206, CbToG = 12276, CrToG = 30679, CbToB = 121609;

    /// <summary>Writes the picture's first <paramref name="rows"/> rows into <paramref name="target"/>, starting at
    /// row <paramref name="top"/> of a BGRA image with <paramref name="stride"/> bytes per row. Rows run in parallel.</summary>
    public static void Convert(DecodedPicture picture, byte[] target, int stride, int top, int rows)
    {
        int width = picture.Width;
        if (rows <= 0) return;
        if (width * 4 > stride || (long)(top + rows) * stride > target.Length)
            throw new ArgumentOutOfRangeException(nameof(rows), "The picture doesn't fit the target image.");
        byte* y = (byte*)picture.Plane(0), u = (byte*)picture.Plane(1), v = (byte*)picture.Plane(2);
        int ly = picture.LineSize(0), lu = picture.LineSize(1), lv = picture.LineSize(2);
        nint yp = (nint)y, up = (nint)u, vp = (nint)v;
        Parallel.For(0, rows, row =>
        {
            var output = target.AsSpan((top + row) * stride, width * 4);
            Row(new ReadOnlySpan<byte>((byte*)yp + (long)row * ly, width), new ReadOnlySpan<byte>((byte*)up + (long)row * lu, width),
                new ReadOnlySpan<byte>((byte*)vp + (long)row * lv, width), output);
        });
    }

    /// <summary>One row: three planes of equal width in, BGRA with opaque alpha out.</summary>
    public static void Row(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, Span<byte> bgra)
    {
        for (int x = 0, o = 0; x < y.Length; x++, o += 4)
        {
            int luma = y[x] << Shift, cb = u[x] - 128, cr = v[x] - 128;
            bgra[o] = Clamp(luma + CbToB * cb + Half);
            bgra[o + 1] = Clamp(luma - CbToG * cb - CrToG * cr + Half);
            bgra[o + 2] = Clamp(luma + CrToR * cr + Half);
            bgra[o + 3] = 255;
        }
    }

    private static byte Clamp(int fixedPoint) => (byte)Math.Clamp(fixedPoint >> Shift, 0, 255);
}
