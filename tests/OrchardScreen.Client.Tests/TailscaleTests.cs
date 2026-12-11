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
        var macs = await TailscaleMacFinder.FindAsync(_ => Task.FromResult<string?>(Connected), (address, port, _) =>
        {
            lock (probed) probed.Add((address, port));
            return Task.FromResult(!address.Equals(IPAddress.Parse("100.64.0.14")));
        }, TestContext.Current.CancellationToken);

        Assert.Equal(["Mini", "Studio"], macs.Select(m => m.Name));
        var studio = macs[1];
        Assert.Equal(("studio.tail1234.ts.net", 5900, NearbySource.Tailscale), (studio.HostName, studio.Port, studio.Source));
        Assert.Equal("100.64.0.10", studio.Address);
        Assert.Equal("studio.tail1234.ts.net · 100.64.0.10 · Tailscale", studio.Details);
        Assert.Equal("Mini", macs[0].HostName);
        lock (probed)
            Assert.Equal([IPAddress.Parse("100.64.0.10"), IPAddress.Parse("100.64.0.13"), IPAddress.Parse("100.64.0.14")],
                probed.Select(p => p.Item1).Order(Comparer<IPAddress>.Create((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()))));
        Assert.All(probed, p => Assert.Equal(5900, p.Item2));
    }

    [Fact(Timeout = 10000)]
    public async Task LimitsSimultaneousScreenSharingProbes()
    {
        var peers = Enumerable.Range(1, 24).ToDictionary(i => $"nodekey:{i}", i => new
        {
            HostName = $"mac-{i}", OS = "macOS", Online = true, TailscaleIPs = new[] { $"100.64.0.{i}" }
        });
        var json = System.Text.Json.JsonSerializer.Serialize(new { BackendState = "Running", Peer = peers });
        var eightRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, maximum = 0;
        var gate = new Lock();
        var finding = TailscaleMacFinder.FindAsync(_ => Task.FromResult<string?>(json), async (_, _, ct) =>
        {
            lock (gate)
            {
                maximum = Math.Max(maximum, ++active);
                if (active == 8) eightRunning.TrySetResult();
            }
            await release.Task.WaitAsync(ct);
            lock (gate) active--;
            return true;
        }, TestContext.Current.CancellationToken);
        await eightRunning.Task.WaitAsync(TestContext.Current.CancellationToken);
        release.SetResult();
        var found = await finding;
        Assert.Equal(8, maximum);
        Assert.Equal(24, found.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tailscale: command failed")]
    [InlineData("""{ "BackendState": "Stopped" }""")]
    public async Task NoTailscaleMeansNoMacs(string? output)
    {
        var macs = await TailscaleMacFinder.FindAsync(_ => Task.FromResult(output), (_, _, _) => Task.FromResult(true),
            TestContext.Current.CancellationToken);
        Assert.Empty(macs);
    }

    [Fact]
    public void StatusIsReadAsUtf8WhateverTheCodePage()
    {
        // Live: on Chinese Windows the launcher decoded "shenxianovoのMac mini" with GBK and listed no Macs.
        var start = TailscaleMacFinder.StatusCommand("tailscale");
        Assert.Equal(System.Text.Encoding.UTF8.WebName, start.StandardOutputEncoding?.WebName);
        Assert.Equal(["status", "--json"], start.ArgumentList);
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
            Tailnet("Render", "render.tail1234.ts.net", "100.64.0.14"),
        };
        var nearby = new[]
        {
            new NearbyMac("Studio Mac", "Studio.local", 5900, [IPAddress.Parse("192.168.1.20")]),
            new NearbyMac("Falco’s Mac Mini", "Falcos-Mac-Mini-2.TAIL1234.ts.net.", 5900, [IPAddress.Parse("192.168.1.21")]),
            new NearbyMac("Desk", "desk.local", 5900, [IPAddress.Parse("100.64.0.12")]),
            new NearbyMac("Render Farm", "render.office.example", 5900, [IPAddress.Parse("192.168.1.22")]),
        };

        // Studio is the same Mac by its local host name, Falco's by its full name, and Laptop by a shared address.
        // render.office.example is no local name, so it says nothing about Tailscale's render.
        Assert.Equal(["Office", "Render"], TailscaleMacFinder.Without(tailnet, nearby).Select(m => m.Name));
        Assert.Equal(5, TailscaleMacFinder.Without(tailnet, []).Count);
    }

    [Fact]
    public void LocalNetworkCardsKeepTheirDetails() =>
        Assert.Equal("mac.local · 192.168.1.20",
            new NearbyMac("Mac", "mac.local", 5900, [IPAddress.Parse("192.168.1.20")]).Details);
}
