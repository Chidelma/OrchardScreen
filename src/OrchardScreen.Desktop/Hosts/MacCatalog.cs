using System.Globalization;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Localization;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.Hosts;

public enum LauncherPage { All, Recent, Nearby, Tailscale }

public enum MacCardKind { Recent, Nearby, Tailscale }

/// <summary>A card with a saved login (<see cref="Host"/>) opens it; one without fills the sign-in dialog from
/// <see cref="Mac"/> and <see cref="PrefillUser"/>. <see cref="Available"/>: the last discovery round found the Mac.</summary>
public sealed record MacCard(MacCardKind Kind, string Title, string Status, string Address, string LastUsed,
    bool Available, SavedHost? Host, NearbyMac? Mac, string? PrefillUser = null, string? PicturePath = null)
{
    public bool HasPicture => PicturePath is not null;
    public bool HasNoPicture => PicturePath is null;
    public bool HasLogin => Host is not null;

    /// <summary>Tells the cards of one page apart, and stays the same when they're rebuilt.</summary>
    public string Id => $"{Kind}|{Host?.Key}|{Mac?.Name}|{Mac?.HostName}|{Mac?.Port}";
}

/// <summary>The header is empty when a page shows a single kind.</summary>
public sealed record MacGroup(string Header, List<MacCard> Cards);

public static class MacCatalog
{
    /// <summary>All Macs shows each Mac once: a saved Mac that discovery finds is its Recent card, marked available,
    /// and Nearby and On Tailscale list the rest. Their own pages list every Mac discovery found.</summary>
    public static List<MacGroup> Groups(LauncherPage page, IReadOnlyList<SavedHost> saved, IReadOnlyList<NearbyMac> nearby,
        IReadOnlyList<NearbyMac> tailnet, string search, DateTimeOffset now, Func<SavedHost, string?> picture)
    {
        var found = nearby.Concat(tailnet).ToList();
        var recent = saved.Select(h => Saved(h, found.Any(m => Opens(h, m)), now)).ToList();
        var local = nearby.Select(m => Discovered(m, MacCardKind.Nearby, saved, now)).ToList();
        var remote = tailnet.Select(m => Discovered(m, MacCardKind.Tailscale, saved, now)).ToList();
        List<MacGroup> groups = page switch
        {
            LauncherPage.Recent => [new("", recent)],
            LauncherPage.Nearby => [new("", local)],
            LauncherPage.Tailscale => [new("", remote)],
            _ => [new(Strings.LauncherRecent, recent), new(Strings.LauncherNearby, [.. local.Where(c => c.Host is null)]),
                new(Strings.LauncherTailscale, [.. remote.Where(c => c.Host is null)])],
        };
        // Pictures are looked up for the cards that stay, so typing a search doesn't touch the disk for every Mac.
        return [.. groups.Select(g => g with { Cards = [.. g.Cards.Where(c => Matches(c, search, found))
                .Select(c => c.Host is { } host ? c with { PicturePath = picture(host) } : c)] })
            .Where(g => g.Cards.Count > 0)];
    }

    /// <summary>Whether two discovery rounds found the same Macs at the same addresses, so the cards can stay.</summary>
    public static bool SameMacs(IReadOnlyList<NearbyMac> a, IReadOnlyList<NearbyMac> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Name == p.Second.Name && p.First.HostName == p.Second.HostName &&
            p.First.Port == p.Second.Port && p.First.Source == p.Second.Source && p.First.Addresses.SequenceEqual(p.Second.Addresses));

    public static string Title(LauncherPage page) => page switch
    {
        LauncherPage.Recent => Strings.LauncherRecent,
        LauncherPage.Nearby => Strings.LauncherNearby,
        LauncherPage.Tailscale => Strings.LauncherTailscale,
        _ => Strings.LauncherAll,
    };

    public static string Empty(LauncherPage page, bool searching) => searching ? Strings.LauncherNoMatches : page switch
    {
        LauncherPage.Recent => Strings.LauncherRecentEmpty,
        LauncherPage.Nearby => Strings.LauncherNearbyEmpty,
        // Discovery lists a Mac found on both networks only under Nearby.
        LauncherPage.Tailscale => Strings.LauncherTailscaleEmpty,
        _ => Strings.LauncherAllEmpty,
    };

    // One login at a time, so every saved account of a found Mac is available, not only the one its Nearby card opens.
    private static bool Opens(SavedHost host, NearbyMac mac) => HostStore.SelectDiscoveryLogin([host], mac).Open is not null;

    // The status line stays put when discovery finds the Mac; only the green dot appears.
    private static MacCard Saved(SavedHost host, bool available, DateTimeOffset now) =>
        new(MacCardKind.Recent, host.DisplayName, Status(host, now),
            host.Login, LastUsedText(host.LastConnected, now), available, host, null);

    private static string Status(SavedHost host, DateTimeOffset now) =>
        string.Format(CultureInfo.CurrentCulture, Strings.LauncherStatus, host.User, LastUsedText(host.LastConnected, now));

    private static MacCard Discovered(NearbyMac mac, MacCardKind kind, IReadOnlyList<SavedHost> saved, DateTimeOffset now)
    {
        var (host, prefillUser) = HostStore.SelectDiscoveryLogin(saved, mac);
        string status = host is null ? mac.Address : Status(host, now);
        return new(kind, mac.Name, status, mac.Details, host is null ? "—" : LastUsedText(host.LastConnected, now),
            true, host, mac, prefillUser);
    }

    // A saved card also matches the name and address discovery found it under, since All Macs shows no other card for it.
    private static bool Matches(MacCard card, string search, IReadOnlyList<NearbyMac> found)
    {
        search = search.Trim();
        bool Has(string text) => text.Contains(search, StringComparison.CurrentCultureIgnoreCase);
        return search.Length == 0 || Has(card.Title) || Has(card.Address) ||
            card is { Mac: null, Host: { } host } && found.Any(m => Opens(host, m) && (Has(m.Name) || Has(m.Details)));
    }

    public static string LastUsedText(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        int days = now.ToLocalTime().Date.Subtract(local.Date).Days;
        var culture = AppLanguage.DateCulture;
        return days switch
        {
            <= 0 => string.Format(culture, Strings.LauncherToday, local.ToString("t", culture)),
            1 => Strings.LauncherYesterday,
            < 7 => culture.DateTimeFormat.GetDayName(local.DayOfWeek),
            _ => local.ToString("d", culture),
        };
    }
}
