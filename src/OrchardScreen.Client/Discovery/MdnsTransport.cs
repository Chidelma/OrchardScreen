using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OrchardScreen.Client.Discovery;

/// <summary>Sends multicast DNS queries on every IPv4 interface and receives the answers.
/// It shares port 5353 with the system's responder (mDNSResponder, Avahi, Windows DNS Client), so answers arrive
/// as multicast, which local firewalls allow for mDNS. If the port can't be shared, it falls back to one-shot
/// queries from a private port (RFC 6762 section 5.1), which responders answer by unicast.</summary>
internal sealed class MdnsTransport : IDisposable
{
    internal static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);
    private const int MaxPacket = 9000;

    private readonly Socket[] sockets;
    private readonly IReadOnlyList<(Socket Socket, IPAddress? Interface, IPEndPoint Destination)> routes;

    /// <summary>True when the transport shares port 5353; false for one-shot queries.</summary>
    internal bool Shared { get; }

    private MdnsTransport(Socket[] sockets, IReadOnlyList<(Socket, IPAddress?, IPEndPoint)> routes, bool shared)
    {
        this.sockets = sockets;
        this.routes = routes;
        Shared = shared;
    }

    internal static MdnsTransport Open()
    {
        var interfaces = MulticastInterfaces();
        return OpenShared(interfaces) ?? OpenOneShot(interfaces);
    }

    /// <summary>Sends to one responder from a private port, as a one-shot query does; for tests.</summary>
    internal static MdnsTransport ForResponder(IPEndPoint responder)
    {
        var socket = new Socket(responder.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(responder.Address, 0));
        return new([socket], [(socket, null, responder)], shared: false);
    }

    internal async Task SendAsync(byte[] message, CancellationToken ct)
    {
        foreach (var (socket, address, destination) in routes)
        {
            try
            {
                if (address is not null && Shared)
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                await socket.SendToAsync(message, SocketFlags.None, destination, ct);
            }
            // An interface can go down between enumeration and send; the others still get the query.
            catch (SocketException) { }
        }
    }

    /// <summary>Calls <paramref name="received"/> for every datagram until cancelled or disposed.</summary>
    internal Task ReceiveAsync(Action<ReadOnlyMemory<byte>> received, CancellationToken ct) =>
        Task.WhenAll(sockets.Select(socket => ReceiveAsync(socket, received, ct)));

    private static async Task ReceiveAsync(Socket socket, Action<ReadOnlyMemory<byte>> received, CancellationToken ct)
    {
        var buffer = new byte[MaxPacket];
        var any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
                received(buffer.AsMemory(0, result.ReceivedBytes));
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            // Windows reports an ICMP port-unreachable for an earlier send as a reset on the next receive.
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize) { }
            catch (SocketException) { return; }
        }
    }

    private static MdnsTransport? OpenShared(IReadOnlyList<IPAddress> interfaces)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = false;
            // On Linux and macOS this also sets SO_REUSEPORT, which the system responders use.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, Group.Port));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            var joined = new List<(Socket, IPAddress?, IPEndPoint)>();
            foreach (var address in interfaces)
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group.Address, address));
                    joined.Add((socket, address, Group));
                }
                catch (SocketException) { }
            }
            if (joined.Count > 0 || interfaces.Count == 0) return new([socket], joined, shared: true);
        }
        catch (SocketException) { }
        socket.Dispose();
        return null;
    }

    private static MdnsTransport OpenOneShot(IReadOnlyList<IPAddress> interfaces)
    {
        var sockets = new List<Socket>();
        var routes = new List<(Socket, IPAddress?, IPEndPoint)>();
        foreach (var address in interfaces)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(address, 0));
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                sockets.Add(socket);
                routes.Add((socket, address, Group));
            }
            catch (SocketException) { socket.Dispose(); }
        }
        return new([.. sockets], routes, shared: false);
    }

    /// <summary>The IPv4 address of each interface that is up and can multicast. Tunnels such as Tailscale
    /// don't carry multicast, so they drop out here.</summary>
    internal static IReadOnlyList<IPAddress> MulticastInterfaces()
    {
        var addresses = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !nic.SupportsMulticast ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                var address = nic.GetIPProperties().UnicastAddresses
                    .Select(u => u.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (address is not null) addresses.Add(address);
            }
            catch (NetworkInformationException) { }
        }
        return addresses;
    }

    /// <summary>The PC's own IPv4 networks, as (address, mask) pairs, to prefer a Mac's address that is reachable.</summary>
    internal static IReadOnlyList<(IPAddress Address, IPAddress Mask)> LocalNetworks()
    {
        var networks = new List<(IPAddress, IPAddress)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && unicast.IPv4Mask is { } mask)
                        networks.Add((unicast.Address, mask));
            }
            catch (NetworkInformationException) { }
        }
        return networks;
    }

    public void Dispose()
    {
        foreach (var socket in sockets) socket.Dispose();
    }
}
