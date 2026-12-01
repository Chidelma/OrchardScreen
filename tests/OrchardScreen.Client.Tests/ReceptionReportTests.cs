using System.Diagnostics;
using System.Security.Cryptography;

namespace OrchardScreen.Client.Tests;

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
        var reports = new ReceptionReports(0x01020304, "orchardscreen", 90000);
        long t = Stopwatch.GetTimestamp();
        // Source 10: sequence numbers 5..9 with 7 missing; ROC 1.
        foreach (ushort seq in new ushort[] { 5, 6, 8, 9 }) reports.Packet(10, (1UL << 16) | seq, 1000, t, 1200);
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
        // SDES: CNAME "orchardscreen", END, padded to a word.
        Assert.Equal((byte)0x81, packet[32]);
        Assert.Equal((byte)202, packet[33]);
        Assert.Equal(packet.Length - 32, 4 * (Wire.U16(packet, 34) + 1));
        Assert.Equal("orchardscreen"u8.ToArray(), packet[42..55]);
        Assert.Equal(0, packet[55]);
        Assert.Equal(0, packet.Length % 4);
        // The next interval reports no new loss.
        Assert.Equal(0, reports.Build(t)[12]);
    }

    [Fact]
    public void TransportTotalsTrackIndependentSequenceRangesAndLatePacketsAcrossRollover()
    {
        var reports = new ReceptionReports(7, "orchardscreen", VideoRateFeedback.ClockRate);
        long t = Stopwatch.Frequency;
        reports.Packet(10, 65534, 24000, t, 100);
        reports.Packet(11, 10, 42, t, 200);
        Assert.Null(reports.Totals().MaxJitterMs);
        reports.Packet(10, 65536, 24000, t * 2, 300);
        var gap = reports.Totals();
        Assert.Equal(3, gap.Received);
        Assert.Equal(4, gap.Expected);
        Assert.Equal(62.5, gap.MaxJitterMs);
        Assert.Equal(600, reports.ReceivedBytes);
        Assert.Equal(0, reports.ReorderedPackets);

        var firstReport = reports.Build(t * 2);
        Assert.Equal(256 / 3, firstReport[12]); // Reading totals preserves the RR interval.
        Assert.Equal(1, firstReport[15]);
        reports.Packet(10, 65535, 24000, t * 2 + 1, 80);
        Assert.Equal(4, reports.Totals().Received);
        Assert.Equal(4, reports.Totals().Expected);
        Assert.Equal(1, reports.ReorderedPackets);
        Assert.Equal(t * 2 + 1, reports.LastPacketTimestamp);
        Assert.Equal(680, reports.ReceivedBytes);
    }
}
