using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace OrchardScreen.Client.Discovery;

/// <summary>The part of <c>tailscale status --json</c> that finding Macs needs.</summary>
internal static class TailscaleStatus
{
    internal sealed record Peer(string HostName, string DnsName, string Os, bool Online, IReadOnlyList<IPAddress> Addresses);

    /// <summary>The tailnet's other devices, or null when Tailscale isn't connected.
    /// Throws <see cref="JsonException"/> for output that isn't JSON.</summary>
    internal static IReadOnlyList<Peer>? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Text(root, "BackendState") != "Running") return null;
        if (!root.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object) return [];
        var result = new List<Peer>();
        foreach (var entry in peers.EnumerateObject())
        {
            var peer = entry.Value;
            if (peer.ValueKind != JsonValueKind.Object) continue;
            var addresses = new List<IPAddress>();
            if (peer.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array)
                foreach (var ip in ips.EnumerateArray())
                    if (ip.ValueKind == JsonValueKind.String && IPAddress.TryParse(ip.GetString(), out var address)) addresses.Add(address);
            bool online = peer.TryGetProperty("Online", out var flag) && flag.ValueKind == JsonValueKind.True;
            result.Add(new(Text(peer, "HostName") ?? "", Text(peer, "DNSName") ?? "", Text(peer, "OS") ?? "", online, addresses));
        }
        return result;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Lists the Macs on the PC's tailnet that have Screen Sharing on: online macOS peers from the Tailscale
/// command line that accept a connection on port 5900. Without Tailscale, or while it's disconnected, the list is
/// empty. Tailscale peers don't announce themselves, so the list refreshes every <see cref="Interval"/>.</summary>
public sealed class TailscaleMacFinder
{
    private const int ScreenSharingPort = 5900;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5), ProbeTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly Func<CancellationToken, Task<string?>> status;
    private readonly Func<IPAddress, int, CancellationToken, Task<bool>> probe;
    private readonly Lock gate = new();
    private IReadOnlyList<NearbyMac> macs = [];

    /// <summary>Raised on a thread pool thread whenever the list changes. Handlers should read <see cref="Macs"/>.</summary>
    public event Action<IReadOnlyList<NearbyMac>>? Changed;

    public IReadOnlyList<NearbyMac> Macs { get { lock (gate) return macs; } }

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    public TailscaleMacFinder() : this(ReadStatusAsync, ProbeAsync) { }

    internal TailscaleMacFinder(Func<CancellationToken, Task<string?>> status, Func<IPAddress, int, CancellationToken, Task<bool>> probe)
    {
        this.status = status;
        this.probe = probe;
    }

    /// <summary>Refreshes until cancelled; it can run again after that.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await RefreshAsync(ct);
                await Task.Delay(Interval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Lists the Macs once, e.g. for the command line.</summary>
    public static async Task<IReadOnlyList<NearbyMac>> FindAsync(CancellationToken ct)
    {
        var finder = new TailscaleMacFinder();
        await finder.RefreshAsync(ct);
        return finder.Macs;
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        IReadOnlyList<TailscaleStatus.Peer>? peers;
        try { peers = await status(ct) is { } json ? TailscaleStatus.Parse(json) : null; }
        catch (JsonException) { peers = null; }
        var candidates = (peers ?? []).Where(p => p.Online && p.Os == "macOS" && p.HostName.Length > 0 &&
            p.Addresses.Any(a => a.AddressFamily == AddressFamily.InterNetwork)).ToList();
        var reachable = await Task.WhenAll(candidates.Select(p =>
            probe(p.Addresses.First(a => a.AddressFamily == AddressFamily.InterNetwork), ScreenSharingPort, ct)));
        var found = candidates.Where((_, i) => reachable[i])
            .Select(p => new NearbyMac(p.HostName, p.DnsName.TrimEnd('.') is { Length: > 0 } name ? name : p.HostName,
                ScreenSharingPort, [.. p.Addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)],
                NearbySource.Tailscale))
            .OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        lock (gate)
        {
            if (found.Select(Signature).SequenceEqual(macs.Select(Signature))) return;
            macs = found;
        }
        Changed?.Invoke(found);
    }

    private static string Signature(NearbyMac mac) => $"{mac.Name}|{mac.HostName}|{string.Join(',', mac.Addresses)}";

    /// <summary>The Tailscale Macs that aren't already on the local network list, where the direct path is faster.
    /// A Mac matches by its host name or by any shared address.</summary>
    public static IReadOnlyList<NearbyMac> Without(IReadOnlyList<NearbyMac> tailscale, IReadOnlyList<NearbyMac> nearby)
    {
        static string Label(string host) => host.Split('.')[0];
        var names = nearby.Select(m => Label(m.HostName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addresses = nearby.SelectMany(m => m.Addresses).ToHashSet();
        return [.. tailscale.Where(m => !names.Contains(Label(m.HostName)) && !names.Contains(m.Name) && !m.Addresses.Any(addresses.Contains))];
    }

    /// <summary>Runs the Tailscale command line, with arguments as a list and no shell; null without Tailscale.</summary>
    private static async Task<string?> ReadStatusAsync(CancellationToken ct)
    {
        if (FindCommand() is not { } command) return null;
        var start = new ProcessStartInfo(command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("status");
        start.ArgumentList.Add("--json");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CommandTimeout);
        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            _ = process.StandardError.ReadToEndAsync(limit.Token);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                process.Kill();
                throw;
            }
            return process.ExitCode == 0 ? await output : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    /// <summary>The Tailscale command line: on PATH, or where each platform's installer puts it.</summary>
    internal static string? FindCommand()
    {
        string name = OperatingSystem.IsWindows() ? "tailscale.exe" : "tailscale";
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, name));
        string[] installed = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe")]
            : OperatingSystem.IsMacOS() ? ["/Applications/Tailscale.app/Contents/MacOS/Tailscale"] : [];
        return onPath.Concat(installed).FirstOrDefault(File.Exists);
    }

    private static async Task<bool> ProbeAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ProbeTimeout);
        using var client = new TcpClient(address.AddressFamily);
        try
        {
            await client.ConnectAsync(address, port, limit.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }
}
