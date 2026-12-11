using System.Net;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Viewer.Hosts;

namespace OrchardScreen.Viewer.Tests;

public class HostStoreTests
{
    private static readonly NearbyMac Card = new("Mac B", "mac-b.local", 5900, [IPAddress.Parse("192.168.1.20")]);
    private static readonly SavedHost OldAddress = new("192.168.1.20", 5900, "alice", DateTimeOffset.UnixEpoch, "Mac A");

    [Fact]
    public void ReassignedAddressCannotOpenASavedLogin()
    {
        var login = HostStore.SelectDiscoveryLogin([OldAddress], Card);
        Assert.Null(login.Open);
        Assert.Equal("alice", login.PrefillUser);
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
