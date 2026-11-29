using RfbDesk.App.Remote;
using RfbDesk.Protocol;
using Vortice.Direct3D;

namespace RfbDesk.App.Tests;

public class VideoStripTests
{
    private static readonly (byte Y, byte U, byte V)[] Samples =
        [(16, 128, 128), (235, 128, 128), (81, 90, 240), (145, 54, 34)];

    [Fact]
    public void FeedAcknowledgesEachDecodedPictureBeforePresentation()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder();
        var units = ReadStrips();
        var first = units[0];
        var second = units[1] with { Strip = first.Strip };
        var invalid = second with { Don = 2, Data = [] };
        var acknowledged = new List<VideoAccessUnit>();

        foreach (var unit in new[] { first, second })
        {
            var strip = VideoFeed.DecodePicture(decoder, unit, acknowledged.Add);
            using var picture = strip?.Picture;
            Assert.NotNull(picture);
        }
        Assert.Null(VideoFeed.DecodePicture(decoder, invalid, acknowledged.Add));
        Assert.Equal([first, second], acknowledged);
    }

    [Fact]
    public unsafe void DecodeReturnsEachLossless444StripImmediately()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder();
        foreach (var au in ReadStrips())
        {
            using var picture = decoder.Decode(au);
            Assert.NotNull(picture);
            Assert.Equal((64, 16), (picture.Width, picture.Height));
            var (y, u, v) = Samples[au.Strip];
            byte[] expected = [y, u, v];
            for (int plane = 0; plane < 3; plane++)
            {
                int pitch = picture.LineSize(plane);
                for (int row = 0; row < picture.Height; row++)
                {
                    var pixels = new ReadOnlySpan<byte>((byte*)picture.Plane(plane) + row * pitch, picture.Width);
                    Assert.False(pixels.ContainsAnyExcept(expected[plane]),
                        $"Unexpected sample in strip {au.Strip}, plane {plane}, row {row}.");
                }
            }
        }
        Assert.Equal(0, decoder.Errors);
    }

    [Fact]
    public void WarpRendersClippedStripsInFullRangeBt709()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder();
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var canvas = new VideoCanvas();
        canvas.Resize(gpu, 64, 60, 16);
        var view = Viewport.Create(new(64, 60, 1, 1), 64, 60, ScaleMode.Actual, 0, 0);
        byte[] Draw(Viewport viewport) =>
            RenderTests.ReadPixels(gpu, viewport, target => gpu.DrawYuv(target, canvas, viewport));

        AssertBlack(Draw(view));
        foreach (var au in ReadStrips())
        {
            Assert.False(canvas.Complete);
            using var picture = decoder.Decode(au);
            Assert.NotNull(picture);
            Assert.True(canvas.Apply(gpu, au.Strip, picture));
            Assert.True(canvas.Apply(gpu, 4, picture)); // This strip lies entirely below row 59.
        }
        Assert.True(canvas.Complete);
        var image = Draw(view);
        for (int row = 0; row < 60; row++)
        {
            var (y, u, v) = Samples[row / 16];
            int cb = u - 128, cr = v - 128;
            byte Channel(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
            byte b = Channel(y + 1.8556 * cb), g = Channel(y - 0.187324 * cb - 0.468124 * cr);
            byte r = Channel(y + 1.5748 * cr);
            for (int x = 0; x < 64; x++)
            {
                int offset = (row * 64 + x) * 4;
                Assert.InRange(Math.Abs(image[offset] - b), 0, 1);
                Assert.InRange(Math.Abs(image[offset + 1] - g), 0, 1);
                Assert.InRange(Math.Abs(image[offset + 2] - r), 0, 1);
                Assert.Equal((byte)255, image[offset + 3]);
            }
        }

        // Make the four cropped rows observable as a black border around the same viewport.
        var bordered = Draw(view with { Surface = new(64, 64, 1, 1) });
        Assert.Equal(image, bordered[..image.Length]);
        AssertBlack(bordered.AsSpan(image.Length));
        Assert.Equal(0, decoder.Errors);
    }

    private static void AssertBlack(ReadOnlySpan<byte> image)
    {
        for (int i = 0; i < image.Length; i += 4)
            Assert.True(image[i] == 0 && image[i + 1] == 0 && image[i + 2] == 0 && image[i + 3] == 255,
                $"Expected opaque black at pixel {i / 4}.");
    }

    private static List<VideoAccessUnit> ReadStrips()
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "strips444.h265"));
        var starts = new List<(int Start, int Type)>();
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            int start = i > 0 && data[i - 1] == 0 ? i - 1 : i;
            starts.Add((start, (data[i + 3] >> 1) & 63));
            i += 2;
        }

        // This fixture has one slice per picture. Keep leading parameter sets in the first AU.
        var units = new List<VideoAccessUnit>();
        int offset = 0;
        for (int n = 0; n < starts.Count; n++)
        {
            if (starts[n].Type >= 32) continue;
            int end = n + 1 < starts.Count ? starts[n + 1].Start : data.Length;
            int strip = units.Count;
            units.Add(new(strip, (uint)strip, (ushort)strip, starts[n].Type is >= 16 and <= 23, 0, data[offset..end]));
            offset = end;
        }
        Assert.Equal(Samples.Length, units.Count);
        return units;
    }

    private static void RequireFFmpeg()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires Windows and the FFmpeg DLLs.");
        foreach (string dll in new[] { "avcodec-62.dll", "avutil-60.dll", "swresample-6.dll" })
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, dll)))
                Assert.Skip($"Missing {dll}. Run scripts/fetch-ffmpeg.ps1 before building the tests.");
    }
}
