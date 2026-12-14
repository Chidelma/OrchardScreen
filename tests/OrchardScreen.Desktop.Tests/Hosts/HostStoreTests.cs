using System.Net;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Tests;

public class HostStoreTests
{
    private static readonly NearbyMac Card = new("Mac B", "mac-b.local", 5900, [IPAddress.Parse("192.168.1.20")]);
    private static readonly SavedHost OldAddress = new("192.168.1.20", 5900, "alice", DateTimeOffset.UnixEpoch, "Mac A");

    // The launcher refills its address field from Address, so parsing it again must give the same host and port.
    [Theory]
    [InlineData("2001:db8::1", 5901)]
    [InlineData("2001:db8::1", 5900)]
    [InlineData("mac-mini.local", 5901)]
    [InlineData("192.168.1.20", 5900)]
    public void AddressParsesBackToTheSavedHost(string host, int port)
    {
        var saved = new SavedHost(host, port, "alice", DateTimeOffset.UnixEpoch);
        Assert.True(HostStore.TryParseAddress(saved.Address, out string parsedHost, out int parsedPort));
        Assert.Equal((host, port), (parsedHost, parsedPort));
    }

    [Fact]
    public void ReassignedAddressCannotOpenASavedLogin()
    {
        var login = HostStore.SelectDiscoveryLogin([OldAddress], Card);
        Assert.Null(login.Open);
        Assert.Equal("alice", login.PrefillUser);
    }

    [Fact]
    public void AddressMatchOpensTheLoginWhenTheMacAtItHasTheSameName()
    {
        // Live: a login saved by connecting to a Tailscale card's address never opened from that card again.
        var card = new NearbyMac("shenxianovoのMac mini", "mac-mini.tail1ea7e9.ts.net", 5900,
            [IPAddress.Parse("100.117.238.101")], NearbySource.Tailscale);
        var saved = new SavedHost("100.117.238.101", 5900, "shenxianovo", DateTimeOffset.UnixEpoch, "shenxianovoのMac mini");
        var login = HostStore.SelectDiscoveryLogin([saved], card);
        Assert.Equal(saved, login.Open);
        Assert.Null(login.PrefillUser);
    }

    [Fact]
    public void TheSameMacOnTheOtherNetworkOpensATailscaleLoginButOnlyFillsInALocalOne()
    {
        var home = new NearbyMac("Studio", "studio.local", 5900, [IPAddress.Parse("192.168.1.20")]);
        var away = new NearbyMac("Studio", "studio.tail1234.ts.net", 5900, [IPAddress.Parse("100.64.0.10")], NearbySource.Tailscale);
        var viaTailscale = new SavedHost("100.64.0.10", 5900, "alice", DateTimeOffset.UnixEpoch, "Studio");
        var viaLan = new SavedHost("192.168.1.20", 5900, "bob", DateTimeOffset.UnixEpoch, "Studio");

        Assert.Equal(viaTailscale, HostStore.SelectDiscoveryLogin([viaTailscale], home).Open);
        // A LAN address may belong to another Mac on the network the PC is on now; send no password there.
        Assert.Equal((null, "bob"), HostStore.SelectDiscoveryLogin([viaLan], away));
        Assert.Equal((null, null), HostStore.SelectDiscoveryLogin([viaTailscale with { Name = "Other" }], home));
    }

    [Fact]
    public void NameMatchOpensNewestLoginForThatNameEvenWithANewerAddressMatch()
    {
        var byName = OldAddress with { Host = "MAC-B.LOCAL.", User = "bob", LastConnected = DateTimeOffset.UnixEpoch.AddDays(-1) };
        var older = byName with { User = "old", LastConnected = byName.LastConnected.AddDays(-1) };
        var otherPort = byName with { Port = 5901, LastConnected = OldAddress.LastConnected };
        var login = HostStore.SelectDiscoveryLogin([older, OldAddress, otherPort, byName], Card);
        Assert.Equal(byName, login.Open);
        Assert.Null(login.PrefillUser);
    }

    [Fact]
    public void AddressMatchCanUseAnyAdvertisedAddressAndOnlyPrefillsTheNewestUser()
    {
        var card = Card with { Addresses = [IPAddress.Parse("192.168.1.21"), .. Card.Addresses] };
        var newer = OldAddress with { User = "bob", LastConnected = OldAddress.LastConnected.AddDays(1) };
        var login = HostStore.SelectDiscoveryLogin([OldAddress, newer], card);
        Assert.Null(login.Open);
        Assert.Equal("bob", login.PrefillUser);
        Assert.Equal("192.168.1.21", card.Address);
    }

    [Fact]
    public void DifferentPortOrShortNameAloneLeavesTheUserBlank()
    {
        var login = HostStore.SelectDiscoveryLogin([OldAddress with { Port = 5901 }, OldAddress with { Host = "mac-b" }], Card);
        Assert.Null(login.Open);
        Assert.Null(login.PrefillUser);
    }
}
