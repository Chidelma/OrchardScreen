using System.Buffers.Binary;
using System.Net;
using System.Text;
using OrchardScreen.Client.Discovery;
using static OrchardScreen.Client.Discovery.DnsMessage;

namespace OrchardScreen.Client.Tests;

public class DiscoveryTests
{
    private static readonly string[] Instance = ["Studio Mac", "_rfb", "_tcp", "local"];
    private static readonly string[] Host = ["studio", "local"];
    private static readonly Question Browse = new(NearbyMacBrowser.ServiceType, Ptr);
    private static readonly Record Pointer = new(Ptr, Browse.Name, Encode(Instance));
    private static readonly Record Service = new(Srv, Instance, [0, 0, 0, 0, 0x17, 0x0C, .. Encode(Host)]);
    private static readonly Record Address = new(A, Host, [192, 168, 1, 20]);

    [Fact]
    public void QueryAsksForScreenSharingServices()
    {
        byte[] expected = [0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            4, .. "_rfb"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0, 0, (byte)Ptr, 0, 1];
        Assert.Equal(expected, Query(0x1234, Browse));
    }

    [Fact]
    public void ParsesCompressedAnswersAndResolvesOnlyRelatedRecords()
    {
        var round = new MdnsRound();
        var query = round.ServiceQuery();
        byte[] packet = Response(query, Browse,
            [Pointer with { Data = [10, .. "Studio Mac"u8, 0xc0, 12] }],
            [Address, new(Txt, Instance, [0, 3, .. "a=1"u8]), Service,
             Service with { Name = ["Other", "_rfb", "_tcp", "local"] }, Address with { Name = ["other", "local"], Data = [10, 0, 0, 99] }]);

        Assert.Empty(round.Receive(5353, packet));
        var mac = Assert.Single(round.Macs());
        Assert.Equal(["a=1"], mac.Txt);
        Assert.Equal(("Studio Mac", "studio.local", 5900, "192.168.1.20"), (mac.Name, mac.HostName, mac.Port, mac.Address));
        Assert.Equal([IPAddress.Parse("192.168.1.20")], mac.Addresses);
    }

    [Theory]
    [InlineData(5354, false)]
    [InlineData(5353, true)]
    public void RejectsWrongSourcePortOrId(int port, bool changeId)
    {
        var round = new MdnsRound();
        byte[] response = Response(round.ServiceQuery(), Browse, [Pointer], [Service, Address]);
        if (changeId) response[1] ^= 1;
        Assert.Empty(round.Receive(port, response));
        Assert.Empty(round.Macs());
    }

    [Fact]
    public void RequiresTheQueriedNameAndTypeInTheQuestionAndAnswer()
    {
        var round = new MdnsRound();
        var query = round.ServiceQuery();
        string[] printer = ["_ipp", "_tcp", "local"];
        Assert.Empty(round.Receive(5353, Response(query, new(printer, Ptr), [Pointer], [Service])));
        Assert.Empty(round.Receive(5353, Response(query, new(Browse.Name, Srv), [Pointer], [Service])));
        Assert.Empty(round.Receive(5353, Response(query, Browse, [Pointer with { Name = printer }], [Service])));
        Assert.Empty(round.Receive(5353, Response(query, Browse, [Service], [Pointer, Address])));
        Assert.Empty(round.Macs());
    }

    [Fact]
    public void AsksOnceForMissingSrvAndIpv4EvenWhenIpv6IsPresent()
    {
        var round = new MdnsRound();
        byte[] ptr = Response(round.ServiceQuery(), Browse, [Pointer]);
        byte[] srv = Assert.Single(round.Receive(5353, ptr));
        Assert.Empty(round.Receive(5353, ptr));
        AssertQuestion(srv, new(Instance, Srv));

        var ipv6 = new Record(Aaaa, Host, IPAddress.IPv6Loopback.GetAddressBytes());
        byte[] a = Assert.Single(round.Receive(5353, Response(srv, new(Instance, Srv), [Service], [ipv6])));
        AssertQuestion(a, new(Host, A));
        Assert.Empty(round.Receive(5353, Response(a, new(Host, A), [Address])));
        Assert.Equal("192.168.1.20", Assert.Single(round.Macs()).Address);
    }

    [Theory]
    [InlineData(new byte[] { 0xc0, 255 })]
    [InlineData(new byte[] { 4, (byte)'_' })]
    [InlineData(new byte[] { 0x40 })]
    public void IgnoresMalformedDatagramsAndContinuesReceiving(byte[] malformedName)
    {
        var round = new MdnsRound();
        var query = round.ServiceQuery();
        Assert.Empty(round.Receive(5353, []));
        Assert.Empty(round.Receive(5353, Response(query, Browse, [Pointer with { Data = malformedName }])));
        Assert.Empty(round.Macs());
        Assert.Empty(round.Receive(5353, Response(query, Browse, [Pointer], [Service, Address])));
        Assert.Single(round.Macs());
    }

    [Fact]
    public void SkipsOtherClassesAndUnknownTypes()
    {
        var query = Query(7, Browse);
        var packet = Response(query, Browse, [Pointer with { Class = 3 }, Pointer with { Type = 47 }]);
        Assert.Empty(ParseResponse(packet, Browse));
    }

    [Fact]
    public void RefusesNamesThatAreNotValidDns()
    {
        Assert.Throws<ArgumentException>(() => Query(0, new(["", "local"], A)));
        Assert.Throws<ArgumentException>(() => Query(0, new([new string('a', 64)], A)));
    }

    [Fact]
    public void AddressPrefersTheMacsAddressOnThisNetwork()
    {
        int Rank(string ip) => NearbyMacBrowser.Rank(IPAddress.Parse(ip),
            [(IPAddress.Parse("192.168.8.10"), IPAddress.Parse("255.255.255.0"))]);
        Assert.Equal(0, Rank("192.168.8.133"));
        Assert.Equal(1, Rank("10.10.10.1"));
        Assert.Equal(2, Rank("169.254.34.236"));
        Assert.Equal(3, Rank("fe80::1"));
        Assert.Equal("192.168.8.133:5901", new NearbyMac("Mac", "mac.local", 5901, [IPAddress.Parse("192.168.8.133")]).Address);
        Assert.Equal("mac.local", new NearbyMac("Mac", "mac.local", 5900, [IPAddress.Parse("fe80::1")]).Address);
    }

    [Fact]
    public void AnAnswerCountsOnlyFromTheQueriedLink()
    {
        bool OnLink(string source) => NearbyMacBrowser.OnLink(IPAddress.Parse(source),
            IPAddress.Parse("192.168.8.10"), IPAddress.Parse("255.255.255.0"));
        Assert.True(OnLink("192.168.8.133"));
        Assert.False(OnLink("192.168.9.133"));
        Assert.False(OnLink("100.64.0.7"));
        Assert.False(OnLink("fe80::1"));
    }

    private sealed record Record(ushort Type, string[] Name, byte[] Data, ushort Class = 1);

    private static void AssertQuestion(byte[] packet, Question question) =>
        Assert.Equal(Query(BinaryPrimitives.ReadUInt16BigEndian(packet), question), packet);

    private static byte[] Response(byte[] query, Question echo, Record[] answers, Record[]? additional = null)
    {
        byte[] header = Query(BinaryPrimitives.ReadUInt16BigEndian(query), echo);
        header[2] = 0x84;
        header[7] = (byte)answers.Length;
        header[11] = (byte)(additional?.Length ?? 0);
        var packet = header.ToList();
        foreach (var record in answers.Concat(additional ?? []))
        {
            packet.AddRange(Encode(record.Name));
            packet.AddRange([(byte)(record.Type >> 8), (byte)record.Type, 0, (byte)record.Class, 0, 0, 0, 10,
                (byte)(record.Data.Length >> 8), (byte)record.Data.Length]);
            packet.AddRange(record.Data);
        }
        return [.. packet];
    }

    private static byte[] Encode(string[] name)
    {
        var bytes = new List<byte>();
        foreach (var label in name)
        {
            byte[] encoded = Encoding.UTF8.GetBytes(label);
            bytes.Add((byte)encoded.Length);
            bytes.AddRange(encoded);
        }
        bytes.Add(0);
        return [.. bytes];
    }
}
