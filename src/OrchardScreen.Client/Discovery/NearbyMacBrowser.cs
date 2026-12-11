using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using static OrchardScreen.Client.Discovery.DnsMessage;

namespace OrchardScreen.Client.Discovery;

/// <summary>Where a Mac was found: announcing itself on the local network, or listed by Tailscale.</summary>
public enum NearbySource { LocalNetwork, Tailscale }

/// <summary>A Mac with Screen Sharing on: one that announces <c>_rfb._tcp</c> on the local network, or a Tailscale
/// peer that answers on the Screen Sharing port.</summary>
public sealed record NearbyMac(string Name, string HostName, int Port, IReadOnlyList<IPAddress> Addresses,
    NearbySource Source = NearbySource.LocalNetwork)
{
    public IReadOnlyList<string> Txt { get; init; } = [];

    /// <summary>What to connect to: an IPv4 address when known, since <c>.local</c> names don't resolve on every
    /// PC (Linux needs nss-mdns), else the host name. Includes the port when it isn't 5900.</summary>
    public string Address
    {
        get
        {
            string host = Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? HostName;
            return Port == 5900 ? host : $"{host}:{Port}";
        }
    }

    public string Details
    {
        get
        {
            string details = Addresses.Count > 0 && Address != HostName ? $"{HostName} · {Address}" : HostName;
            return Source == NearbySource.Tailscale ? $"{details} · Tailscale" : details;
        }
    }
}

public static class NearbyMacBrowser
{
    internal static readonly string[] ServiceType = ["_rfb", "_tcp", "local"];
    // 1.5 seconds leaves room for delayed multicast responses and two unicast resolution steps on Wi-Fi.
    public static readonly TimeSpan AnswerWindow = TimeSpan.FromMilliseconds(1500);

    public static async Task<IReadOnlyList<NearbyMac>> BrowseAsync(TimeSpan duration, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<UnicastIPAddressInformation> links;
        try { links = MdnsTransport.Interfaces(); }
        catch (NetworkInformationException) { return []; }
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(duration);
        var results = await Task.WhenAll(links.Select(link => MdnsTransport.BrowseAsync(link.Address, link.IPv4Mask, window.Token)));
        ct.ThrowIfCancellationRequested();
        var networks = links.Select(link => (link.Address, link.IPv4Mask)).ToList();
        return results.SelectMany(macs => macs)
            .GroupBy(mac => (mac.Name.ToUpperInvariant(), mac.HostName.ToUpperInvariant(), mac.Port))
            .Select(group => group.First() with
            {
                Txt = group.Select(mac => mac.Txt).FirstOrDefault(txt => txt.Count > 0) ?? [],
                Addresses = group.SelectMany(mac => mac.Addresses).Distinct().OrderBy(ip => Rank(ip, networks))
                    .ThenBy(ip => ip.ToString(), StringComparer.Ordinal).ToArray()
            })
            .OrderBy(mac => mac.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // A Mac can advertise bridge and VM addresses too. Prefer an address on one of our networks.
    internal static int Rank(IPAddress address, IReadOnlyList<(IPAddress Address, IPAddress Mask)> networks)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return 3;
        if (networks.Any(network => OnLink(address, network.Address, network.Mask))) return 0;
        return address.GetAddressBytes() is [169, 254, ..] ? 2 : 1;
    }

    /// <summary>Whether an IPv4 address is in the subnet of a local interface address.</summary>
    internal static bool OnLink(IPAddress address, IPAddress local, IPAddress mask)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || local.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] ip = address.GetAddressBytes(), host = local.GetAddressBytes(), bits = mask.GetAddressBytes();
        return bits.Any(b => b != 0) && Enumerable.Range(0, 4).All(i => (ip[i] & bits[i]) == (host[i] & bits[i]));
    }
}

/// <summary>Questions and their related records on one link during a single answer window.</summary>
internal sealed class MdnsRound
{
    private readonly Dictionary<ushort, Question> pending = [];
    private readonly HashSet<(string Name, ushort Type)> asked = [];
    private readonly Dictionary<string, Service> instances = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<IPAddress>> addresses = new(StringComparer.OrdinalIgnoreCase);

    internal byte[] ServiceQuery() => Ask(new(NearbyMacBrowser.ServiceType, Ptr));

    private byte[] Ask(Question question)
    {
        ushort id;
        do { id = (ushort)RandomNumberGenerator.GetInt32(1, 65536); } while (!pending.TryAdd(id, question));
        return Query(id, question);
    }

    internal List<byte[]> Receive(int sourcePort, ReadOnlySpan<byte> packet)
    {
        if (sourcePort != MdnsTransport.ResponderPort || packet.Length < 2 ||
            !pending.TryGetValue(BinaryPrimitives.ReadUInt16BigEndian(packet), out var question)) return [];
        IReadOnlyList<Answer> records;
        try { records = ParseResponse(packet, question); }
        catch (FormatException) { return []; }
        if (records.Count == 0) return [];

        // Follow only the chain rooted in this particular answer, even when the additional section
        // includes records belonging to other services or hosts.
        var followups = new List<byte[]>();
        if (question.Type == Ptr)
        {
            foreach (var ptr in records.OfType<PtrAnswer>())
            {
                if (ptr.Target.Length != question.Name.Length + 1 || !SameName(ptr.Target[1..], question.Name)) continue;
                ResolveService(ptr.Target, records, followups);
            }
        }
        else if (question.Type == Srv) ResolveService(question.Name, records, followups);
        else ResolveAddresses(question.Name, records, followups);
        return followups;
    }

    private sealed class Service(string name)
    {
        internal string Name { get; } = name;
        internal SrvAnswer? Location;
        internal string[] Txt = [];
    }

    private void ResolveService(string[] name, IReadOnlyList<Answer> records, List<byte[]> followups)
    {
        string key = Key(name);
        if (!instances.TryGetValue(key, out var service))
        {
            if (instances.Count >= 256) return;
            instances[key] = service = new(name[0]);
        }

        foreach (var record in records.Where(r => SameName(r.Name, name)))
        {
            if (record is TxtAnswer txt) service.Txt = txt.Entries;
            if (record is SrvAnswer { Port: > 0, Target.Length: > 0 } srv) service.Location ??= srv;
        }

        if (service.Location is { } location) ResolveAddresses(location.Target, records, followups);
        else AskOnce(name, Srv, followups);
    }

    private void ResolveAddresses(string[] host, IReadOnlyList<Answer> records, List<byte[]> followups)
    {
        string key = Key(host);
        if (!addresses.TryGetValue(key, out var ips)) addresses[key] = ips = [];
        foreach (var address in records.OfType<AddressAnswer>().Where(a => SameName(a.Name, host))) ips.Add(address.Address);
        if (!ips.Any(ip => ip.AddressFamily == AddressFamily.InterNetwork)) AskOnce(host, A, followups);
    }

    private void AskOnce(string[] name, ushort type, List<byte[]> followups)
    {
        if (asked.Add((Key(name).ToUpperInvariant(), type))) followups.Add(Ask(new(name, type)));
    }

    private static string Key(string[] name) => string.Join('\0', name);

    internal IReadOnlyList<NearbyMac> Macs()
    {
        var macs = new List<NearbyMac>();
        foreach (var service in instances.Values)
            if (service.Location is { } srv)
                macs.Add(new(service.Name, Display(srv.Target), srv.Port, [.. addresses[Key(srv.Target)]]) { Txt = service.Txt });
        return macs;
    }
}
