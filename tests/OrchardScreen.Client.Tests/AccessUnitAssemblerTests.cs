namespace OrchardScreen.Client.Tests;

public class AccessUnitAssemblerTests
{
    private static NalUnit Unit(uint ssrc, ushort don, int type, bool last = true) =>
        new(ssrc, 1200, don, [0, 0, 0, 1, (byte)(type << 1), 1], last, 3456);

    [Fact]
    public void ParameterSetsAndFragmentedIdrFormOneAnnexBPicture()
    {
        var depacketizer = new HevcDepacketizer();
        var order = new DonOrder();
        var assembler = new AccessUnitAssembler();
        List<NalUnit> units = [], ordered = [];
        byte[] Packet(byte seq, bool marker, byte[] payload) =>
            [0x80, (byte)(marker ? 0xe4 : 100), 0, seq, 0, 0, 0, 80, 0, 0, 0, 10, .. payload];
        depacketizer.Push(Packet(1, false, [0x60, 1, 0, 8, 0, 2, 0x40, 1, 0, 2, 0x42, 1, 0, 2, 0x44, 1]), units, 100);
        depacketizer.Push(Packet(2, false, [0x62, 1, 0x94, 0, 8, 1]), units, 200);
        depacketizer.Push(Packet(3, true, [0x62, 1, 0x54, 0, 8, 2]), units, 300);
        foreach (var unit in units) order.Add(unit, ordered);
        var au = Assert.Single(ordered.Select(assembler.Add).OfType<VideoAccessUnit>());
        Assert.Equal((0, 80u, (ushort)8, true, 300L), (au.Strip, au.RtpTimestamp, au.Don, au.Irap, au.ArrivedTimestamp));
        Assert.Equal(Convert.FromHexString("0000000140010000000142010000000144010000000128010102"), au.Data);
    }

    [Fact]
    public void NewDonDiscardsUnfinishedPicture()
    {
        var assembler = new AccessUnitAssembler();
        Assert.Null(assembler.Add(Unit(10, 8, 20, last: false)));
        var au = assembler.Add(Unit(11, 9, 1));
        Assert.NotNull(au);
        Assert.Equal(Convert.FromHexString("000000010201"), au.Data);
        Assert.False(au.Irap);
        Assert.Equal(1, au.Strip);
        Assert.Equal(1, assembler.Incomplete);
    }

    [Fact]
    public void FirstIrapSetsStripZeroAndOnlySixteenStripsPass()
    {
        var assembler = new AccessUnitAssembler();
        Assert.Null(assembler.Add(Unit(100, 1, 1)));
        Assert.Equal(0, assembler.Add(Unit(200, 2, 16))!.Strip);
        Assert.Equal(15, assembler.Add(Unit(215, 3, 21))!.Strip);
        Assert.Null(assembler.Add(Unit(216, 4, 1)));
        Assert.Null(assembler.Add(Unit(199, 5, 1)));
        Assert.Equal(3, assembler.Incomplete);
    }

    [Fact]
    public void RestartStillUsesParameterSetsAfterTheConsumerChangesAPicture()
    {
        var assembler = new AccessUnitAssembler();
        assembler.Add(Unit(10, 1, 20));
        foreach (int type in new[] { 32, 33, 34 })
        {
            var parameterSet = Unit(10, (ushort)type, type);
            assembler.RememberParameterSet(parameterSet);
            var picture = assembler.Add(parameterSet);
            Array.Clear(picture!.Data);
        }
        var refresh = assembler.Add(Unit(10, 35, 20), generation: 1, restarting: true);
        Assert.Equal(Convert.FromHexString("000000014001000000014201000000014401000000012801"), refresh!.Data);
    }
}
