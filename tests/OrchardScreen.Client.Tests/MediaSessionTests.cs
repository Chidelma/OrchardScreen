using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace OrchardScreen.Client.Tests;

public class MediaSessionTests
{
    private static byte[] VideoKey(byte[] offer) =>
        offer.AsSpan(0x80 + Wire.U16(offer, 0x0a) + 46, 46).ToArray();

    [Fact(Timeout = 5000)]
    public async Task DetachingVideoPacketTapWaitsForCallbackAndSkipsLaterPackets()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = VideoKey(media.CreateOffer());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        async Task Send(byte seq) =>
            await peer.SendAsync(SrtpSender.Protect(key, seq, 0, 20, [0x28, 1, 0, seq, 1], true),
                media.LocalVideoEndPoint, ct);

        int callbacks = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        media.VideoPacketTap = _ =>
        {
            Interlocked.Increment(ref callbacks);
            entered.TrySetResult();
            release.Wait();
        };
        media.Answered(Stopwatch.GetTimestamp(), 20);
        var detach = new Thread(() => media.VideoPacketTap = null) { IsBackground = true };
        try
        {
            await Send(1);
            await entered.Task.WaitAsync(ct);
            detach.Start();
            // The setter is the thread's only operation. Observe it blocked or finished before releasing the tap.
            while (detach.IsAlive && !detach.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
                await Task.Yield();
            Assert.True(detach.IsAlive, "Detaching returned while the callback was still running.");
        }
        finally { release.Set(); }

        Assert.True(detach.Join(TimeSpan.FromSeconds(1)));
        await Send(2);
        Assert.Equal(1, (await media.Video.ReadAsync(ct)).Don);
        Assert.Equal(2, (await media.Video.ReadAsync(ct)).Don);
        Assert.Equal(1, callbacks);
    }

    [Theory(Timeout = 5000)]
    [InlineData(null)] // Established stream with no display change
    [InlineData(0)]    // 0x1d is in flight
    [InlineData(11)]   // The Mac never acknowledged the display change
    public async Task VideoFeedbackToAClosedPeerPortDuringAndOutsideResize(int? secondsSinceRequest)
    {
        var ct = TestContext.Current.CancellationToken;
        long? sent = Stopwatch.GetTimestamp() - secondsSinceRequest * Stopwatch.Frequency;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0, () => sent);
        var key = VideoKey(media.CreateOffer());
        media.Answered(Stopwatch.GetTimestamp(), 20);

        IPEndPoint endpoint;
        VideoAccessUnit first;
        using (var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            endpoint = (IPEndPoint)peer.Client.LocalEndPoint!;
            await peer.SendAsync(SrtpSender.Protect(key, 1, 0, 20, [0x28, 1, 0, 8, 0x99], true),
                media.LocalVideoEndPoint, ct);
            first = await media.Video.ReadAsync(ct);
        }
        // The Mac closes this port during a display change. On Windows a late RTCP ACK
        // gets an ICMP port-unreachable response, reported on the next UDP receive.
        media.AcknowledgePicture(first);
        if (OperatingSystem.IsWindows() && secondsSinceRequest != 0)
        {
            var error = await Assert.ThrowsAsync<SocketException>(() => media.Video.Completion.WaitAsync(ct));
            Assert.Equal(SocketError.ConnectionReset, error.SocketErrorCode);
            Assert.Equal(MediaEndReason.ReceiveFailed, media.EndReason);
            return;
        }
        using var reopened = new UdpClient(endpoint);
        await reopened.SendAsync(SrtpSender.Protect(key, 2, 0, 20, [2, 1, 0, 9, 1], true),
            media.LocalVideoEndPoint, ct);
        Assert.Equal(9, (await media.Video.ReadAsync(ct)).Don);
        Assert.Equal(MediaState.Active, media.State);
    }

    [Fact(Timeout = 6000)]
    public async Task VideoPeerReceivesRateFeedbackAndExplicitDecodedStripAcks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var offer = media.CreateOffer();
        var key = VideoKey(offer);
        using var receiver = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        using var mac = new UdpClient(AddressFamily.InterNetwork);
        Assert.Equal(default, media.Snapshot.Transport);
        media.Answered(Stopwatch.GetTimestamp());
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
        var stats = media.Snapshot.Transport;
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
        media.Answered(Stopwatch.GetTimestamp());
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
        while (media.Snapshot.Stats.AudioPackets == 0) await Task.Delay(1, ct);
        media.Dispose();
        await media.Video.Completion.WaitAsync(ct);
        Assert.Equal(new MediaStats(7, 1, 1, 2, 0, 0, 0, 0, 0, 0, 0), media.Snapshot.Stats);
        var stats = media.Snapshot.Transport;
        Assert.Equal(4, stats.ReceivedPackets);
        Assert.Equal(4, stats.ExpectedPackets);
        Assert.Equal(0, stats.MissingPackets);
        Assert.Equal(1, stats.RtcpReceived);
        Assert.Equal(tapped.Sum(packet => packet.Length + 10), stats.VideoRtpBytes);
        Assert.Equal(4, tapped.Count);
        Assert.Equal(Convert.FromHexString("0201000911"), tapped[^1][12..]);
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResizeSwitchesStripGroupAndParametersWithoutClosingAudio(bool reuse)
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var first = media.CreateOffer(retainForReuse: reuse);
        media.Answered(Stopwatch.GetTimestamp(), videoBaseSsrc: 20);
        using var mac = new UdpClient(AddressFamily.InterNetwork);
        async Task Send(byte[] offer, uint source, ushort sequence, byte[] payload, bool marker = true) =>
            await mac.SendAsync(SrtpSender.Protect(VideoKey(offer), sequence, 0, source, payload, marker, 1200),
                media.LocalVideoEndPoint, ct);
        async Task Audio(byte[] offer, uint source, ushort seq) =>
            await mac.SendAsync(SrtpSender.Protect(offer[0x52..0x80], seq, 0, source, [9], true, (uint)seq * 480, 101),
                media.LocalAudioEndPoint, ct);
        static byte[] Sets(byte don, byte tag) =>
            [0x60, 1, 0, don, 0, 3, 0x40, 1, tag, 0, 3, 0x42, 1, tag, 0, 3, 0x44, 1, tag];
        await Send(first, 20, 1, Sets(8, 41), false);
        await Send(first, 20, 2, [0x28, 1, 0, 8, 99]);
        var old = await media.Video.ReadAsync(ct);
        Assert.Equal(0, old.Generation);
        // A partial FU and an old DON deliberately straddle the transition.
        await Send(first, 20, 3, [0x62, 1, 0x81, 0, 9, 2], false);
        await Audio(first, 33, 10);
        Assert.Equal((ushort)10, (await media.Audio.ReadAsync(ct)).Sequence);

        var layout = new DisplayLayout(1572, 896, 3144, 1792, 0, 0, []);
        var second = Assert.IsType<byte[]>(media.BeginReoffer(layout, reuse));
        Assert.Equal(reuse, first.SequenceEqual(second));
        Assert.True(media.ReofferPending);
        Assert.Null(media.BeginReoffer(layout, reuse));
        media.OfferSent(Stopwatch.GetTimestamp());
        await Audio(first, 33, 11);
        Assert.Equal((ushort)11, (await media.Audio.ReadAsync(ct)).Sequence);
        long firstBytes = media.Snapshot.Transport.VideoRtpBytes;
        media.Answered(Stopwatch.GetTimestamp(), videoBaseSsrc: 70);
        media.Answered(Stopwatch.GetTimestamp(), videoBaseSsrc: 20); // unsolicited duplicate
        Assert.False(media.ReofferPending);
        media.AcknowledgePicture(old);
        await Send(first, 20, 4, [0x62, 1, 0x41, 0, 9, 3]);
        await Send(first, 21, 1, [0x28, 1, 0, 10, 2]);
        // A bare IDR cannot borrow either the retired parameters or source mapping.
        await Send(second, 70, 1, [0x28, 1, 0, 60, 1]);
        await Send(second, 70, 2, Sets(61, 42), false);
        await Send(second, 70, 3, [0x28, 1, 0, 61, 99]);
        var idr = await media.Video.ReadAsync(ct);
        Assert.Equal((1, 0, (ushort)61), (idr.Generation, idr.Strip, idr.Don));
        Assert.Same(layout, idr.Layout);
        Assert.Equal(Convert.FromHexString("0000000140012A0000000142012A0000000144012A00000001280163"), idr.Data);
        for (ushort strip = 1; strip < 4; strip++)
        {
            await Send(second, (uint)(70 + strip), 1, [2, 1, 0, (byte)(61 + strip), 7]);
            var next = await media.Video.ReadAsync(ct);
            Assert.Equal((1, (int)strip), (next.Generation, next.Strip));
        }
        media.AcknowledgePicture(old);
        Assert.Equal(0, media.Snapshot.Transport.PictureAcksSent);
        Assert.Equal(0, media.Snapshot.Transport.RecoveryAttempts);
        Assert.True(media.Snapshot.Transport.VideoRtpBytes > firstBytes);
        media.AcknowledgePicture(idr);
        Assert.Equal(1, media.Snapshot.Transport.PictureAcksSent);
        using var feedback = new SrtpReceiver(second.AsSpan(0x80 + Wire.U16(second, 0x0a), 46));
        bool receivedReport = false, receivedAck = false;
        while (!receivedReport || !receivedAck)
        {
            var packet = feedback.UnprotectRtcp((await mac.ReceiveAsync(ct)).Buffer);
            if (packet is null) continue; // Previous generation's protected feedback can still be in flight.
            if (packet[1] == 204 && Wire.U32(packet, 8) == 5)
            {
                Assert.Equal((uint)idr.Don, Wire.U32(packet, 12));
                receivedAck = true;
            }
            if (packet[1] == 201 && (packet[0] & 31) == 4)
            {
                Assert.Equal([70u, 71u, 72u, 73u], Enumerable.Range(0, 4).Select(i => Wire.U32(packet, 8 + i * 24)));
                receivedReport = true;
            }
        }
        uint newAudioSource = 89;
        await Audio(second, newAudioSource, 12);
        Assert.Equal(newAudioSource, (await media.Audio.ReadAsync(ct)).Ssrc);
        await Audio(first, 33, 13); // old source, still authentically keyed when reusing the offer
        await Audio(second, newAudioSource, 14);
        Assert.Equal((ushort)14, (await media.Audio.ReadAsync(ct)).Sequence);
        Assert.Equal(MediaState.Active, media.State);
    }

    [Fact(Timeout = 5000)]
    public async Task AudioKeyPromotionAcceptsNewSourceEvenAfterAnEarlierSourceSwitch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var first = media.CreateOffer();
        media.Answered(Stopwatch.GetTimestamp(), videoBaseSsrc: 20);
        using var mac = new UdpClient(AddressFamily.InterNetwork);
        async Task Audio(byte[] offer, uint source, ushort seq) =>
            await mac.SendAsync(SrtpSender.Protect(offer[0x52..0x80], seq, 0, source, [9], true, (uint)seq * 480, 101),
                media.LocalAudioEndPoint, ct);

        await Audio(first, 33, 1);
        Assert.Equal(33u, (await media.Audio.ReadAsync(ct)).Ssrc);

        var second = Assert.IsType<byte[]>(media.BeginReoffer(new(1572, 896, 3144, 1792, 0, 0, [])));
        media.OfferSent(Stopwatch.GetTimestamp());
        // An old-key source switch before the new key arrives consumes audioSourceMayChange.
        await Audio(first, 34, 2);
        Assert.Equal(34u, (await media.Audio.ReadAsync(ct)).Ssrc);

        media.Answered(Stopwatch.GetTimestamp(), videoBaseSsrc: 70);
        await Audio(second, 89, 1);
        var promoted = await media.Audio.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(1), ct);
        Assert.Equal(89u, promoted.Ssrc);
    }

    [Fact(Timeout = 5000)]
    public async Task ReofferWithNoAnswerTimesOutAndIgnoresLateAnswer()
    {
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        media.Answered(Stopwatch.GetTimestamp());
        Assert.NotNull(media.BeginReoffer(new(100, 100, 200, 200, 0, 0, [])));
        media.OfferSent(Stopwatch.GetTimestamp() - 11 * Stopwatch.Frequency);
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(TestContext.Current.CancellationToken));
        media.Answered(Stopwatch.GetTimestamp());
        Assert.Equal(MediaEndReason.NegotiationTimeout, media.EndReason);
        Assert.False(media.ReofferPending);
    }

    [Fact(Timeout = 5000)]
    public async Task AudioDeliversOwnedPayloadsUsingItsOwnKeyAndSkipsControlAndReplays()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var offer = media.CreateOffer();
        var key = offer[0x52..(0x52 + SrtpReceiver.BlobLength)];
        media.Answered(Stopwatch.GetTimestamp());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        byte[] Packet(byte[] crypto, ushort sequence, byte payload, byte type = 101) =>
            SrtpSender.Protect(crypto, sequence, 0, 42, [payload], true, (uint)(sequence * 480), type);
        var first = Packet(key, 10, 91);
        using var sender = new SrtcpSender(key);
        byte[] sr = new byte[28];
        sr[0] = 0x80;
        sr[1] = 200;
        Wire.Put16(sr, 2, 6);
        foreach (var wire in new[] { first, first, Packet(VideoKey(offer), 11, 0),
                     Packet(key, 11, 0, 100), sender.Protect(sr), Packet(key, 11, 92) })
            await peer.SendAsync(wire, media.LocalAudioEndPoint, ct);
        var a = await media.Audio.ReadAsync(ct);
        var b = await media.Audio.ReadAsync(ct);
        Assert.Equal((42u, (ushort)10, 4800u, (byte)91), (a.Ssrc, a.Sequence, a.RtpTimestamp, Assert.Single(a.Payload)));
        Assert.Equal((42u, (ushort)11, 5280u, (byte)92), (b.Ssrc, b.Sequence, b.RtpTimestamp, Assert.Single(b.Payload)));
        media.Dispose();
        await media.Audio.Completion.WaitAsync(ct);
    }

    [Theory(Timeout = 5000)]
    [InlineData(10)]
    [InlineData(65534)]
    public async Task AudioCountsMissingSequencesAtReleaseAndAuthenticLateArrivals(int first)
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = media.CreateOffer()[0x52..0x80];
        media.Answered(Stopwatch.GetTimestamp());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        async Task Send(int index) =>
            await peer.SendAsync(SrtpSender.Protect(key, (ushort)index, (uint)index >> 16, 42, [1], payloadType: 101),
                media.LocalAudioEndPoint, ct);

        Assert.Null(media.Snapshot.Stats.AudioGapPackets);
        await Send(first);
        var immediate = await media.Audio.ReadAsync(ct);
        Assert.InRange(immediate.Released - immediate.Arrived, 0, RtpPacketOrder.WaitTicks - 1);
        await Send(first + 4);
        var delayed = await media.Audio.ReadAsync(ct); // The timeout releases it across three missing sequences.
        Assert.Equal((ushort)(first + 4), delayed.Sequence);
        Assert.True(delayed.Released - delayed.Arrived >= RtpPacketOrder.WaitTicks);
        await Send(first + 1);
        await Send(first + 1); // SRTP rejects the replay before ordering.
        await Send(first + 5);
        Assert.Equal((ushort)(first + 5), (await media.Audio.ReadAsync(ct)).Sequence);
        var stats = media.Snapshot.Stats;
        Assert.Equal(3, stats.AudioGapPackets);
        Assert.Equal(1, stats.AudioLatePackets);
        Assert.Equal(0, stats.AudioQueueDrops);
    }

    [Fact(Timeout = 5000)]
    public async Task SlowAudioReaderDropsOldestPacketsWithoutRecordingNetworkLoss()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var key = media.CreateOffer()[0x52..0x80];
        media.Answered(Stopwatch.GetTimestamp());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        for (ushort i = 1; i <= 11; i++)
            await peer.SendAsync(SrtpSender.Protect(key, i, 0, 42, [1], payloadType: 101), media.LocalAudioEndPoint, ct);
        while (media.Snapshot.Stats.AudioQueueDrops is not >= 3) await Task.Delay(1, ct);
        for (ushort i = 4; i <= 11; i++)
            Assert.Equal(i, (await media.Audio.ReadAsync(ct)).Sequence);
        var stats = media.Snapshot.Stats;
        Assert.Equal(3, stats.AudioQueueDrops);
        Assert.Equal(0, stats.AudioGapPackets);
        Assert.Equal(0, stats.AudioLatePackets);
    }

    [Fact(Timeout = 5000)]
    public async Task AudioResumesOnTheSamePortWithTheSameSrtpStateAfterLosingItsSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = AudioMediaReceiver.Bind(new(IPAddress.Loopback, 0));
        using var media = new MediaSession(socket, 0);
        var offer = media.CreateOffer();
        var key = offer[0x52..(0x52 + SrtpReceiver.BlobLength)];
        var endpoint = media.LocalAudioEndPoint;
        media.Answered(Stopwatch.GetTimestamp());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        byte[] first = SrtpSender.Protect(key, ushort.MaxValue, 0, 42, [91], true, 480, 101);
        await peer.SendAsync(first, endpoint, ct);
        Assert.Equal(ushort.MaxValue, (await media.Audio.ReadAsync(ct)).Sequence);

        // Invalidate only the actual UDP socket while the authenticated session stays connected.
        socket.Dispose();
        byte[] next = SrtpSender.Protect(key, 0, 1, 42, [92], true, 960, 101);
        var received = media.Audio.ReadAsync(ct).AsTask();
        while (!received.IsCompleted)
        {
            await peer.SendAsync(first, endpoint, ct); // An old packet must still be rejected as a replay.
            await peer.SendAsync(next, endpoint, ct);
            await Task.WhenAny(received, Task.Delay(TimeSpan.FromMilliseconds(10), ct));
        }

        var packet = await received;
        Assert.Equal(((ushort)0, (byte)92), (packet.Sequence, Assert.Single(packet.Payload)));
        await peer.SendAsync(SrtpSender.Protect(key, 1, 1, 42, [93], true, 1440, 101), endpoint, ct);
        Assert.Equal((ushort)1, (await media.Audio.ReadAsync(ct)).Sequence);
        Assert.Equal(MediaState.Active, media.State);
        Assert.Equal(1, media.Snapshot.Stats.AudioReceiveErrors);
        Assert.Equal(1, media.Snapshot.Stats.AudioSocketReopens);
    }

    [Fact(Timeout = 5000)]
    public async Task UnansweredOfferExpiresAndIgnoresALateAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        media.OfferSent(Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency);
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
        media.Answered(Stopwatch.GetTimestamp());
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal(MediaEndReason.NegotiationTimeout, media.EndReason);
    }

    [Theory(Timeout = 8000)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FullVideoChannelDiscardsTheBacklogAndRequestsANewBaseIdr(bool peerRefreshes, bool display)
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var offer = media.CreateOffer();
        var key = VideoKey(offer);
        using var feedback = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        var overflow = new TaskCompletionSource<MediaState>(TaskCreationOptions.RunContinuationsAsynchronously);
        media.PictureLost += () => overflow.TrySetResult(media.State);
        media.StateChanged += state => { if (state == MediaState.Failed) overflow.TrySetResult(state); };
        if (display) media.RequireInitialVideoCanvas();
        media.Answered(Stopwatch.GetTimestamp());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        async Task Send(byte don, bool idr = false) =>
            await peer.SendAsync(SrtpSender.Protect(key, don, 0, 10, [(byte)(idr ? 40 : 2), 1, 0, don, 1], true),
                media.LocalVideoEndPoint, ct);
        await Send(0, idr: true);
        var inFlight = await media.Video.ReadAsync(ct);
        if (display) media.ConfirmVideoCanvas(inFlight.Generation);
        else media.ConfirmCapturedPicture(inFlight);
        for (byte i = 1; i <= 65; i++) await Send(i);

        Assert.Equal(MediaState.Active, await overflow.Task.WaitAsync(ct));
        Assert.Equal(1, media.VideoGeneration);
        Assert.False(media.Video.TryRead(out _));
        Assert.Equal(1, media.Snapshot.Stats.Overflows);
        Assert.Equal(1, media.Snapshot.Transport.RecoveryAttempts);
        while (feedback.UnprotectRtcp((await peer.ReceiveAsync(ct)).Buffer)?[1] != 192) { }
        media.AcknowledgePicture(inFlight);
        media.ConfirmVideoCanvas(inFlight.Generation);
        Assert.Equal(0, media.Snapshot.Transport.PictureAcksSent);
        Assert.Equal(0, media.Snapshot.Transport.CompletedRecoveries);
        await Send(66);
        if (!peerRefreshes)
        {
            await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
            Assert.Equal(MediaState.Failed, media.State);
            Assert.Equal(MediaEndReason.RecoveryTimeout, media.EndReason);
            return;
        }

        await Send(67, idr: true);
        var refreshed = await media.Video.ReadAsync(ct);
        Assert.Equal((67, 1, true, 0), ((int)refreshed.Don, refreshed.Generation, refreshed.Irap, refreshed.Strip));
        if (display) media.ConfirmVideoCanvas(refreshed.Generation);
        else media.ConfirmCapturedPicture(refreshed);
        await Send(68);
        var following = await media.Video.ReadAsync(ct);
        Assert.Equal((68, 1, false), ((int)following.Don, following.Generation, following.Irap));
        Assert.Equal(MediaState.Active, media.State);
        Assert.Equal(1, media.Snapshot.Stats.Overflows);
        Assert.Equal(1, media.Snapshot.Transport.CompletedRecoveries);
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
        media.Answered(Stopwatch.GetTimestamp());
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
        Assert.Equal(0, media.Snapshot.Transport.PictureAcksSent);
        Assert.Equal(0, media.Snapshot.Transport.CompletedRecoveries);
        media.AcknowledgePicture(refreshed);
        media.ConfirmVideoCanvas(refreshed.Generation);
        media.ConfirmVideoCanvas(refreshed.Generation);
        Assert.Equal(1, media.Snapshot.Transport.RecoveryAttempts);
        Assert.Equal(1, media.Snapshot.Transport.CompletedRecoveries);
        Assert.Equal(1, media.Snapshot.Transport.RefreshRequestsSent);
        Assert.Equal(1, media.Snapshot.Transport.PictureAcksSent);
        await Send(8, [0x02, 1, 0, 13, 7]);
        var following = await media.Video.ReadAsync(ct);
        Assert.Equal(13, following.Don);
        Assert.Equal(refreshed.Generation, following.Generation);
        Assert.Equal(MediaState.Active, media.State);
    }

    [Fact(Timeout = 8000)]
    public async Task LostFragmentWithNoReplyToTheRefreshEndsTheVideoSession()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        var offer = media.CreateOffer();
        var key = VideoKey(offer);
        using var feedback = new SrtpReceiver(offer.AsSpan(0x80 + Wire.U16(offer, 0x0a), 46));
        var lost = new TaskCompletionSource<MediaState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        media.PictureLost += () => lost.TrySetResult(media.State);
        media.StateChanged += state => { if (state == MediaState.Failed) failed.TrySetResult(); };
        media.Answered(Stopwatch.GetTimestamp());
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        // The start and end fragments of one IDR, with the middle packet (seq 2) lost.
        await sender.SendAsync(SrtpSender.Protect(key, 1, 0, 100, [0x62, 1, 0x94, 0, 8, 1]), media.LocalVideoEndPoint, ct);
        await sender.SendAsync(SrtpSender.Protect(key, 3, 0, 100, [0x62, 1, 0x54, 0, 8, 2], true), media.LocalVideoEndPoint, ct);
        Assert.Equal(MediaState.Active, await lost.Task.WaitAsync(ct));
        Assert.Equal(1, media.Snapshot.Stats.Abandoned);
        Assert.Equal(1, media.Snapshot.Transport.MissingPackets);
        while (feedback.UnprotectRtcp((await sender.ReceiveAsync(ct)).Buffer)?[1] != 192) { }

        // The peer received the FIR but sends no replacement picture.
        await Assert.ThrowsAsync<IOException>(() => media.Video.Completion.WaitAsync(ct));
        await failed.Task.WaitAsync(ct);
        Assert.Equal(MediaEndReason.RecoveryTimeout, media.EndReason);
    }

    [Fact(Timeout = 5000)]
    public async Task AnswerWithoutVideoFailsAtTheFirstPictureDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        media.CreateOffer();
        media.Answered(Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency);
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
        media.Answered(Stopwatch.GetTimestamp());
        var changes = new List<MediaState>();
        media.StateChanged += changes.Add;
        media.Dispose();
        media.Dispose();
        Assert.Equal(MediaState.Failed, media.State);
        Assert.Equal([MediaState.Failed], changes);
        await media.Video.Completion.WaitAsync(ct);
    }
}
