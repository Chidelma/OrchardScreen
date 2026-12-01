namespace OrchardScreen.Client.Tests;

public class HevcDepacketizerTests
{
    private static byte[] Rtp(ushort seq, uint ssrc, byte[] payload, int padding = 0)
    {
        var packet = new byte[12 + payload.Length + padding];
        packet[0] = (byte)(0x80 | (padding > 0 ? 0x20 : 0));
        packet[1] = 100;
        packet[2] = (byte)(seq >> 8);
        packet[3] = (byte)seq;
        packet[8] = (byte)(ssrc >> 24);
        packet[11] = (byte)ssrc;
        payload.CopyTo(packet, 12);
        if (padding > 0) packet[^1] = (byte)padding;
        return packet;
    }

    private static List<NalUnit> Push(HevcDepacketizer d, params byte[][] packets)
    {
        var output = new List<NalUnit>();
        foreach (var packet in packets) d.Push(packet, output);
        return output;
    }

    [Fact]
    public void SingleNalDropsItsDonl()
    {
        var units = Push(new(), Rtp(1, 1, [0x02, 0x01, 0x00, 0x07, 0xaa, 0xbb], padding: 3));
        var unit = Assert.Single(units);
        Assert.Equal(7, unit.Don);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x02, 0x01, 0xaa, 0xbb }, unit.AnnexB);
        Assert.Equal(1, unit.Type);
    }

    [Fact]
    public void AggregationUnitsShareTheirDonl()
    {
        // AP header, DONL 0x10, then a VPS (type 32) and an SPS (type 33); the marker bit is set.
        var packet = Rtp(1, 1, [0x60, 0x01, 0x00, 0x10, 0x00, 0x03, 0x40, 0x01, 0x0c, 0x00, 0x02, 0x42, 0x01]);
        packet[1] |= 0x80;
        var units = Push(new(), packet);
        Assert.Equal([(32, 0x10, false), (33, 0x10, true)], units.Select(u => (u.Type, (int)u.Don, u.Last)));
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x40, 0x01, 0x0c }, units[0].AnnexB);
    }

    [Fact]
    public void FragmentsRebuildTheNalHeader()
    {
        // FU of an IDR_N_LP (type 20): start, middle, end, each with DONL 5.
        var units = Push(new(),
            Rtp(1, 1, [0x62, 0x01, 0x80 | 20, 0x00, 0x05, 1, 2]),
            Rtp(2, 1, [0x62, 0x01, 20, 0x00, 0x05, 3]),
            Rtp(3, 1, [0x62, 0x01, 0x40 | 20, 0x00, 0x05, 4]));
        var unit = Assert.Single(units);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 20 << 1, 0x01, 1, 2, 3, 4 }, unit.AnnexB);
        Assert.Equal(5, unit.Don);
    }

    [Fact]
    public void LateMiddleFragmentCompletesThePictureWithoutLoss()
    {
        var depacketizer = new HevcDepacketizer();
        byte[] start = Rtp(100, 1, [0x62, 1, 0x80 | 20, 0, 5, 1]);
        byte[] middle = Rtp(101, 1, [0x62, 1, 20, 0, 5, 2]);
        byte[] end = Rtp(102, 1, [0x62, 1, 0x40 | 20, 0, 5, 3]);
        end[1] |= 0x80;
        var expected = Assert.Single(Push(new(), start, middle, end));
        var order = new RtpPacketOrder();
        var packets = new List<OrderedRtpPacket>();
        var units = new List<NalUnit>();
        // Each socket read overwrites the previous datagram.
        var buffer = new byte[start.Length];
        void Receive(byte[] data, ulong index, long arrived)
        {
            data.CopyTo(buffer, 0);
            order.Add(1, index, buffer, arrived, packets);
            foreach (var packet in packets)
            {
                Assert.False(packet.GapBefore);
                depacketizer.Push(packet.Data.Span, units, packet.Arrived);
            }
            packets.Clear();
        }
        Receive(start, 100, 1);
        Receive(end, 102, 2);
        Receive(middle, 101, 3);
        var picture = Assert.Single(units);
        Assert.Equal(expected.AnnexB, picture.AnnexB);
        Assert.True(picture.Last);
        Assert.Equal(3, picture.ArrivedTimestamp);
        Assert.Equal(0, depacketizer.Abandoned + depacketizer.Orphans);
    }

    [Fact]
    public void SequenceGapDropsTheFragmentedUnit()
    {
        var d = new HevcDepacketizer();
        var units = Push(d,
            Rtp(1, 1, [0x62, 0x01, 0x80 | 1, 0x00, 0x05, 1]),
            Rtp(3, 1, [0x62, 0x01, 0x40 | 1, 0x00, 0x05, 3]),
            Rtp(4, 1, [0x02, 0x01, 0x00, 0x06, 9]));
        Assert.Equal([6], units.Select(u => (int)u.Don));
        Assert.Equal(1, d.Abandoned);
    }

    [Fact]
    public void UnparseableMiddleFragmentAbandonsTheUnit()
    {
        var d = new HevcDepacketizer();
        var units = Push(d,
            Rtp(1, 1, [0x62, 0x01, 0x80 | 1, 0x00, 0x05, 1]),
            Rtp(2, 1, [0x62, 0x01, 1, 0x00]),
            Rtp(3, 1, [0x62, 0x01, 0x40 | 1, 0x00, 0x05, 3]));
        Assert.Empty(units);
        Assert.Equal(1, d.Abandoned);
        Assert.Equal(1, d.Orphans);
    }

    [Fact]
    public void FragmentsOfDifferentSsrcsInterleave()
    {
        var units = Push(new(),
            Rtp(1, 1, [0x62, 0x01, 0x80 | 1, 0x00, 0x05, 1]),
            Rtp(9, 2, [0x62, 0x01, 0x80 | 1, 0x00, 0x06, 7]),
            Rtp(2, 1, [0x62, 0x01, 0x40 | 1, 0x00, 0x05, 2]),
            Rtp(3, 1, [0x62, 0x01, 0x80 | 1, 0x00, 0x07, 3]),
            Rtp(4, 1, [0x62, 0x01, 0x40 | 1, 0x00, 0x07, 4]),
            Rtp(10, 2, [0x62, 0x01, 0x40 | 1, 0x00, 0x06, 8]));
        Assert.Equal([(5, 1u), (7, 1u), (6, 2u)], units.Select(u => ((int)u.Don, u.Ssrc)));
        Assert.Equal(["0000000102010102", "0000000102010304", "0000000102010708"],
            units.Select(u => Convert.ToHexString(u.AnnexB)));
    }

    private static NalUnit Unit(int don, bool last = true, int type = 1) => new(0, 0, (ushort)don, [0, 0, 0, 1, (byte)(type << 1), 1], last);
    private static NalUnit Idr(int don) => Unit(don, type: 20);

    private static List<int> Order(DonOrder order, params NalUnit[] units)
    {
        var output = new List<NalUnit>();
        foreach (var unit in units) order.Add(unit, output);
        return output.Select(u => (int)u.Don).ToList();
    }

    [Fact]
    public void DonOrderWaitsForEarlierPicturesAcrossTheWrap()
    {
        Assert.Equal([65534, 65535, 0, 1], Order(new(), Idr(65534), Unit(0), Unit(65535), Unit(1)));
    }

    [Fact]
    public void DonOrderStartsAtTheFirstIrapEvenWhenLaterPicturesArriveFirst()
    {
        var order = new DonOrder(window: 1);
        var output = Order(order, Unit(11), Unit(12), Unit(9), Unit(10, last: false, type: 32), Idr(10));
        Assert.Equal([10, 10, 11, 12], output);
        Assert.Equal(1, order.Late);
    }

    [Fact]
    public void DonOrderHoldsTheNextPictureUntilTheCurrentOneEnds()
    {
        // Picture 5 is parameter sets then a slice; picture 6 arrives between them.
        var output = Order(new(), Unit(5, last: false, type: 32), Unit(6), Idr(5));
        Assert.Equal([5, 5, 6], output);
    }

    [Fact]
    public void DonOrderSkipsAnIncompletePictureOnceTheWindowFills()
    {
        var order = new DonOrder(window: 2);
        var output = Order(order, Idr(10), Unit(11, last: false), Unit(12), Unit(13), Unit(14), Unit(11));
        Assert.Equal([10, 11, 12, 13, 14], output);
        Assert.Equal(1, order.Skipped);
        Assert.Equal(1, order.Late);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DonOrderReleasesWaitingPicturesAfterTwentyMilliseconds(bool missingPictureArrivesLate)
    {
        var order = new DonOrder();
        var output = new List<NalUnit>();
        long start = 12345;
        order.Add(Idr(10), output);
        // The longest wait belongs to DON 14, even though 13 will be released first.
        order.Add(Unit(14) with { ArrivedTimestamp = start }, output);
        order.Add(Unit(13) with { ArrivedTimestamp = start + 100 }, output);
        long deadline = start + System.Diagnostics.Stopwatch.Frequency / 50;
        order.AdvanceTime(deadline, output);
        Assert.Equal([10], output.Select(u => (int)u.Don));
        Assert.Equal(0, order.Skipped);
        if (missingPictureArrivesLate) order.Add(Unit(11) with { ArrivedTimestamp = deadline + 1 }, output);
        else order.AdvanceTime(deadline + 1, output);
        Assert.Equal(missingPictureArrivesLate ? 1 : 0, order.Late);
        Assert.Equal([10, 13, 14], output.Select(u => (int)u.Don));
        Assert.Equal(start, output[^1].ArrivedTimestamp);
        Assert.Equal(2, order.Skipped);
    }

    [Fact]
    public void FlushPassesPicturesWaitingBehindAnUnfinishedOne()
    {
        var order = new DonOrder();
        var output = new List<NalUnit>();
        foreach (var unit in new[] { Idr(10), Unit(11, last: false), Unit(12), Unit(13) }) order.Add(unit, output);
        Assert.Equal([10, 11], output.Select(u => (int)u.Don));
        order.Flush(output);
        Assert.Equal([10, 11, 12, 13], output.Select(u => (int)u.Don));
        Assert.Equal(1, order.Skipped);
    }

    [Fact]
    public void LiveShapeDecodesInOrder()
    {
        // SSRC 1: parameter sets (no marker), then the IDR as two fragments, marker on the last.
        // SSRC 2's next picture arrives in between.
        var d = new HevcDepacketizer();
        var order = new DonOrder();
        var output = new List<NalUnit>();
        byte[] marked(byte[] packet) { packet[1] |= 0x80; return packet; }
        foreach (var packet in new[]
        {
            Rtp(1, 1, [0x60, 0x01, 0x00, 0x0a, 0x00, 0x02, 0x40, 0x01, 0x00, 0x02, 0x42, 0x01, 0x00, 0x02, 0x44, 0x01]),
            Rtp(2, 1, [0x62, 0x01, 0x80 | 20, 0x00, 0x0a, 1]),
            marked(Rtp(7, 2, [0x02, 0x01, 0x00, 0x0b, 9])),
            marked(Rtp(3, 1, [0x62, 0x01, 0x40 | 20, 0x00, 0x0a, 2])),
        })
        {
            var units = new List<NalUnit>();
            d.Push(packet, units);
            foreach (var unit in units) order.Add(unit, output);
        }
        Assert.Equal([(1u, 10, 32), (1u, 10, 33), (1u, 10, 34), (1u, 10, 20), (2u, 11, 1)],
            output.Select(u => (u.Ssrc, (int)u.Don, u.Type)));
        Assert.Equal(new byte[] { 0, 0, 0, 1, 20 << 1, 0x01, 1, 2 }, output[3].AnnexB);
    }
}
