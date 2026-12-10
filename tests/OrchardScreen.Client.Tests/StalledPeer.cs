using System.Net;
using System.Net.Sockets;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

// A real loopback peer that completes setup and then never reads, so large writes fill the socket buffers.
internal sealed class StalledPeer(RfbSession session, Socket server, TcpListener listener) : IAsyncDisposable
{
    private static readonly byte[] Setup = Convert.FromHexString("010001002018000100FF00FF00FF10080000000000000000" +
        "0000000100000000000000000000044F" + new string('0', 72));

    internal RfbSession Session => session;

    internal static async Task<StalledPeer> Start(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        var server = await listener.AcceptSocketAsync(ct);
        server.ReceiveBufferSize = 4096;
        client.SendBufferSize = 4096;
        await server.SendAsync(Setup, ct);
        var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(client.GetStream(), null), new RecordLayer(new byte[16]), ct);
        return new(session, server, listener);
    }

    public async ValueTask DisposeAsync()
    {
        await session.DisposeAsync();
        server.Dispose();
        listener.Stop();
    }
}
