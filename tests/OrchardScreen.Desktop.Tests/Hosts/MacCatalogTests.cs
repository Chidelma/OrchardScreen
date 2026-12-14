using System.Net;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Tests;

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
    public void AllMacsShowsEachMacOnceWithSavedLoginsFirst()
    {
        var groups = MacCatalog.Groups(LauncherPage.All, [Mini, Studio], [MiniNearby, Air], [Travel], "", Now, NoPicture);

        Assert.Equal(["Recent", "Nearby", "On Tailscale"], groups.Select(g => g.Header));
        Assert.Equal(["Mac mini", "Studio Mac"], groups[0].Cards.Select(c => c.Title));
        Assert.True(groups[0].Cards[0].Available);
        // The saved Mac mini is its Recent card, so Nearby lists only the Mac without a login.
        Assert.Equal(["MacBook Air"], groups[1].Cards.Select(c => c.Title));
        Assert.Equal(["mac-travel"], groups[2].Cards.Select(c => c.Title));
    }

    [Fact]
    public void AllMacsListsAFoundSavedMacOnlyUnderRecent()
    {
        var groups = MacCatalog.Groups(LauncherPage.All, [Mini], [MiniNearby], [], "", Now, NoPicture);

        Assert.Equal("Recent", Assert.Single(groups).Header);
        Assert.Equal(MiniNearby, Assert.Single(MacCatalog.Groups(LauncherPage.Nearby, [Mini], [MiniNearby], [], "", Now, NoPicture)).Cards[0].Mac);
    }

    [Fact]
    public void EverySavedAccountOfAFoundMacIsAvailable()
    {
        var other = Mini with { User = "guest", LastConnected = Now.AddDays(-1) };

        var recent = MacCatalog.Groups(LauncherPage.Recent, [Mini, other], [MiniNearby], [], "", Now, NoPicture)[0].Cards;

        Assert.All(recent, card => Assert.True(card.Available));
    }

    [Fact]
    public void ACardOfTheMacsOtherNetworkPrefillsTheUser()
    {
        // Saved by its LAN address; found again on Tailscale under the same name.
        var byAddress = new SavedHost("192.168.8.20", 5900, "falco", Now.AddHours(-1), "Mac mini");
        var onTailnet = new NearbyMac("Mac mini", "mac-mini.tail1234.ts.net", 5900, [IPAddress.Parse("100.100.1.3")], NearbySource.Tailscale);

        var card = MacCatalog.Groups(LauncherPage.Tailscale, [byAddress], [], [onTailnet], "", Now, NoPicture)[0].Cards[0];

        Assert.Null(card.Host);
        Assert.Equal("falco", card.PrefillUser);
    }

    [Fact]
    public void RoundsWithTheSameMacsAndAddressesAreTheSame()
    {
        var again = MiniNearby with { Addresses = [IPAddress.Parse("192.168.8.20")], Txt = ["model=Macmini9,1"] };
        var moved = MiniNearby with { Addresses = [IPAddress.Parse("192.168.8.21")] };

        Assert.True(MacCatalog.SameMacs([MiniNearby, Air], [again, Air]));
        Assert.False(MacCatalog.SameMacs([MiniNearby], [moved]));
        Assert.False(MacCatalog.SameMacs([MiniNearby], [MiniNearby, Air]));
    }

    [Fact]
    public void PicturesAreLookedUpOnlyForTheCardsShown()
    {
        var asked = new List<SavedHost>();

        MacCatalog.Groups(LauncherPage.All, [Mini, Studio], [], [], "studio", Now, host => { asked.Add(host); return null; });

        Assert.Equal([Studio], asked);
    }

    [Fact]
    public void ASavedMacFoundByDiscoveryIsAvailable()
    {
        var recent = MacCatalog.Groups(LauncherPage.Recent, [Mini, Studio], [MiniNearby], [], "", Now, NoPicture)[0].Cards;

        Assert.True(recent[0].Available);
        Assert.False(recent[1].Available);
        // Discovery adds only the dot, so the line doesn't jump when a round finishes.
        Assert.All(recent, card => Assert.StartsWith("falco · ", card.Status));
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
    public void ASavedMacIsFoundByTheAddressDiscoverySawItAt()
    {
        var groups = MacCatalog.Groups(LauncherPage.All, [Mini], [MiniNearby], [], "192.168.8.20", Now, NoPicture);

        Assert.Equal("Mac mini", Assert.Single(Assert.Single(groups).Cards).Title);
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
