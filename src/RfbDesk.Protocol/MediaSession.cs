using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace RfbDesk.Protocol;

public enum MediaState { Negotiating, Unavailable, Active, Failed }

public readonly record struct MediaStats(
    long VideoPackets, long AudioPackets, long AuthFailures,
    long AccessUnits, long Incomplete, long Abandoned, long Orphans, long Malformed,
    long SkippedPictures, long LateUnits, long Overflows);

public sealed class MediaSession : IDisposable
{
    private readonly Channel<VideoAccessUnit> video = Channel.CreateBounded<VideoAccessUnit>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly object lifecycle = new();
    private readonly Lock statsLock = new();
    private readonly Socket? videoSocket, audioSocket;
    private Thread? videoThread, audioThread;
    private long? offerSentAt, answeredAt;
    private SrtpReceiver? receiver;
    private SrtcpSender? feedback;
    private ReceptionReports? reports;
    private VideoRateFeedback? rateFeedback;
    private SocketAddress? feedbackPeer;
    private long rtcpReceived, rtcpSent;
    private volatile MediaState state = MediaState.Negotiating;
    private volatile bool disposed;

    private readonly HevcDepacketizer depacketizer = new();
    private readonly DonOrder order = new();
    private readonly AccessUnitAssembler assembler = new();
    private readonly List<NalUnit> reassembled = [], ordered = [];
    private long videoPackets, audioPackets, authFailures, accessUnits, overflows;

    public MediaState State => state;
    /// <summary>Raised on the control reader, a media receive thread, or the thread that calls Stop or Dispose.
    /// Disposing a live session also ends in Failed.</summary>
    public event Action<MediaState>? StateChanged;
    /// <summary>Raised on the video receive thread when packet loss costs a picture: a fragment abandoned or
    /// orphaned, a malformed aggregation packet, or a picture left incomplete or skipped.</summary>
    public event Action? PictureLost;
    /// <summary>Complete pictures in decoding order. One consumer reads this 64-picture channel.
    /// A full channel fails the session and completes the channel with an error.</summary>
    public ChannelReader<VideoAccessUnit> Video => video.Reader;
    /// <summary>Authenticated video RTCP datagrams received from the Mac and feedback datagrams sent to it.</summary>
    public (long Received, long Sent) Rtcp => (Interlocked.Read(ref rtcpReceived), Interlocked.Read(ref rtcpSent));
    public MediaStats Stats
    {
        get
        {
            lock (statsLock) return new(videoPackets, Interlocked.Read(ref audioPackets), authFailures,
                accessUnits, assembler.Incomplete, depacketizer.Abandoned, depacketizer.Orphans,
                depacketizer.Malformed, order.Skipped, order.Late, overflows);
        }
    }

    internal bool IsDisposed => disposed;
    internal IPEndPoint LocalVideoEndPoint => (IPEndPoint)videoSocket!.LocalEndPoint!;
    internal IPEndPoint LocalAudioEndPoint => (IPEndPoint)audioSocket!.LocalEndPoint!;
    internal Action<ReadOnlySpan<byte>>? VideoPacketTap { get; set; }
    /// <summary>After the answer, the Mac starts with an IDR of every strip; no picture by then means the
    /// video packets do not reach this socket.</summary>
    internal TimeSpan FirstPictureDeadline { get; set; } = TimeSpan.FromSeconds(5);

    internal MediaSession(MediaState terminal)
    {
        state = terminal;
        video.Writer.Complete();
    }

    internal MediaSession(IPAddress local, int audioPort, int videoPort)
    {
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        try
        {
            audioSocket = Bind(local, audioPort);
            // On macOS closing a UDP socket can leave its blocking receive in recvmsg.
            audioSocket.ReceiveTimeout = 100;
            videoSocket = Bind(local, videoPort);
            videoSocket.ReceiveTimeout = 5;
        }
        catch
        {
            audioSocket?.Dispose();
            videoSocket?.Dispose();
            throw;
        }
    }

    private static Socket Bind(IPAddress local, int port)
    {
        var socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ReceiveBufferSize = 4 << 20;
            socket.Bind(new IPEndPoint(local, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal byte[] CreateOffer()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            static byte[] Key() => RandomNumberGenerator.GetBytes(SrtpReceiver.BlobLength);
            var keys = new MediaOfferKeys(Key(), Key(), Key(), Key());
            try
            {
                byte[] offer = MediaOffer.Create(keys, out uint videoSsrc);
                receiver = new(keys.VideoToViewer);
                feedback = new(keys.VideoToServer);
                reports = new(videoSsrc, "rfbdesk", VideoRateFeedback.ClockRate);
                rateFeedback = new(videoSsrc);
                videoThread = Start("RfbDesk video", ReceiveVideoAfterAnswer);
                return offer;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keys.AudioToServer);
                CryptographicOperations.ZeroMemory(keys.AudioToViewer);
                CryptographicOperations.ZeroMemory(keys.VideoToServer);
                CryptographicOperations.ZeroMemory(keys.VideoToViewer);
            }
        }
    }

    internal void OfferSent(long timestamp)
    {
        lock (lifecycle)
        {
            if (disposed || state != MediaState.Negotiating) return;
            offerSentAt = timestamp;
            Monitor.PulseAll(lifecycle);
        }
    }

    internal void Answered()
    {
        lock (lifecycle)
        {
            if (disposed || state != MediaState.Negotiating) return;
            state = MediaState.Active;
            answeredAt = Stopwatch.GetTimestamp();
            audioThread = Start("RfbDesk audio", ReceiveAudio);
            Monitor.PulseAll(lifecycle);
        }
        StateChanged?.Invoke(MediaState.Active);
    }

    private Thread Start(string name, Action receive)
    {
        var thread = new Thread(() =>
        {
            try { receive(); }
            catch (Exception e) { Fail(e); }
        }) { Name = name, IsBackground = true };
        thread.Start();
        return thread;
    }

    private static bool IsReceiveTimeout(SocketException e) =>
        e.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock;

    private void ReceiveAudio()
    {
        var buffer = new byte[65536];
        while (!disposed && state == MediaState.Active)
        {
            try
            {
                audioSocket!.Receive(buffer);
                if (!disposed && state == MediaState.Active) Interlocked.Increment(ref audioPackets);
            }
            catch (SocketException e) when (IsReceiveTimeout(e)) { }
        }
    }

    private void ReceiveVideoAfterAnswer()
    {
        lock (lifecycle)
        {
            while (!disposed && state == MediaState.Negotiating)
            {
                if (offerSentAt is not long sent)
                {
                    Monitor.Wait(lifecycle);
                    continue;
                }
                var remaining = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(sent);
                if (remaining <= TimeSpan.Zero) break;
                Monitor.Wait(lifecycle, remaining);
            }
        }
        if (state == MediaState.Negotiating && !disposed)
            Fail(new IOException("The Mac sent no media answer within 10 seconds."), onlyNegotiating: true);
        if (!disposed && state == MediaState.Active) ReceiveVideo();
    }

    private void ReceiveVideo()
    {
        var buffer = new byte[65536];
        var from = new SocketAddress(videoSocket!.AddressFamily);
        long reported = Stopwatch.GetTimestamp(), rateReported = reported;
        while (!disposed && state == MediaState.Active)
        {
            int size;
            try { size = videoSocket!.ReceiveFrom(buffer, SocketFlags.None, from); }
            catch (SocketException e) when (IsReceiveTimeout(e))
            {
                size = -1;
            }
            long now = Stopwatch.GetTimestamp();
            byte[]? plain = null;
            bool rejected = false;
            if (size >= 0)
            {
                var packet = buffer.AsSpan(0, size);
                if (size >= 2 && packet[1] is >= 200 and <= 207)
                {
                    var control = receiver!.UnprotectRtcp(packet);
                    rejected = control is null;
                    if (control is not null)
                    {
                        reports!.Compound(control, now);
                        Interlocked.Increment(ref rtcpReceived);
                    }
                }
                else
                {
                    plain = receiver!.UnprotectRtp(packet, out bool authenticated, out ulong index);
                    rejected = !authenticated;
                    if (plain is not null)
                    {
                        VideoPacketTap?.Invoke(plain);
                        uint source = Wire.U32(plain, 8), timestamp = Wire.U32(plain, 4);
                        reports!.Packet(source, index, timestamp, now);
                        if ((plain[1] & 0x7f) == 100)
                            rateFeedback!.Packet(source, timestamp, index, now, size, (plain[1] & 0x80) != 0);
                    }
                }
                // The Mac's video port takes its RTCP (rtcp-mux, §10.4).
                if (!rejected && !from.Equals(feedbackPeer))
                {
                    var peer = new SocketAddress(from.Family, from.Size);
                    from.Buffer.CopyTo(peer.Buffer);
                    lock (lifecycle) feedbackPeer = peer;
                }
            }
            if (feedbackPeer is not null && now - reported >= Stopwatch.Frequency)
            {
                reported = now;
                SendFeedback(reports!.Build(now));
            }
            if (now - rateReported >= Stopwatch.Frequency / 20)
            {
                rateReported = now;
                if (rateFeedback!.Build(now) is { } rate) SendFeedback(rate);
            }

            bool lost;
            lock (statsLock)
            {
                long losses = Losses();
                if (size >= 0) videoPackets++;
                if (rejected) authFailures++;
                if (plain is not null && (plain[1] & 0x7f) == 100)
                    depacketizer.Push(plain, reassembled, now);
                if (reassembled.Count == 0) order.AdvanceTime(now, ordered);
                foreach (var unit in reassembled) order.Add(unit, ordered);
                reassembled.Clear();
                foreach (var unit in ordered)
                {
                    if (assembler.Add(unit) is not { } picture) continue;
                    if (!video.Writer.TryWrite(picture))
                    {
                        if (disposed || state != MediaState.Active) return;
                        overflows++;
                        break;
                    }
                    accessUnits++;
                }
                ordered.Clear();
                lost = Losses() != losses;
            }
            if (overflows > 0)
            {
                Fail(new IOException("The media video channel is full."));
                return;
            }
            if (lost) PictureLost?.Invoke();
            if (accessUnits == 0 && Stopwatch.GetElapsedTime(answeredAt!.Value) > FirstPictureDeadline)
                Fail(new IOException($"No video arrived within {FirstPictureDeadline.TotalSeconds:0} seconds of the media answer."));
        }
    }

    /// <summary>Acknowledges a successfully decoded strip, including when a newer strip supersedes it
    /// before presentation. The four strips share an RTP timestamp and have distinct DONs.</summary>
    public void AcknowledgePicture(VideoAccessUnit unit)
    {
        if (reports is null || state != MediaState.Active) return;
        Span<byte> ack = stackalloc byte[16];
        Wire.Put32(ack, 0, 0x80cc0003); // RTCP APP, 16 bytes.
        Wire.Put32(ack, 4, reports.Ssrc);
        Wire.Put32(ack, 8, 5);
        Wire.Put32(ack, 12, unit.Don);
        SendFeedback(ack);
    }

    private void SendFeedback(ReadOnlySpan<byte> plain)
    {
        // The receive and decode threads share one SRTCP index and send in that same order.
        lock (lifecycle)
        {
            if (state != MediaState.Active || feedbackPeer is null) return;
            var packet = feedback!.Protect(plain);
            try
            {
                videoSocket!.SendTo(packet, SocketFlags.None, feedbackPeer);
                Interlocked.Increment(ref rtcpSent);
            }
            catch (SocketException) { } // Feedback is best effort over UDP.
        }
    }

    private long Losses() => depacketizer.Abandoned + depacketizer.Orphans + depacketizer.Malformed +
        assembler.Incomplete + order.Skipped;

    /// <summary>Gives up the media path: the session fails, the video channel completes with an error,
    /// and RfbSession goes back to framebuffer updates. Safe to call from any thread.</summary>
    public void Stop(string reason) => Fail(new IOException(reason));

    private void Fail(Exception error, bool onlyNegotiating = false)
    {
        lock (lifecycle)
        {
            if (disposed || state == MediaState.Failed || (onlyNegotiating && state != MediaState.Negotiating)) return;
            state = MediaState.Failed;
            CloseSockets();
            video.Writer.TryComplete(error);
            Monitor.PulseAll(lifecycle); // Wakes a video thread still waiting for the offer to go out.
        }
        StateChanged?.Invoke(MediaState.Failed);
    }

    private void CloseSockets()
    {
        audioSocket?.Dispose();
        videoSocket?.Dispose();
    }

    public void Dispose()
    {
        bool ended;
        lock (lifecycle)
        {
            ended = !disposed && state is MediaState.Negotiating or MediaState.Active;
            if (ended) state = MediaState.Failed;
            disposed = true;
            Monitor.PulseAll(lifecycle);
            CloseSockets();
        }
        if (Thread.CurrentThread != audioThread) audioThread?.Join();
        if (Thread.CurrentThread != videoThread) videoThread?.Join();
        lock (lifecycle)
        {
            receiver?.Dispose();
            receiver = null;
            feedback?.Dispose();
            feedback = null;
            video.Writer.TryComplete();
        }
        if (ended) StateChanged?.Invoke(MediaState.Failed);
    }
}
