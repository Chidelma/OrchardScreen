using System.Diagnostics;
using System.Security.Cryptography;

namespace RfbDesk.Protocol.Tests;

public class ReceptionReportTests
{
    [Fact]
    public void SrtcpSenderOutputAuthenticatesAndDecryptsWithTheSameBlob()
    {
        var blob = RandomNumberGenerator.GetBytes(SrtpReceiver.BlobLength);
        using var sender = new SrtcpSender(blob);
        using var receiver = new SrtpReceiver(blob);
        byte[] report = [0x80, 201, 0, 1, 0xaa, 0xbb, 0xcc, 0xdd];
        var first = sender.Protect(report);
        var second = sender.Protect(report);
        Assert.Equal(0x8000_0000u, Wire.U32(first, report.Length));
        Assert.Equal(0x8000_0001u, Wire.U32(second, report.Length));
        Assert.Equal(report, receiver.UnprotectRtcp(first));
        Assert.Equal(report, receiver.UnprotectRtcp(second));
    }

    [Fact]
    public void ReportCarriesLossHighestSequenceAndSenderReportDelay()
    {
        var reports = new ReceptionReports(0x01020304, "rfbdesk", 90000);
        long t = Stopwatch.GetTimestamp();
        // Source 10: sequence numbers 5..9 with 7 missing; ROC 1.
        foreach (ushort seq in new ushort[] { 5, 6, 8, 9 }) reports.Packet(10, (1UL << 16) | seq, 1000, t);
        byte[] sr = new byte[28];
        sr[0] = 0x80;
        sr[1] = 200;
        Wire.Put16(sr, 2, 6);
        Wire.Put32(sr, 4, 10);
        Wire.Put32(sr, 8, 0x1111_2222);
        Wire.Put32(sr, 12, 0x3333_4444);
        reports.Compound(sr, t);
        var packet = reports.Build(t + Stopwatch.Frequency / 2);

        Assert.Equal((byte)0x81, packet[0]);
        Assert.Equal((byte)201, packet[1]);
        Assert.Equal(7, Wire.U16(packet, 2));
        Assert.Equal(0x01020304u, Wire.U32(packet, 4));
        Assert.Equal(10u, Wire.U32(packet, 8));
        Assert.Equal(256 / 5, packet[12]); // one of five expected packets lost
        Assert.Equal(1, packet[15]);
        Assert.Equal(0x0001_0009u, Wire.U32(packet, 16));
        Assert.Equal(0x2222_3333u, Wire.U32(packet, 24));
        Assert.InRange(Wire.U32(packet, 28), 32767u, 32769u); // half a second in 1/65536 s
        // SDES: CNAME "rfbdesk", END, padded to a word.
        Assert.Equal((byte)0x81, packet[32]);
        Assert.Equal((byte)202, packet[33]);
        Assert.Equal(packet.Length - 32, 4 * (Wire.U16(packet, 34) + 1));
        Assert.Equal("rfbdesk"u8.ToArray(), packet[42..49]);
        Assert.Equal(0, packet[49]);
        Assert.Equal(0, packet.Length % 4);
        // The next interval reports no new loss.
        Assert.Equal(0, reports.Build(t)[12]);
    }
}
