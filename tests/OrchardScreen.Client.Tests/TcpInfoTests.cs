using System.Net;
using System.Net.Sockets;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class TcpInfoTests
{
    [Fact(Timeout = 5000)]
    public async Task ReadsTheControlSocketEstimateWhenSupported()
    {
        var token = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        await client.GetStream().WriteAsync(new byte[] { 42 }, token);
        await peer.GetStream().ReadExactlyAsync(new byte[1], token);

        Socket socket = client.Client;
        var rtt = WindowsTcpInfo.RoundTripTimeMs(socket);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
            Assert.InRange(Assert.IsType<double>(rtt), 0, 5000);
        else
            Assert.Null(rtt);

        client.Dispose();
        Assert.Null(WindowsTcpInfo.RoundTripTimeMs(socket));
    }
}
