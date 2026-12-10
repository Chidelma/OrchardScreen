using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OrchardScreen.Client.Discovery;
using static OrchardScreen.Client.Discovery.DnsMessage;

namespace OrchardScreen.Client.Tests;

public class DiscoveryTests
{
    private static readonly string[] Instance = ["Studio Mac", "_rfb", "_tcp", "local"];
    private static readonly string[] Host = ["studio", "local"];

    [Fact]
    public void QueryAsksForScreenSharingServices()
    {
        byte[] query = Query(0x1234, [new(NearbyMacBrowser.ServiceType, Ptr)]);

        byte[] expected = [0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            4, .. "_rfb"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0, 0, (byte)Ptr, 0, 1];
        Assert.Equal(expected, query);
        var question = Assert.Single(ParseQuestions(query));
        Assert.Equal(NearbyMacBrowser.ServiceType, question.Name);
        Assert.Equal(Ptr, question.Type);
        Assert.Empty(ParseResponse(query));
    }

    [Fact]
    public void ParsesCompressedServiceAnswer()
    {
        var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 3 };
        int service = packet.Count;
        Name(packet, NearbyMacBrowser.ServiceType);
        Record(packet, Ptr, 4500, [10, .. "Studio Mac"u8, 0xC0, (byte)service]);
        int instance = 12 + 17 + 10;
        int srv = packet.Count;
        packet.AddRange([0xC0, (byte)instance]);
        Record(packet, Srv, 120, [0, 0, 0, 0, 0x17, 0x0C, 6, .. "studio"u8, 0xC0, (byte)(service + 10)]);
        packet.AddRange([0xC0, (byte)instance]);
        Record(packet, Txt, 4500, [0, 6, .. "a=1 b2"u8]);
        int host = srv + 2 + 10 + 6;
        packet.AddRange([0xC0, (byte)host]);
        Record(packet, A, 120, [192, 168, 1, 20]);

        var answers = ParseResponse([.. packet]);

        var ptr = Assert.IsType<PtrAnswer>(answers[0]);
        Assert.Equal(Instance, ptr.Target);
        Assert.Equal(TimeSpan.FromSeconds(4500), ptr.Ttl);
        var srvAnswer = Assert.IsType<SrvAnswer>(answers[1]);
        Assert.Equal(Instance, srvAnswer.Name);
        Assert.Equal(5900, srvAnswer.Port);
        Assert.Equal(Host, srvAnswer.Target);
        Assert.Equal(["a=1 b2"], Assert.IsType<TxtAnswer>(answers[2]).Entries);
        var address = Assert.IsType<AddressAnswer>(answers[3]);
        Assert.Equal(Host, address.Name);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), address.Address);
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12 })]
    [InlineData(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 40 })]
    [InlineData(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 4, (byte)'_', (byte)'r' })]
    [InlineData(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1, 0, 9, 1 })]
    [InlineData(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0x40 })]
    [InlineData(new byte[] { 0, 0, 0x84 })]
    public void RejectsMalformedResponses(byte[] packet) =>
        Assert.Throws<FormatException>(() => ParseResponse(packet));

    [Fact]
    public void SkipsOtherClassesAndUnknownTypes()
    {
        var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 2, 0, 0, 0, 0 };
        Name(packet, Host);
        Record(packet, A, 120, [10, 0, 0, 1], recordClass: 3);
        Name(packet, Host);
        Record(packet, 47, 120, [1, 2, 3]);

        Assert.Empty(ParseResponse([.. packet]));
    }

    [Fact]
    public void RefusesNamesThatAreNotValidDns()
    {
        Assert.Throws<ArgumentException>(() => Query(0, [new(["", "local"], A)]));
        Assert.Throws<ArgumentException>(() => Query(0, [new([new string('a', 64)], A)]));
    }

    [Fact]
    public void AddressPrefersTheMacsAddressOnThisNetwork()
    {
        var browser = Browser(new FakeClock(), new IPEndPoint(IPAddress.Loopback, 9),
            [(IPAddress.Parse("192.168.8.10"), IPAddress.Parse("255.255.255.0"))]);

        Assert.Equal(0, browser.Rank(IPAddress.Parse("192.168.8.133")));
        Assert.Equal(1, browser.Rank(IPAddress.Parse("10.10.10.1")));
        Assert.Equal(2, browser.Rank(IPAddress.Parse("169.254.34.236")));
        Assert.Equal(3, browser.Rank(IPAddress.Parse("fe80::1")));
        Assert.Equal("192.168.8.133", new NearbyMac("Mac", "mac.local", 5900, [IPAddress.Parse("192.168.8.133")]).Address);
        Assert.Equal("192.168.8.133:5901", new NearbyMac("Mac", "mac.local", 5901, [IPAddress.Parse("192.168.8.133")]).Address);
        Assert.Equal("mac.local", new NearbyMac("Mac", "mac.local", 5900, [IPAddress.Parse("fe80::1")]).Address);
        Assert.Equal("mac.local", new NearbyMac("Mac", "mac.local", 5900, []).Details);
    }

    [Fact(Timeout = 10000)]
    public async Task FindsAMacAndDropsItWhenItSaysGoodbye()
    {
        var token = TestContext.Current.CancellationToken;
        using var mac = new FakeMac(question => question.Type == Ptr ? Full(ttl: 120) : null);
        var clock = new FakeClock();
        using var browser = Browser(clock, mac.EndPoint);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = browser.RunAsync(stop.Token);

        var found = await WaitFor(browser, macs => macs.Count == 1, token);
        Assert.Equal(new NearbyMac("Studio Mac", "studio.local", 5900, [IPAddress.Parse("192.168.1.20")]),
            found[0], new MacComparer());
        Assert.Equal("192.168.1.20", found[0].Address);

        mac.Answer = _ => null;
        await mac.Send(Response([(Ptr, NearbyMacBrowser.ServiceType, 0, Encode(Instance))]), token);
        Assert.Empty(await WaitFor(browser, macs => macs.Count == 0, token));

        stop.Cancel();
        await running;
    }

    [Fact(Timeout = 10000)]
    public async Task AsksForTheRecordsAnAnswerLeftOut()
    {
        var token = TestContext.Current.CancellationToken;
        var asked = new List<ushort>();
        using var mac = new FakeMac(question =>
        {
            lock (asked) asked.Add(question.Type);
            return question.Type switch
            {
                Ptr => Response([(Ptr, NearbyMacBrowser.ServiceType, 120, Encode(Instance))]),
                Srv => Response([(Srv, Instance, 120, [0, 0, 0, 0, 0x17, 0x0D, .. Encode(Host)])]),
                A => Response([(A, Host, 120, [192, 168, 1, 20])]),
                _ => null,
            };
        });
        using var browser = Browser(new FakeClock(), mac.EndPoint);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = browser.RunAsync(stop.Token);

        var found = await WaitFor(browser, macs => macs.Count == 1 && macs[0].Addresses.Count == 1, token);
        Assert.Equal("192.168.1.20:5901", found[0].Address);
        lock (asked) Assert.Superset(new HashSet<ushort> { Ptr, Srv, A }, asked.ToHashSet());

        stop.Cancel();
        await running;
    }

    [Fact(Timeout = 10000)]
    public async Task DropsAMacThatStopsAnswering()
    {
        var token = TestContext.Current.CancellationToken;
        using var mac = new FakeMac(question => question.Type == Ptr ? Full(ttl: 4500) : null);
        var clock = new FakeClock();
        using var browser = Browser(clock, mac.EndPoint);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = browser.RunAsync(stop.Token);
        await WaitFor(browser, macs => macs.Count == 1, token);

        mac.Answer = _ => null;
        clock.Advance(browser.StaleAfter + TimeSpan.FromSeconds(1));
        Assert.Empty(await WaitFor(browser, macs => macs.Count == 0, token));

        stop.Cancel();
        await running;
    }

    [Fact]
    public void IgnoresOtherServicesAndBrokenPackets()
    {
        using var browser = Browser(new FakeClock(), new IPEndPoint(IPAddress.Loopback, 9));
        string[] printer = ["Printer", "_ipp", "_tcp", "local"];
        browser.Receive(Response([(Ptr, ["_ipp", "_tcp", "local"], 120, Encode(printer)),
            (Srv, printer, 120, [0, 0, 0, 0, 0x02, 0x77, .. Encode(Host)])]));
        browser.Receive(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12 });
        browser.Publish();

        Assert.Empty(browser.Macs);
    }

    private static NearbyMacBrowser Browser(FakeClock clock, IPEndPoint responder,
        IReadOnlyList<(IPAddress, IPAddress)>? networks = null) =>
        new(MdnsTransport.ForResponder(responder), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50), clock.Now,
            networks ?? []);

    private static async Task<IReadOnlyList<NearbyMac>> WaitFor(NearbyMacBrowser browser,
        Func<IReadOnlyList<NearbyMac>, bool> done, CancellationToken ct)
    {
        while (!done(browser.Macs)) await Task.Delay(10, ct);
        return browser.Macs;
    }

    private static byte[] Full(uint ttl) => Response([
        (Ptr, NearbyMacBrowser.ServiceType, ttl, Encode(Instance)),
        (Srv, Instance, ttl, [0, 0, 0, 0, 0x17, 0x0C, .. Encode(Host)]),
        (A, Host, ttl, [192, 168, 1, 20]),
    ]);

    private static byte[] Response(IReadOnlyList<(ushort Type, string[] Name, uint Ttl, byte[] Data)> records)
    {
        var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, (byte)records.Count, 0, 0, 0, 0 };
        foreach (var (type, name, ttl, data) in records)
        {
            Name(packet, name);
            Record(packet, type, ttl, data);
        }
        return [.. packet];
    }

    private static byte[] Encode(string[] name)
    {
        var bytes = new List<byte>();
        Name(bytes, name);
        return [.. bytes];
    }

    private static void Name(List<byte> packet, string[] name)
    {
        foreach (var label in name)
        {
            byte[] encoded = Encoding.UTF8.GetBytes(label);
            packet.Add((byte)encoded.Length);
            packet.AddRange(encoded);
        }
        packet.Add(0);
    }

    private static void Record(List<byte> packet, ushort type, uint ttl, byte[] data, ushort recordClass = 1)
    {
        Span<byte> fields = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(fields, type);
        BinaryPrimitives.WriteUInt16BigEndian(fields[2..], (ushort)(0x8000 | recordClass));
        BinaryPrimitives.WriteUInt32BigEndian(fields[4..], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(fields[8..], (ushort)data.Length);
        packet.AddRange(fields);
        packet.AddRange(data);
    }

    private sealed class FakeClock
    {
        private DateTimeOffset time = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Now() { lock (this) return time; }
        public void Advance(TimeSpan by) { lock (this) time += by; }
    }

    private sealed class MacComparer : IEqualityComparer<NearbyMac>
    {
        public bool Equals(NearbyMac? a, NearbyMac? b) => a!.Name == b!.Name && a.HostName == b.HostName &&
            a.Port == b.Port && a.Addresses.SequenceEqual(b.Addresses);
        public int GetHashCode(NearbyMac mac) => mac.Name.GetHashCode();
    }

    /// <summary>Answers each question the way a Mac's responder would, from a loopback port.</summary>
    private sealed class FakeMac : IDisposable
    {
        private readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource stop = new();
        private IPEndPoint? browser;

        public volatile Func<Question, byte[]?> Answer;
        public IPEndPoint EndPoint => (IPEndPoint)socket.Client.LocalEndPoint!;

        public FakeMac(Func<Question, byte[]?> answer)
        {
            Answer = answer;
            _ = Task.Run(Serve);
        }

        public async Task Send(byte[] packet, CancellationToken ct)
        {
            while (browser is null) await Task.Delay(5, ct);
            await socket.SendAsync(packet, browser, ct);
        }

        private async Task Serve()
        {
            try
            {
                while (true)
                {
                    var query = await socket.ReceiveAsync(stop.Token);
                    browser = query.RemoteEndPoint;
                    foreach (var question in ParseQuestions(query.Buffer))
                        if (Answer(question) is { } response) await socket.SendAsync(response, query.RemoteEndPoint, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            stop.Cancel();
            socket.Dispose();
        }
    }
}
