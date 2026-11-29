using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RfbDesk.Protocol.Tests;

public class MediaNegotiationTests
{
    [Theory(Timeout = 5000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnnouncementNegotiatesOnceOnTheTcpAddressWhenMediaIsEnabled(bool enabled, bool hasPorts)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var session = new RfbSession(new("127.0.0.1", "fixture", ((IPEndPoint)listener.LocalEndpoint).Port, Media: enabled));
        var connecting = session.ConnectAsync(_ => ValueTask.FromResult<string?>("fixture"), ct);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();
        using var rsa = RSA.Create(2048);
        var wrap = await new Type33Server("fixture", "fixture", rsa, 1000).Accept(stream, ct);
        Assert.Equal(Messages.ClientInit, await Type33Server.Read(stream, 1, ct));
        var rekey = Relay.RekeyBody(wrap);
        byte[] init = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000000");
        byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");
        await stream.WriteAsync((byte[])[.. init, .. rekeyHeader, .. rekey], ct);
        Assert.Equal((byte[])[.. Messages.Encryption1, .. Messages.Encryption2], await Type33Server.Read(stream, 20, ct));
        using var records = new RecordLayer(wrap);
        records.Install(rekey);
        async Task<byte[]> Next()
        {
            int length = Wire.U16(await Type33Server.Read(stream, 2, ct));
            return records.Decrypt(await Type33Server.Read(stream, length, ct));
        }
        await connecting;
        Assert.Equal(0x1d, (await Next())[0]);
        Assert.Equal(Messages.SetEncodings(enabled ? [0x3f2, .. Messages.Encodings] : Messages.Encodings), await Next());
        Assert.Equal(3, (await Next())[0]);
        Assert.Equal(9, (await Next())[0]);
        Assert.Null(session.Media);

        int starts = 0;
        session.MediaStarted += media =>
        {
            Assert.Same(media, session.Media);
            Assert.Equal(hasPorts ? MediaState.Negotiating : MediaState.Unavailable, media.State);
            starts++;
        };
        byte[] announcement = hasPorts ? new byte[36] : Convert.FromHexString("00030001000000000000000100000001");
        if (hasPorts)
        {
            // Select two distinct ephemeral ports for the announcement on this loopback host.
            using var audio = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var video = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Wire.Put16(announcement, 0, 1);
            Wire.Put16(announcement, 2, 1);
            Wire.Put16(announcement, 8, ((IPEndPoint)audio.Client.LocalEndPoint!).Port);
            Wire.Put16(announcement, 14, ((IPEndPoint)video.Client.LocalEndPoint!).Port);
        }
        async Task Update(byte[] payload)
        {
            byte[] rectangle = [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0xf2, 0, (byte)payload.Length, .. payload];
            await stream.WriteAsync(records.Encrypt(rectangle), ct);
            await session.ReadMessageAsync(ct);
        }
        await Update(announcement);
        if (hasPorts)
        {
            var media = Assert.IsType<MediaSession>(session.Media);
            Assert.Equal(0x1c, (await Next())[0]);
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, Wire.U16(announcement, 8)), media.LocalAudioEndPoint);
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, Wire.U16(announcement, 14)), media.LocalVideoEndPoint);
        }
        Assert.Equal(3, (await Next())[0]);
        await Update(announcement);
        Assert.Equal(3, (await Next())[0]);
        await Update([0, 2, 0, 2, .. new byte[14]]);
        Assert.Equal(3, (await Next())[0]);
        Assert.Equal(enabled ? 1 : 0, starts);
        if (enabled)
        {
            var media = Assert.IsType<MediaSession>(session.Media);
            Assert.Equal(hasPorts ? MediaState.Active : MediaState.Unavailable, media.State);
            await session.DisposeAsync();
            await media.Video.Completion.WaitAsync(ct);
        }
        else Assert.Null(session.Media);
    }
}
