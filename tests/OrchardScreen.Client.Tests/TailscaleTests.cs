using System.Net;
using OrchardScreen.Client.Discovery;

namespace OrchardScreen.Client.Tests;

public class TailscaleTests
{
    // The shape of `tailscale status --json`, trimmed to the fields the finder reads and a few it ignores.
    private const string Connected = """
        {
          "Version": "1.90.0",
          "BackendState": "Running",
          "Self": { "HostName": "surface", "OS": "windows", "Online": true, "TailscaleIPs": ["100.64.0.1"] },
          "Peer": {
            "nodekey:a": { "HostName": "Studio", "DNSName": "studio.tail1234.ts.net.", "OS": "macOS", "Online": true,
                           "TailscaleIPs": ["100.64.0.10", "fd7a:115c:a1e0::a"] },
            "nodekey:b": { "HostName": "Laptop", "DNSName": "laptop.tail1234.ts.net.", "OS": "macOS", "Online": false,
                           "TailscaleIPs": ["100.64.0.11"] },
            "nodekey:c": { "HostName": "nas", "DNSName": "nas.tail1234.ts.net.", "OS": "linux", "Online": true,
                           "TailscaleIPs": ["100.64.0.12"] },
            "nodekey:d": { "HostName": "Mini", "DNSName": "", "OS": "macOS", "Online": true, "TailscaleIPs": ["100.64.0.13"] },
            "nodekey:e": { "HostName": "Sharing off", "DNSName": "off.tail1234.ts.net.", "OS": "macOS", "Online": true,
                           "TailscaleIPs": ["100.64.0.14"] },
            "nodekey:f": "not an object"
          }
        }
        """;

    [Fact]
    public void ParsesTheConnectedTailnet()
    {
        var peers = Assert.IsAssignableFrom<IReadOnlyList<TailscaleStatus.Peer>>(TailscaleStatus.Parse(Connected));
        Assert.Equal(5, peers.Count);
        var studio = peers[0];
        Assert.Equal(("Studio", "studio.tail1234.ts.net.", "macOS", true), (studio.HostName, studio.DnsName, studio.Os, studio.Online));
        Assert.Equal([IPAddress.Parse("100.64.0.10"), IPAddress.Parse("fd7a:115c:a1e0::a")], studio.Addresses);
        Assert.False(peers[1].Online);
    }

    [Theory]
    [InlineData("""{ "BackendState": "Stopped", "Peer": {} }""")]
    [InlineData("""{ "BackendState": "NeedsLogin" }""")]
    [InlineData("""[]""")]
    public void ADisconnectedTailscaleHasNoPeers(string json) => Assert.Null(TailscaleStatus.Parse(json));

    [Fact]
    public void AConnectedTailnetWithoutPeersIsEmpty() =>
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<TailscaleStatus.Peer>>(TailscaleStatus.Parse("""{ "BackendState": "Running" }""")));

    [Fact]
    public async Task ListsOnlineMacsThatAnswerOnTheScreenSharingPort()
    {
        var probed = new List<(IPAddress, int)>();
        var finder = new TailscaleMacFinder(_ => Task.FromResult<string?>(Connected), (address, port, _) =>
        {
            lock (probed) probed.Add((address, port));
            return Task.FromResult(!address.Equals(IPAddress.Parse("100.64.0.14")));
        });

        await finder.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["Mini", "Studio"], finder.Macs.Select(m => m.Name));
        var studio = finder.Macs[1];
        Assert.Equal(("studio.tail1234.ts.net", 5900, NearbySource.Tailscale), (studio.HostName, studio.Port, studio.Source));
        Assert.Equal("100.64.0.10", studio.Address);
        Assert.Equal("studio.tail1234.ts.net · 100.64.0.10 · Tailscale", studio.Details);
        Assert.Equal("Mini", finder.Macs[0].HostName);
        lock (probed)
            Assert.Equal([IPAddress.Parse("100.64.0.10"), IPAddress.Parse("100.64.0.13"), IPAddress.Parse("100.64.0.14")],
                probed.Select(p => p.Item1).Order(Comparer<IPAddress>.Create((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()))));
        Assert.All(probed, p => Assert.Equal(5900, p.Item2));
    }

    [Fact]
    public async Task RaisesChangedOnlyWhenTheListChanges()
    {
        string? json = Connected;
        var finder = new TailscaleMacFinder(_ => Task.FromResult<string?>(json), (_, _, _) => Task.FromResult(true));
        int changes = 0;
        finder.Changed += _ => Interlocked.Increment(ref changes);
        var ct = TestContext.Current.CancellationToken;

        await finder.RefreshAsync(ct);
        await finder.RefreshAsync(ct);
        Assert.Equal(1, changes);

        json = null;
        await finder.RefreshAsync(ct);
        Assert.Equal(2, changes);
        Assert.Empty(finder.Macs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tailscale: command failed")]
    [InlineData("""{ "BackendState": "Stopped" }""")]
    public async Task NoTailscaleMeansNoMacs(string? output)
    {
        var finder = new TailscaleMacFinder(_ => Task.FromResult(output), (_, _, _) => Task.FromResult(true));
        await finder.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Empty(finder.Macs);
    }

    [Fact]
    public void MacsAlreadyOnTheLocalNetworkAreListedOnce()
    {
        NearbyMac Tailnet(string name, string host, string ip) => new(name, host, 5900, [IPAddress.Parse(ip)], NearbySource.Tailscale);
        var tailnet = new[]
        {
            Tailnet("Studio", "studio.tail1234.ts.net", "100.64.0.10"),
            Tailnet("Falcos-Mac-Mini-2", "falcos-mac-mini-2.tail1234.ts.net", "100.64.0.11"),
            Tailnet("Laptop", "laptop.tail1234.ts.net", "100.64.0.12"),
            Tailnet("Office", "office.tail1234.ts.net", "100.64.0.13"),
        };
        var nearby = new[]
        {
            new NearbyMac("Studio Mac", "Studio.local", 5900, [IPAddress.Parse("192.168.1.20")]),
            new NearbyMac("Falco’s Mac Mini", "Falcos-Mac-Mini-2.local", 5900, [IPAddress.Parse("192.168.1.21")]),
            new NearbyMac("Desk", "desk.local", 5900, [IPAddress.Parse("100.64.0.12")]),
        };

        Assert.Equal(["Office"], TailscaleMacFinder.Without(tailnet, nearby).Select(m => m.Name));
        Assert.Equal(4, TailscaleMacFinder.Without(tailnet, []).Count);
    }

    [Fact]
    public void LocalNetworkCardsKeepTheirDetails() =>
        Assert.Equal("mac.local · 192.168.1.20",
            new NearbyMac("Mac", "mac.local", 5900, [IPAddress.Parse("192.168.1.20")]).Details);
}
