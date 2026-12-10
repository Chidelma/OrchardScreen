using OrchardScreen.Client;
using OrchardScreen.Media.Video;

namespace OrchardScreen.Linux.Tests;

public class YuvToBgraTests
{
    // Full-range BT.709, as the Windows shader computes it, rounded to the nearest value.
    [Theory]
    [InlineData(16, 128, 128, 16, 16, 16)]
    [InlineData(235, 128, 128, 235, 235, 235)]
    [InlineData(255, 128, 128, 255, 255, 255)]
    [InlineData(0, 128, 128, 0, 0, 0)]
    [InlineData(81, 90, 240, 10, 36, 255)]
    [InlineData(145, 54, 34, 8, 203, 0)]
    public void ConvertsOnePixel(byte y, byte u, byte v, byte blue, byte green, byte red)
    {
        var bgra = new byte[4];
        YuvToBgra.Row([y], [u], [v], bgra);
        Assert.Equal([blue, green, red, 255], bgra);
    }

    [Fact]
    public void DecodesTheMacsYuv444StripsToTheExpectedColors()
    {
        RequireFFmpeg();
        byte[][] expected = [[16, 16, 16, 255], [235, 235, 235, 255], [10, 36, 255, 255], [8, 203, 0, 255]];
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        var units = ReadStrips();

        for (int i = 0; i < units.Count; i++)
        {
            using var picture = Assert.IsType<DecodedPicture>(decoder.Decode(units[i]));
            Assert.Equal((64, 16), (picture.Width, picture.Height));
            var bgra = new byte[picture.Width * 4 * (picture.Height + 2)];
            // Rows 1..16 of an 18-row target: the strip lands at its offset and leaves the rows around it alone.
            YuvToBgra.Convert(picture, bgra, picture.Width * 4, top: 1, rows: picture.Height);

            Assert.All(bgra.AsSpan(0, picture.Width * 4).ToArray(), b => Assert.Equal(0, b));
            for (int pixel = picture.Width; pixel < picture.Width * (picture.Height + 1); pixel++)
                Assert.Equal(expected[i], bgra.AsSpan(pixel * 4, 4).ToArray());
            Assert.All(bgra.AsSpan(picture.Width * 4 * (picture.Height + 1)).ToArray(), b => Assert.Equal(0, b));
        }
    }

    private static List<VideoAccessUnit> ReadStrips()
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "strips444.h265"));
        var units = new List<VideoAccessUnit>();
        var accessUnit = new List<byte>();
        foreach (var nal in Nals(data))
        {
            accessUnit.AddRange(new byte[] { 0, 0, 0, 1 });
            accessUnit.AddRange(nal);
            int type = (nal[0] >> 1) & 63;
            // Parameter sets (types 32 and up) travel with the next slice, as the Mac sends them.
            if (type >= 32) continue;
            units.Add(new(0, (uint)units.Count, (ushort)units.Count, type is >= 16 and <= 23, 0, [.. accessUnit]));
            accessUnit.Clear();
        }
        return units;
    }

    private static List<byte[]> Nals(byte[] data)
    {
        var nals = new List<byte[]>();
        int offset = -1;
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            int start = i > 0 && data[i - 1] == 0 ? i - 1 : i;
            if (offset >= 0) nals.Add(data[offset..start]);
            offset = i + 3;
            i += 2;
        }
        nals.Add(data[offset..]);
        return nals;
    }

    private static void RequireFFmpeg()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Requires Linux and the FFmpeg from scripts/build-ffmpeg-linux.sh.");
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "libavcodec.so.62"))) return;
        const string missing = "Run scripts/build-ffmpeg-linux.sh into third_party/ffmpeg-linux/<rid> to test decoding.";
        // CI sets this, so a missing library fails there instead of skipping the decoder test silently.
        if (Environment.GetEnvironmentVariable("ORCHARDSCREEN_REQUIRE_FFMPEG") == "1") Assert.Fail(missing);
        Assert.Skip(missing);
    }
}
