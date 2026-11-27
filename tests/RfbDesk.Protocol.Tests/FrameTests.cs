using System.IO.Compression;
using RfbDesk.Protocol;

namespace RfbDesk.Protocol.Tests;

public class FrameTests
{
    [Fact]
    public void MetadataFieldsFollowAppendixC5AndSection8()
    {
        // C.5 specifies fields, not a complete byte dump. Build two records,
        // including the sentinel and the unused eight-byte suffix of §8.4.
        byte[] layout = Convert.FromHexString(
            "0005FFFFFFFF020000000001" +
            "3FF00000000000003FF0000000000000000000110000000007800438000000000F000870000000012018000100FF00FF00FF100800000000" +
            "3FF00000000000003FF00000000000000000001207800000078004380F0000000F000870000000002018000100FF00FF00FF100800000000" +
            "0000000000000000");
        var display = Metadata.Layout(layout, default);
        Assert.Equal((1920, 1080, 3840, 2160), (display.LogicalWidth, display.LogicalHeight, display.Width, display.Height));
        Assert.Equal(uint.MaxValue, display.CurrentDisplay);
        Assert.Equal(0x02000000u, display.Flags);
        Assert.Equal(2, display.Displays.Count);
        Assert.Equal(0x12u, display.Displays[1].Id);
        var compact = Metadata.Layout(Convert.FromHexString("0005078004380F000870"), default);
        Assert.Equal((1920,1080,3840,2160), (compact.LogicalWidth, compact.LogicalHeight, compact.Width, compact.Height));

        var vendor = Convert.FromHexString("0014000100041008FD001008FD011008FD021008FD03");
        Assert.Equal(vendor.Length - 2, Wire.U16(vendor));
        Assert.Equal(new uint[] { 0x1008fd00, 0x1008fd01, 0x1008fd02, 0x1008fd03 }, Metadata.Keysyms(vendor[2..]));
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
        var frame = new Framebuffer(256, 256);
        var pixels = new byte[65536 * 2];
        for (int v = 0; v < 65536; v++) (pixels[2 * v], pixels[2 * v + 1]) = ((byte)v, (byte)(v >> 8));
        frame.Paint(new(0, 0, 256, 256), pixels, format);
        var expected = new byte[4];
        for (int v = 0; v < 65536; v++)
        {
            format.Convert(pixels.AsSpan(2 * v, 2), expected);
            Assert.Equal(expected, frame.Bgra.Span.Slice(4 * v, 4).ToArray());
        }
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
