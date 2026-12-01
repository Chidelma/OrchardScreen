using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using OrchardScreen.Cli;

namespace OrchardScreen.Client.Tests;

public class MediaNegotiationTests
{
    /// <summary>A connected session on a 2×1 framebuffer whose startup messages have been read.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private TcpClient peer = null!;
        private NetworkStream stream = null!;
        private RecordLayer records = null!;
        private CancellationToken ct;
        public RfbSession Session { get; private set; } = null!;

        public static async Task<Fixture> Connect(bool media, CancellationToken ct)
        {
            var fixture = new Fixture { ct = ct };
            await fixture.Start(media);
            return fixture;
        }

        private async Task Start(bool media)
        {
            listener.Start();
            Session = new RfbSession(new("127.0.0.1", "fixture", ((IPEndPoint)listener.LocalEndpoint).Port, Media: media));
            var connecting = Session.ConnectAsync(_ => ValueTask.FromResult<string?>("fixture"), ct);
            peer = await listener.AcceptTcpClientAsync(ct);
            stream = peer.GetStream();
            using var rsa = RSA.Create(2048);
            var wrap = await new Type33Server("fixture", "fixture", rsa, 1000).Accept(stream, ct);
            Assert.Equal(Messages.ClientInit, await Type33Server.Read(stream, 1, ct));
            var rekey = Relay.RekeyBody(wrap);
            byte[] init = Convert.FromHexString("000200012018000100FF00FF00FF10080000000000000000");
            byte[] rekeyHeader = Convert.FromHexString("0000000100000000000000000000044F");
            await stream.WriteAsync((byte[])[.. init, .. rekeyHeader, .. rekey], ct);
            Assert.Equal((byte[])[.. Messages.Encryption1, .. Messages.Encryption2], await Type33Server.Read(stream, 20, ct));
            records = new RecordLayer(wrap);
            records.Install(rekey);
            await connecting;
            Assert.Equal(0x1d, (await Next())[0]);
            Assert.Equal(Messages.SetEncodings(media ? [0x3f2, .. Messages.Encodings] : Messages.Encodings), await Next());
            Assert.Equal(3, (await Next())[0]);
            Assert.Equal(9, (await Next())[0]);
            Assert.Null(Session.Media);
        }

        public async Task<byte[]> Next()
        {
            int length = Wire.U16(await Type33Server.Read(stream, 2, ct));
            return records.Decrypt(await Type33Server.Read(stream, length, ct));
        }

        /// <summary>Sends a one-rectangle FramebufferUpdate and lets the session read it.</summary>
        public async Task Update(uint encoding, byte[] payload)
        {
            byte[] rectangle = [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(encoding >> 24), (byte)(encoding >> 16),
                (byte)(encoding >> 8), (byte)encoding, 0, (byte)payload.Length, .. payload];
            await stream.WriteAsync(records.Encrypt(rectangle), ct);
            await Session.ReadMessageAsync(ct);
        }

        public Task Media(byte[] payload) => Update(0x3f2, payload);

        public async Task AssertNoQueuedRequests()
        {
            // A distinguishable record delimits the loopback peer's replies without a timeout.
            await Session.SendKeyAsync(0xffe1, false, ct);
            Assert.Equal(Messages.KeyEvent(0xffe1, false), await Next());
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            records?.Dispose();
            peer?.Dispose();
            listener.Dispose();
        }
    }

    private static readonly byte[] Answer = [0, 2, 0, 2, .. new byte[14]];

    /// <summary>A media announcement with two free loopback ports.</summary>
    private static byte[] Announcement()
    {
        var announcement = new byte[36];
        using var audio = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var video = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Wire.Put16(announcement, 0, 1);
        Wire.Put16(announcement, 2, 1);
        Wire.Put16(announcement, 8, ((IPEndPoint)audio.Client.LocalEndPoint!).Port);
        Wire.Put16(announcement, 14, ((IPEndPoint)video.Client.LocalEndPoint!).Port);
        return announcement;
    }

    [Theory(Timeout = 5000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnnouncementNegotiatesOnceOnTheTcpAddressWhenMediaIsEnabled(bool enabled, bool hasPorts)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(enabled, ct);
        var session = fixture.Session;
        Func<Task<byte[]>> Next = fixture.Next;
        Func<byte[], Task> Update = fixture.Media;
        int starts = 0;
        session.MediaStarted += media =>
        {
            Assert.Same(media, session.Media);
            Assert.Equal(hasPorts ? MediaState.Negotiating : MediaState.Unavailable, media.State);
            starts++;
        };
        byte[] announcement = hasPorts ? Announcement() : Convert.FromHexString("00030001000000000000000100000001");
        await Update(announcement);
        if (hasPorts)
        {
            var media = Assert.IsType<MediaSession>(session.Media);
            Assert.Equal(0x1c, (await Next())[0]);
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, Wire.U16(announcement, 8)), media.LocalAudioEndPoint);
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, Wire.U16(announcement, 14)), media.LocalVideoEndPoint);
        }
        else if (enabled)
        {
            // Without ports the Mac sends pixels only once 0x3f2 is withdrawn.
            Assert.Equal(Messages.SetEncodings(Messages.Encodings), await Next());
            Assert.Equal(9, (await Next())[0]);
        }
        Assert.Equal(3, (await Next())[0]);
        await fixture.AssertNoQueuedRequests();
        await Update(announcement);
        Assert.Equal(3, (await Next())[0]);
        await Update(Answer);
        // The answer turns media on within this update, so it draws no request.
        if (!hasPorts) Assert.Equal(3, (await Next())[0]);
        Assert.Equal(enabled ? 1 : 0, starts);
        if (enabled)
        {
            var media = Assert.IsType<MediaSession>(session.Media);
            Assert.Equal(hasPorts ? MediaState.Active : MediaState.Unavailable, media.State);
            if (hasPorts)
            {
                // Active media: an update draws no request. Stopping goes back to a full-frame request,
                // and the next update starts a fresh framebuffer for it.
                await Update(announcement);
                var stale = session.Framebuffer;
                media.Stop("test");
                Assert.Equal(MediaState.Failed, media.State);
                Assert.Equal(Messages.SetEncodings(Messages.Encodings), await Next());
                Assert.Equal(9, (await Next())[0]);
                Assert.Equal(Messages.FrameRequest(2, 1), await Next());
                await Update(announcement);
                Assert.NotSame(stale, session.Framebuffer);
                Assert.Equal(3, (await Next())[0]);
            }
            await session.DisposeAsync();
            // A stopped session ends its video with the reason; an unavailable one never had video.
            if (hasPorts) Assert.Equal("test", (await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct))).Message);
            else await media.Video.Completion.WaitAsync(ct);
        }
        else Assert.Null(session.Media);
    }

    [Fact(Timeout = 5000)]
    public async Task ResizeDuringVideoStopsMediaWithOneSetOfRequests()
    {
        await using var fixture = await Fixture.Connect(true, TestContext.Current.CancellationToken);
        await fixture.Media(Announcement());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        await fixture.Media(Answer);
        var media = Assert.IsType<MediaSession>(fixture.Session.Media);
        Assert.Equal(MediaState.Active, media.State);

        await fixture.Update(0x451, [0, 5, 0, 4, 0, 2, 0, 4, 0, 2]);
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal((4, 2), (fixture.Session.Framebuffer.Width, fixture.Session.Framebuffer.Height));
        Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(Messages.FrameRequest(4, 2), await fixture.Next());
        await fixture.AssertNoQueuedRequests();
        // A further update asks for the frame that is still missing; no second resume set came before it.
        await fixture.Media(Answer);
        Assert.Equal(Messages.FrameRequest(4, 2), await fixture.Next());
    }

    [Fact(Timeout = 5000)]
    public async Task MediaStoppedBeforeTheOfferSendsNoOffer()
    {
        await using var fixture = await Fixture.Connect(true, TestContext.Current.CancellationToken);
        fixture.Session.MediaStarted += media => media.Stop("decoder unavailable");
        await fixture.Media(Announcement());
        Assert.Equal(MediaState.Failed, fixture.Session.Media!.State);
        Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        await fixture.AssertNoQueuedRequests();
    }
}
