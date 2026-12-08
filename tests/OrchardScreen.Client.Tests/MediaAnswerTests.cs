using System.IO.Compression;

namespace OrchardScreen.Client.Tests;

public class MediaAnswerTests
{
    internal static byte[] Answer(byte[] protobuf)
    {
        using var stream = new MemoryStream();
        using (var zlib = new ZLibStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(protobuf);
        byte[] audio = BinaryPlist.Dictionary(("avcMediaStreamNegotiatorMediaBlob", new byte[] { 1, 2, 3 }));
        byte[] video = BinaryPlist.Dictionary(("avcMediaStreamOptionRemoteEndpointInfo", new byte[] { 8, 1 }),
            ("avcMediaStreamNegotiatorMediaBlob", stream.ToArray()));
        byte[] payload = [.. new byte[18], .. audio, .. video];
        Wire.Put16(payload, 0, 2);
        Wire.Put16(payload, 2, 2);
        Wire.Put16(payload, 8, audio.Length);
        Wire.Put16(payload, 10, video.Length);
        return payload;
    }

    [Fact]
    public void ReadsTheNegotiatedVideoSsrcAndCanvas()
    {
        // Includes an unrelated payload entry (5.3) and top-level fields 1 and 2.
        var answer = Answer(Convert.FromHexString("080110012A0F08FFFFFFFF0F1A012020801E28F010"));
        Assert.Equal(new MediaAnswer(uint.MaxValue, (3840, 2160)), MediaAnswer.Parse(answer));
    }

    [Fact]
    public void UnknownCanvasStillExposesTheSsrc()
    {
        // The pair is usable only when both dimensions are present.
        var answer = Answer(Convert.FromHexString("2A05081720801E"));
        Assert.Equal(new MediaAnswer(23, null), MediaAnswer.Parse(answer));
        var canvasOnly = Answer(Convert.FromHexString("2A0620802828C016"));
        Assert.Equal(new MediaAnswer(null, (5120, 2880)), MediaAnswer.Parse(canvasOnly));
    }

    [Theory]
    [InlineData("1A020801")] // Audio description only
    [InlineData("2A030880")] // Truncated descriptor
    [InlineData("2A020880")] // Truncated 5.1 varint
    public void MissingOrMalformedVideoMetadataIsOptional(string hex) =>
        Assert.Null(MediaAnswer.Parse(Answer(Convert.FromHexString(hex))));

    [Fact]
    public void IncompleteOrOversizedBlobsDoNotSupplyMetadata()
    {
        byte[] payload = Answer(Convert.FromHexString("2A020801"));
        Assert.Null(MediaAnswer.Parse(payload.AsSpan(0, payload.Length - 1)));
        payload[^1] = 0xff; // Plist offsets no longer point to the table.
        Assert.Null(MediaAnswer.Parse(payload));
        Assert.Null(MediaAnswer.Parse(Answer(new byte[65537])));
    }
}
