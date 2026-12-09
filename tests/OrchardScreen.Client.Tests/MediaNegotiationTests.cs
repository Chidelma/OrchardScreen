using System.Diagnostics;
using System.IO.Compression;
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

        public static async Task<Fixture> Connect(bool media, CancellationToken ct, bool createDisplay = true)
        {
            var fixture = new Fixture { ct = ct };
            await fixture.Start(media, createDisplay);
            return fixture;
        }

        private async Task Start(bool media, bool createDisplay)
        {
            listener.Start();
            Session = new RfbSession(new("127.0.0.1", "fixture", ((IPEndPoint)listener.LocalEndpoint).Port, Media: media, CreateDisplay: createDisplay));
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
            Assert.Equal((byte[])[.. Messages.ViewerInfo(), .. Messages.Encryption1, .. Messages.Encryption2], await Type33Server.Read(stream, 86, ct));
            records = new RecordLayer(wrap);
            records.Install(rekey);
            await connecting;
            if (createDisplay) Assert.Equal(0x1d, (await Next())[0]);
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
            var blob = new byte[2 + payload.Length];
            Wire.Put16(blob, 0, payload.Length);
            payload.CopyTo(blob, 2);
            await Rectangle(encoding, 0, 0, blob);
        }

        public async Task Rectangle(uint encoding, int width, int height, byte[] payload, bool read = true)
        {
            byte[] rectangle = [0, 0, 0, 1, .. new byte[12], .. payload];
            Wire.Put16(rectangle, 8, width);
            Wire.Put16(rectangle, 10, height);
            Wire.Put32(rectangle, 12, encoding);
            await stream.WriteAsync(records.Encrypt(rectangle), ct);
            if (read) await Session.ReadMessageAsync(ct);
        }

        public Task Media(byte[] payload) => Update(0x3f2, payload);

        public async Task Layout()
        {
            await Update(0x451, [0, 5, 0, 2, 0, 1, 0, 2, 0, 1]);
            Assert.Equal(Messages.AutoUpdate(2, 1), await Next());
            Assert.Equal(Messages.FrameRequest(2, 1), await Next());
        }

        public async Task Fallback()
        {
            Assert.Equal(Messages.SetEncodings(Messages.Encodings), await Next());
            Assert.Equal(Messages.AutoUpdate(2, 1), await Next());
            Assert.Equal(Messages.FrameRequest(2, 1), await Next());
        }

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

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryOnOneRemainingDisplayRestoresOnlyAPreviousSelection(bool startedWithMultiple)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var layout = DisplayLayoutTests.LayoutA;
        var single = layout with { Displays = [layout.Displays[0]], LogicalWidth = 1920, LogicalHeight = 1200,
            Width = 3840, Height = 2400 };
        await fixture.Update(0x451, DisplayLayoutTests.Payload(startedWithMultiple ? layout : single));
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        await fixture.Media(Announcement());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
        await fixture.Media(Answer);
        fixture.Session.Media!.Stop("fixture", MediaEndReason.ReceiveFailed);
        Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
        if (startedWithMultiple) Assert.Equal(Messages.SetDisplay(false, 120), await fixture.Next());
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        await fixture.Update(0x451, DisplayLayoutTests.Payload(single));
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        Assert.True(await fixture.Session.RetryMediaAsync(ct));
        if (startedWithMultiple) Assert.Equal(Messages.SetDisplay(true, 0), await fixture.Next());
        Assert.Equal(Messages.SetEncodings([0x3f2, .. Messages.Encodings]), await fixture.Next());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
    }

    [Fact(Timeout = 10000)]
    public async Task ProbeSelectionWaitsForItsOwnReplyAndMissingGeometryInvalidatesTheMeasurement()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct);
        var layout = DisplayLayoutTests.LayoutB;
        var selected = DisplayLayoutTests.Payload(layout with { Width = 3840, Height = 2400 });
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
        await fixture.Next();
        await fixture.Next();
        var probe = PointerMapProbe.ConfirmSelection(fixture.Session, 131, ct);
        Assert.Equal(Messages.SetDisplay(false, 131), await fixture.Next());
        await fixture.Update(0x451, selected); // The earlier automatic selection of 130.
        await fixture.Next();
        await fixture.Next();
        Assert.False(probe.IsCompleted);
        await fixture.Update(0x451, selected);
        Assert.Equal(131u, (await probe)!.SelectedDisplayId);
        await fixture.Next();
        await fixture.Next();
        var combine = PointerMapProbe.ConfirmSelection(fixture.Session, null, ct);
        Assert.Equal(Messages.SetDisplay(true, 0), await fixture.Next());
        await fixture.Update(0x451, selected); // An unsolicited repeat of the old framebuffer size.
        Assert.False(combine.IsCompleted);
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        Assert.Null((await combine)!.SelectedDisplayId);
        Assert.Null(await PointerMapProbe.ConfirmSelection(fixture.Session, 130, ct, TimeSpan.Zero));
    }

    [Fact(Timeout = 10000)]
    public async Task ResizeBeforeSelectionSettlesOnItsOwnLayout()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var layout = DisplayLayoutTests.LayoutB;
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        await fixture.Next();
        await fixture.Next();
        await fixture.Session.SetDisplaySizeAsync(3840, 2400, 1920, 1200, ct);
        await fixture.Session.SelectDisplayAsync(false, 130, ct);
        Assert.Equal(0x1d, (await fixture.Next())[0]);
        Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        Assert.False(fixture.Session.DisplayRequestPending);
        Assert.Null(fixture.Session.DesktopLayout.SelectedDisplayId);
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout with { Width = 3840, Height = 2400 }));
        Assert.Equal(130u, fixture.Session.DesktopLayout.SelectedDisplayId);
    }

    [Fact(Timeout = 10000)]
    public async Task UnpluggingTheDisplayUnderAHeldButtonReleasesAtItsLastWirePoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var layout = DisplayLayoutTests.LayoutB;
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        await fixture.Next();
        await fixture.Next();
        await fixture.Session.SendGlobalPointerAsync(new(-960, 0), PointerButtons.Right, ct);
        Assert.Equal(Messages.PointerEvent(1920, 1200, PointerButtons.Right), await fixture.Next());
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout with { Displays = [layout.Displays[0]] }));
        Assert.Equal(Messages.PointerEvent(1920, 1200, PointerButtons.None), await fixture.Next());
    }

    [Theory(Timeout = 10000)]
    [InlineData(PointerButtons.None)]
    [InlineData(PointerButtons.Right)]
    public async Task EndingGlobalLeftDragClearsEncryptedClickCountForTheNextFileDrag(PointerButtons buttons)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var session = fixture.Session;
        await fixture.Update(0x451, DisplayLayoutTests.Payload(DisplayLayoutTests.LayoutB));
        await fixture.Next();
        await fixture.Next();
        await session.SendGlobalDragPointerAsync(new(-960, 0), PointerButtons.Left, ct);
        Assert.Equal(new byte[] { 0x10, 3 }, (await fixture.Next())[..2]);
        // Adding a second button keeps the left button down. Only its actual release ends the encrypted drag.
        const PointerButtons chord = PointerButtons.Left | PointerButtons.Right;
        await session.SendGlobalPointerAsync(new(-960, 0), chord, ct);
        Assert.Equal(Messages.PointerEvent(1920, 1200, chord), await fixture.Next());
        await session.SendGlobalPointerAsync(new(-960, 0), buttons, ct);
        Assert.Equal(new byte[] { 0x10, 3 }, (await fixture.Next())[..2]);
        if (buttons != 0) Assert.Equal(Messages.PointerEvent(1920, 1200, buttons), await fixture.Next());
        await session.SendDragPointerAsync(0, 0, PointerButtons.None, ct);
        Assert.Equal(new byte[] { 0x10, 1 }, (await fixture.Next())[..2]);
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedRegionUsesTheWireOriginAtSendTime(bool select)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var session = fixture.Session;
        var layout = DisplayLayoutTests.LayoutB;
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        await fixture.Next();
        await fixture.Next();
        var picture = layout.SessionRegion(130, null);
        await session.SelectDisplayAsync(false, 130, ct);
        Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
        if (!select)
        {
            picture = picture with { Pixels = new(0, 0, 3840, 2400) };
            await session.SelectDisplayAsync(true, 0, ct);
            Assert.Equal(Messages.SetDisplay(true, 0), await fixture.Next());
        }
        int x = select ? 1920 : 5760, y = select ? 1800 : 2400;
        await session.SendPointerAsync(960, 900, 0, ct, picture);
        Assert.Equal(Messages.PointerEvent(x, y, 0), await fixture.Next());
        await session.SendScrollAsync(960, 900, 0, 0, 1, ScrollUnit.Lines, ct: ct, region: picture);
        Assert.Equal(Messages.ScrollEvent(x, y, 0, 1, false), await fixture.Next());
    }

    [Fact(Timeout = 10000)]
    public async Task SelectionReplyPublishesSelectedSizeAndDoesNotSettleLaterResize()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct);
        var session = fixture.Session;
        var layout = DisplayLayoutTests.LayoutB;
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
        await fixture.Next();
        await fixture.Next();
        Assert.Equal(layout.FramebufferRegion, session.DesktopLayout.FramebufferRegion);
        await session.SetDisplaySizeAsync(800, 600, 800, 600, ct);
        Assert.Equal(0x1d, (await fixture.Next())[0]);
        var compact = DisplayLayoutTests.Payload(layout with { Width = 3840, Height = 2400 })[..10];
        await fixture.Update(0x451, compact);
        Assert.Equal(layout.Displays, session.DesktopLayout.Displays);
        Assert.Equal(new PresentationRegion(new(0, 0, 3840, 2400), 1920, 1200, 130), session.DesktopLayout.FramebufferRegion);
        Assert.True(session.DesktopLayout.StillMapsVideo(layout.SessionRegion(130, null)));
        Assert.True(session.DisplayRequestPending);
        await fixture.Next();
        await fixture.Next();
        await fixture.Update(0x451, compact);
        Assert.False(session.DisplayRequestPending);
    }

    [Fact(Timeout = 10000)]
    public async Task ExistingMainDisplaySkipsConfigurationAndSingleDisplayNeedsNoSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct, createDisplay: false);
        await fixture.Session.SetDisplaySizeAsync(100, 100, 100, 100, ct);
        var layout = DisplayLayoutTests.LayoutA with { Displays = [DisplayLayoutTests.LayoutA.Displays[0]],
            Width = 3840, Height = 2400, LogicalWidth = 1920, LogicalHeight = 1200 };
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        Assert.Equal(Messages.AutoUpdate(3840, 2400), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(3840, 2400), await fixture.Next());
        await fixture.AssertNoQueuedRequests();
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoMediaPortsSelectsTheSessionDisplayAsSoonAsItsIdIsKnown(bool layoutFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var layout = DisplayLayoutTests.LayoutB;
        async Task Layout()
        {
            await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
            if (!layoutFirst) Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
            Assert.Equal(9, (await fixture.Next())[0]);
            Assert.Equal(3, (await fixture.Next())[0]);
        }
        if (layoutFirst) await Layout();
        await fixture.Media(Convert.FromHexString("00030001000000000000000100000001"));
        Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
        if (layoutFirst) Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        if (!layoutFirst) await Layout();
        await fixture.AssertNoQueuedRequests();
    }

    [Fact(Timeout = 10000)]
    public async Task FirstMediaOfferRestoresCombinedCoordinatesAfterRfbPixels()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        await fixture.Update(0x451, DisplayLayoutTests.Payload(DisplayLayoutTests.LayoutB));
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        await fixture.Rectangle(0, 1, 1, new byte[4]);
        Assert.Equal(Messages.SetDisplay(false, 130), await fixture.Next());
        Assert.Equal(3, (await fixture.Next())[0]);
        await fixture.Media(Announcement());
        Assert.Equal(Messages.SetDisplay(true, 0), await fixture.Next());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
    }

    [Fact(Timeout = 10000)]
    public async Task RfbSelectsAgainWhenTheSelectedDisplayDisappears()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct);
        var session = fixture.Session;
        var layout = DisplayLayoutTests.LayoutA;
        foreach (var current in new[] { layout, DisplayLayoutTests.LayoutB })
        {
            await fixture.Update(0x451, DisplayLayoutTests.Payload(current));
            Assert.Equal(Messages.SetDisplay(false, current.Displays[0].Id), await fixture.Next());
            Assert.Equal(9, (await fixture.Next())[0]);
            Assert.Equal(3, (await fixture.Next())[0]);
        }
        var selected = DisplayLayoutTests.LayoutB with { Width = 3840, Height = 2400 };
        await fixture.Update(0x451, DisplayLayoutTests.Payload(selected));
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        var region = session.DesktopLayout.FramebufferRegion;
        Assert.Equal(new(0, 0, 3840, 2400), region.Pixels);
        Assert.True(session.DesktopLayout.StillMaps(region));
        Assert.False(session.DesktopLayout.StillMaps(selected.SessionRegion(130, null)));
        await session.SendPointerAsync(960, 900, 0, ct, region);
        Assert.Equal(Messages.PointerEvent(1920, 1800, 0), await fixture.Next());
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendGlobalPointerAsync(new(0, 0), 0, ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendGlobalDragPointerAsync(new(0, 0), 0, ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendGlobalScrollAsync(new(0, 0), 0, 0, 1, ScrollUnit.Lines, ct: ct).AsTask());
        await fixture.AssertNoQueuedRequests();
    }

    [Fact(Timeout = 10000)]
    public async Task FallbackSelectsMainDisplayBeforeRequestAndRetryCombinesBeforeOffer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var session = fixture.Session;
        var layout = DisplayLayoutTests.LayoutA;
        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout));
        Assert.Equal(Messages.AutoUpdate(layout.Width, layout.Height), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(layout.Width, layout.Height), await fixture.Next());
        await fixture.Media(Announcement());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
        await fixture.Media(Answer);
        await session.SendGlobalPointerAsync(new(2880, 1800), PointerButtons.Left, ct);
        Assert.Equal(Messages.PointerEvent(5760, 3600, PointerButtons.Left), await fixture.Next());
        await session.SendGlobalScrollAsync(new(2880.75, 1800.75), PointerButtons.Left, 0, 2, ScrollUnit.Pixels, ct: ct);
        Assert.Equal(Messages.ScrollEvent(5761, 3601, 0, 2, true), await fixture.Next());
        await session.SendGlobalDragPointerAsync(new(2880.75, 1800.75), PointerButtons.Left, ct);
        Assert.Equal(0x10, (await fixture.Next())[0]);
        session.Media!.Stop("fixture", MediaEndReason.ReceiveFailed);
        Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
        Assert.Equal(new byte[] { 0x10, 3 }, (await fixture.Next())[..2]); // Encrypted left-drag release.
        Assert.Equal(Messages.SetDisplay(false, 120), await fixture.Next());
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);

        await fixture.Update(0x451, DisplayLayoutTests.Payload(layout with { Width = 3840, Height = 2400 }));
        Assert.Equal(Messages.AutoUpdate(3840, 2400), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(3840, 2400), await fixture.Next());
        var region = new PresentationRegion(new(0, 0, 3840, 2400), 1920, 1200, 120);
        Assert.Equal(region, session.DesktopLayout.FramebufferRegion);
        Assert.Equal(region, session.SessionDisplay(session.DesktopLayout));
        Assert.True(session.DesktopLayout.StillMaps(region));
        await session.SendPointerAsync(960, 600, 0, ct);
        Assert.Equal(Messages.PointerEvent(1920, 1200, 0), await fixture.Next());

        // A real selected-size frame can now cover every backing pixel, including on the gap layout.
        using var pixels = new MemoryStream();
        pixels.Write(new byte[4]);
        using (var zlib = new ZLibStream(pixels, CompressionLevel.SmallestSize, true))
        {
            var row = new byte[3840 * 4];
            for (int y = 0; y < 2400; y++) zlib.Write(row);
        }
        var packed = pixels.ToArray();
        Wire.Put32(packed, 0, (uint)(packed.Length - 4));
        await fixture.Rectangle(6, 3840, 2400, packed);
        Assert.True(session.Framebuffer.IsComplete);
        Assert.Equal(Messages.FrameRequest(3840, 2400, true), await fixture.Next());

        Assert.True(await session.RetryMediaAsync(ct));
        Assert.Equal(Messages.SetDisplay(true, 0), await fixture.Next());
        Assert.Equal(Messages.SetEncodings([0x3f2, .. Messages.Encodings]), await fixture.Next());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
    }

    [Fact]
    public async Task AFailedReadReleasesTheSessionSoReplyWaitsEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        await fixture.Media(Announcement());
        await fixture.Next(); // media offer
        await fixture.Media(Answer);
        var media = fixture.Session.Media!;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = fixture.Session.ReadMessageAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(MediaEndReason.Disposed, media.EndReason);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Session.ReadMessageAsync(ct));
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
        if (!hasPorts) Assert.Equal(3, (await Next())[0]);
        await fixture.AssertNoQueuedRequests();
        await Update(announcement);
        if (!hasPorts) Assert.Equal(3, (await Next())[0]);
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

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResizeRearmsAndReoffersOnTheSameConnection(bool timeout)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        await fixture.Layout();
        await fixture.Media(Announcement());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
        await fixture.Media(Answer);
        var session = fixture.Session;
        var media = Assert.IsType<MediaSession>(session.Media);
        byte[] geometry = [0, 5, 0, 2, 0, 1, 0, 4, 0, 2];
        await session.SetDisplaySizeAsync(4, 2, 2, 1, ct);
        Assert.Equal(Messages.DynamicDisplayConfiguration(new(4, 2, 2, 1)), await fixture.Next());
        await fixture.Update(0x451, geometry);
        Assert.Equal((2, 1), session.DesktopLayout.FramebufferRegion.LogicalSize);
        Assert.Equal((4, 2), (session.Framebuffer.Width, session.Framebuffer.Height));
        Assert.Equal(Messages.AutoUpdate(4, 2), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(4, 2), await fixture.Next());
        Assert.Equal(0x1c, (await fixture.Next())[0]);
        Assert.True(media.ReofferPending);
        Assert.False(await session.RetryMediaAsync(ct));
        await fixture.AssertNoQueuedRequests();
        if (timeout)
        {
            media.OfferSent(Stopwatch.GetTimestamp() - 11 * Stopwatch.Frequency);
            Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
            Assert.Equal(Messages.AutoUpdate(4, 2), await fixture.Next());
            Assert.Equal(Messages.FrameRequest(4, 2), await fixture.Next());
            await fixture.Rectangle(0, 4, 2, new byte[32]);
            Assert.True(session.Framebuffer.IsComplete);
            Assert.Equal(Messages.FrameRequest(4, 2, incremental: true), await fixture.Next());
            return;
        }
        await fixture.Media(Answer);
        Assert.Equal(MediaState.Active, media.State);
        Assert.False(media.ReofferPending);
        Assert.Equal(1, media.VideoGeneration);
        // Login / cursor layout notifications and duplicate answers leave the current stream running.
        await fixture.Update(0x451, geometry);
        Assert.Equal(Messages.AutoUpdate(4, 2), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(4, 2), await fixture.Next());
        await fixture.Media(Answer);
        await fixture.AssertNoQueuedRequests();

        // A requested size the server clamps to the existing one still tears down the encoder.
        await session.SetDisplaySizeAsync(8, 4, 4, 2, ct);
        Assert.Equal(0x1d, (await fixture.Next())[0]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.SetDisplaySizeAsync(16, 8, 8, 4, new CancellationToken(true)).AsTask());
        await fixture.Update(0x451, geometry);
        Assert.True(media.ReofferPending);
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
        Assert.Equal(0x1c, (await fixture.Next())[0]);
        await fixture.Media(Answer);
        Assert.Equal(2, media.VideoGeneration);
    }

    [Fact(Timeout = 10000)]
    public async Task RetryUsesFirstPortsAndFreshVideoAndAudioKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var session = fixture.Session;
        await fixture.Layout();
        await fixture.Media(Announcement());
        byte[] first = await fixture.Next();
        var old = session.Media!;
        var audioPort = old.LocalAudioEndPoint;
        var videoPort = old.LocalVideoEndPoint;
        await fixture.Media(Answer);
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        await peer.SendAsync(SrtpSender.Protect(VideoKey(first), 1, 0, 20, [0x28, 1, 0, 7, 1], true), videoPort, ct);
        Assert.Equal(7, (await old.Video.ReadAsync(ct)).Don);
        old.RequestVideoRecovery(0);
        await fixture.Fallback();
        Assert.Equal(MediaEndReason.RecoveryTimeout, old.EndReason);

        await session.SetDisplaySizeAsync(2, 1, 2, 1, ct);
        Assert.Equal(0x1d, (await fixture.Next())[0]);
        Assert.False(await session.RetryMediaAsync(ct));
        await fixture.Layout();
        var calls = await Task.WhenAll(Task.Run(() => session.RetryMediaAsync(ct), ct),
            Task.Run(() => session.RetryMediaAsync(ct), ct));
        Assert.Single(calls, started => started);
        Assert.Equal(Messages.SetEncodings([0x3f2, .. Messages.Encodings]), await fixture.Next());
        byte[] retry = await fixture.Next();
        Assert.Equal(0x1c, retry[0]);
        Assert.True(old.IsDisposed);
        var current = session.Media!;
        Assert.NotSame(old, current);
        Assert.False(await session.RetryMediaAsync(ct));
        // Deliver an already-dispatched failure callback after the replacement has started.
        await session.ResumeFramebuffer(old);
        Assert.Equal(audioPort, current.LocalAudioEndPoint);
        Assert.Equal(videoPort, current.LocalVideoEndPoint);
        static byte[] VideoKey(byte[] offer) => offer.AsSpan(0x80 + Wire.U16(offer, 10) + 46, 46).ToArray();
        static byte[] AudioKey(byte[] offer) => offer[0x52..0x80];
        Assert.NotEqual(VideoKey(first), VideoKey(retry));
        Assert.NotEqual(AudioKey(first), AudioKey(retry));
        await fixture.Media(Answer);
        await peer.SendAsync(SrtpSender.Protect(VideoKey(retry), 1, 0, 20, [0x28, 1, 0, 8, 1], true), videoPort, ct);
        await peer.SendAsync(SrtpSender.Protect(AudioKey(retry), 1, 0, 42, [17], payloadType: 101), audioPort, ct);
        Assert.Equal(8, (await current.Video.ReadAsync(ct)).Don);
        Assert.Equal(new byte[] { 17 }, (await current.Audio.ReadAsync(ct)).Payload.ToArray());
        await fixture.AssertNoQueuedRequests();
    }

    [Fact(Timeout = 5000)]
    public async Task InitialAndQueuedResizeEachNeedTheirOwnLayoutBeforeRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var session = fixture.Session;
        await fixture.Media(Announcement());
        await fixture.Next();
        session.Media!.Stop("fixture", MediaEndReason.ReceiveFailed);
        await fixture.Fallback();
        await session.SetDisplaySizeAsync(2, 1, 2, 1, ct);
        await fixture.Next();
        await fixture.Layout();
        Assert.False(await session.RetryMediaAsync(ct));
        await fixture.Layout();
        Assert.True(await session.RetryMediaAsync(ct));
    }

    [Theory(Timeout = 9000)]
    [InlineData(false, false, MediaEndReason.NegotiationTimeout, 3.0)]
    [InlineData(true, false, MediaEndReason.FirstPictureTimeout, 3.5)]
    [InlineData(true, true, MediaEndReason.RecoveryTimeout, 3.5)]
    public async Task RetryDeadlineWithdrawsMediaAndRearmsFramebuffer(bool answer, bool partialCanvas,
        MediaEndReason reason, double seconds)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        await fixture.Layout();
        await fixture.Media(Announcement());
        await fixture.Next();
        var session = fixture.Session;
        session.Media!.Stop("fixture", MediaEndReason.ReceiveFailed);
        await fixture.Fallback();
        session.MediaStarted += media => media.RequireInitialVideoCanvas();
        long started = Stopwatch.GetTimestamp();
        Assert.True(await session.RetryMediaAsync(ct));
        Assert.Equal(Messages.SetEncodings([0x3f2, .. Messages.Encodings]), await fixture.Next());
        byte[] offer = await fixture.Next();
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        if (answer)
        {
            started = Stopwatch.GetTimestamp();
            await fixture.Media(Answer);
        }
        if (partialCanvas)
        {
            var media = session.Media!;
            byte[] key = offer.AsSpan(0x80 + Wire.U16(offer, 10) + 46, 46).ToArray();
            await peer.SendAsync(SrtpSender.Protect(key, 1, 0, 20, [0x28, 1, 0, 8, 1], true), media.LocalVideoEndPoint, ct);
            await media.Video.ReadAsync(ct);
            Assert.True(session.IsMediaBusy);
            // Start a recovery late enough that its normal three seconds would exceed the startup budget.
            await Task.Delay(1500, ct);
            media.RequestVideoRecovery(0);
        }
        await fixture.Fallback();
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalSeconds, seconds - 0.1, seconds + 0.75);
        Assert.Equal(reason, session.Media!.EndReason);
        await fixture.Rectangle(0, 2, 1, new byte[8]);
        Assert.True(session.Framebuffer.IsComplete);
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryRequiresUsableAnnouncedPortsAndAnOpenConnection(bool occupied)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        await fixture.Layout();
        using var held = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] ports = Announcement();
        Wire.Put16(ports, 8, occupied ? ((IPEndPoint)held.Client.LocalEndPoint!).Port : 0);
        await fixture.Media(ports);
        Assert.Equal(occupied ? MediaEndReason.BindFailed : MediaEndReason.NoPorts, fixture.Session.Media!.EndReason);
        await fixture.Fallback();
        Assert.False(await fixture.Session.RetryMediaAsync(ct));
        await fixture.AssertNoQueuedRequests();
        await fixture.Session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Session.RetryMediaAsync(ct));
    }

    [Fact(Timeout = 5000)]
    public async Task LayoutBetweenOfferAndAnswerBindsTheFirstVideoGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        await fixture.Media(Announcement());
        byte[] offer = await fixture.Next();
        Assert.Equal(0x1c, offer[0]);
        // The layout matches the initial request but differs from the fixture's 2x1 ServerInit.
        await fixture.Update(0x451, [0, 5, 7, 128, 4, 56, 7, 128, 4, 56]);
        Assert.Equal(Messages.AutoUpdate(1920, 1080), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(1920, 1080), await fixture.Next());
        await fixture.Media(Answer);
        await fixture.AssertNoQueuedRequests();
        using var mac = new UdpClient(AddressFamily.InterNetwork);
        var media = fixture.Session.Media!;
        byte[] key = offer.AsSpan(0x80 + Wire.U16(offer, 0x0a) + 46, 46).ToArray();
        await mac.SendAsync(SrtpSender.Protect(key, 7, 0, 20, [0x28, 1, 0, 8, 1], marker: true),
            media.LocalVideoEndPoint, ct);
        var unit = await media.Video.ReadAsync(ct);
        Assert.Equal(0, unit.Generation);
        Assert.Equal((1920, 1080), unit.CanvasSize);
    }

    [Theory(Timeout = 10000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CombinedLayoutReoffersOnlyWhenTheCapturedDisplayChangesSize(bool layoutFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(true, ct);
        var layout = FrameTests.CombinedLayout();
        async Task Layout()
        {
            await fixture.Update(0x451, layout);
            Assert.Equal(Messages.AutoUpdate(7252, 2400), await fixture.Next());
            Assert.Equal(Messages.FrameRequest(7252, 2400), await fixture.Next());
        }
        if (layoutFirst) await Layout();
        await fixture.Media(Announcement());
        byte[] offer = await fixture.Next();
        await fixture.Media(MediaAnswerTests.Answer(Convert.FromHexString("2A0620D41A28D410")));
        if (!layoutFirst) await Layout();
        await fixture.AssertNoQueuedRequests();
        var media = fixture.Session.Media!;
        using var mac = new UdpClient(AddressFamily.InterNetwork);
        async Task<VideoAccessUnit> Picture(uint source)
        {
            byte[] key = offer.AsSpan(0x80 + Wire.U16(offer, 0x0a) + 46, 46).ToArray();
            await mac.SendAsync(SrtpSender.Protect(key, 6, 0, source,
                [0x60, 1, 0, 8, 0, 3, 0x40, 1, 1, 0, 3, 0x42, 1, 1, 0, 3, 0x44, 1, 1], marker: false), media.LocalVideoEndPoint, ct);
            await mac.SendAsync(SrtpSender.Protect(key, 7, 0, source, [0x28, 1, 0, 8, 1], marker: true), media.LocalVideoEndPoint, ct);
            return await media.Video.ReadAsync(ct);
        }
        Assert.Equal((3412, 2132), (await Picture(20)).CanvasSize);
        Wire.Put32(layout, 20 + 36, 0);
        Wire.Put32(layout, 20 + 56 + 36, 1);
        await Layout();
        await fixture.AssertNoQueuedRequests();
        Assert.Equal(81u, fixture.Session.SessionDisplay(fixture.Session.DesktopLayout).DisplayId);
        // 89 is now the main display. Were it also 3412x2132, the canvas would still be 81's.
        var desktop = fixture.Session.DesktopLayout;
        var lookalike = desktop with { Displays = [desktop.Displays[0], desktop.Displays[1] with { ScaledBounds = new(3412, 0, 3412, 2132) }] };
        Assert.Equal(89u, lookalike.PresentedRegion((3412, 2132)).DisplayId);
        Assert.Equal(81u, fixture.Session.PresentedVideoRegion(lookalike, (3412, 2132)).DisplayId);
        Wire.Put16(layout, 20 + 26, 1600);
        Wire.Put16(layout, 20 + 34, 3200);
        await Layout();
        offer = await fixture.Next();
        Assert.Equal(0x1c, offer[0]);
        await fixture.Media(Answer);
        Assert.Equal((3200, 2132), (await Picture(40)).CanvasSize);
        await fixture.AssertNoQueuedRequests();
        media.Stop("fixture", MediaEndReason.ReceiveFailed);
        Assert.Equal(Messages.SetEncodings(Messages.Encodings), await fixture.Next());
        Assert.Equal(Messages.SetDisplay(false, 81), await fixture.Next()); // Captured display, even though 89 is main.
        Assert.Equal(9, (await fixture.Next())[0]);
        Assert.Equal(3, (await fixture.Next())[0]);
    }

    [Fact(Timeout = 5000)]
    public async Task LayoutWithoutGeometryStillRearmsAndKeepsTheDesktop()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct);
        await fixture.Layout();
        var desktop = fixture.Session.DesktopLayout;
        var changes = 0;
        fixture.Session.LayoutChanged += _ => changes++;
        // Provider form with no complete display record, in a zero-sized rectangle.
        await fixture.Update(0x451, [0, 5, 0xff, 0xff, 0xff, 0xff, 0, 0, 0, 0, 0, 1]);
        Assert.Equal(Messages.AutoUpdate(2, 1), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(2, 1), await fixture.Next());
        Assert.Same(desktop, fixture.Session.DesktopLayout);
        Assert.Equal(0, changes);
        Assert.False(fixture.Session.DisplayRequestPending);
    }

    [Fact(Timeout = 5000)]
    public async Task FramebufferResizeAcceptsPixelsAndThePreviousCursorCache()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct);
        var session = fixture.Session;
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionMode.Compress, true))
            zlib.Write([0x11, 0x22, 0x33, 0, 0xff]);
        byte[] store = [0, 0, 0, 7, 0, 0, 0, 0, .. packed.ToArray()];
        Wire.Put32(store, 4, (uint)packed.Length);
        var changes = new List<CursorShape>();
        session.CursorChanged += changes.Add;
        await fixture.Rectangle(0x450, 1, 1, store);
        Assert.Equal(3, (await fixture.Next())[0]);
        await session.SetDisplaySizeAsync(4, 2, 2, 1, ct);
        Assert.Equal(0x1d, (await fixture.Next())[0]);
        await fixture.Update(0x451, [0, 5, 0, 2, 0, 1, 0, 4, 0, 2]);
        Assert.Equal(Messages.AutoUpdate(4, 2), await fixture.Next());
        Assert.Equal(Messages.FrameRequest(4, 2), await fixture.Next());
        await fixture.Rectangle(0, 4, 2, new byte[32]);
        Assert.Equal(Messages.FrameRequest(4, 2, true), await fixture.Next());
        Assert.True(session.Framebuffer.IsComplete);
        await fixture.Rectangle(0x450, 0, 0, [0, 0, 0, 7, 0, 0, 0, 0]);
        Assert.Equal(2, changes.Count);
        Assert.Same(changes[0], changes[1]);
        Assert.Null(session.Media);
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
    [Theory(Timeout = 5000)]
    [InlineData(false, false, "0x451")]
    [InlineData(true, false, "framebuffer")]
    [InlineData(true, true, null)]
    public async Task ResizeProbeRequiresTheLayoutAndTheNewFramebuffer(bool layout, bool frame, string? missing)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.Connect(false, ct);
        // ResizeProbe drives the reader while the fake Mac sends its frames.
        var probe = ResizeProbe.Run(fixture.Session, 1, 1, 1, 1, null, TimeSpan.FromMilliseconds(500), ct);
        await fixture.Rectangle(0, 2, 1, new byte[8], read: false);
        while ((await fixture.Next())[0] != 0x1d) { }
        if (layout)
            await fixture.Rectangle(0x451, 1, 1, Convert.FromHexString("000A00050001000100010001"), read: false);
        if (frame) await fixture.Rectangle(0, 1, 1, new byte[4], read: false);
        if (missing is null) await probe;
        else Assert.Contains(missing, (await Assert.ThrowsAsync<IOException>(() => probe)).Message);
    }

}
