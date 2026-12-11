using System.Text.Json;
using System.Text.Json.Serialization;
using OrchardScreen.Client.Discovery;

namespace OrchardScreen.Viewer.Hosts;

/// <summary>A Mac the user has connected to. Each app keeps passwords in its platform credential store.</summary>
public sealed record SavedHost(string Host, int Port, string User, DateTimeOffset LastConnected, string? Name = null)
{
    [JsonIgnore] public string Address => Port == 5900 ? Host : $"{Host}:{Port}";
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

    /// <summary>The most recent saved login for a Mac found nearby, matched by its host name or any of its
    /// addresses, since the user may have typed either.</summary>
    public static SavedHost? FindSaved(IEnumerable<SavedHost> saved, NearbyMac mac) =>
        saved.Where(h => h.Port == mac.Port && Names(mac).Contains(h.Host.TrimEnd('.'), StringComparer.OrdinalIgnoreCase))
            .MaxBy(h => h.LastConnected);

    private static string[] Names(NearbyMac mac) =>
        [mac.HostName.TrimEnd('.'), .. mac.Addresses.Select(a => a.ToString())];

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
