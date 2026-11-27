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
}
