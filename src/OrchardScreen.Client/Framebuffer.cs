using System.Numerics;
using System.Runtime.InteropServices;

namespace OrchardScreen.Client;

public readonly record struct Rectangle(int X, int Y, int Width, int Height);
public readonly record struct GlobalPoint(double X, double Y);
public sealed record FrameUpdate(Framebuffer Framebuffer, IReadOnlyList<Rectangle> Regions);
public sealed record CursorShape(uint Id, Rectangle Geometry, ReadOnlyMemory<byte> Bgra);
public sealed record DisplayInfo(uint Id, Rectangle GlobalBounds, Rectangle ScaledBounds, uint Flags);
public readonly record struct PresentationRegion(Rectangle Pixels, int LogicalWidth, int LogicalHeight, uint? DisplayId = null)
{
    public (int Width, int Height) LogicalSize => (LogicalWidth, LogicalHeight);
    public (int Width, int Height) PixelSize => (Pixels.Width, Pixels.Height);

    internal (int X, int Y) PointerPixels(int x, int y)
    {
        if ((uint)x >= LogicalWidth) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= LogicalHeight) throw new ArgumentOutOfRangeException(nameof(y));
        return (Pixels.X + (int)((long)x * Pixels.Width / LogicalWidth),
            Pixels.Y + (int)((long)y * Pixels.Height / LogicalHeight));
    }
}

public sealed record DisplayLayout(int LogicalWidth, int LogicalHeight, int Width, int Height,
    uint CurrentDisplay, uint Flags, IReadOnlyList<DisplayInfo> Displays)
{
    // SetDisplay determines the pointer origin. The server keeps reporting combined display records.
    internal uint? SelectedDisplayId { get; init; }
    public bool SingleDisplaySelected => SelectedDisplayId.HasValue;
    public bool HasMultipleDisplays => Displays.Count > 1;
    public PresentationRegion FramebufferRegion => Find(SelectedDisplayId) is { } selected
        ? new(new(0, 0, Width, Height), selected.GlobalBounds.Width, selected.GlobalBounds.Height, selected.Id)
        : new(new(0, 0, Width, Height), LogicalWidth, LogicalHeight);

    internal DisplayLayout Combined => SingleDisplaySelected ? this with { SelectedDisplayId = null } : this;

    public PresentationRegion PresentedRegion((int Width, int Height)? canvas) =>
        canvas is { } size ? Region(Matching(size)) : FramebufferRegion;

    internal PresentationRegion SessionRegion(uint? displayId, (int Width, int Height)? canvas) =>
        SelectedDisplayId.HasValue ? FramebufferRegion : Region(Find(displayId) ?? (canvas is { } size ? Matching(size) : null) ?? Displays.FirstOrDefault(display => (display.Flags & 1) != 0));

    /// <summary>Whether input mapped through <paramref name="region"/> still reaches the same place in this layout.</summary>
    public bool StillMaps(PresentationRegion region) =>
        region.LogicalWidth > 0 && (SelectedDisplayId.HasValue ? region == FramebufferRegion : region.DisplayId is { } id ? Find(id) is { } display && Region(display) == region : FramebufferRegion == region);

    // A retained HEVC canvas keeps its combined-space origin, including after RFB selects its display.
    public bool StillMapsVideo(PresentationRegion region) =>
        (!SingleDisplaySelected || region.DisplayId == SelectedDisplayId) && Combined.StillMaps(region);

    public GlobalPoint ClampGlobal(GlobalPoint point)
    {
        if (DisplayAt(point) != null) return point;
        GlobalPoint closest = default;
        double best = double.PositiveInfinity;
        foreach (var display in Displays)
        {
            var r = display.GlobalBounds;
            var candidate = new GlobalPoint(Math.Clamp(point.X, r.X, r.X + r.Width - 1),
                Math.Clamp(point.Y, r.Y, r.Y + r.Height - 1));
            double dx = point.X - candidate.X, dy = point.Y - candidate.Y;
            double distance = dx * dx + dy * dy;
            if (distance < best) (closest, best) = (candidate, distance);
        }
        if (double.IsPositiveInfinity(best)) throw new InvalidOperationException("No display contains usable coordinates.");
        return closest;
    }

    internal DisplayInfo? DisplayAt(GlobalPoint point)
    {
        foreach (var display in Displays)
        {
            var r = display.GlobalBounds;
            if (point.X >= r.X && point.X < r.X + r.Width && point.Y >= r.Y && point.Y < r.Y + r.Height)
                return display;
        }
        return null;
    }

    public (int X, int Y) GlobalToWire(GlobalPoint point) => GlobalToWire(point, out _);

    internal (int X, int Y) GlobalToWire(GlobalPoint point, out PresentationRegion region)
    {
        var display = DisplayAt(point);
        if (display == null)
        {
            point = ClampGlobal(point);
            display = DisplayAt(point)!;
        }
        var bounds = display.GlobalBounds;
        region = Region(display);
        var pixels = region.Pixels;
        return (pixels.X + (int)Math.Floor((point.X - bounds.X) * pixels.Width / bounds.Width),
            pixels.Y + (int)Math.Floor((point.Y - bounds.Y) * pixels.Height / bounds.Height));
    }

    internal bool ReportsSelectionSize(uint? id)
    {
        if (Find(id) is { } display)
            return (Width, Height) == (display.ScaledBounds.Width, display.ScaledBounds.Height);
        // A removed display also settles its request; the caller adopts the surviving session display.
        if (id.HasValue || !HasMultipleDisplays) return true;
        int right = Displays.Max(d => d.ScaledBounds.X + d.ScaledBounds.Width);
        int bottom = Displays.Max(d => d.ScaledBounds.Y + d.ScaledBounds.Height);
        return Width == right - Displays.Min(d => d.ScaledBounds.X) && Height == bottom - Displays.Min(d => d.ScaledBounds.Y);
    }

    internal DisplayInfo? Find(uint? id) => id.HasValue ? Displays.FirstOrDefault(display => display.Id == id) : null;

    private DisplayInfo? Matching((int Width, int Height) size)
    {
        DisplayInfo? first = null;
        foreach (var display in Displays)
        {
            if ((display.ScaledBounds.Width, display.ScaledBounds.Height) != size) continue;
            if ((display.Flags & 1) != 0) return display;
            first ??= display;
        }
        return first;
    }

    private PresentationRegion Region(DisplayInfo? display)
    {
        if (display is null) return FramebufferRegion;
        var pixels = display.ScaledBounds;
        return new(pixels with { X = pixels.X - Displays.Min(item => item.ScaledBounds.X),
            Y = pixels.Y - Displays.Min(item => item.ScaledBounds.Y) },
            display.GlobalBounds.Width, display.GlobalBounds.Height, display.Id);
    }
}

public sealed class Framebuffer
{
    private readonly byte[] pixels;
    private readonly ulong[] valid;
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
        valid = new ulong[(missing + 63) / 64];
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
            SetCoverage(y * Width + r.X, r.Width, false);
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
            if (missing != 0) SetCoverage(first, r.Width, true);
        }
    }

    /// <summary>CopyRect: move an area already on screen. Overlapping rows are copied in a safe order.</summary>
    internal void Copy(int sourceX, int sourceY, Rectangle r)
    {
        Validate(r);
        Validate(r with { X = sourceX, Y = sourceY });
        int stride = r.Width * 4;
        bool down = r.Y > sourceY;
        bool right = r.Y == sourceY && r.X > sourceX;
        for (int i = 0; i < r.Height; i++)
        {
            int y = down ? r.Height - 1 - i : i;
            int source = (sourceY + y) * Width + sourceX;
            int target = (r.Y + y) * Width + r.X;
            pixels.AsSpan(source * 4, stride).CopyTo(pixels.AsSpan(target * 4, stride));
            if (missing == 0) continue;
            // Move the coverage bits in the same overlap-safe order as the pixels.
            for (int j = 0; j < r.Width; j++)
            {
                int x = right ? r.Width - 1 - j : j;
                int from = source + x;
                bool known = (valid[from / 64] & (1UL << (from % 64))) != 0;
                SetCoverage(target + x, 1, known);
            }
        }
    }

    // One bit per pixel. Count only the bits that changed, even when rectangles overlap.
    private void SetCoverage(int first, int length, bool known)
    {
        while (length > 0)
        {
            int offset = first % 64;
            int count = Math.Min(length, 64 - offset);
            ulong mask = (ulong.MaxValue >> (64 - count)) << offset;
            ref ulong word = ref valid[first / 64];
            ulong next = known ? word | mask : word & ~mask;
            int changed = BitOperations.PopCount(word ^ next);
            missing += known ? -changed : changed;
            word = next;
            first += count;
            length -= count;
        }
    }

    // Same rounding as PixelFormat.Convert: value * 255 / max.
    private static readonly byte[] Five = [.. Enumerable.Range(0, 32).Select(v => (byte)(v * 255 / 31))];
    private static readonly byte[] Six = [.. Enumerable.Range(0, 64).Select(v => (byte)(v * 255 / 63))];

    private static void Expand565(ReadOnlySpan<byte> rgb565, Span<byte> bgra)
    {
        static Vector<uint> OpaqueBgra(Vector<uint> p)
        {
            // These rounded-up ratios preserve floor(v * 255 / max) throughout each channel's range.
            const uint scale5 = 1053, scale6 = 4145; // ceil(255 * 128 / 31), ceil(255 * 1024 / 63)
            var red = ((p >> 11) * scale5) >> 7;
            var green = (((p >> 5) & new Vector<uint>(63)) * scale6) >> 10;
            var blue = ((p & new Vector<uint>(31)) * scale5) >> 7;
            return new Vector<uint>(0xff000000) | (red << 16) | (green << 8) | blue;
        }

        var source = MemoryMarshal.Cast<byte, ushort>(rgb565);
        var target = MemoryMarshal.Cast<byte, uint>(bgra);
        int i = 0;
        if (BitConverter.IsLittleEndian && Vector.IsHardwareAccelerated)
        {
            for (; i <= source.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
            {
                Vector.Widen(new Vector<ushort>(source[i..]), out var lower, out var upper);
                OpaqueBgra(lower).CopyTo(target[i..]);
                OpaqueBgra(upper).CopyTo(target[(i + Vector<uint>.Count)..]);
            }
        }
        for (; i < source.Length; i++)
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
