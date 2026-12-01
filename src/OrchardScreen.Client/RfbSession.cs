using System.Net.Sockets;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

// Live Mac (pending a right-click check in the viewer): mask bit 1 is the right button and bit 2
// the middle one, in Quartz button order, not RFC 6143's X11 order.
[Flags]
public enum PointerButtons : byte
{
    None = 0, Left = 1, Right = 2, Middle = 4,
    ScrollUp = 8, ScrollDown = 16, ScrollLeft = 32, ScrollRight = 64
}

/// <summary>One FramebufferUpdate. Latency runs from the moment the request it answers was written to the
/// arrival of the record holding the update's first byte. Busy runs from that arrival until every rectangle is
/// read and decoded; Decode is the part of Busy spent inflating, painting and copying. Deliver is the time
/// FrameUpdated handlers took. Bytes count the decrypted message. Pixels are painted from encoded data;
/// Copied are moved by CopyRect.</summary>
public readonly record struct UpdateStats(TimeSpan Latency, TimeSpan Busy, TimeSpan Decode, TimeSpan Deliver,
    long Bytes, long Pixels, long Copied, int Rectangles);

/// <summary>Live-test knobs for the development CLI. Poll=false stops asking for updates after the first,
/// relying on AutoFrameBufferUpdate (§8.11). Encodings replaces the advertised list. Full asks
/// for every update non-incrementally. Local binds the TCP connection to one of this machine's
/// addresses; the Mac sends UDP media to that address (§10.4).</summary>
internal sealed record Experiment(bool Poll = true, int[]? Encodings = null, bool Full = false, System.Net.IPAddress? Local = null,
    uint Rotations = 0, bool ReuseOffer = false);

/// <summary>Bits per pixel the Mac sends. Bits16 (RGB 5-6-5) roughly halves the bytes of a frame and the
/// Mac's encoding time, at the cost of colour banding.</summary>
public enum PixelDepth { Bits32, Bits16 }

public sealed record ConnectionOptions(string Host, string User, int Port = 5900,
    int LogicalWidth = 1920, int LogicalHeight = 1080, bool Trace = false, PixelDepth Depth = PixelDepth.Bits32,
    bool Media = false, int? RenderWidth = null, int? RenderHeight = null, bool DynamicResolution = false);

/// <summary>A single connection. Await ConnectAsync, then call ReadMessageAsync serially.
/// Frame, layout and cursor callbacks run on the reader. Trace callbacks also run on senders.
/// Input can be sent from other threads after ConnectAsync completes.</summary>
public sealed partial class RfbSession(ConnectionOptions options) : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private readonly SessionInflater inflater = new();
    private readonly Dictionary<uint, CursorShape> cursors = [];
    private readonly Dictionary<string, long> counts = [];
    private readonly LinkedList<TaskCompletionSource<IReadOnlyList<PasteboardItem>>> fetches = new();
    private Transport io = null!;
    private PixelFormat format;
    private bool started;
    private volatile bool ready, disposed;
    private int reading;
    private readonly Lock lifetime = new();

    private volatile MediaSession? media;
    private volatile Framebuffer framebuffer = null!;
    private volatile DisplayLayout? inputLayout;
    public Framebuffer Framebuffer => framebuffer;
    /// <summary>Logical desktop bounds for pointer and scroll events. ServerInit describes the
    /// framebuffer before the Mac applies our display request. A subsequent layout can refine it.</summary>
    public (int Width, int Height) InputSize
    {
        get
        {
            var mode = InputMode;
            return (mode.LogicalWidth, mode.LogicalHeight);
        }
    }
    public string DesktopName { get; private set; } = "";
    public string? KeyboardInputSource { get; private set; }
    public IReadOnlyDictionary<string, long> Counts => counts;
    public event Action<string>? Log;
    public event Action<FrameUpdate>? FrameUpdated;
    public event Action<DisplayLayout>? LayoutChanged;
    public event Action<CursorShape>? CursorChanged;
    public event Action<UpdateStats>? UpdateMeasured;
    public MediaSession? Media => media;
    internal bool MediaRequested => options.Media;
    public DisplayLayout? Layout => inputLayout;
    /// <summary>The Windows TCP stack's current RTT estimate for the RFB control socket, in milliseconds.</summary>
    public double? GetTcpRoundTripTimeMs() =>
        ready && !disposed ? WindowsTcpInfo.RoundTripTimeMs(client.Client) : null;
    /// <summary>Raised once on the reader for the first announcement, including one without ports.</summary>
    public event Action<MediaSession>? MediaStarted;
    internal Experiment Probe { get; set; } = new();

    public async Task ConnectAsync(Func<CancellationToken, ValueTask<string?>> password, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) throw new InvalidOperationException("Session already started.");
        started = true;
        try
        {
            InitialMode.Validate();
            if (Probe.Local is { } local) client.Client.Bind(new System.Net.IPEndPoint(local, 0));
            await client.ConnectAsync(options.Host, options.Port, ct);
            client.NoDelay = true;
            var transport = new Transport(client.GetStream(), options.Trace ? Report : null);
            await Negotiate(transport, ct);
            byte[] wrap = await Type33.Authenticate(transport, options.User, password, Report, ct);
            var recordLayer = new RecordLayer(wrap);
            CryptographicOperations.ZeroMemory(wrap);
            await Initialize(transport, recordLayer, ct);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private void Report(string text) => Log?.Invoke(text);
    private void Count(string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

    private Messages.Mode InitialMode => new(options.RenderWidth ?? options.LogicalWidth,
        options.RenderHeight ?? options.LogicalHeight, options.LogicalWidth, options.LogicalHeight);

    private Messages.Mode InputMode => inputLayout is { } layout
        ? new(layout.Width, layout.Height, layout.LogicalWidth, layout.LogicalHeight) : InitialMode;

    /// <summary>Sends a dynamic display descriptor. LayoutChanged supplies the geometry accepted by the Mac.</summary>
    public async ValueTask SetDisplaySizeAsync(int renderWidth, int renderHeight, int logicalWidth, int logicalHeight,
        CancellationToken ct = default)
    {
        EnsureReady();
        var mode = new Messages.Mode(renderWidth, renderHeight, logicalWidth, logicalHeight);
        var message = Messages.DynamicDisplayConfiguration(mode, Probe.Rotations);
        ct.ThrowIfCancellationRequested();
        lock (lifetime)
        {
            pendingDisplayRequests++;
            lastDisplayRequest = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        try { await io.Send("SetDisplayConfiguration", message, ct).ConfigureAwait(false); }
        catch
        {
            TakeDisplayRequest();
            throw;
        }
    }

    private long? PendingDisplayRequest()
    {
        lock (lifetime) return pendingDisplayRequests > 0 ? lastDisplayRequest : null;
    }

    private void TakeDisplayRequest()
    {
        lock (lifetime)
        {
            if (pendingDisplayRequests > 0) pendingDisplayRequests--;
        }
    }

    /// <summary>Send an X11 keysym transition. Input may be sent concurrently with the reader.</summary>
    public ValueTask SendKeyAsync(uint keysym, bool down, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("KeyEvent", Messages.KeyEvent(keysym, down), ct);
    }

    /// <summary>Send logical desktop coordinates and the complete RFB button mask.
    /// A wheel step uses a scroll bit followed by its release.</summary>
    public ValueTask SendPointerAsync(int x, int y, PointerButtons buttons, CancellationToken ct = default)
    {
        EnsureReady();
        (x, y) = PointerPixels(x, y, InputMode);
        return io.Send("PointerEvent", Messages.PointerEvent(x, y, buttons), ct);
    }

    /// <summary>Send a run of wheel steps at one position in a single write.
    /// The button mask includes the held buttons and one scroll direction.</summary>
    public ValueTask SendScrollAsync(int x, int y, PointerButtons buttons, int steps, CancellationToken ct = default)
        => SendScrollAsync(x, y, buttons, steps, refreshDragPosition: false, ct);

    /// <summary>Send a wheel run, optionally refreshing an established drag at its original location.</summary>
    public ValueTask SendScrollAsync(int x, int y, PointerButtons buttons, int steps, bool refreshDragPosition, CancellationToken ct)
    {
        EnsureReady();
        var mode = InputMode;
        (x, y) = PointerPixels(x, y, mode);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps);
        const PointerButtons scroll = PointerButtons.ScrollUp | PointerButtons.ScrollDown |
            PointerButtons.ScrollLeft | PointerButtons.ScrollRight;
        var held = buttons & ~scroll;
        if (held == PointerButtons.Left && (buttons & scroll) != 0)
        {
            // The Mac ignores the wheel when the same record also carries the left button.
            // Send the wheel on its own, then resume the held button once for the entire batch.
            bool horizontal = mode.LogicalWidth > 1 && mode.RenderWidth > 1;
            bool move = refreshDragPosition && (horizontal || (mode.LogicalHeight > 1 && mode.RenderHeight > 1));
            var dragScroll = new byte[checked(steps + (move ? 3 : 1))][];
            Array.Fill(dragScroll, Messages.PointerEvent(x, y, buttons & scroll), 0, steps);
            byte[] atPointer = Messages.PointerEvent(x, y, held);
            dragScroll[steps] = atPointer;
            if (move)
            {
                // A stationary drag needs fresh motion for the application to extend its
                // selection into the scrolled content. Return to the user's exact position.
                int adjacentX = x, adjacentY = y;
                if (horizontal) adjacentX = AdjacentPixel(x, mode.LogicalWidth, mode.RenderWidth);
                else adjacentY = AdjacentPixel(y, mode.LogicalHeight, mode.RenderHeight);
                dragScroll[steps + 1] = Messages.PointerEvent(adjacentX, adjacentY, held);
                dragScroll[steps + 2] = atPointer;
            }
            return io.SendBatch("PointerEvent", dragScroll, ct);
        }
        byte[] press = Messages.PointerEvent(x, y, buttons), release = Messages.PointerEvent(x, y, held);
        var bodies = new byte[checked(2 * steps)][];
        for (int i = 0; i < bodies.Length; i += 2) (bodies[i], bodies[i + 1]) = (press, release);
        return io.SendBatch("PointerEvent", bodies, ct);
    }

    private static (int X, int Y) PointerPixels(int x, int y, Messages.Mode mode)
    {
        if ((uint)x >= mode.LogicalWidth) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= mode.LogicalHeight) throw new ArgumentOutOfRangeException(nameof(y));
        // screensharingd interprets RFB PointerEvent positions in backing pixels.
        return ((int)((long)x * mode.RenderWidth / mode.LogicalWidth),
            (int)((long)y * mode.RenderHeight / mode.LogicalHeight));
    }

    private static int AdjacentPixel(int pixel, int logicalLength, int backingLength)
    {
        // Move by at least one Mac point and one representable wire pixel.
        int step = (backingLength + logicalLength - 1) / logicalLength;
        return pixel + step < backingLength ? pixel + step : Math.Max(0, pixel - step);
    }

    /// <summary>Fetch the Mac's current pasteboard. The Mac sends no change notifications to
    /// this client, so callers fetch when they need the latest content.</summary>
    public async Task<IReadOnlyList<PasteboardItem>> FetchClipboardAsync(CancellationToken ct = default)
    {
        EnsureReady();
        var reply = new TaskCompletionSource<IReadOnlyList<PasteboardItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedListNode<TaskCompletionSource<IReadOnlyList<PasteboardItem>>> pending;
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            pending = fetches.AddLast(reply);
        }
        try
        {
            await io.Send("ClipboardFetch", Messages.ClipboardFetch, ct);
        }
        catch
        {
            // No reply will come for a request that did not go out.
            lock (lifetime) if (pending.List != null) fetches.Remove(pending);
            throw;
        }
        // Replies are snapshots in request order; an abandoned wait still consumes its own reply.
        return await reply.Task.WaitAsync(ct);
    }

    /// <summary>Replace the Mac's pasteboard. Large content is split across records and holds
    /// the writer, so input waits until it is sent.</summary>
    public async ValueTask SendClipboardAsync(IReadOnlyList<PasteboardItem> items, CancellationToken ct = default)
    {
        EnsureReady();
        // Compressing an image can take long enough to stall a UI thread that owns a keyboard hook.
        byte[] message = await Task.Run(() => Pasteboard.Message(items), ct).ConfigureAwait(false);
        await io.Send("ClipboardSend", message, ct).ConfigureAwait(false);
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ready) throw new InvalidOperationException("ConnectAsync must complete first.");
    }

    public async Task ReadMessageAsync(CancellationToken ct = default)
    {
        EnsureReady();
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("A session read is already in progress.");
        try
        {
            await ReadServerMessage(ct);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifetime)
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            foreach (var pending in fetches) pending.TrySetException(new ObjectDisposedException(nameof(RfbSession)));
            fetches.Clear();
        }
        media?.Dispose();
        client.Dispose();
        io?.Dispose();
        inflater.Dispose();
        return ValueTask.CompletedTask;
    }
}
