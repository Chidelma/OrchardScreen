using System.Collections;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RfbDesk.Protocol;

public readonly record struct Rectangle(int X, int Y, int Width, int Height);
/// <summary>Arrived is the Stopwatch timestamp at which the update began arriving (see UpdateStats.Latency).</summary>
public sealed record FrameUpdate(Framebuffer Framebuffer, IReadOnlyList<Rectangle> Regions, long Arrived);
public sealed record CursorShape(uint Id, Rectangle Geometry, ReadOnlyMemory<byte> Bgra);
public sealed record DisplayInfo(uint Id, Rectangle GlobalBounds, Rectangle ScaledBounds, uint Flags);
public sealed record DisplayLayout(int LogicalWidth, int LogicalHeight, int Width, int Height,
    uint CurrentDisplay, uint Flags, IReadOnlyList<DisplayInfo> Displays);

public sealed class Framebuffer
{
    private readonly byte[] pixels;
    private readonly BitArray valid;
    private int missing;
    public int Width { get; }
    public int Height { get; }
    // Updated in-place on the session reader. Copy inside the callback for asynchronous presentation.
    public ReadOnlyMemory<byte> Bgra => pixels;
    public bool IsComplete => missing == 0;

    internal Framebuffer(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 64 * 1024 * 1024)
            throw new InvalidDataException($"Unsupported framebuffer dimensions {width}x{height}.");
        Width = width;
        Height = height;
        missing = width * height;
        pixels = new byte[missing * 4];
        valid = new BitArray(missing);
    }

    internal void Validate(Rectangle r)
    {
        if (r.X + r.Width > Width || r.Y + r.Height > Height)
            throw new InvalidDataException($"Rectangle {r} outside framebuffer {Width}x{Height}.");
    }

    internal void Invalidate(Rectangle r)
    {
        Validate(r);
        for (int y = r.Y; y < r.Y + r.Height; y++)
            for (int x = r.X; x < r.X + r.Width; x++)
            {
                int i = y * Width + x;
                if (valid[i]) { valid[i] = false; missing++; }
            }
    }

    internal void Paint(Rectangle r, ReadOnlySpan<byte> source, PixelFormat format)
    {
        Validate(r);
        int size = format.BytesPerPixel, stride = r.Width * size;
        for (int y = 0; y < r.Height; y++)
        {
            int first = (r.Y + y) * Width + r.X;
            var row = source.Slice(y * stride, stride);
            var target = pixels.AsSpan(first * 4, r.Width * 4);
            if (format.IsBgrx) CopyOpaque(row, target);
            else if (format.IsRgb565) Expand565(row, target);
            else for (int x = 0; x < r.Width; x++) format.Convert(row.Slice(x * size, size), target.Slice(x * 4, 4));
            MarkValid(first, r.Width);
        }
    }

    /// <summary>CopyRect: move an area already on screen. Overlapping rows are copied in a safe order.</summary>
    internal void Copy(int sourceX, int sourceY, Rectangle r)
    {
        Validate(r);
        Validate(r with { X = sourceX, Y = sourceY });
        bool sourceValid = missing == 0 || AllValid(sourceX, sourceY, r.Width, r.Height);
        int stride = r.Width * 4;
        bool down = r.Y > sourceY;
        for (int i = 0; i < r.Height; i++)
        {
            int y = down ? r.Height - 1 - i : i;
            pixels.AsSpan(((sourceY + y) * Width + sourceX) * 4, stride)
                .CopyTo(pixels.AsSpan(((r.Y + y) * Width + r.X) * 4, stride));
        }
        if (!sourceValid) Invalidate(r);
        else for (int y = r.Y; y < r.Y + r.Height; y++) MarkValid(y * Width + r.X, r.Width);
    }

    private bool AllValid(int x, int y, int width, int height)
    {
        for (int row = y; row < y + height; row++)
            for (int i = row * Width + x; i < row * Width + x + width; i++)
                if (!valid[i]) return false;
        return true;
    }

    private void MarkValid(int first, int count)
    {
        if (missing == 0) return;
        for (int i = first; i < first + count; i++)
            if (!valid[i])
            {
                valid[i] = true;
                missing--;
            }
    }

    // Same rounding as PixelFormat.Convert: value * 255 / max.
    private static readonly byte[] Five = [.. Enumerable.Range(0, 32).Select(v => (byte)(v * 255 / 31))];
    private static readonly byte[] Six = [.. Enumerable.Range(0, 64).Select(v => (byte)(v * 255 / 63))];

    private static void Expand565(ReadOnlySpan<byte> rgb565, Span<byte> bgra)
    {
        var source = MemoryMarshal.Cast<byte, ushort>(rgb565);
        var target = MemoryMarshal.Cast<byte, uint>(bgra);
        for (int i = 0; i < source.Length; i++)
        {
            int p = BitConverter.IsLittleEndian ? source[i] : System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(source[i]);
            target[i] = 0xff000000u | (uint)Five[p >> 11] << 16 | (uint)Six[(p >> 5) & 63] << 8 | Five[p & 31];
        }
    }

    private static void CopyOpaque(ReadOnlySpan<byte> bgrx, Span<byte> bgra)
    {
        var source = MemoryMarshal.Cast<byte, uint>(bgrx);
        var target = MemoryMarshal.Cast<byte, uint>(bgra);
        var opaque = new Vector<uint>(0xff000000);
        int i = 0;
        for (; i <= source.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            (new Vector<uint>(source[i..]) | opaque).CopyTo(target[i..]);
        for (; i < source.Length; i++) target[i] = source[i] | 0xff000000;
    }
}
