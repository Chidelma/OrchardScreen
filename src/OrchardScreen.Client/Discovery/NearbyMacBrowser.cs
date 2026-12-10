using System.Net;
using System.Net.Sockets;
using static OrchardScreen.Client.Discovery.DnsMessage;

namespace OrchardScreen.Client.Discovery;

/// <summary>Where a Mac was found: announcing itself on the local network, or listed by Tailscale.</summary>
public enum NearbySource { LocalNetwork, Tailscale }

/// <summary>A Mac with Screen Sharing on: one that announces <c>_rfb._tcp</c> on the local network, or a Tailscale
/// peer that answers on the Screen Sharing port.</summary>
public sealed record NearbyMac(string Name, string HostName, int Port, IReadOnlyList<IPAddress> Addresses,
    NearbySource Source = NearbySource.LocalNetwork)
{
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

/// <summary>Finds Macs with Screen Sharing on, the way the Mac's Screen Sharing app lists them. Queries are
/// repeated, so a Mac that stops answering drops out after <see cref="StaleAfter"/>; a Mac that turns Screen
/// Sharing off says goodbye (TTL 0) and drops out at once.</summary>
public sealed class NearbyMacBrowser : IDisposable
{
    internal static readonly string[] ServiceType = ["_rfb", "_tcp", "local"];
    private const int MaxMacs = 256;

    private readonly MdnsTransport transport;
    private readonly TimeSpan first, interval;
    private readonly Func<DateTimeOffset> now;
    private readonly IReadOnlyList<(IPAddress Address, IPAddress Mask)> localNetworks;
    private readonly Lock gate = new();
    private readonly Dictionary<string, (string[] Name, DateTimeOffset Seen)> services = [];
    private readonly Dictionary<string, (int Port, string[] Target)> targets = [];
    private readonly Dictionary<string, Dictionary<IPAddress, DateTimeOffset>> addresses = [];
    private IReadOnlyList<NearbyMac> macs = [];
    private ushort nextId = (ushort)Random.Shared.Next(1, ushort.MaxValue);

    /// <summary>Raised on a thread pool thread whenever a Mac appears, changes or leaves. Handlers on another
    /// thread should read <see cref="Macs"/>, which is always the newest list.</summary>
    public event Action<IReadOnlyList<NearbyMac>>? Changed;

    /// <summary>A Mac that hasn't answered for this long is dropped.</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(25);

    public IReadOnlyList<NearbyMac> Macs { get { lock (gate) return macs; } }

    public NearbyMacBrowser() : this(MdnsTransport.Open(), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8),
        () => DateTimeOffset.UtcNow, MdnsTransport.LocalNetworks()) { }

    internal NearbyMacBrowser(MdnsTransport transport, TimeSpan first, TimeSpan interval, Func<DateTimeOffset> now,
        IReadOnlyList<(IPAddress Address, IPAddress Mask)> localNetworks)
    {
        this.transport = transport;
        this.first = first;
        this.interval = interval;
        this.now = now;
        this.localNetworks = localNetworks;
    }

    /// <summary>Browses until cancelled; it can run again after that. The first answers usually arrive within a
    /// second. The wait between queries doubles from one second, as RFC 6762 section 5.2 asks, up to the refresh
    /// interval that keeps the list current.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var receiving = transport.ReceiveAsync(Receive, ct);
        try
        {
            for (var wait = first; !ct.IsCancellationRequested; wait = wait * 2 < interval ? wait * 2 : interval)
            {
                await transport.SendAsync(NextQuery(), ct);
                await Task.Delay(wait, ct);
                Publish();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { await receiving; }
    }

    /// <summary>Browses for a fixed time and returns what was found, e.g. for the command line.</summary>
    public static async Task<IReadOnlyList<NearbyMac>> BrowseAsync(TimeSpan duration, CancellationToken ct)
    {
        using var browser = new NearbyMacBrowser();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(duration);
        await browser.RunAsync(stop.Token);
        ct.ThrowIfCancellationRequested();
        return browser.Macs;
    }

    /// <summary>The service query, plus follow-up questions for any record the answers left out.</summary>
    internal byte[] NextQuery()
    {
        var questions = new List<Question> { new(ServiceType, Ptr) };
        lock (gate)
        {
            foreach (var (key, service) in services)
            {
                if (!targets.TryGetValue(key, out var target)) questions.Add(new(service.Name, Srv));
                else if (!addresses.ContainsKey(DnsMessage.Key(target.Target))) questions.Add(new(target.Target, A));
            }
            return Query(transport.Shared ? (ushort)0 : nextId++, questions);
        }
    }

    internal void Receive(ReadOnlyMemory<byte> packet)
    {
        IReadOnlyList<Answer> records;
        try { records = ParseResponse(packet.Span); }
        catch (FormatException) { return; }
        if (records.Count == 0) return;
        var time = now();
        lock (gate)
        {
            foreach (var record in records) Apply(record, time);
        }
        Publish();
    }

    private void Apply(Answer record, DateTimeOffset time)
    {
        switch (record)
        {
            case PtrAnswer ptr when SameName(ptr.Name, ServiceType) && ptr.Target.Length == ServiceType.Length + 1 &&
                                    SameName(ptr.Target[1..], ServiceType):
                string key = DnsMessage.Key(ptr.Target);
                if (ptr.Ttl == TimeSpan.Zero) services.Remove(key);
                else if (services.Count < MaxMacs || services.ContainsKey(key)) services[key] = (ptr.Target, time);
                break;
            case SrvAnswer srv when IsService(srv.Name):
                string instance = DnsMessage.Key(srv.Name);
                if (srv.Ttl == TimeSpan.Zero) targets.Remove(instance);
                else if (srv.Port > 0 && srv.Target.Length > 0 && (targets.Count < MaxMacs || targets.ContainsKey(instance)))
                    targets[instance] = (srv.Port, srv.Target);
                break;
            case AddressAnswer address:
                string host = DnsMessage.Key(address.Name);
                if (!addresses.TryGetValue(host, out var known))
                {
                    if (address.Ttl == TimeSpan.Zero || addresses.Count >= MaxMacs * 4) break;
                    addresses[host] = known = [];
                }
                if (address.Ttl == TimeSpan.Zero) known.Remove(address.Address);
                else known[address.Address] = time + address.Ttl;
                if (known.Count == 0) addresses.Remove(host);
                break;
        }
    }

    private static bool IsService(string[] name) => name.Length == ServiceType.Length + 1 && SameName(name[1..], ServiceType);

    private static bool SameName(string[] a, string[] b) =>
        a.Length == b.Length && a.Zip(b).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));

    /// <summary>Drops stale Macs and expired addresses, then raises <see cref="Changed"/> if the list differs.</summary>
    internal void Publish()
    {
        IReadOnlyList<NearbyMac> current;
        lock (gate)
        {
            var time = now();
            foreach (var (key, service) in services.ToList())
                if (time - service.Seen > StaleAfter) services.Remove(key);
            foreach (var key in targets.Keys.Where(k => !services.ContainsKey(k)).ToList()) targets.Remove(key);
            foreach (var known in addresses.Values)
                foreach (var (address, expires) in known.ToList())
                    if (expires <= time) known.Remove(address);
            current = Snapshot();
            if (Same(current, macs)) return;
            macs = current;
        }
        Changed?.Invoke(current);
    }

    private List<NearbyMac> Snapshot()
    {
        var list = new List<NearbyMac>();
        foreach (var (key, service) in services)
        {
            if (!targets.TryGetValue(key, out var target)) continue;
            var ips = addresses.TryGetValue(DnsMessage.Key(target.Target), out var known)
                ? known.Keys.OrderBy(Rank).ThenBy(a => a.ToString(), StringComparer.Ordinal).ToArray()
                : [];
            list.Add(new(service.Name[0], Display(target.Target), target.Port, ips));
        }
        list.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        return list;
    }

    /// <summary>A Mac lists every interface's address, including ones only it can use (a Thunderbolt bridge,
    /// a VM network), so addresses on one of this PC's networks come first, then other IPv4, then IPv6.</summary>
    internal int Rank(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return 3;
        if (localNetworks.Any(n => SameNetwork(address, n.Address, n.Mask))) return 0;
        return address.GetAddressBytes() is [169, 254, ..] ? 2 : 1;
    }

    private static bool SameNetwork(IPAddress address, IPAddress local, IPAddress mask)
    {
        byte[] a = address.GetAddressBytes(), b = local.GetAddressBytes(), m = mask.GetAddressBytes();
        return a.Length == m.Length && b.Length == m.Length && !m.All(x => x == 0) &&
            Enumerable.Range(0, m.Length).All(i => (a[i] & m[i]) == (b[i] & m[i]));
    }

    private static bool Same(IReadOnlyList<NearbyMac> a, IReadOnlyList<NearbyMac> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Name == p.Second.Name && p.First.HostName == p.Second.HostName &&
            p.First.Port == p.Second.Port && p.First.Addresses.SequenceEqual(p.Second.Addresses));

    public void Dispose() => transport.Dispose();
}
