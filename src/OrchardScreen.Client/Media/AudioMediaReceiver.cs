using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace OrchardScreen.Client;

// The session serializes reoffers, key changes and shutdown with packet processing on lifecycle.
// Receive counters share the session's statsLock; always take lifecycle first when both are needed.
internal sealed class AudioMediaReceiver
{
    // Closing a blocking UDP receive on macOS can leave it in recvmsg until its timeout.
    private static readonly int ReceiveTimeoutMs = (int)Math.Ceiling(RtpPacketOrder.WaitTicks * 1000.0 / Stopwatch.Frequency);
    // A slow output device must not block the UDP reader or accumulate stale audio.
    private readonly Channel<AudioPacket> packets;
    private readonly object lifecycle;
    private readonly Lock statsLock;
    private readonly Func<bool> isActive;
    private Socket? socket;
    private SrtpReceiver? receiver, nextReceiver;
    private uint? currentSource;
    private bool sourceMayChange;
    private readonly HashSet<uint> retiredSources = [];
    private readonly RtpPacketOrder order = new();
    private long packetCount;
    private long? lastReopenAttempt;

    internal AudioMediaReceiver(Socket? initialSocket, object lifecycle, Lock statsLock, Func<bool> isActive)
    {
        this.lifecycle = lifecycle;
        this.statsLock = statsLock;
        this.isActive = isActive;
        socket = initialSocket;
        LocalEndPoint = (IPEndPoint?)socket?.LocalEndPoint;
        packets = Channel.CreateBounded<AudioPacket>(
            new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            _ => { lock (statsLock) QueueDrops++; });
    }

    internal IPEndPoint? LocalEndPoint { get; }
    internal bool HasAudio { get; private set; }
    internal long GapPackets { get; private set; }
    internal long LatePackets => order.LatePackets;
    internal long QueueDrops { get; private set; }
    internal ChannelReader<AudioPacket> Reader => packets.Reader;
    internal long PacketCount => Interlocked.Read(ref packetCount);
    internal int ReceiveErrors { get; private set; }
    internal int SocketReopens { get; private set; }
    internal SocketError? LastSocketError { get; private set; }

    internal static Socket Bind(IPEndPoint endPoint) => MediaSession.BindUdp(endPoint, ReceiveTimeoutMs);
    internal void CloseSocket() => socket?.Dispose();
    internal void Complete() => packets.Writer.TryComplete();
    internal void AllowSourceChange() => sourceMayChange = true;

    internal void OfferKey(ReadOnlySpan<byte> key)
    {
        if (receiver is null) receiver = new(key);
        else
        {
            nextReceiver?.Dispose();
            nextReceiver = new(key);
        }
    }

    internal void DisposeKeys()
    {
        receiver?.Dispose();
        receiver = null;
        nextReceiver?.Dispose();
        nextReceiver = null;
    }

    private int ReceiveDatagram(byte[] buffer)
    {
        SocketError? error;
        try
        {
            int size = socket!.Receive(buffer, SocketFlags.None, out var result);
            if (result == SocketError.Success) return size;
            error = result;
        }
        catch (SocketException ex) { error = ex.SocketErrorCode; }
        catch (ObjectDisposedException) { error = null; }

        if (error is not (SocketError.TimedOut or SocketError.WouldBlock)) RecoverSocket(error);
        return -1;
    }

    private void RecoverSocket(SocketError? error)
    {
        lock (lifecycle)
        {
            if (!isActive()) return;
            lock (statsLock)
            {
                ReceiveErrors++;
                LastSocketError = error;
            }
            // These errors describe an individual UDP datagram (including ICMP port unreachable).
            if (error is SocketError.MessageSize or SocketError.ConnectionReset or SocketError.ConnectionRefused)
                return;

            socket!.Dispose();
            socket = null;
            // The peer keeps sending to the negotiated endpoint. Preserve the SRTP replay
            // window, RTP packet order and decoder's channel while replacing this socket.
            while (isActive())
            {
                // Reopen a failed socket immediately. Pace repeated failures while this address is unavailable.
                if (lastReopenAttempt is long attempted)
                {
                    var remaining = TimeSpan.FromMilliseconds(250) - Stopwatch.GetElapsedTime(attempted);
                    if (remaining > TimeSpan.Zero)
                    {
                        Monitor.Wait(lifecycle, remaining);
                        continue;
                    }
                }
                lastReopenAttempt = Stopwatch.GetTimestamp();
                try
                {
                    socket = Bind(LocalEndPoint!);
                    lock (statsLock) SocketReopens++;
                    break;
                }
                catch (SocketException ex)
                {
                    lock (statsLock) LastSocketError = ex.SocketErrorCode;
                    if (ex.SocketErrorCode is not (SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable
                        or SocketError.NetworkDown or SocketError.NoBufferSpaceAvailable)) throw;
                }
            }
        }
    }

    internal void Receive()
    {
        var buffer = new byte[65536];
        var ready = new List<OrderedRtpPacket>();
        try
        {
            while (isActive())
            {
                int size = ReceiveDatagram(buffer);
                long now = Stopwatch.GetTimestamp();
                lock (lifecycle)
                {
                    if (size < 0) order.AdvanceTime(now, ready);
                    else
                    {
                        Interlocked.Increment(ref packetCount);
                        ProcessPacket(buffer.AsMemory(0, size), now, ready);
                    }
                    long released = Stopwatch.GetTimestamp();
                    foreach (var ordered in ready)
                    {
                        var packet = ordered.Data.Span;
                        ushort sequence = Wire.U16(packet, 2);
                        if (ordered.FirstMissing is ulong missing)
                            lock (statsLock) GapPackets += unchecked((ushort)(sequence - (ushort)missing));
                        if (SrtpReceiver.TryGetRtpPayload(packet, out var payload) && !payload.IsEmpty)
                            packets.Writer.TryWrite(new(Wire.U32(packet, 8), sequence, Wire.U32(packet, 4),
                                payload.ToArray(), ordered.Arrived, released));
                    }
                    ready.Clear();
                }
            }
        }
        catch (SocketException e) { packets.Writer.TryComplete(!isActive() ? null : e); }
        catch (ObjectDisposedException) when (!isActive()) { }
        finally { packets.Writer.TryComplete(); }
    }

    private void ProcessPacket(Memory<byte> datagram, long now, List<OrderedRtpPacket> ready)
    {
        // RTCP shares this socket. Only authenticated audio RTP belongs in the decoder.
        if (datagram.Length < 12 || (datagram.Span[1] & 0x7f) != 101) return;
        uint source = Wire.U32(datagram.Span, 8);
        ulong index = 0;
        var packet = nextReceiver?.UnprotectRtp(datagram, out _, out index) ?? default;
        if (!packet.IsEmpty)
        {
            // Retire the previous key only once a packet authenticates with the new one.
            receiver!.Dispose();
            receiver = nextReceiver;
            nextReceiver = null;
            retiredSources.Clear();
            order.Clear();
            currentSource = null;
            sourceMayChange = false;
        }
        else
        {
            if (retiredSources.Contains(source)) return;
            packet = receiver!.UnprotectRtp(datagram, out _, out index);
        }
        if (packet.IsEmpty) return;
        if (currentSource is uint previous && source != previous)
        {
            if (!sourceMayChange) return;
            retiredSources.Add(previous);
            order.Clear();
            sourceMayChange = false;
        }
        currentSource = source;
        lock (statsLock)
        {
            HasAudio = true;
            order.Add(source, index, packet, now, ready);
        }
    }
}
