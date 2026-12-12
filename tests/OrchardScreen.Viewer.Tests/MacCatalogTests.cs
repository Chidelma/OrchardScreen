using System.Net;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Viewer.Hosts;

namespace OrchardScreen.Viewer.Tests;

public class MacCatalogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
    private static readonly SavedHost Mini = new("mac-mini.local", 5900, "falco", Now.AddHours(-2), "Mac mini");
    private static readonly SavedHost Studio = new("studio.local", 5900, "falco", Now.AddDays(-3), "Studio Mac");
    private static readonly NearbyMac MiniNearby = new("Mac mini", "mac-mini.local", 5900, [IPAddress.Parse("192.168.8.20")]);
    private static readonly NearbyMac Air = new("MacBook Air", "air.local", 5900, [IPAddress.Parse("192.168.8.52")]);
    private static readonly NearbyMac Travel = new("mac-travel", "mac-travel.tail1234.ts.net", 5900,
        [IPAddress.Parse("100.100.1.2")], NearbySource.Tailscale);

    private static string? NoPicture(SavedHost host) => null;

    [Fact]
    public void AllMacsShowsSavedLoginsFirstAndEveryDiscoveredMac()
    {
        var groups = MacCatalog.Groups(LauncherPage.All, [Mini, Studio], [MiniNearby, Air], [Travel], "", Now, NoPicture);

        Assert.Equal(["Recent", "Nearby", "On Tailscale"], groups.Select(g => g.Header));
        Assert.Equal(["Mac mini", "Studio Mac"], groups[0].Cards.Select(c => c.Title));
        Assert.Equal(["Mac mini", "MacBook Air"], groups[1].Cards.Select(c => c.Title));
        Assert.Equal(Mini, groups[1].Cards[0].Host);
        Assert.Equal(["mac-travel"], groups[2].Cards.Select(c => c.Title));
    }

    [Fact]
    public void ASavedMacFoundByDiscoveryIsAvailable()
    {
        var recent = MacCatalog.Groups(LauncherPage.Recent, [Mini, Studio], [MiniNearby], [], "", Now, NoPicture)[0].Cards;

        Assert.True(recent[0].Available);
        Assert.Equal("Available · falco", recent[0].Status);
        Assert.False(recent[1].Available);
        Assert.StartsWith("Last used ", recent[1].Status);
    }

    [Fact]
    public void TheNearbyPageListsEveryNearbyMacAndOpensTheSavedOne()
    {
        var cards = MacCatalog.Groups(LauncherPage.Nearby, [Mini], [MiniNearby, Air], [Travel], "", Now, _ => "mini.png")[0].Cards;

        Assert.Equal(["Mac mini", "MacBook Air"], cards.Select(c => c.Title));
        Assert.Equal(Mini, cards[0].Host);
        Assert.Equal("mini.png", cards[0].PicturePath);
        Assert.Null(cards[1].Host);
        Assert.True(cards[1].HasNoPicture);
    }

    [Fact]
    public void SearchMatchesNamesAndAddressesAndDropsEmptyGroups()
    {
        var byName = MacCatalog.Groups(LauncherPage.All, [Mini, Studio], [Air], [Travel], "studio", Now, NoPicture);
        var byAddress = MacCatalog.Groups(LauncherPage.All, [Mini, Studio], [Air], [Travel], "192.168.8.52", Now, NoPicture);

        Assert.Equal("Studio Mac", Assert.Single(Assert.Single(byName).Cards).Title);
        Assert.Equal("MacBook Air", Assert.Single(Assert.Single(byAddress).Cards).Title);
        Assert.Empty(MacCatalog.Groups(LauncherPage.All, [Mini], [], [], "nothing", Now, NoPicture));
    }

    [Fact]
    public void LastUsedTextNamesRecentDays()
    {
        var now = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 11)));

        Assert.StartsWith("Today, ", MacCatalog.LastUsedText(now.AddHours(-1), now));
        Assert.Equal("Yesterday", MacCatalog.LastUsedText(now.AddDays(-1), now));
        Assert.Equal(now.AddDays(-3).ToString("dddd"), MacCatalog.LastUsedText(now.AddDays(-3), now));
        Assert.Equal(now.AddDays(-30).ToString("d"), MacCatalog.LastUsedText(now.AddDays(-30), now));
    }
}
