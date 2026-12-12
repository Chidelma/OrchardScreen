using System.Globalization;
using OrchardScreen.Client.Discovery;

namespace OrchardScreen.Viewer.Hosts;

/// <summary>The launcher's side menu: every Mac in sections, or the Macs of one kind.</summary>
public enum LauncherPage { All, Recent, Nearby, Tailscale }

/// <summary>Where a card's Mac comes from.</summary>
public enum MacCardKind { Recent, Nearby, Tailscale }

/// <summary>One Mac in the launcher's gallery or list. A card with a saved login opens it; one without fills the
/// sign-in dialog from <see cref="Mac"/>. <see cref="Available"/>: the last discovery round found the Mac.</summary>
public sealed record MacCard(MacCardKind Kind, string Title, string Status, string Address, string LastUsed,
    bool Available, SavedHost? Host, NearbyMac? Mac, string? PicturePath)
{
    public bool HasPicture => PicturePath is not null;
    public bool HasNoPicture => PicturePath is null;
    public bool Unavailable => !Available;

    /// <summary>Tells the cards of one page apart; a Mac can be both a Recent and a Nearby card.</summary>
    public string Id => $"{Kind}|{Host?.Key}|{Mac?.Name}|{Mac?.HostName}|{Mac?.Port}";
}

/// <summary>A titled run of cards. The header is empty when a page shows a single kind.</summary>
public sealed record MacGroup(string Header, List<MacCard> Cards);

/// <summary>Builds the launcher's cards from the saved logins and the latest discovery round.</summary>
public static class MacCatalog
{
    public static List<MacGroup> Groups(LauncherPage page, IReadOnlyList<SavedHost> saved, IReadOnlyList<NearbyMac> nearby,
        IReadOnlyList<NearbyMac> tailnet, string search, DateTimeOffset now, Func<SavedHost, string?> picture)
    {
        var found = nearby.Concat(tailnet).Select(m => HostStore.SelectDiscoveryLogin(saved, m).Open)
            .OfType<SavedHost>().Select(h => h.Key).ToHashSet();
        var recent = saved.Select(h => Saved(h, found.Contains(h.Key), now, picture)).ToList();
        var local = nearby.Select(m => Discovered(m, MacCardKind.Nearby, saved, now, picture)).ToList();
        var remote = tailnet.Select(m => Discovered(m, MacCardKind.Tailscale, saved, now, picture)).ToList();
        List<MacGroup> groups = page switch
        {
            LauncherPage.Recent => [new("", recent)],
            LauncherPage.Nearby => [new("", local)],
            LauncherPage.Tailscale => [new("", remote)],
            // A saved Mac that discovery finds shows in both places: Nearby must list every Mac it found.
            _ => [new("Recent", recent), new("Nearby", local), new("On Tailscale", remote)],
        };
        return [.. groups.Select(g => g with { Cards = [.. g.Cards.Where(c => Matches(c, search))] }).Where(g => g.Cards.Count > 0)];
    }

    public static string Title(LauncherPage page) => page switch
    {
        LauncherPage.Recent => "Recent",
        LauncherPage.Nearby => "Nearby",
        LauncherPage.Tailscale => "On Tailscale",
        _ => "All Macs",
    };

    /// <summary>What an empty page says, which depends on whether a search hid its cards.</summary>
    public static string Empty(LauncherPage page, bool searching) => searching ? "No Macs match your search." : page switch
    {
        LauncherPage.Recent => "Macs you connect to appear here.",
        LauncherPage.Nearby => "No Macs with Screen Sharing on were found on this network.",
        LauncherPage.Tailscale => "No Macs with Screen Sharing on were found on your tailnet.",
        _ => "Add a Mac to get started. On your Mac, turn on Screen Sharing in System Settings > General > Sharing.",
    };

    private static MacCard Saved(SavedHost host, bool available, DateTimeOffset now, Func<SavedHost, string?> picture) =>
        new(MacCardKind.Recent, host.DisplayName, available ? $"Available · {host.User}" : $"Last used {LastUsedText(host.LastConnected, now)}",
            host.Login, LastUsedText(host.LastConnected, now), available, host, null, picture(host));

    private static MacCard Discovered(NearbyMac mac, MacCardKind kind, IReadOnlyList<SavedHost> saved, DateTimeOffset now,
        Func<SavedHost, string?> picture)
    {
        var host = HostStore.SelectDiscoveryLogin(saved, mac).Open;
        string status = host is null ? "Screen Sharing on" : $"Available · {host.User}";
        return new(kind, mac.Name, status, mac.Details, host is null ? "Never" : LastUsedText(host.LastConnected, now),
            true, host, mac, host is null ? null : picture(host));
    }

    private static bool Matches(MacCard card, string search)
    {
        search = search.Trim();
        return search.Length == 0 || card.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
            card.Address.Contains(search, StringComparison.CurrentCultureIgnoreCase);
    }

    /// <summary>"Today, 13:10", "Yesterday", a weekday within the last week, else the date.</summary>
    public static string LastUsedText(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        int days = now.ToLocalTime().Date.Subtract(local.Date).Days;
        var culture = CultureInfo.CurrentCulture;
        return days switch
        {
            <= 0 => $"Today, {local.ToString("t", culture)}",
            1 => "Yesterday",
            < 7 => culture.DateTimeFormat.GetDayName(local.DayOfWeek),
            _ => local.ToString("d", culture),
        };
    }
}
