namespace OrchardScreen.Client.Tests;

public class RtpPacketOrderTests
{
    [Fact]
    public void OtherSourcesAndContiguousPacketsPassWhileOneSourceWaitsAcrossAWrap()
    {
        var order = new RtpPacketOrder();
        var packets = new List<OrderedRtpPacket>();
        order.Add(1, 65534, new byte[] { 1 }, 100, packets);
        Assert.Single(packets);
        order.Add(1, 65536, new byte[] { 3 }, 101, packets);
        Assert.Single(packets);
        order.Add(2, 40, new byte[] { 9 }, 102, packets);
        Assert.Equal([1, 9], packets.Select(p => (int)p.Data.Span[0]));
        order.Add(1, 65535, new byte[] { 2 }, 103, packets);
        Assert.Equal([1, 9, 2, 3], packets.Select(p => (int)p.Data.Span[0]));
        Assert.Equal([100L, 102L, 103L, 101L], packets.Select(p => p.Arrived));
        Assert.All(packets, p => Assert.False(p.GapBefore));
    }

    [Fact]
    public void ExpiryReleasesTheFirstContiguousRunAndRejectsLateOrRepeatedPackets()
    {
        var order = new RtpPacketOrder();
        var packets = new List<OrderedRtpPacket>();
        order.Add(5, 10, new byte[] { 10 }, 10, packets);
        order.Add(5, 13, new byte[] { 13 }, 20, packets);
        order.Add(5, 12, new byte[] { 12 }, 30, packets);
        order.Add(5, 12, new byte[] { 12 }, 40, packets);
        order.Add(5, 16, new byte[] { 16 }, 50, packets);
        order.AdvanceTime(19 + RtpPacketOrder.WaitTicks, packets);
        Assert.Single(packets);
        order.AdvanceTime(20 + RtpPacketOrder.WaitTicks, packets);
        Assert.Equal([(10, false), (12, true), (13, false)], packets.Select(p => ((int)p.Data.Span[0], p.GapBefore)));
        Assert.Equal(0, order.LatePackets);
        order.Add(5, 11, new byte[] { 11 }, 21 + RtpPacketOrder.WaitTicks, packets);
        order.Add(5, 14, new byte[] { 14 }, 22 + RtpPacketOrder.WaitTicks, packets);
        order.Add(5, 15, new byte[] { 15 }, 23 + RtpPacketOrder.WaitTicks, packets);
        Assert.Equal([10, 12, 13, 14, 15, 16], packets.Select(p => (int)p.Data.Span[0]));
        Assert.Single(packets, p => p.GapBefore);
        Assert.Equal(1, order.LatePackets);
        order.Clear();
        Assert.Equal(1, order.LatePackets);
    }

    [Fact]
    public void AdvancesWhenSrtpCanNoLongerAcceptTheMissingIndex()
    {
        var order = new RtpPacketOrder();
        var packets = new List<OrderedRtpPacket>();
        order.Add(1, 100, new byte[] { 0 }, 0, packets);
        for (ulong index = 102; index <= 164; index++) order.Add(1, index, new byte[] { (byte)index }, (long)index, packets);
        Assert.Single(packets);
        order.Add(1, 165, new byte[] { 165 }, 165, packets);
        Assert.Equal(65, packets.Count);
        Assert.Equal(102, Assert.Single(packets, p => p.GapBefore).Data.Span[0]);
    }

    [Fact]
    public void ResetDropsBufferedPacketsAndAcceptsAFreshSequence()
    {
        var order = new RtpPacketOrder();
        var packets = new List<OrderedRtpPacket>();
        order.Add(1, 20, new byte[] { 20 }, 10, packets);
        order.Add(1, 22, new byte[] { 22 }, 20, packets);
        order.Clear();
        order.Add(1, 1, new byte[] { 1 }, 40, packets);
        order.AdvanceTime(RtpPacketOrder.WaitTicks + 50, packets);
        Assert.Equal([20, 1], packets.Select(p => (int)p.Data.Span[0]));
        Assert.All(packets, p => Assert.False(p.GapBefore));
    }
}
