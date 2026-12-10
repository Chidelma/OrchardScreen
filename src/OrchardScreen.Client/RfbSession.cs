using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

// Live Mac (pending a right-click check in the viewer): mask bit 1 is the right button and bit 2
// the middle one, in Quartz button order, not RFC 6143's X11 order.
[Flags]
public enum PointerButtons : byte
{
    None = 0, Left = 1, Right = 2, Middle = 4,
    // Direction flags accepted by the button-mask overloads.
    ScrollUp = 8, ScrollDown = 16, ScrollLeft = 32, ScrollRight = 64
}

/// <summary>Discrete lines or Quartz scroll points. Retina scaling applies only to the event position.</summary>
public enum ScrollUnit { Lines, Pixels }

/// <summary>One FramebufferUpdate. Latency runs from the moment the request it answers was written to the
/// arrival of the record holding the update's first byte. Busy runs from that arrival until every rectangle is
/// read and decoded; Decode is the part of Busy spent inflating, painting and copying. Bytes count the decrypted message. Pixels are painted from encoded data;
/// Copied are moved by CopyRect.</summary>
public readonly record struct UpdateStats(TimeSpan Latency, TimeSpan Busy, TimeSpan Decode,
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
    bool Media = false, int? RenderWidth = null, int? RenderHeight = null, bool DynamicResolution = false, bool CreateDisplay = true);

/// <summary>A single connection. Await ConnectAsync, then call ReadMessageAsync serially.
/// Frame, layout and cursor callbacks run on the reader. Trace callbacks also run on senders.
/// Input can be sent from other threads after ConnectAsync completes.</summary>
public sealed partial class RfbSession(ConnectionOptions options) : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private readonly SessionInflater inflater = new();
    private readonly Dictionary<uint, CursorShape> cursors = [];
    private readonly Dictionary<string, long> counts = [];
    private sealed class Fetch(uint id, bool promises)
    {
        internal uint Id => id;
        internal bool Promises => promises;
        internal readonly TaskCompletionSource<ClipboardMessage> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly LinkedList<Fetch> fetches = new();
    private readonly SemaphoreSlim fetchWriter = new(1);
    internal event Action<ushort>? MiscStatusReceived;
    public event Action? ClipboardChanged;
    public event Action? UserSessionChanged;
    private int nextClipboardId;
    public event Action<ClipboardMessage>? UnsolicitedClipboardReceived;
    internal event Action<bool, ReadOnlyMemory<byte>>? ClipboardHeader;
    private Transport io = null!;
    private PixelFormat format;
    private bool started;
    private volatile bool ready, disposed;
    private int reading;
    private readonly Lock lifetime = new();

    private volatile MediaSession? media;
    private volatile Framebuffer framebuffer = null!;
    private volatile DisplayLayout? displayLayout;
    private readonly DisplayLayout requestedLayout = new(options.LogicalWidth, options.LogicalHeight,
        options.RenderWidth ?? options.LogicalWidth, options.RenderHeight ?? options.LogicalHeight, uint.MaxValue, 0, []);
    public Framebuffer Framebuffer => framebuffer;
    public DisplayLayout DesktopLayout => displayLayout ?? requestedLayout;
    internal string Host => options.Host;
    internal ReadOnlyMemory<byte> ServerNameField { get; private set; }
    public bool CanReceiveFiles => ServerNameField.Length >= 22 && (ServerNameField.Span[6 + 0x20 / 8] & 0xa0) == 0xa0;
    public event Action<uint, string>? DropTargetReceived;
    private readonly Dictionary<uint, FileUpload> uploads = [];
    private uint nextUploadId;
    internal event Action<DropReply>? DropReceived;
    public string DesktopName { get; private set; } = "";
    public string? KeyboardInputSource { get; private set; }
    public IReadOnlyDictionary<string, long> Counts => counts;
    public event Action<string>? Log;
    public event Action<FrameUpdate>? FrameUpdated;
    public event Action<DisplayLayout>? LayoutChanged;
    public event Action<CursorShape>? CursorChanged;
    public event Action<UpdateStats>? UpdateMeasured;
    public MediaSession? Media => media;
    public bool MediaRequested => options.Media;
    public DisplayLayout? Layout => displayLayout;
    /// <summary>The Windows TCP stack's current RTT estimate for the RFB control socket, in milliseconds.</summary>
    public double? GetTcpRoundTripTimeMs() =>
        ready && !disposed ? WindowsTcpInfo.RoundTripTimeMs(client.Client) : null;
    /// <summary>Raised once per media session, including retries and announcements without ports.</summary>
    public event Action<MediaSession>? MediaStarted;
    public bool DisplayRequestPending { get { lock (lifetime) return initialLayoutPending || layoutRequests.Any(request => request.ResizeTime.HasValue); } }
    public bool IsMediaBusy => retrySettled is not null || media is { State: MediaState.Negotiating } or { ReofferPending: true };
    /// <summary>A retry completed startup or a display request settled. Recheck pending work on this connection.</summary>
    public event Action? MediaOrDisplaySettled;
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

    /// <summary>Sends a dynamic display descriptor. LayoutChanged supplies the geometry accepted by the Mac.</summary>
    public async ValueTask SetDisplaySizeAsync(int renderWidth, int renderHeight, int logicalWidth, int logicalHeight,
        CancellationToken ct = default)
    {
        EnsureReady();
        if (!options.CreateDisplay) return;
        var mode = new Messages.Mode(renderWidth, renderHeight, logicalWidth, logicalHeight);
        var message = Messages.DynamicDisplayConfiguration(mode, Probe.Rotations);
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task? settling;
            ValueTask sending = default;
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                settling = retrySettled?.Task;
                if (settling == null)
                {
                    var reply = layoutRequests.AddLast(new LayoutRequest(ResizeTime: Stopwatch.GetTimestamp()));
                    sending = SendLayoutRequest(reply, io.Send("SetDisplayConfiguration", message, ct));
                }
            }
            if (settling == null)
            {
                await sending.ConfigureAwait(false);
                return;
            }
            await settling.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    // 0x451 carries no request ID. Enqueue 0x0d and 0x1d under the same lock as their writes.
    private sealed record LayoutRequest(long? ResizeTime = null, uint? DisplayId = null,
        TaskCompletionSource<DisplayLayout>? Confirmation = null);
    private readonly LinkedList<LayoutRequest> layoutRequests = [];
    private readonly Dictionary<uint, Rectangle> lastDisplayBounds = [];
    private bool probeCombined;
    private uint? selectedDisplayId; // Wire origin; DesktopLayout.SelectedDisplayId follows the server's reply.
    private readonly record struct HeldPointer(GlobalPoint Point, int X, int Y, bool Drag);
    private HeldPointer? heldGlobal;

    private async ValueTask SendLayoutRequest(LinkedListNode<LayoutRequest> request, ValueTask write)
    {
        try { await write.ConfigureAwait(false); }
        catch
        {
            lock (lifetime)
                if (request.List != null) layoutRequests.Remove(request);
            MediaOrDisplaySettled?.Invoke();
            throw;
        }
    }

    internal ValueTask SelectDisplayAsync(bool combine, uint displayId, CancellationToken ct,
        TaskCompletionSource<DisplayLayout>? confirmation = null)
    {
        EnsureReady();
        lock (lifetime)
        {
            probeCombined = combine;
            return SetDisplay(combine ? null : displayId, ct, confirmation);
        }
    }

    // The transport writer sees both operations under lifetime, in the old and then the new coordinate system.
    private ValueTask SetDisplay(uint? id, CancellationToken ct, TaskCompletionSource<DisplayLayout>? confirmation = null)
    {
        ct.ThrowIfCancellationRequested();
        var release = id.HasValue && heldGlobal is { } held ? ReleaseGlobal(held.Point, held, CancellationToken.None) : default;
        selectedDisplayId = id;
        var reply = layoutRequests.AddLast(new LayoutRequest(DisplayId: id, Confirmation: confirmation));
        var select = SendLayoutRequest(reply, io.Send("SetDisplay", Messages.SetDisplay(!id.HasValue, id ?? 0), CancellationToken.None));
        return SentBoth(release, select);
    }

    private static async ValueTask SentBoth(ValueTask first, ValueTask second)
    {
        try { await first.ConfigureAwait(false); }
        finally { await second.ConfigureAwait(false); }
    }

    private long? PendingDisplayRequest()
    {
        lock (lifetime) return layoutRequests.LastOrDefault(request => request.ResizeTime.HasValue)?.ResizeTime;
    }

    /// <summary>Send an X11 keysym transition. Input may be sent concurrently with the reader.</summary>
    public ValueTask SendKeyAsync(uint keysym, bool down, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("KeyEvent", Messages.KeyEvent(keysym, down), ct);
    }

    private const PointerButtons WheelDirections = PointerButtons.ScrollUp | PointerButtons.ScrollDown |
        PointerButtons.ScrollLeft | PointerButtons.ScrollRight;

    /// <summary>Send logical desktop coordinates and the complete button state.
    /// A scroll direction in the mask adds a one-point scroll at that position.</summary>
    public ValueTask SendPointerAsync(int x, int y, PointerButtons buttons, CancellationToken ct = default, PresentationRegion? region = null)
    {
        EnsureReady();
        lock (lifetime)
        {
            (x, y) = PointerPixels(x, y, region, out _);
            return SendPointerPixels(x, y, buttons, ct);
        }
    }

    private ValueTask SendPointerPixels(int x, int y, PointerButtons buttons, CancellationToken ct)
    {
        var pointer = Messages.PointerEvent(x, y, buttons & ~WheelDirections);
        int dx = (buttons.HasFlag(PointerButtons.ScrollRight) ? 1 : 0) - (buttons.HasFlag(PointerButtons.ScrollLeft) ? 1 : 0);
        int dy = (buttons.HasFlag(PointerButtons.ScrollUp) ? 1 : 0) - (buttons.HasFlag(PointerButtons.ScrollDown) ? 1 : 0);
        if (dx == 0 && dy == 0) return io.Send("PointerEvent", pointer, ct);
        return io.Send("PointerEvent", pointer, ct, ("ScrollEvent", Messages.ScrollEvent(x, y, -dx, dy, pixels: true)));
    }

    public ValueTask SendDragPointerAsync(int x, int y, PointerButtons buttons, CancellationToken ct = default, PresentationRegion? region = null)
    {
        EnsureReady();
        if (buttons is not (PointerButtons.None or PointerButtons.Left)) throw new ArgumentOutOfRangeException(nameof(buttons));
        lock (lifetime)
        {
            (x, y) = PointerPixels(x, y, region, out _);
            return io.SendEncryptedPointer(x, y, buttons, ct);
        }
    }

    /// <summary>Scroll the given number of points in the direction specified by the mask.</summary>
    public ValueTask SendScrollAsync(int x, int y, PointerButtons buttons, int steps, CancellationToken ct = default, PresentationRegion? region = null)
        => SendScrollAsync(x, y, buttons, steps, refreshDragPosition: false, ct, region);

    public ValueTask SendScrollAsync(int x, int y, PointerButtons buttons, int steps, bool refreshDragPosition, CancellationToken ct, PresentationRegion? region = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps);
        var (dx, dy) = ScrollDirection(buttons, steps);
        return SendScroll(x, y, buttons & ~WheelDirections, dx, dy, ScrollUnit.Pixels, refreshDragPosition,
            setButtons: true, ct, region);
    }

    private static (int X, int Y) ScrollDirection(PointerButtons buttons, int steps) => (buttons & WheelDirections) switch
    {
        PointerButtons.ScrollUp => (0, steps),
        PointerButtons.ScrollDown => (0, -steps),
        PointerButtons.ScrollLeft => (-steps, 0),
        PointerButtons.ScrollRight => (steps, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(buttons), "Expected one scroll direction.")
    };

    /// <summary>Send one two-axis scroll at a logical desktop position. Positive X scrolls right and
    /// positive Y scrolls up. The held buttons describe the current drag. The scroll preserves them.</summary>
    public ValueTask SendScrollAsync(int x, int y, PointerButtons held, int deltaX, int deltaY, ScrollUnit unit,
        bool refreshDragPosition = false, CancellationToken ct = default, PresentationRegion? region = null)
        => SendScroll(x, y, held, deltaX, deltaY, unit, refreshDragPosition, setButtons: false, ct, region);

    private ValueTask SendScroll(int x, int y, PointerButtons held, int deltaX, int deltaY, ScrollUnit unit,
        bool refreshDragPosition, bool setButtons, CancellationToken ct, PresentationRegion? picture)
    {
        lock (lifetime)
        {
            (x, y) = PointerPixels(x, y, picture, out var region);
            return SendScrollPixels(x, y, held, deltaX, deltaY, unit, refreshDragPosition, setButtons, ct, region);
        }
    }

    private ValueTask SendScrollPixels(int x, int y, PointerButtons held, int deltaX, int deltaY, ScrollUnit unit,
        bool refreshDragPosition, bool setButtons, CancellationToken ct, PresentationRegion region)
    {
        EnsureReady();
        if ((held & ~(PointerButtons.Left | PointerButtons.Middle | PointerButtons.Right)) != 0)
            throw new ArgumentOutOfRangeException(nameof(held));
        if (unit is not (ScrollUnit.Lines or ScrollUnit.Pixels)) throw new ArgumentOutOfRangeException(nameof(unit));
        if (deltaX == int.MinValue) throw new ArgumentOutOfRangeException(nameof(deltaX));
        if (deltaX == 0 && deltaY == 0) return ValueTask.CompletedTask;
        // Quartz axis 2 is positive to the left. The event location uses backing pixels in both modes.
        bool dragging = refreshDragPosition && held == PointerButtons.Left;
        // A browser animates discrete line scrolls beyond the drag-position update. Use the same
        // point distance as a continuous event so the selection follows the scrolled content.
        var scroll = Messages.ScrollEvent(x, y, -deltaX, deltaY, unit == ScrollUnit.Pixels, continuous: dragging);
        if (dragging)
        {
            // Refresh the stationary selection with the left button down, then return to its real position.
            var pixels = region.Pixels;
            int adjacentX = pixels.X + AdjacentPixel(x - pixels.X, region.LogicalWidth, pixels.Width);
            int adjacentY = adjacentX == x ? pixels.Y + AdjacentPixel(y - pixels.Y, region.LogicalHeight, pixels.Height) : y;
            if (adjacentX != x || adjacentY != y)
            {
                byte[] atPointer = Messages.PointerEvent(x, y, held);
                return io.SendBatch("ScrollEvent and drag motion",
                    [scroll, atPointer, Messages.PointerEvent(adjacentX, adjacentY, held), atPointer], ct);
            }
        }
        // The button-mask overload also sets the complete physical button state after scrolling.
        if (setButtons) return io.Send("ScrollEvent", scroll, ct, ("PointerEvent", Messages.PointerEvent(x, y, held)));
        return io.Send("ScrollEvent", scroll, ct);
    }

    private (int X, int Y) PointerPixels(int x, int y, PresentationRegion? picture, out PresentationRegion wire)
    {
        var layout = DesktopLayout;
        wire = picture ?? layout.FramebufferRegion;
        if (wire.DisplayId is not { } id) return wire.PointerPixels(x, y);
        if ((uint)x >= wire.LogicalWidth) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= wire.LogicalHeight) throw new ArgumentOutOfRangeException(nameof(y));
        // Keep the last bounds for unplugged displays until queued input for their pictures drains.
        if (!lastDisplayBounds.TryGetValue(id, out var source))
            throw new ArgumentException($"Unknown display {id}.", nameof(picture));
        var point = new GlobalPoint(source.X + x * (double)source.Width / wire.LogicalWidth,
            source.Y + y * (double)source.Height / wire.LogicalHeight);
        if (layout.Find(selectedDisplayId) is not { } selected)
            return layout.GlobalToWire(point, out wire);
        var bounds = selected.GlobalBounds;
        wire = selected.Id == layout.SelectedDisplayId ? layout.FramebufferRegion :
            new(new(0, 0, selected.ScaledBounds.Width, selected.ScaledBounds.Height), bounds.Width, bounds.Height, selected.Id);
        var pixels = wire.Pixels;
        return ((int)Math.Clamp(Math.Floor((point.X - bounds.X) * pixels.Width / bounds.Width), 0, pixels.Width - 1),
            (int)Math.Clamp(Math.Floor((point.Y - bounds.Y) * pixels.Height / bounds.Height), 0, pixels.Height - 1));
    }

    private ValueTask ReleaseGlobal(GlobalPoint point, HeldPointer held, CancellationToken ct, bool encrypted = false)
    {
        var layout = DesktopLayout;
        var (x, y) = layout.DisplayAt(point) != null ? layout.GlobalToWire(point) : (held.X, held.Y);
        heldGlobal = null;
        return encrypted || held.Drag ? io.SendEncryptedPointer(x, y, PointerButtons.None, ct)
            : SendPointerPixels(x, y, PointerButtons.None, ct);
    }

    private (int X, int Y) GlobalPixels(GlobalPoint point, out PresentationRegion region)
    {
        EnsureReady();
        var layout = DesktopLayout;
        if (selectedDisplayId.HasValue) throw new InvalidOperationException("Global pointer input requires combined displays.");
        return layout.GlobalToWire(point, out region);
    }

    public ValueTask SendGlobalPointerAsync(GlobalPoint point, PointerButtons buttons, CancellationToken ct = default)
    {
        lock (lifetime)
        {
            EnsureReady();
            ct.ThrowIfCancellationRequested();
            ValueTask release = default;
            if (heldGlobal is { } held && (buttons == 0 || held.Drag && (buttons & PointerButtons.Left) == 0))
            {
                release = ReleaseGlobal(point, held, ct);
                if (buttons == 0) return release;
            }
            var (x, y) = GlobalPixels(point, out _);
            heldGlobal = buttons == 0 ? null : new(point, x, y, heldGlobal?.Drag == true);
            var send = SendPointerPixels(x, y, buttons, ct);
            return release.IsCompletedSuccessfully ? send : SentBoth(release, send);
        }
    }

    public ValueTask SendGlobalDragPointerAsync(GlobalPoint point, PointerButtons buttons, CancellationToken ct = default)
    {
        if (buttons is not (PointerButtons.None or PointerButtons.Left)) throw new ArgumentOutOfRangeException(nameof(buttons));
        lock (lifetime)
        {
            EnsureReady();
            ct.ThrowIfCancellationRequested();
            if (buttons == 0 && heldGlobal is { } held) return ReleaseGlobal(point, held, ct, encrypted: true);
            var (x, y) = GlobalPixels(point, out _);
            heldGlobal = buttons == 0 ? null : new(point, x, y, true);
            return io.SendEncryptedPointer(x, y, buttons, ct);
        }
    }

    public ValueTask SendGlobalScrollAsync(GlobalPoint point, PointerButtons held, int deltaX, int deltaY,
        ScrollUnit unit, bool refreshDragPosition = false, CancellationToken ct = default)
    {
        lock (lifetime)
        {
            var (x, y) = GlobalPixels(point, out var region);
            return SendScrollPixels(x, y, held, deltaX, deltaY, unit, refreshDragPosition, false, ct, region);
        }
    }

    private static int AdjacentPixel(int pixel, int logicalLength, int backingLength)
    {
        // Move by at least one Mac point and one representable wire pixel.
        if (logicalLength == 1 || backingLength == 1) return pixel;
        int step = (backingLength + logicalLength - 1) / logicalLength;
        return pixel + step < backingLength ? pixel + step : Math.Max(0, pixel - step);
    }

    public Task<ClipboardMessage> RequestClipboardFormatsAsync(CancellationToken ct = default)
    {
        uint id;
        do { id = unchecked((uint)Interlocked.Increment(ref nextClipboardId)); } while (id == 0);
        return RequestClipboardAsync(true, id, ct);
    }

    public Task<ClipboardMessage> RequestClipboardDataAsync(CancellationToken ct = default) =>
        RequestClipboardAsync(false, 0, ct);

    internal async Task<ClipboardMessage> RequestClipboardAsync(bool promises, uint requestId, CancellationToken ct = default)
    {
        EnsureReady();
        var fetch = new Fetch(requestId, promises);
        var message = Messages.ClipboardFetch(promises, requestId);
        // Legacy peers reply with ID zero. Keep registration and wire order identical for these peers.
        await fetchWriter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (requestId != 0 && fetches.Any(f => f.Id == requestId))
                    throw new ArgumentException("Clipboard request ID already outstanding.", nameof(requestId));
                fetches.AddLast(fetch);
            }
            try
            {
                await io.Send("ClipboardFetch", message, ct, finishWrite: true).ConfigureAwait(false);
            }
            catch
            {
                lock (lifetime) fetches.Remove(fetch);
                throw;
            }
            ClipboardHeader?.Invoke(true, message);
        }
        finally { fetchWriter.Release(); }
        try { return await fetch.Reply.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            // An abandoned ID-zero data request still owns its position in wire order.
            if (promises && requestId != 0) lock (lifetime) fetches.Remove(fetch);
        }
    }

    // Updated in wire order under the transport writer lock. The reader captures the
    // declaration when cmd=3 arrives; a later replacement invalidates its reply.
    private sealed class ClipboardDeclaration(ClipboardDemand demand) { internal readonly ClipboardDemand Demand = demand; }
    private volatile ClipboardDeclaration? clipboardDeclaration;
    private static readonly TimeSpan ClipboardReplyWindow = TimeSpan.FromSeconds(40);
    internal TimeProvider ClipboardClock { get; init; } = TimeProvider.System;
    private bool clipboardMonitoring;

    public ValueTask SetAutoPasteboardAsync(bool enabled, CancellationToken ct = default) =>
        SendClipboardRecords([Messages.AutoPasteboard(enabled)], ct, () =>
        {
            clipboardMonitoring = enabled;
            if (!enabled) clipboardDeclaration = null;
        });

    public ValueTask DeclareClipboardAsync(IReadOnlyList<PasteboardItem> formats, ClipboardDemand demand, CancellationToken ct = default) =>
        SendDeclaration(new(1, 0, [formats]), new(demand), ct);

    public ValueTask RevokeClipboardAsync(CancellationToken ct = default) => SendDeclaration(new(1, 0, []), null, ct);

    private async ValueTask SendDeclaration(ClipboardMessage board, ClipboardDeclaration? declaration, CancellationToken ct)
    {
        byte[] message = await Task.Run(() => Pasteboard.Message(board), ct).ConfigureAwait(false);
        await SendClipboardRecords([message], ct, () =>
            clipboardDeclaration = clipboardMonitoring ? declaration : null).ConfigureAwait(false);
    }

    /// <summary>Replace the Mac pasteboard directly, optionally restarting automatic monitoring.</summary>
    public async ValueTask PublishClipboardAsync(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct = default)
    {
        byte[] data = await Task.Run(() => Pasteboard.Message(flavors), ct).ConfigureAwait(false);
        byte[] off = Messages.AutoPasteboard(false);
        byte[][] records = resumeMonitoring ? [off, data, Messages.AutoPasteboard(true)] : [off, data];
        await SendClipboardRecords(records, ct, () =>
        {
            clipboardDeclaration = null;
            clipboardMonitoring = resumeMonitoring;
        }).ConfigureAwait(false);
    }

    private void NotifyClipboardDataRequested(ClipboardDeclaration declaration, long received)
    {
        var clock = ClipboardClock;
        bool answered = false;
        _ = Dispatch();

        async Task Dispatch()
        {
            var remaining = ClipboardReplyWindow - clock.GetElapsedTime(received);
            if (remaining <= TimeSpan.Zero) return;
            using var deadline = new CancellationTokenSource(remaining, clock);
            try { await declaration.Demand(Reply, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception error) { Log?.Invoke($"Clipboard request: {error.Message}"); }
        }

        async Task Reply(IReadOnlyList<PasteboardItem> flavors, CancellationToken ct)
        {
            var remaining = ClipboardReplyWindow - clock.GetElapsedTime(received);
            if (remaining <= TimeSpan.Zero) throw new OperationCanceledException("Clipboard request expired.");
            using var deadline = new CancellationTokenSource(remaining, clock);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            byte[] data = await Task.Run(() => Pasteboard.Message(flavors), limit.Token).ConfigureAwait(false);
            await SendClipboardRecords([data], limit.Token, () =>
            {
                if (clock.GetElapsedTime(received) >= ClipboardReplyWindow) throw new OperationCanceledException("Clipboard request expired.");
                if (answered) throw new InvalidOperationException("Clipboard request already answered.");
                if (clipboardDeclaration != declaration) throw new OperationCanceledException("Clipboard declaration replaced.");
                answered = true;
            }).ConfigureAwait(false);
        }
    }

    private async ValueTask SendClipboardRecords(byte[][] records, CancellationToken ct, Action beginWrite)
    {
        EnsureReady();
        await io.SendBatch("Clipboard", records, ct, finishWrite: true, beginWrite: beginWrite).ConfigureAwait(false);
        foreach (var record in records)
            ClipboardHeader?.Invoke(true, record.AsMemory(0, Math.Min(record.Length, 16)));
    }

    private void DeliverClipboard(ClipboardMessage board)
    {
        Fetch? fetch;
        lock (lifetime)
        {
            fetch = fetches.FirstOrDefault(f => board.RequestId == 0 ? f.Promises == board.IsPromise : f.Id == board.RequestId);
            if (fetch != null) fetches.Remove(fetch);
        }
        if (fetch != null) fetch.Reply.TrySetResult(board);
        else UnsolicitedClipboardReceived?.Invoke(board);
    }

    public ValueTask SendDragEnterAsync(uint dragId, IReadOnlyList<DragItem> items, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("DropEvent", Pasteboard.DropEvent(dragId, items), ct);
    }

    public ValueTask SendDragCancelAsync(uint dragId, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("DropCancel", Pasteboard.CancelDrop(dragId), ct);
    }

    public async Task<UploadResult> UploadAsync(string directory, IReadOnlyList<UploadEntry> entries,
        Action<UploadProgress>? progress = null, CancellationToken ct = default)
    {
        uint id;
        FileUpload upload;
        lock (lifetime)
        {
            if (disposed) return new(UploadStatus.Disconnected);
            EnsureReady();
            do { id = unchecked(++nextUploadId); } while (id == 0 || uploads.ContainsKey(id));
            upload = new(id, message => io.Send($"FileCopy({Wire.U16(message, 8)})", message, CancellationToken.None),
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
            uploads.Add(id, upload);
        }
        try { return await upload.Run(directory, entries, progress, ct).ConfigureAwait(false); }
        finally { lock (lifetime) uploads.Remove(id); }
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
            await ReadServerMessage(ct).ConfigureAwait(false);
        }
        catch
        {
            // Ends pending clipboard fetches and later calls, which wait on replies this reader would deliver.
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
            foreach (var upload in uploads.Values) upload.Disconnect();
            foreach (var pending in fetches) pending.Reply.TrySetException(new ObjectDisposedException(nameof(RfbSession)));
            fetches.Clear();
            foreach (var request in layoutRequests) request.Confirmation?.TrySetCanceled();
            layoutRequests.Clear();
        }
        media?.Dispose();
        client.Dispose();
        io?.Dispose();
        inflater.Dispose();
        return ValueTask.CompletedTask;
    }
}
