using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RfbDesk.Protocol.Tests;

public class MediaSessionTests
{
    private static byte[] VideoKey(byte[] offer) =>
        offer.AsSpan(0x80 + Wire.U16(offer, 0x0a) + 46, 46).ToArray();

    [Fact(Timeout = 6000)]
    public async Task VideoPeerReceivesRateFeedbackAndExplicitDecodedStripAcks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var offer = media.CreateOffer();
        var key = VideoKey(offer);
        using var receiver = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        using var mac = new UdpClient(AddressFamily.InterNetwork);
        Assert.Equal(default, media.TransportStats);
        media.Answered();
        // Two pictures share a frame timestamp; their DONs wrap between strips.
        for (ushort i = 0; i < 4; i++)
        {
            byte fragment = (byte)(20 | (i == 0 ? 0x80 : 0) | (i == 3 ? 0x40 : 0));
            await mac.SendAsync(SrtpSender.Protect(key, i, 0, 20, [0x62, 1, fragment, 255, 255, 1], i == 3, 1200),
                media.LocalVideoEndPoint, ct);
        }
        await mac.SendAsync(SrtpSender.Protect(key, 10, 0, 21, [2, 1, 0, 0, 2], true, 1200), media.LocalVideoEndPoint, ct);
        var first = await media.Video.ReadAsync(ct);
        var second = await media.Video.ReadAsync(ct);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var acks = new List<uint>();
        int rates = 0;
        int lastRate = 0, lastQueue = 0;
        bool rr = false;
        uint? viewerSsrc = null, previousIndex = null;
        while (rates < 2 || acks.Count < 2 || !rr)
        {
            var wire = (await mac.ReceiveAsync(deadline.Token)).Buffer;
            var packet = Assert.IsType<byte[]>(receiver.UnprotectRtcp(wire));
            uint index = Wire.U32(wire, packet.Length);
            if (previousIndex.HasValue) Assert.Equal(previousIndex.Value + 1, index);
            previousIndex = index;
            viewerSsrc ??= Wire.U32(packet, 4);
            Assert.Equal(viewerSsrc.Value, Wire.U32(packet, 4));
            if (packet[1] == 201) { rr = true; continue; }
            Assert.Equal(204, packet[1]);
            Assert.Equal(packet.Length, 4 * (Wire.U16(packet, 2) + 1));
            if (Wire.U32(packet, 8) == 5)
            {
                Assert.True(rates >= 2, "Receiving an access unit alone must not acknowledge decoding.");
                Assert.Equal(16, packet.Length);
                acks.Add(Wire.U32(packet, 12));
            }
            else
            {
                Assert.Equal("RCTL"u8.ToArray(), packet[8..12]);
                Assert.Equal(32, packet.Length);
                lastRate = Wire.U16(packet, 30) & ~1;
                lastQueue = Wire.U16(packet, 26);
                if (++rates == 2)
                {
                    media.AcknowledgePicture(first);
                    media.AcknowledgePicture(second);
                }
            }
        }
        Assert.Equal([65535u, 0u], acks);
        media.Dispose();
        media.AcknowledgePicture(second);
        var stats = media.TransportStats;
        Assert.Equal(2, stats.PictureAcksSent);
        Assert.True(stats.RtcpSent >= 5);
        Assert.Equal(lastRate, stats.ReportedRateKbps);
        Assert.Equal(lastQueue * (1000.0 / 8192), stats.ReportedQueueMs);
        Assert.Equal(first.ArrivedTimestamp, stats.LastRateSampleTimestamp);
        Assert.Equal(second.ArrivedTimestamp, stats.LastVideoPacketTimestamp);
    }

    [Fact(Timeout = 5000)]
    public async Task LoopbackDeliversTwoStripPicturesFromTheOfferedVideoKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = VideoKey(media.CreateOffer());
        Assert.Equal(MediaState.Negotiating, media.State);
        var changes = new List<MediaState>();
        media.StateChanged += changes.Add;
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var tapped = new List<byte[]>();
        media.VideoPacketTap = packet => tapped.Add(packet.ToArray());
        media.Answered();
        Assert.Equal([MediaState.Active], changes);
        await sender.SendAsync(new byte[] { 1 }, media.LocalAudioEndPoint, ct);
        await sender.SendAsync(new byte[] { 1 }, media.LocalVideoEndPoint, ct);
        using var control = new SrtcpSender(key);
        byte[] sr = new byte[28];
        sr[0] = 0x80;
        sr[1] = 200;
        Wire.Put16(sr, 2, 6);
        Wire.Put32(sr, 4, 100);
        await sender.SendAsync(control.Protect(sr), media.LocalVideoEndPoint, ct);
        long start = Stopwatch.GetTimestamp();
        async Task Send(ushort seq, uint ssrc, byte[] payload, bool marker = false) =>
            await sender.SendAsync(SrtpSender.Protect(key, seq, 0, ssrc, payload, marker, 1200), media.LocalVideoEndPoint, ct);
        await Send(1, 100, [0x60, 1, 0, 8, 0, 2, 0x40, 1, 0, 2, 0x42, 1, 0, 2, 0x44, 1]);
        await Send(2, 100, [0x62, 1, 0x94, 0, 8, 1]);
        // An authenticated duplicate is dropped before the packet tap.
        await Send(2, 100, [0x62, 1, 0x94, 0, 8, 1]);
        await Send(3, 100, [0x62, 1, 0x54, 0, 8, 2], true);
        await Send(1, 101, [0x02, 1, 0, 9, 17], true);
        var idr = await media.Video.ReadAsync(ct);
        var next = await media.Video.ReadAsync(ct);
        Assert.Equal((0, (ushort)8, 1200u, true), (idr.Strip, idr.Don, idr.RtpTimestamp, idr.Irap));
        Assert.Equal((1, (ushort)9, 1200u, false), (next.Strip, next.Don, next.RtpTimestamp, next.Irap));
        Assert.InRange(idr.ArrivedTimestamp, start, next.ArrivedTimestamp);
        Assert.InRange(next.ArrivedTimestamp, start, Stopwatch.GetTimestamp());
        Assert.Equal(Convert.FromHexString("0000000140010000000142010000000144010000000128010102"), idr.Data);
        Assert.Equal(Convert.FromHexString("00000001020111"), next.Data);
        while (media.Stats.AudioPackets == 0) await Task.Delay(1, ct);
        media.Dispose();
        await media.Video.Completion.WaitAsync(ct);
        Assert.Equal(new MediaStats(7, 1, 1, 2, 0, 0, 0, 0, 0, 0, 0), media.Stats);
        var stats = media.TransportStats;
        Assert.Equal(4, stats.ReceivedPackets);
        Assert.Equal(4, stats.ExpectedPackets);
        Assert.Equal(0, stats.MissingPackets);
        Assert.Equal(1, stats.RtcpReceived);
        Assert.Equal(tapped.Sum(packet => packet.Length + 10), stats.VideoRtpBytes);
        Assert.Equal(4, tapped.Count);
        Assert.Equal(Convert.FromHexString("0201000911"), tapped[^1][12..]);
    }

    [Fact(Timeout = 5000)]
    public async Task UnansweredOfferExpiresAndIgnoresALateAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        media.OfferSent(Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency);
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
        media.Answered();
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal(MediaEndReason.NegotiationTimeout, media.EndReason);
    }

    [Fact(Timeout = 5000)]
    public async Task FullVideoChannelFailsOnTheSixtyFifthPicture()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = VideoKey(media.CreateOffer());
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        media.StateChanged += state => { if (state == MediaState.Failed) failed.SetResult(); };
        media.Answered();
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        for (byte i = 0; i < 65; i++)
        {
            byte[] payload = [(byte)(i == 0 ? 40 : 2), 1, 0, i, 1];
            await sender.SendAsync(SrtpSender.Protect(key, i, 0, 10, payload, true), media.LocalVideoEndPoint, ct);
        }
        await failed.Task.WaitAsync(ct);
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal(MediaEndReason.ChannelFull, media.EndReason);
        Assert.Equal(1, media.Stats.Overflows);
        for (int i = 0; i < 64; i++) Assert.Equal(i, (await media.Video.ReadAsync(ct)).Don);
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion);
    }

    [Fact(Timeout = 5000)]
    public async Task LostFragmentRequestsARefreshAndRestartsAtTheNewIdr()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var offer = media.CreateOffer();
        var key = VideoKey(offer);
        using var feedback = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        media.Answered();
        async Task Send(ushort seq, byte[] data, bool last = true) =>
            await peer.SendAsync(SrtpSender.Protect(key, seq, 0, 100, data, last, 1200), media.LocalVideoEndPoint, ct);
        await Send(1, [0x60, 1, 0, 8, 0, 2, 0x40, 1, 0, 2, 0x42, 1, 0, 2, 0x44, 1], false);
        await Send(2, [0x28, 1, 0, 8, 1]);
        var original = await media.Video.ReadAsync(ct);
        await Send(3, [0x62, 1, 0x81, 0, 9, 2], false);
        await Send(5, [0x62, 1, 0x41, 0, 9, 4]);
        await Send(6, [0x02, 1, 0, 10, 5]);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        byte[]? message;
        do { message = feedback.UnprotectRtcp((await peer.ReceiveAsync(deadline.Token)).Buffer); }
        while (message is null || message[1] != 192);
        Assert.False(media.Video.TryRead(out _));
        await Send(7, [0x28, 1, 0, 12, 6]);
        var refreshed = await media.Video.ReadAsync(ct);
        Assert.True(refreshed.Irap);
        Assert.Equal(12, refreshed.Don);
        Assert.Equal(original.Data[..^1], refreshed.Data[..^1]);
        Assert.Equal(1, refreshed.Generation);
        media.AcknowledgePicture(original);
        media.ConfirmVideoCanvas(original.Generation);
        media.RequestVideoRecovery(original.Generation);
        Assert.Equal(0, media.TransportStats.PictureAcksSent);
        Assert.Equal(0, media.TransportStats.CompletedRecoveries);
        media.AcknowledgePicture(refreshed);
        media.ConfirmVideoCanvas(refreshed.Generation);
        media.ConfirmVideoCanvas(refreshed.Generation);
        Assert.Equal(1, media.TransportStats.RecoveryAttempts);
        Assert.Equal(1, media.TransportStats.CompletedRecoveries);
        Assert.Equal(1, media.TransportStats.RefreshRequestsSent);
        Assert.Equal(1, media.TransportStats.PictureAcksSent);
        await Send(8, [0x02, 1, 0, 13, 7]);
        var following = await media.Video.ReadAsync(ct);
        Assert.Equal(13, following.Don);
        Assert.Equal(refreshed.Generation, following.Generation);
        Assert.Equal(MediaState.Active, media.State);
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryDeadlineIncludesWaitingForVisibleStrips(bool sendsIdr)
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0) { RecoveryDeadline = TimeSpan.FromMilliseconds(350) };
        var offer = media.CreateOffer();
        var key = VideoKey(offer);
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        media.Answered();
        async Task Send(byte seq) => await peer.SendAsync(SrtpSender.Protect(key, seq, 0, 100,
            [0x28, 1, 0, seq, 5], true), media.LocalVideoEndPoint, ct);
        await Send(1);
        var original = await media.Video.ReadAsync(ct);
        media.RequestVideoRecovery(original.Generation);
        media.RequestVideoRecovery(original.Generation);
        if (sendsIdr)
        {
            await Send(2);
            var partial = await media.Video.ReadAsync(ct);
            media.AcknowledgePicture(partial);
        }
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
        Assert.Equal(MediaEndReason.RecoveryTimeout, media.EndReason);
        Assert.Equal(1, media.TransportStats.RecoveryAttempts);
        Assert.Equal(0, media.TransportStats.CompletedRecoveries);
    }

    [Fact(Timeout = 5000)]
    public async Task StreamStartingOnDependentPicturesAsksForItsFirstIdr()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0) { FirstPictureDeadline = TimeSpan.FromMilliseconds(100) };
        var offer = media.CreateOffer();
        using var feedback = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        media.Answered();
        await peer.SendAsync(SrtpSender.Protect(VideoKey(offer), 1, 0, 100, [0x02, 1, 0, 6, 1], true), media.LocalVideoEndPoint, ct);
        while (feedback.UnprotectRtcp((await peer.ReceiveAsync(ct)).Buffer)?[1] != 192) { }
        Assert.False(media.Video.TryRead(out _));
        Assert.Equal(MediaState.Active, media.State);
    }

    [Fact(Timeout = 5000)]
    public async Task StaticDesktopMissingItsLastInitialStripRequestsARefreshThenFallsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0)
        {
            FirstPictureDeadline = TimeSpan.FromMilliseconds(150),
            RecoveryDeadline = TimeSpan.FromMilliseconds(200)
        };
        var offer = media.CreateOffer();
        media.RequireInitialVideoCanvas();
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        media.Answered();
        await peer.SendAsync(SrtpSender.Protect(VideoKey(offer), 1, 0, 100, [0x28, 1, 0, 8, 1], true),
            media.LocalVideoEndPoint, ct);
        var strip = await media.Video.ReadAsync(ct);
        media.AcknowledgePicture(strip);
        Assert.Equal(0, strip.Strip);
        // No subsequent packet exposes a gap in RTP or DON. One strip cannot fill the viewer.
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(TimeSpan.FromSeconds(2), ct));
        Assert.Equal(MediaEndReason.RecoveryTimeout, media.EndReason);
        Assert.Equal(1, media.TransportStats.RefreshRequestsSent);
        Assert.Equal(0, media.TransportStats.CompletedRecoveries);
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedInitialCanvasAndCaptureOnlyStreamsRemainActiveWhileIdle(bool display)
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0) { FirstPictureDeadline = TimeSpan.FromMilliseconds(300) };
        var offer = media.CreateOffer();
        using var feedback = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        if (display) media.RequireInitialVideoCanvas();
        await peer.SendAsync(SrtpSender.Protect(VideoKey(offer), 1, 0, 100, [0x28, 1, 0, 8, 1], true),
            media.LocalVideoEndPoint, ct);
        media.Answered();
        var strip = await media.Video.ReadAsync(ct);
        if (display) media.ConfirmVideoCanvas(strip.Generation);
        // Receiver reports come every second, so the first-picture deadline has passed.
        while (feedback.UnprotectRtcp((await peer.ReceiveAsync(ct)).Buffer)?[1] != 201) { }
        Assert.Equal(MediaState.Active, media.State);
        Assert.Equal(0, media.TransportStats.RecoveryAttempts);
    }

    [Fact(Timeout = 5000)]
    public async Task LostFragmentRaisesPictureLostWithoutALaterPicture()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = VideoKey(media.CreateOffer());
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        media.PictureLost += () => lost.TrySetResult();
        media.Answered();
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        // The start and end fragments of one IDR, with the middle packet (seq 2) lost.
        await sender.SendAsync(SrtpSender.Protect(key, 1, 0, 100, [0x62, 1, 0x94, 0, 8, 1]), media.LocalVideoEndPoint, ct);
        await sender.SendAsync(SrtpSender.Protect(key, 3, 0, 100, [0x62, 1, 0x54, 0, 8, 2], true), media.LocalVideoEndPoint, ct);
        await lost.Task.WaitAsync(ct);
        Assert.Equal(MediaState.Active, media.State);
        Assert.Equal(1, media.Stats.Abandoned);
        Assert.Equal(1, media.TransportStats.MissingPackets);
    }

    [Fact(Timeout = 5000)]
    public async Task AnswerWithoutVideoFailsAtTheFirstPictureDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0) { FirstPictureDeadline = TimeSpan.FromMilliseconds(50) };
        media.CreateOffer();
        media.OfferSent(Stopwatch.GetTimestamp());
        media.Answered();
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal(MediaEndReason.FirstPictureTimeout, media.EndReason);
    }

    [Fact]
    public void StopBeforeTheOfferIsSentEndsTheVideoThread()
    {
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        var thread = (Thread)typeof(MediaSession).GetField("videoThread",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(media)!;
        // Let the thread reach its wait for the offer to go out.
        while ((thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0) Thread.Sleep(1);
        media.Stop("test");
        Assert.True(thread.Join(1000));
    }

    [Fact(Timeout = 5000)]
    public async Task DisposingAnActiveSessionEndsInFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        media.Answered();
        var changes = new List<MediaState>();
        media.StateChanged += changes.Add;
        media.Dispose();
        media.Dispose();
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal([MediaState.Failed], changes);
        await media.Video.Completion.WaitAsync(ct);
    }
}
