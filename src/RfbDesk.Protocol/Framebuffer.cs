using System.Collections;

namespace RfbDesk.Protocol;

public readonly record struct Rectangle(int X, int Y, int Width, int Height);
public sealed record FrameUpdate(Framebuffer Framebuffer, IReadOnlyList<Rectangle> Regions);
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

    internal void Paint(Rectangle r, byte[] source, PixelFormat format)
    {
        Validate(r);
        int p = 0;
        for (int y = r.Y; y < r.Y + r.Height; y++)
        {
            int first = y * Width + r.X;
            for (int i = first; i < first + r.Width; i++, p += 4)
            {
                format.Convert(source.AsSpan(p, 4), pixels.AsSpan(i * 4, 4));
                if (missing > 0 && !valid[i])
                {
                    valid[i] = true;
                    missing--;
                }
            }
        }
    }
}
