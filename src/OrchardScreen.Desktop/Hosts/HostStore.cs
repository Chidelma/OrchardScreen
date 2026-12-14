using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrchardScreen.Client.Discovery;

namespace OrchardScreen.Desktop.Hosts;

/// <summary>A Mac the user has connected to. Each app keeps passwords in its platform credential store.</summary>
public sealed record SavedHost(string Host, int Port, string User, DateTimeOffset LastConnected, string? Name = null)
{
    [JsonIgnore] public string Address => Port == 5900 ? Host : Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    [JsonIgnore] public string DisplayName => string.IsNullOrEmpty(Name) ? Address : Name;
    [JsonIgnore] public string Login => $"{User}@{Address}";
    [JsonIgnore] public string Key => $"{User}@{Host}:{Port}";
}

[JsonSerializable(typeof(List<SavedHost>))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class HostJson : JsonSerializerContext;

/// <summary>Recent connections in hosts.json in the local app data folder (%LOCALAPPDATA%\OrchardScreen on Windows, ~/.local/share/OrchardScreen on Linux), newest first.</summary>
public static class HostStore
{
    private static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrchardScreen", "hosts.json");

    public static List<SavedHost> Load()
    {
        if (!File.Exists(Path)) return [];
        using var file = File.OpenRead(Path);
        return [.. (JsonSerializer.Deserialize(file, HostJson.Default.ListSavedHost) ?? [])
            .OrderByDescending(h => h.LastConnected)];
    }

    public static void Remember(SavedHost host) =>
        Save([host, .. Load().Where(h => h.Key != host.Key)]);

    // A card fills in the Mac's address, so that's what a login made from a card saves. An address can change hands,
    // so a login saved by address opens only while the Mac has the name it reported when the login was saved, and the
    // address is still this Mac's: on the card, or a Tailscale address, which stays with its device. The same Mac's
    // other network gives only the user name.
    internal static (SavedHost? Open, string? PrefillUser) SelectDiscoveryLogin(IEnumerable<SavedHost> saved, NearbyMac mac)
    {
        var sameName = saved.Where(h => h.Port == mac.Port && h.Name?.Trim() is { Length: > 0 } name && name == mac.Name.Trim()).ToList();
        var open = FindSaved(saved, mac, includeAddresses: false) ?? FindSaved(sameName, mac) ??
            sameName.Where(h => IPAddress.TryParse(h.Host.TrimEnd('.'), out var ip) && IsTailscale(ip)).MaxBy(h => h.LastConnected);
        if (open is not null) return (open, null);
        return (null, FindSaved(saved, mac)?.User ?? sameName.MaxBy(h => h.LastConnected)?.User);
    }

    // Tailscale gives each device a fixed IPv4 address in 100.64.0.0/10.
    private static bool IsTailscale(IPAddress ip) =>
        ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.GetAddressBytes() is [100, >= 64 and < 128, ..];

    public static SavedHost? FindSaved(IEnumerable<SavedHost> saved, NearbyMac mac, bool includeAddresses = true)
    {
        string name = mac.HostName.TrimEnd('.');
        return saved.Where(h => h.Port == mac.Port && (IPAddress.TryParse(h.Host.TrimEnd('.'), out var ip)
                ? includeAddresses && mac.Addresses.Contains(ip)
                : name.Equals(h.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
            .MaxBy(h => h.LastConnected);
    }

    public static void Forget(SavedHost host) => Save([.. Load().Where(h => h.Key != host.Key)]);

    private static void Save(List<SavedHost> hosts)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        File.WriteAllText(Path, JsonSerializer.Serialize(hosts, HostJson.Default.ListSavedHost));
    }

    /// <summary>Parses "host", "host:port", "[v6]" or "[v6]:port", optionally as a vnc:// URL,
    /// which is how macOS shows the address under Screen Sharing.</summary>
    public static bool TryParseAddress(string text, out string host, out int port)
    {
        text = text.Trim();
        if (text.StartsWith("vnc://", StringComparison.OrdinalIgnoreCase)) text = text[6..].TrimEnd('/');
        host = text;
        port = 5900;
        if (text.StartsWith('['))
        {
            int end = text.IndexOf(']');
            if (end < 2) return false;
            host = text[1..end];
            string rest = text[(end + 1)..];
            return rest.Length == 0 || rest[0] == ':' && int.TryParse(rest[1..], out port) && port is > 0 and < 65536;
        }
        int colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            host = text[..colon];
            if (!int.TryParse(text[(colon + 1)..], out port) || port is <= 0 or >= 65536) return false;
        }
        return host.Length > 0 && !host.Contains(' ');
    }
}
