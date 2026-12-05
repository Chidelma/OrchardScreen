using System.Security.Cryptography;
using OrchardScreen.Cli;

namespace OrchardScreen.Client.Tests;

public class VideoDumpTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    private string Input => Path.Combine(dir.FullName, "in.rtp");
    private string Output => Path.Combine(dir.FullName, "out.h265");

    [Fact]
    public async Task ReplayAndMeasureAgreeOnExactAnnexBBytesAcrossRuns()
    {
        using (var stream = File.Create(Input))
        {
            VideoDump.WritePacket(stream, Convert.FromHexString("80E4000100000000000000012801000780AA"));
            VideoDump.WritePacket(stream, Convert.FromHexString("80E4000200000001000000010201000880BB"));
        }
        var replay = await CliProcess.Run(["depacketize", Input, Output]);
        Assert.Equal(0, replay.Code);
        Assert.Contains("Access units: 2 written", replay.Output);
        byte[] expected = Convert.FromHexString("00000001280180AA00000001020180BB");
        Assert.Equal(expected, File.ReadAllBytes(Output));
        string digest = Convert.ToHexStringLower(SHA256.HashData(expected));
        for (int i = 0; i < 2; i++)
        {
            var result = await CliProcess.Run(["depacketize", "--measure", Input]);
            Assert.Equal(0, result.Code);
            string[] lines = result.Output.ReplaceLineEndings("\n").TrimEnd().Split('\n');
            Assert.Equal(3, lines.Length);
            Assert.Equal("2 access units, 16 bytes; incomplete 0, abandoned 0, orphan fragments 0, malformed 0, skipped pictures 0, late 0", lines[0]);
            Assert.Equal("SHA-256 " + digest, lines[1]);
            Assert.Matches(@"^Median of 7 in-memory replays: \d+\.\d{3} ms, \d+ managed bytes$", lines[2]);
        }
    }

    [Theory]
    [InlineData("00")]
    [InlineData("0004AA")]
    public void TruncatedLengthOrPayloadFailsInEitherMode(string hex)
    {
        File.WriteAllBytes(Input, Convert.FromHexString(hex));
        Assert.Throws<InvalidDataException>(() => VideoDump.Replay([Input, Output]));
        Assert.Throws<InvalidDataException>(() => VideoDump.Replay(["--measure", Input]));
    }

    [Fact]
    public void SameOutputPathFailsBeforeTruncatingInput()
    {
        File.WriteAllText(Input, "original");
        Assert.Throws<ArgumentException>(() => VideoDump.Replay([Input, Path.Combine(dir.FullName, ".", "in.rtp")]));
        Assert.Equal("original", File.ReadAllText(Input));
    }

    public void Dispose() => dir.Delete(true);
}
