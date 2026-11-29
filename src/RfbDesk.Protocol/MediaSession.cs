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
    private long? offerSentAt;
    private SrtpReceiver? receiver;
    private volatile MediaState state = MediaState.Negotiating;
    private volatile bool disposed;

    private readonly HevcDepacketizer depacketizer = new();
    private readonly DonOrder order = new();
    private readonly AccessUnitAssembler assembler = new();
    private readonly List<NalUnit> reassembled = [], ordered = [];
    private long videoPackets, audioPackets, authFailures, accessUnits, overflows;

    public MediaState State => state;
    /// <summary>Raised on the control reader or a media receive thread.</summary>
    public event Action<MediaState>? StateChanged;
    /// <summary>Complete pictures in decoding order. One consumer reads this 64-picture channel.
    /// A full channel fails the session and completes the channel with an error.</summary>
    public ChannelReader<VideoAccessUnit> Video => video.Reader;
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
                byte[] offer = MediaOffer.Create(keys);
                receiver = new(keys.VideoToViewer);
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
        while (!disposed && state == MediaState.Active)
        {
            int size;
            try { size = videoSocket!.Receive(buffer); }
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
                    rejected = receiver!.UnprotectRtcp(packet) is null;
                else
                {
                    plain = receiver!.UnprotectRtp(packet, out bool authenticated);
                    rejected = !authenticated;
                    if (plain is not null) VideoPacketTap?.Invoke(plain);
                }
            }

            lock (statsLock)
            {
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
                if (overflows == 0) continue;
            }
            Fail(new IOException("The media video channel is full."));
        }
    }

    private void Fail(Exception error, bool onlyNegotiating = false)
    {
        lock (lifecycle)
        {
            if (disposed || state == MediaState.Failed || (onlyNegotiating && state != MediaState.Negotiating)) return;
            state = MediaState.Failed;
            CloseSockets();
            video.Writer.TryComplete(error);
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
        lock (lifecycle)
        {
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
            video.Writer.TryComplete();
        }
    }
}
