using System.Buffers.Binary;
using System.IO.Compression;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class FrameTests
{
    internal static byte[] CombinedLayout() => Convert.FromHexString(
        "00050E2A04B01C540960FFFFFFFF000000050002" +
        "3FF000000000000040000000000000000000005100000000042A06AA0000000008540D54000000012020000100FF00FF00FF100800000000" +
        "3FF0000000000000400000000000000000000059000006AA04B00E2A00000D5409601C54000000002020000100FF00FF00FF100800000000");

    [Fact]
    public void CombinedLiveLayoutIncludesBothQuickDrawRectangles()
    {
        var layout = Metadata.Layout(CombinedLayout(), default);
        Assert.Equal((3626, 1200, 7252, 2400), (layout.LogicalWidth, layout.LogicalHeight, layout.Width, layout.Height));
        Assert.Collection(layout.Displays,
            first => Assert.Equal(new DisplayInfo(81, new(0, 0, 1706, 1066), new(0, 0, 3412, 2132), 1), first),
            second => Assert.Equal(new DisplayInfo(89, new(1706, 0, 1920, 1200), new(3412, 0, 3840, 2400), 0), second));
    }

    internal static byte[] LeftDisplayLayout()
    {
        var payload = CombinedLayout();
        Convert.FromHexString("0000F88004B000000000F10009600000").CopyTo(payload, 20 + 56 + 20);
        return payload;
    }

    [Fact]
    public void NegativeDisplayOriginsAreRelativeToTheMergedFramebuffer()
    {
        var layout = Metadata.Layout(LeftDisplayLayout(), default);
        Assert.Equal(new(-1920, 0, 1920, 1200), layout.Displays[1].GlobalBounds);
        Assert.Equal(new(-3840, 0, 3840, 2400), layout.Displays[1].ScaledBounds);
        Assert.Equal(new(3840, 0, 3412, 2132), layout.PresentedRegion((3412, 2132)).Pixels);
        Assert.Equal(new(0, 0, 3840, 2400), layout.PresentedRegion((3840, 2400)).Pixels);
        Assert.Equal(layout.FramebufferRegion, layout.PresentedRegion((1, 1)));
    }

    [Fact]
    public void MatchingCanvasesPreferPrimaryThenRecordOrder()
    {
        var layout = Metadata.Layout(CombinedLayout(), default);
        var first = layout.Displays[0] with { Flags = 0 };
        var second = first with { Id = 89, Flags = 1 };
        Assert.Equal(89u, (layout with { Displays = [first, second] }).PresentedRegion((3412, 2132)).DisplayId);
        Assert.Equal(81u, (layout with { Displays = [first, second with { Flags = 0 }] }).PresentedRegion((3412, 2132)).DisplayId);
        Assert.Single(Metadata.Layout(CombinedLayout().AsSpan(0, 100), default).Displays);
    }

    [Fact]
    public void LiveScaledLayoutCanHaveFewerBackingPixelsThanLogicalPoints()
    {
        var payload = Convert.FromHexString(
            "000507800438064E038CFFFFFFFF0000000500013FF00000000000003FEAE759203CAE76" +
            "00000042000000000438078000000000038C064E000000012020000100FF00FF00FF100800000000");
        var layout = Metadata.Layout(payload, default);
        Assert.Equal((1920, 1080, 1614, 908), (layout.LogicalWidth, layout.LogicalHeight, layout.Width, layout.Height));
        Assert.Equal(new DisplayInfo(0x42, new(0, 0, 1920, 1080), new(0, 0, 1614, 908), 1), Assert.Single(layout.Displays));
    }

    [Fact]
    public void MetadataFieldsFollowAppendixC5AndSection8()
    {
        // C.5 specifies fields, not a complete byte dump. Build two records,
        // including the sentinel and the unused eight-byte suffix of §8.4.
        byte[] layout = Convert.FromHexString(
            "0005FFFFFFFF020000000001" +
            "3FF00000000000003FF00000000000000000001100000000043807800000000008700F00000000012018000100FF00FF00FF100800000000" +
            "3FF00000000000003FF0000000000000000000120000078004380F0000000F0008701E00000000002018000100FF00FF00FF100800000000" +
            "0000000000000000");
        var display = Metadata.Layout(layout, default);
        Assert.Equal((1920, 1080, 3840, 2160), (display.LogicalWidth, display.LogicalHeight, display.Width, display.Height));
        Assert.Equal(uint.MaxValue, display.CurrentDisplay);
        Assert.Equal(0x02000000u, display.Flags);
        Assert.Equal(2, display.Displays.Count);
        Assert.Equal(0x12u, display.Displays[1].Id);
        var compact = Metadata.Layout(Convert.FromHexString("0005078004380F000870"), default);
        Assert.Equal((1920,1080,3840,2160), (compact.LogicalWidth, compact.LogicalHeight, compact.Width, compact.Height));

        byte[] keyboard = [.. Convert.FromHexString("001F0001000000000017"), .. "com.apple.keylayout.ABC"u8];
        Assert.Equal(keyboard.Length - 2, Wire.U16(keyboard));
        Assert.Equal("com.apple.keylayout.ABC", Metadata.InputSource(keyboard[2..]));
    }

    [Fact]
    public void ContinuousZlibRectanglesKeepTheirDictionary()
    {
        var random = new Random(42);
        var pixels = new byte[8192];
        random.NextBytes(pixels);
        using var data = new MemoryStream();
        using var deflater = new ZLibStream(data, CompressionLevel.Optimal, true);
        using var reader = new SessionInflater();
        deflater.Write(pixels);
        deflater.Flush();
        Assert.Equal(pixels, reader.Decode(data.ToArray(), pixels.Length));
        int boundary = (int)data.Length;
        deflater.Write(pixels);
        deflater.Flush();
        var second = data.ToArray()[boundary..];
        Assert.True(second.Length < 200);
        Assert.Equal(pixels, reader.Decode(second, pixels.Length));
    }

    [Fact]
    public void OverlapDoesNotCountTwiceAndBigEndianPixelsConvertToBgra()
    {
        var format = new PixelFormat(32, true, true, 255,255,255,16,8,0);
        var frame = new Framebuffer(2, 2);
        var strip = new Rectangle(0, 0, 2, 1);
        byte[] pixels = [0, 0x11, 0x22, 0x33, 0, 0xaa, 0xbb, 0xcc];
        frame.Paint(strip, pixels, format);
        frame.Paint(strip, pixels, format);
        Assert.False(frame.IsComplete);
        frame.Paint(strip with { Y = 1 }, pixels, format);
        Assert.True(frame.IsComplete);
        Assert.Equal(new byte[] { 0x33, 0x22, 0x11, 255, 0xcc, 0xbb, 0xaa, 255 }, frame.Bgra.Span[..8].ToArray());
    }

    private static readonly PixelFormat Bgrx = new(32, true, false, 255, 255, 255, 16, 8, 0);

    [Theory]
    [InlineData(3)]
    [InlineData(37)]
    public void NativePixelsCopyAsOpaqueBgra(int width)
    {
        var frame = new Framebuffer(width, 2);
        var source = new byte[width * 2 * 4];
        new Random(7).NextBytes(source);
        frame.Paint(new(0, 0, width, 2), source, Bgrx);
        Assert.True(frame.IsComplete);
        var expected = source.ToArray();
        for (int i = 3; i < expected.Length; i += 4) expected[i] = 255;
        Assert.Equal(expected, frame.Bgra.ToArray());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    public void CopyRectMovesOverlappingAreasLikeAScroll(int dx, int dy)
    {
        const int size = 4;
        var frame = new Framebuffer(size, size);
        var source = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++) source[i * 4] = (byte)i;
        frame.Paint(new(0, 0, size, size), source, Bgrx);
        // Move the 3x3 block at (1,1) or (0,0) by one pixel, overlapping itself.
        int sx = dx < 0 || dy < 0 ? 1 : 0, sy = sx;
        var target = new Rectangle(sx + dx, sy + dy, 3, 3);
        frame.Copy(sx, sy, target);
        Assert.True(frame.IsComplete);
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 3; x++)
                Assert.Equal((byte)((sy + y) * size + sx + x), frame.Bgra.Span[((target.Y + y) * size + target.X + x) * 4]);
    }

    [Fact]
    public void CopyRectFromMissingPixelsLeavesTheTargetMissing()
    {
        var frame = new Framebuffer(2, 1);
        frame.Paint(new(0, 0, 1, 1), new byte[4], Bgrx);
        frame.Copy(1, 0, new(0, 0, 1, 1));
        frame.Paint(new(1, 0, 1, 1), new byte[4], Bgrx);
        Assert.False(frame.IsComplete);
        frame.Copy(1, 0, new(0, 0, 1, 1));
        Assert.True(frame.IsComplete);
    }

    [Fact]
    public void PartialPaintsAndInvalidationsKeepCoverageAcrossWordAndRowBoundaries()
    {
        // Each row starts two bits further into a coverage word.
        var frame = new Framebuffer(130, 3);
        void Paint(Rectangle r) => frame.Paint(r, new byte[r.Width * r.Height * 4], Bgrx);
        Paint(new(2, 0, 127, 3));
        Paint(new(0, 0, 3, 3));
        Assert.False(frame.IsComplete);
        frame.Invalidate(new(63, 0, 2, 3));
        Paint(new(128, 0, 2, 3));
        Paint(new(63, 0, 2, 2));
        Assert.False(frame.IsComplete);
        Paint(new(63, 2, 2, 1));
        Assert.True(frame.IsComplete);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    public void CopyRectKeepsTheKnownPartOfAnOverlappingScroll(int dx, int dy)
    {
        // Before the scroll the middle pixel is missing. It must move with the pixels:
        // repainting its new position completes the frame.
        int width = dx == 0 ? 1 : 3, height = dy == 0 ? 1 : 3;
        var frame = new Framebuffer(width, height);
        frame.Paint(new(0, 0, width, height), new byte[width * height * 4], Bgrx);
        int x = width / 2, y = height / 2;
        frame.Invalidate(new(x, y, 1, 1));
        frame.Copy(Math.Max(0, -dx), Math.Max(0, -dy),
            new(Math.Max(0, dx), Math.Max(0, dy), width - Math.Abs(dx), height - Math.Abs(dy)));
        Assert.False(frame.IsComplete);
        frame.Paint(new(x + dx, y + dy, 1, 1), new byte[4], Bgrx);
        Assert.True(frame.IsComplete);
    }

    [Fact]
    public void Rgb565PixelsExpandToFullRangeBgra()
    {
        var format = PixelFormat.Parse(Messages.SetPixelFormat565.AsSpan(4));
        format.Validate();
        var frame = new Framebuffer(3, 1);
        // White, pure red, and green at half of its 6-bit range (32/63).
        byte[] pixels = [0xff, 0xff, 0x00, 0xf8, 0x00, 0x04];
        frame.Paint(new(0, 0, 3, 1), pixels, format);
        Assert.True(frame.IsComplete);
        Assert.Equal(new byte[] { 255, 255, 255, 255, 0, 0, 255, 255, 0, 32 * 255 / 63, 0, 255 }, frame.Bgra.ToArray());
    }

    [Fact]
    public void Rgb565FastPathMatchesTheGeneralConversionForEveryValue()
    {
        var format = PixelFormat.Parse(Messages.SetPixelFormat565.AsSpan(4));
        Assert.True(format.IsRgb565);
        const int width = 257, height = 256; // Every 16-bit value, with a scalar tail on each row.
        var frame = new Framebuffer(width, height);
        var pixels = new byte[width * height * 2];
        var expected = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            var pixel = pixels.AsSpan(2 * i, 2);
            BinaryPrimitives.WriteUInt16LittleEndian(pixel, (ushort)i);
            format.Convert(pixel, expected.AsSpan(4 * i, 4));
        }
        frame.Paint(new(0, 0, width, height), pixels, format);
        Assert.Equal(expected, frame.Bgra.ToArray());
    }

    [Fact(Timeout = 5000)]
    public async Task LargeZlibRectangleDecodesAcrossMultipleChunksAndRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        const int w = 320, h = 240; // 320*240*4 = 307,200 bytes (> 64 KB chunk scratch and > 1 record)
        var raw = new byte[w * h * 4];
        new Random(123).NextBytes(raw);
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(raw);
                z.Flush();
            }
            compressed = ms.ToArray();
        }
        Assert.True(compressed.Length > RecordLayer.MaxBody);

        // Build FramebufferUpdate with 1 zlib rectangle (encoding 6).
        byte[] update = new byte[4 + 12 + 4 + compressed.Length];
        Wire.Put16(update, 2, 1);
        Wire.Put16(update, 8, w);
        Wire.Put16(update, 10, h);
        Wire.Put32(update, 12, 6);
        Wire.Put32(update, 16, (uint)compressed.Length);
        compressed.CopyTo(update, 20);

        byte[] wrap = new byte[16], rekey = new byte[36];
        using var server = new RecordLayer(wrap);
        server.Install(rekey);
        byte[] init = new byte[24];
        Wire.Put16(init, 0, w);
        Wire.Put16(init, 2, h);
        Messages.SetPixelFormat.AsSpan(4, 16).CopyTo(init.AsSpan(4));
        byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");

        var inbound = new MemoryStream();
        inbound.Write(init);
        inbound.Write(rekeyHeader);
        inbound.Write(rekey);
        for (int offset = 0; offset < update.Length; offset += RecordLayer.MaxBody)
            inbound.Write(server.Encrypt(update.AsSpan(offset, Math.Min(RecordLayer.MaxBody, update.Length - offset))));

        using var stream = new SinkMemoryStream(inbound.ToArray());
        await using var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(stream, null), new RecordLayer(wrap), ct);
        await session.ReadMessageAsync(ct);

        Assert.True(session.Framebuffer.IsComplete);
        var expected = raw.ToArray();
        for (int i = 3; i < expected.Length; i += 4) expected[i] = 255;
        Assert.Equal(expected, session.Framebuffer.Bgra.ToArray());
    }

    private sealed class SinkMemoryStream(byte[] inbound) : MemoryStream(inbound)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
