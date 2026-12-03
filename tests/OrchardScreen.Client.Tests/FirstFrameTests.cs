using System.Net;
using System.Net.Sockets;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

public class FirstFrameTests
{
    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachUpdateRequestsTheNextFullUntilPixelsArriveThenIncremental(bool pixelsInFirstUpdate)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var connection = new TcpClient();
        await connection.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();

        var rekey = new byte[36];
        rekey[3] = 1;
        using var serverRecords = new RecordLayer(new byte[16]);
        serverRecords.Install(rekey);
        // ServerInit (2 x 1, 32bpp, empty name), followed by the initial rekey.
        byte[] init = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000000");
        byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");
        byte[] deviceInfo = Convert.FromHexString("00000000000000000000045600020102");
        byte[] keysyms = Convert.FromHexString("0000000000000000000004530014000100041008FD001008FD011008FD021008FD03");
        byte[] pixels = Convert.FromHexString("0000000000020001000000003322110066554400");
        byte[] first = pixelsInFirstUpdate ? [0,0,0,3, ..deviceInfo, ..keysyms, ..pixels] : [0,0,0,1, ..deviceInfo];
        byte[] second = [0,0,0,1, ..deviceInfo];
        byte[] bootstrap = [..init, ..rekeyHeader, ..rekey];
        await stream.WriteAsync(bootstrap, ct);
        await stream.WriteAsync(serverRecords.Encrypt(first), ct);
        await stream.WriteAsync(serverRecords.Encrypt(second), ct);

        await using var session = new RfbSession(new("localhost", "fixture", LogicalWidth: 3840, LogicalHeight: 2160));
        await session.Initialize(new Transport(connection.GetStream(), null), new RecordLayer(new byte[16]), ct);
        await session.ReadMessageAsync(ct);
        await session.ReadMessageAsync(ct);
        Assert.Equal(pixelsInFirstUpdate, session.Framebuffer.IsComplete);
        connection.Client.Shutdown(SocketShutdown.Send);

        byte[] prelude = new byte[87];
        await stream.ReadExactlyAsync(prelude, ct);
        Assert.Equal((byte[])[.. Messages.ClientInit, .. Messages.ViewerInfo(), .. Messages.Encryption1, .. Messages.Encryption2], prelude);
        var responses = new List<byte[]>();
        byte[] prefix = new byte[2];
        while (await stream.ReadAsync(prefix.AsMemory(0, 1), ct) > 0)
        {
            await stream.ReadExactlyAsync(prefix.AsMemory(1), ct);
            byte[] ciphertext = new byte[Wire.U16(prefix)];
            await stream.ReadExactlyAsync(ciphertext, ct);
            responses.Add(serverRecords.Decrypt(ciphertext));
        }
        Assert.Equal(6, responses.Count);
        // Request the selected mode, but keep polling the 2×1 framebuffer the server actually supplied.
        Assert.Equal(Messages.DisplayConfiguration(new Messages.Mode(3840, 2160, 3840, 2160)), responses[0]);
        Assert.Equal(0x02, responses[1][0]);
        Assert.Equal("03000000000000020001", Convert.ToHexString(responses[2]));
        Assert.Equal("09000001FFFFFFFF0000000000020001", Convert.ToHexString(responses[3]));
        string next = pixelsInFirstUpdate ? "03010000000000020001" : "03000000000000020001";
        Assert.Equal(next, Convert.ToHexString(responses[4]));
        Assert.Equal(next, Convert.ToHexString(responses[5]));
    }

    [Fact(Timeout = 5000)]
    public async Task OnceCompleteTheNextRequestGoesOutBeforeTheRectanglesAreRead()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var connection = new TcpClient();
        await connection.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();

        var rekey = new byte[36];
        rekey[3] = 1;
        using var serverRecords = new RecordLayer(new byte[16]);
        serverRecords.Install(rekey);
        byte[] init = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000000");
        byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");
        byte[] pixels = Convert.FromHexString("0000000000020001000000003322110066554400");
        byte[] bootstrap = [..init, ..rekeyHeader, ..rekey];
        await stream.WriteAsync(bootstrap, ct);
        await stream.WriteAsync(serverRecords.Encrypt([0, 0, 0, 1, ..pixels]), ct);
        // The second update's header arrives; its rectangle is held back.
        await stream.WriteAsync(serverRecords.Encrypt([0, 0, 0, 1]), ct);

        await using var session = new RfbSession(new("localhost", "fixture"));
        await session.Initialize(new Transport(connection.GetStream(), null), new RecordLayer(new byte[16]), ct);
        await session.ReadMessageAsync(ct);
        var second = session.ReadMessageAsync(ct);

        await stream.ReadExactlyAsync(new byte[87], ct);
        async Task<byte[]> Next()
        {
            byte[] prefix = new byte[2];
            await stream.ReadExactlyAsync(prefix, ct);
            byte[] ciphertext = new byte[Wire.U16(prefix)];
            await stream.ReadExactlyAsync(ciphertext, ct);
            return serverRecords.Decrypt(ciphertext);
        }
        for (int i = 0; i < 4; i++) await Next(); // 0x1d, 0x02, full request, 0x09
        Assert.Equal("03010000000000020001", Convert.ToHexString(await Next()));
        Assert.Equal("03010000000000020001", Convert.ToHexString(await Next()));
        Assert.False(second.IsCompleted);

        await stream.WriteAsync(serverRecords.Encrypt(pixels), ct);
        await second;
        Assert.True(session.Framebuffer.IsComplete);
    }
}
