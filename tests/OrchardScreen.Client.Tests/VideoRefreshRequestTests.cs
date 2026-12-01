namespace OrchardScreen.Client.Tests;

public class VideoRefreshRequestTests
{
    [Fact]
    public void LegacyFirCarriesTheViewersSsrcOnTheVideoFeedbackStream()
    {
        const uint viewerSsrc = 0x1234_abcd;
        byte[] expected = [0x80, 192, 0, 1, 0x12, 0x34, 0xab, 0xcd];
        var blob = new byte[SrtpReceiver.BlobLength];
        using var sender = new SrtcpSender(blob);
        using var receiver = new SrtpReceiver(blob);
        byte[] rr = [0x80, 201, 0, 1, 0x12, 0x34, 0xab, 0xcd];
        sender.Protect(rr);

        byte[] packet = sender.Protect(VideoRefreshRequest.Build(viewerSsrc));

        Assert.Equal(0x8000_0001u, Wire.U32(packet, 8));
        Assert.Equal(expected, receiver.UnprotectRtcp(packet));
    }
}
