using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace OrchardScreen.Client;

public enum MediaState { Negotiating, Unavailable, Active, Failed }

public readonly record struct MediaStats(
    long VideoPackets, long AudioPackets, long AuthFailures,
    long AccessUnits, long Incomplete, long Abandoned, long Orphans, long Malformed,
    long SkippedPictures, long LateUnits, long Overflows)
{
    public int AudioReceiveErrors { get; init; }
    public int AudioSocketReopens { get; init; }
    public SocketError? LastAudioSocketError { get; init; }
}

public sealed class MediaSession : IDisposable
{
    private const int VideoReceiveTimeoutMs = 5;
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);
    private static readonly int AudioReceiveTimeoutMs = (int)Math.Ceiling(RtpPacketOrder.WaitTicks * 1000.0 / Stopwatch.Frequency);
    // One decoder reads pictures. On overflow the UDP publisher also drains invalidated pictures.
    private readonly Channel<VideoAccessUnit> video = Channel.CreateBounded<VideoAccessUnit>(64);
    // A slow output device must not block the UDP reader or accumulate stale audio.
    private readonly Channel<AudioPacket> audio = Channel.CreateBounded<AudioPacket>(
        new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object lifecycle = new();
    private readonly Lock statsLock = new();
    private readonly Socket? videoSocket;
    private readonly IPEndPoint? audioEndPoint;
    private readonly Func<long?>? pendingDisplayRequest;
    private Socket? audioSocket;
    private Thread? videoThread, audioThread;
    private long? offerSentAt;
    private volatile bool reofferPending;
    private byte[]? currentOffer;
    private uint localVideoSsrc;
    private SrtpReceiver? nextAudioReceiver;
    private uint? audioSource;
    private bool audioSourceMayChange;
    private readonly HashSet<uint> retiredAudioSources = [];
    private readonly RtpPacketOrder audioOrder = new();
    private SrtpReceiver? receiver, audioReceiver;
    private SrtcpSender? feedback;
    private ReceptionReports? reports;
    private VideoRateFeedback? rateFeedback;
    private SocketAddress? feedbackPeer;
    private long rtcpReceived, rtcpSent, pictureAcksSent, refreshRequestsSent;
    private int? reportedRateKbps;
    private double? reportedQueueMs;
    private long? lastRateSampleTimestamp;
    private volatile MediaState state = MediaState.Negotiating;
    private volatile bool disposed;
    private MediaEndReason? endReason;

    private readonly HevcVideoReceiver pictures = new();
    private long videoPackets, audioPackets, authFailures;
    private int audioReceiveErrors, audioSocketReopens;
    private SocketError? lastAudioSocketError;
    private long? lastAudioReopenAttempt;

    public MediaState State => state;
    public bool ReofferPending => reofferPending;
    public int VideoGeneration { get { lock (statsLock) return pictures.Generation; } }
    public MediaEndReason? EndReason { get { lock (lifecycle) return endReason; } }
    /// <summary>Raised on the control reader, a media receive thread, or the thread that calls Stop or Dispose.
    /// Disposing a live session also ends in Failed.</summary>
    public event Action<MediaState>? StateChanged;
    /// <summary>Raised on the receive thread when the incoming stream needs a new decoding reference.</summary>
    public event Action? PictureLost;
    /// <summary>Complete pictures in decoding order for one consumer. If its 64-picture queue fills,
    /// the receiver discards the backlog and restarts on a new generation's base-strip IDR.</summary>
    public ChannelReader<VideoAccessUnit> Video => video.Reader;
    public ChannelReader<AudioPacket> Audio => audio.Reader;
    /// <summary>Authenticated video RTCP datagrams received from the Mac and feedback datagrams sent to it.</summary>
    public (long Received, long Sent) Rtcp => (Interlocked.Read(ref rtcpReceived), Interlocked.Read(ref rtcpSent));
    public MediaTransportStats TransportStats
    {
        get
        {
            lock (statsLock)
            {
                var totals = reports?.Totals() ?? default;
                return new(reports?.ReceivedBytes ?? 0, totals.Received, totals.Expected, reports?.ReorderedPackets ?? 0,
                    totals.MaxJitterMs, reports?.LastPacketTimestamp, Interlocked.Read(ref rtcpReceived),
                    rtcpSent, pictureAcksSent, reportedRateKbps, reportedQueueMs, lastRateSampleTimestamp,
                    pictures.RecoveryAttempts, pictures.CompletedRecoveries, refreshRequestsSent);
            }
        }
    }
    public MediaStats Stats
    {
        get
        {
            lock (statsLock) return new(videoPackets, Interlocked.Read(ref audioPackets), authFailures,
                pictures.AccessUnits, pictures.Assembler.Incomplete, pictures.Depacketizer.Abandoned, pictures.Depacketizer.Orphans,
                pictures.Depacketizer.Malformed, pictures.Order.Skipped, pictures.Order.Late, pictures.Overflows)
            {
                AudioReceiveErrors = audioReceiveErrors, AudioSocketReopens = audioSocketReopens,
                LastAudioSocketError = lastAudioSocketError,
            };
        }
    }

    internal bool IsDisposed => disposed;
    internal IPEndPoint LocalVideoEndPoint => (IPEndPoint)videoSocket!.LocalEndPoint!;
    internal IPEndPoint LocalAudioEndPoint => audioEndPoint!;
    internal Action<ReadOnlySpan<byte>>? VideoPacketTap { get; set; }

    internal MediaSession(MediaState terminal, MediaEndReason reason)
    {
        endReason = reason;
        state = terminal;
        video.Writer.Complete();
        audio.Writer.Complete();
    }

    internal MediaSession(IPAddress local, int audioPort, int videoPort, Func<long?>? pendingDisplayRequest = null)
    {
        this.pendingDisplayRequest = pendingDisplayRequest;
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        try
        {
            // On macOS closing a UDP socket can leave its blocking receive in recvmsg.
            audioSocket = Bind(new(local, audioPort), AudioReceiveTimeoutMs);
            audioEndPoint = (IPEndPoint)audioSocket.LocalEndPoint!;
            videoSocket = Bind(new(local, videoPort), VideoReceiveTimeoutMs);
        }
        catch
        {
            audioSocket?.Dispose();
            videoSocket?.Dispose();
            throw;
        }
    }

    private static Socket Bind(IPEndPoint endPoint, int receiveTimeoutMs)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ReceiveBufferSize = 4 << 20;
            socket.ReceiveTimeout = receiveTimeoutMs;
            socket.Bind(endPoint);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal byte[] CreateOffer(bool retainForReuse = false)
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            byte[] offer = PrepareOffer(retainForReuse);
            videoThread = Start("OrchardScreen video", ReceiveVideoAfterAnswer);
            return offer;
        }
    }

    internal void SetInitialLayout(DisplayLayout layout)
    {
        lock (statsLock) pictures.Layout = layout;
    }

    private byte[] PrepareOffer(bool retainForReuse)
    {
        static byte[] Key() => RandomNumberGenerator.GetBytes(SrtpReceiver.BlobLength);
        var keys = new MediaOfferKeys(Key(), Key(), Key(), Key());
        try
        {
            byte[] offer = MediaOffer.Create(keys, out localVideoSsrc);
            if (currentOffer is not null) CryptographicOperations.ZeroMemory(currentOffer);
            currentOffer = retainForReuse ? (byte[])offer.Clone() : null;
            if (audioReceiver is null) audioReceiver = new(keys.AudioToViewer);
            else
            {
                nextAudioReceiver?.Dispose();
                nextAudioReceiver = new(keys.AudioToViewer);
            }
            receiver?.Dispose();
            feedback?.Dispose();
            receiver = new(keys.VideoToViewer);
            feedback = new(keys.VideoToServer);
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

    internal byte[]? BeginReoffer(DisplayLayout layout, bool reuseOffer = false)
    {
        lock (lifecycle)
        lock (statsLock)
        {
            if (disposed || state != MediaState.Active || reofferPending) return null;
            if (reuseOffer && currentOffer is null)
                throw new InvalidOperationException("The initial media offer was not retained for a reuse experiment.");
            reofferPending = true;
            offerSentAt = null;
            pictures.StartStream(layout, reuseOffer);
            audioSourceMayChange = true;
            feedbackPeer = null;
            reportedRateKbps = null;
            reportedQueueMs = null;
            lastRateSampleTimestamp = null;
            // Keeping the offer also keeps the SRTP replay windows and the outgoing SRTCP index.
            return reuseOffer ? (byte[])currentOffer!.Clone() : PrepareOffer(retainForReuse: currentOffer is not null);
        }
    }

    internal void OfferSent(long timestamp)
    {
        lock (lifecycle)
        {
            if (disposed || state != MediaState.Negotiating && !reofferPending) return;
            offerSentAt = timestamp;
            Monitor.PulseAll(lifecycle);
        }
    }

    internal void Answered(long timestamp, uint? videoBaseSsrc = null)
    {
        lock (lifecycle)
        {
            if (disposed || state != MediaState.Negotiating && !reofferPending) return;
            bool initial = state == MediaState.Negotiating;
            lock (statsLock)
            {
                if (reports is null) reports = new(localVideoSsrc, "orchardscreen", VideoRateFeedback.ClockRate);
                else reports.StartStream(localVideoSsrc);
                rateFeedback = new(localVideoSsrc);
                pictures.Answered(timestamp, videoBaseSsrc);
                reofferPending = false;
                state = MediaState.Active;
            }
            offerSentAt = null;
            if (initial) audioThread = Start("OrchardScreen audio", ReceiveAudio);
            Monitor.PulseAll(lifecycle);
        }
        StateChanged?.Invoke(MediaState.Active);
    }

    private Thread Start(string name, Action receive)
    {
        var thread = new Thread(() =>
        {
            try { receive(); }
            catch (Exception e) { Fail(e, MediaEndReason.ReceiveFailed); }
        }) { Name = name, IsBackground = true };
        thread.Start();
        return thread;
    }

    private static bool IsReceiveTimeout(SocketError? error) =>
        error is SocketError.TimedOut or SocketError.WouldBlock;

    private int ReceiveAudioDatagram(byte[] buffer)
    {
        SocketError? error;
        try
        {
            int size = audioSocket!.Receive(buffer, SocketFlags.None, out var result);
            if (result == SocketError.Success) return size;
            error = result;
        }
        catch (SocketException ex) { error = ex.SocketErrorCode; }
        catch (ObjectDisposedException) { error = null; }

        if (!IsReceiveTimeout(error)) RecoverAudioReceive(error);
        return -1;
    }

    private void RecoverAudioReceive(SocketError? error)
    {
        lock (lifecycle)
        {
            if (disposed || state != MediaState.Active) return;
            lock (statsLock)
            {
                audioReceiveErrors++;
                lastAudioSocketError = error;
            }
            // These errors describe an individual UDP datagram (including ICMP port unreachable).
            if (error is SocketError.MessageSize or SocketError.ConnectionReset or SocketError.ConnectionRefused)
                return;

            audioSocket!.Dispose();
            audioSocket = null;
            // The peer keeps sending to the negotiated endpoint. Preserve the SRTP replay
            // window, RTP packet order and decoder's channel while replacing this socket.
            while (!disposed && state == MediaState.Active)
            {
                // Reopen a failed socket immediately. Pace repeated failures while this address is unavailable.
                if (lastAudioReopenAttempt is long attempted)
                {
                    var remaining = TimeSpan.FromMilliseconds(250) - Stopwatch.GetElapsedTime(attempted);
                    if (remaining > TimeSpan.Zero)
                    {
                        Monitor.Wait(lifecycle, remaining);
                        continue;
                    }
                }
                lastAudioReopenAttempt = Stopwatch.GetTimestamp();
                try
                {
                    audioSocket = Bind(audioEndPoint!, AudioReceiveTimeoutMs);
                    lock (statsLock) audioSocketReopens++;
                    break;
                }
                catch (SocketException ex)
                {
                    lock (statsLock) lastAudioSocketError = ex.SocketErrorCode;
                    if (ex.SocketErrorCode is not (SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable
                        or SocketError.NetworkDown or SocketError.NoBufferSpaceAvailable)) throw;
                }
            }
        }
    }

    private void ReceiveAudio()
    {
        var buffer = new byte[65536];
        var ready = new List<OrderedRtpPacket>();
        try
        {
            while (!disposed && state == MediaState.Active)
            {
                int size = ReceiveAudioDatagram(buffer);
                long now = Stopwatch.GetTimestamp();
                lock (lifecycle)
                {
                    if (size < 0) audioOrder.AdvanceTime(now, ready);
                    else
                    {
                        Interlocked.Increment(ref audioPackets);
                        ProcessAudio(buffer.AsMemory(0, size), now, ready);
                    }
                    foreach (var ordered in ready)
                    {
                        var packet = ordered.Data.Span;
                        if (SrtpReceiver.TryGetRtpPayload(packet, out var payload) && !payload.IsEmpty)
                            audio.Writer.TryWrite(new(Wire.U32(packet, 8), Wire.U16(packet, 2), Wire.U32(packet, 4), payload.ToArray()));
                    }
                    ready.Clear();
                }
            }
        }
        catch (SocketException e) { audio.Writer.TryComplete(disposed || state != MediaState.Active ? null : e); }
        catch (ObjectDisposedException) when (disposed || state != MediaState.Active) { }
        finally { audio.Writer.TryComplete(); }
    }

    private void ProcessAudio(Memory<byte> datagram, long now, List<OrderedRtpPacket> ready)
    {
        // RTCP shares this socket. Only authenticated audio RTP belongs in the decoder.
        if (datagram.Length < 12 || (datagram.Span[1] & 0x7f) != 101) return;
        uint source = Wire.U32(datagram.Span, 8);
        ulong index = 0;
        var packet = nextAudioReceiver?.UnprotectRtp(datagram, out _, out index) ?? default;
        if (!packet.IsEmpty)
        {
            // Retire the previous key only once a packet authenticates with the new one.
            audioReceiver!.Dispose();
            audioReceiver = nextAudioReceiver;
            nextAudioReceiver = null;
            retiredAudioSources.Clear();
            audioOrder.Clear();
            audioSource = null;
            audioSourceMayChange = false;
        }
        else
        {
            if (retiredAudioSources.Contains(source)) return;
            packet = audioReceiver!.UnprotectRtp(datagram, out _, out index);
        }
        if (packet.IsEmpty) return;
        if (audioSource is uint previous && source != previous)
        {
            if (!audioSourceMayChange) return;
            retiredAudioSources.Add(previous);
            audioOrder.Clear();
            audioSourceMayChange = false;
        }
        audioSource = source;
        audioOrder.Add(source, index, packet, now, ready);
    }

    private void ReceiveVideoAfterAnswer()
    {
        try { ReceiveVideo(); }
        finally { lock (statsLock) pictures.DiscardBuffers(); }
    }

    private bool WaitForAnswer()
    {
        lock (lifecycle)
        {
            while (!disposed && (state == MediaState.Negotiating || state == MediaState.Active && reofferPending))
            {
                if (offerSentAt is not long sent)
                {
                    Monitor.Wait(lifecycle);
                    continue;
                }
                var remaining = AnswerTimeout - Stopwatch.GetElapsedTime(sent);
                if (remaining <= TimeSpan.Zero) break;
                Monitor.Wait(lifecycle, remaining);
            }
            if (disposed || state != MediaState.Negotiating && !reofferPending)
                return !disposed && state == MediaState.Active;
        }
        Fail(new IOException("The Mac sent no media answer within 10 seconds."), MediaEndReason.NegotiationTimeout, onlyNegotiating: true);
        return state == MediaState.Active;
    }

    private bool ExpectPortChange()
    {
        // An old feedback datagram may be rejected before 0x451, during the offer, or
        // while the replacement stream is starting. Without a layout, the exception
        // applies for at most one negotiation interval after the display request.
        if (pendingDisplayRequest?.Invoke() is long sent && Stopwatch.GetElapsedTime(sent) < AnswerTimeout)
            return true;
        lock (statsLock) return reofferPending || pictures.AwaitingNewStream;
    }

    private void ReceiveVideo()
    {
        var buffer = new byte[65536];
        var from = new SocketAddress(videoSocket!.AddressFamily);
        long reported = Stopwatch.GetTimestamp(), rateReported = reported;
        bool pollBeforeReceive = true;
        while (!disposed && state is MediaState.Negotiating or MediaState.Active)
        {
            if ((state == MediaState.Negotiating || reofferPending) && !WaitForAnswer()) return;
            int size = -1;
            if (!pollBeforeReceive || videoSocket.Poll(VideoReceiveTimeoutMs * 1000, SelectMode.SelectRead))
            {
                try { size = videoSocket.ReceiveFrom(buffer, SocketFlags.None, from); }
                catch (SocketException e) when (IsReceiveTimeout(e.SocketErrorCode)) { }
                // Windows reports ICMP port-unreachable from an outgoing RTCP datagram on
                // ReceiveFrom. The Mac temporarily closes its video port during a resize.
                catch (SocketException e) when (OperatingSystem.IsWindows() &&
                    e.SocketErrorCode == SocketError.ConnectionReset && ExpectPortChange()) { }
            }
            long now = Stopwatch.GetTimestamp();
            VideoReceiveResult result;
            lock (lifecycle)
            {
                if (reofferPending || disposed || state != MediaState.Active) continue;
                ReadOnlyMemory<byte> plain = default;
                ulong index = 0;
                bool rejected = false;
                bool rtcp = size >= 2 && buffer[1] is >= 200 and <= 207;
                bool retired = size >= (rtcp ? 8 : 12) && !pictures.AcceptsSource(Wire.U32(buffer, rtcp ? 4 : 8));
                if (size >= 0 && !retired)
                {
                    var packet = buffer.AsMemory(0, size);
                    if (rtcp)
                    {
                        var control = receiver!.UnprotectRtcp(packet.Span);
                        rejected = control is null;
                        if (control is not null)
                        {
                            reports!.Compound(control, now);
                            Interlocked.Increment(ref rtcpReceived);
                        }
                    }
                    else
                    {
                        plain = receiver!.UnprotectRtp(packet, out bool authenticated, out index);
                        rejected = !authenticated;
                        if (!plain.IsEmpty) VideoPacketTap?.Invoke(plain.Span);
                    }
                    // The Mac's video port takes its RTCP (rtcp-mux, §10.4).
                    if (!rejected && !from.Equals(feedbackPeer))
                    {
                        var peer = new SocketAddress(from.Family, from.Size);
                        from.Buffer.CopyTo(peer.Buffer);
                        feedbackPeer = peer;
                    }
                }
                // Read contiguous fragments directly. A marker closes a strip and can be followed
                // by a static screen; poll at that boundary so idle timer ticks need no exceptions.
                pollBeforeReceive = plain.IsEmpty || (plain.Span[1] & 0x80) != 0;
                lock (statsLock)
                {
                    ReadOnlyMemory<byte> hevc = default;
                    if (size >= 0) videoPackets++;
                    if (rejected) authFailures++;
                    if (!plain.IsEmpty)
                    {
                        var rtp = plain.Span;
                        uint source = Wire.U32(rtp, 8), timestamp = Wire.U32(rtp, 4);
                        reports!.Packet(source, index, timestamp, now, size);
                        if ((rtp[1] & 0x7f) == 100)
                        {
                            rateFeedback!.Packet(source, timestamp, index, now, size, (rtp[1] & 0x80) != 0);
                            hevc = plain;
                        }
                    }
                    result = pictures.Receive(hevc, index, now, video);
                }
                if (result.RequestRefresh) SendFeedback(VideoRefreshRequest.Build(reports!.Ssrc), refresh: result);
                if (feedbackPeer is not null && now - reported >= Stopwatch.Frequency)
                {
                    reported = now;
                    SendFeedback(reports!.Build(now));
                }
                if (now - rateReported >= Stopwatch.Frequency / 20)
                {
                    rateReported = now;
                    if (rateFeedback!.Build(now) is { } rate) SendFeedback(rate, rate: rateFeedback);
                }
            }
            if (result.PictureLost) PictureLost?.Invoke();
            if (result.EndReason == MediaEndReason.RecoveryTimeout)
                Fail(new IOException("HEVC recovery timed out before all visible strips decoded."),
                    MediaEndReason.RecoveryTimeout, recoveryGeneration: result.Generation);
            if (result.EndReason == MediaEndReason.FirstPictureTimeout)
                Fail(new IOException($"No video arrived within {HevcVideoReceiver.FirstPictureDeadline.TotalSeconds:0} seconds of the media answer."),
                    MediaEndReason.FirstPictureTimeout, pictureGeneration: result.Generation);
        }
    }

    /// <summary>Requests a fresh video reference after a decode failure in the specified generation.</summary>
    public void RequestVideoRecovery(int generation)
    {
        lock (statsLock)
            if (state == MediaState.Active && !reofferPending) pictures.RequestRecovery(generation, Stopwatch.GetTimestamp());
    }

    /// <summary>A display consumer needs all visible strips before the first frame can replace RFB.
    /// A capture-only consumer can use each access unit independently.</summary>
    public void RequireInitialVideoCanvas()
    {
        lock (statsLock) pictures.RequireInitialCanvas();
    }

    /// <summary>The decoder has every visible strip for the first frame or a recovered frame.</summary>
    public void ConfirmVideoCanvas(int generation)
    {
        lock (statsLock)
            if (state == MediaState.Active) pictures.ConfirmCanvas(generation);
    }

    // A capture-only consumer can resume its Annex B stream as soon as it consumes the new base IDR.
    internal void ConfirmCapturedPicture(VideoAccessUnit unit)
    {
        if (unit is { Strip: 0, Irap: true }) ConfirmVideoCanvas(unit.Generation);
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
        SendFeedback(ack, pictureGeneration: unit.Generation);
    }

    private void SendFeedback(ReadOnlySpan<byte> plain, VideoRateFeedback? rate = null, int? pictureGeneration = null,
        VideoReceiveResult? refresh = null)
    {
        // The receive and decode threads share one SRTCP index and send in that same order.
        lock (lifecycle)
        lock (statsLock)
        {
            if (state != MediaState.Active || reofferPending || feedbackPeer is null) return;
            if (pictureGeneration is int gen && gen != pictures.Generation) return;
            if (refresh is { } request && (request.Generation != pictures.Generation ||
                (request.EarlyRefresh is null && pictures.RecoveryStarted is null))) return;
            var packet = feedback!.Protect(plain);
            try
            {
                videoSocket!.SendTo(packet, SocketFlags.None, feedbackPeer);
            }
            catch (SocketException) { return; } // Feedback is best effort over UDP.
            Interlocked.Increment(ref rtcpSent);
            if (pictureGeneration.HasValue) pictureAcksSent++;
            if (refresh.HasValue)
            {
                refreshRequestsSent++;
                if (refresh.Value.EarlyRefresh is { } gap)
                    pictures.EarlyRefreshSent(gap, Stopwatch.GetTimestamp());
            }
            if (rate is not null)
            {
                reportedRateKbps = rate.RateKbps;
                reportedQueueMs = rate.QueueDelayUnits * (1000.0 / 8192);
                lastRateSampleTimestamp = rate.LastSampleTimestamp;
            }
        }
    }

    /// <summary>Gives up the media path: the session fails, the video channel completes with an error,
    /// and RfbSession goes back to framebuffer updates. Safe to call from any thread.</summary>
    public void Stop(string reason) => Stop(reason, MediaEndReason.Stopped);

    public void Stop(string reason, MediaEndReason endReason) => Fail(new IOException(reason), endReason);

    private void Fail(Exception error, MediaEndReason reason, bool onlyNegotiating = false, int? recoveryGeneration = null, int? pictureGeneration = null)
    {
        lock (lifecycle)
        {
            lock (statsLock)
            {
                if (disposed || state == MediaState.Failed || (onlyNegotiating && state != MediaState.Negotiating && !reofferPending)) return;
                if (pictureGeneration is int generation && pictures.Generation != generation) return;
                if (recoveryGeneration is int gen && (pictures.Generation != gen || pictures.RecoveryStarted is null)) return;
                endReason = reason;
                state = MediaState.Failed;
                reofferPending = false;
            }
            CloseSockets();
            video.Writer.TryComplete(error);
            audio.Writer.TryComplete();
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
            if (ended)
            {
                endReason = MediaEndReason.Disposed;
                state = MediaState.Failed;
                reofferPending = false;
            }
            disposed = true;
            Monitor.PulseAll(lifecycle);
            CloseSockets();
        }
        if (Thread.CurrentThread != audioThread) audioThread?.Join();
        if (Thread.CurrentThread != videoThread) videoThread?.Join();
        lock (lifecycle)
        {
            audioReceiver?.Dispose();
            audioReceiver = null;
            nextAudioReceiver?.Dispose();
            nextAudioReceiver = null;
            if (currentOffer is not null) CryptographicOperations.ZeroMemory(currentOffer);
            currentOffer = null;
            receiver?.Dispose();
            receiver = null;
            feedback?.Dispose();
            feedback = null;
            video.Writer.TryComplete();
            audio.Writer.TryComplete();
        }
        if (ended) StateChanged?.Invoke(MediaState.Failed);
    }
}
