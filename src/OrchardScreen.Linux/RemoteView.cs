using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Platform;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Media.Video;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;
using PixelFormat = Avalonia.Platform.PixelFormat;

namespace OrchardScreen.Linux;

/// <summary>Draws the Mac's screen and sends the keyboard, pointer and wheel to the Mac. Framebuffer updates
/// arrive on the session's reader thread; they are copied into a staging buffer there and into the picture on the
/// UI thread, once per rendered frame however many updates arrived. HEVC video, when the Mac sends it, is decoded by
/// the shared <see cref="VideoFeed"/>, converted to BGRA on a worker, and shown once every strip has arrived; when
/// video stops, the framebuffer shows again.</summary>
internal sealed class RemoteView : Control
{
    private const int WheelNotch = 120;
    // Linux desktops scroll three lines per wheel notch by default.
    private const int LinesPerNotch = 3;

    private readonly Lock gate = new();
    private readonly KeyboardState keys = new();
    private readonly WheelAccumulator wheel = new();
    private readonly DispatcherTimer modifierTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private RfbSession? session;
    private InputSender? sender;
    private Action? detachEvents;
    private byte[]? staging;
    private int stagingWidth, stagingHeight;
    private Rectangle? dirty;
    private bool flushPosted;
    private WriteableBitmap? picture;
    private WriteableBitmap? cursorBitmap;
    private ScaleMode scale;
    private PointerButtons buttons;
    private int lastX, lastY;
    private PresentationRegion lastRegion;

    // Video. convertGate orders batches; the feed's threads never take it, so Take can't deadlock with them.
    private readonly Lock videoGate = new(), convertGate = new();
    private MediaSession? video;
    private VideoFeed? feed;
    private Action<MediaState>? videoState;
    private int videoPending;
    private byte[]? videoStaging;
    private int videoWidth, videoHeight, stripHeight;
    private bool[] covered = [];
    private (int Top, int Bottom)? videoDirty;
    private bool videoFlushPosted, videoComplete;
    private WriteableBitmap? videoPicture;

    // Match window: the picture last captured for a resize transition. It is the framebuffer or video bitmap
    // itself, kept instead of disposed when a new size replaces it, so capturing never copies pixels.
    private readonly ResizeTransition transition = new();
    private WriteableBitmap? snapshot;
    private Rect snapshotSource;

    public ModifierLayout Modifiers { get; set; }

    public ScaleMode Scale
    {
        get => scale;
        set
        {
            scale = value;
            InvalidateVisual();
        }
    }

    /// <summary>A viewer shortcut (Ctrl+Alt+Shift with F, M, G or P) that stays on this PC.</summary>
    public event Action<LocalCommand>? LocalCommand;

    // File copy: dropped files and folders go to where they land on the Mac, through the shared upload queue.
    private DropDrag? drop;
    private FileTransfers? transfers;
    private int dragGeneration;
    public event Action<FileTransferState?>? TransferChanged;
    public event Action<FileTransferResult>? TransferCompleted;
    public event Action? DropRefused;

    public RemoteView()
    {
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        modifierTimer.Tick += (_, _) =>
        {
            modifierTimer.Stop();
            keys.FlushModifiers(SendKey);
        };
        keys.PrefixTimerChanged += restart =>
        {
            modifierTimer.Stop();
            if (restart) modifierTimer.Start();
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { dragGeneration++; drop?.Leave(); });
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public void Attach(RfbSession next)
    {
        session = next;
        sender = new InputSender(next, () => Region);
        var copies = new FileTransfers(next);
        transfers = copies;
        copies.StateChanged += state => Dispatcher.UIThread.Post(() => { if (transfers == copies) TransferChanged?.Invoke(state); });
        copies.Completed += result => Dispatcher.UIThread.Post(() => { if (transfers == copies) TransferCompleted?.Invoke(result); });
        drop = new DropDrag(next, sender.Queue, copies);
        void Frame(FrameUpdate update) => Copy(update);
        void CursorShape(CursorShape shape) => Dispatcher.UIThread.Post(() => { if (session == next) SetCursor(shape); });
        void Layout(DisplayLayout layout) => Dispatcher.UIThread.Post(InvalidateVisual);
        void Media(MediaSession media) => StartVideo(next, media);
        next.FrameUpdated += Frame;
        next.CursorChanged += CursorShape;
        next.LayoutChanged += Layout;
        next.MediaStarted += Media;
        detachEvents = () =>
        {
            next.FrameUpdated -= Frame;
            next.CursorChanged -= CursorShape;
            next.LayoutChanged -= Layout;
            next.MediaStarted -= Media;
        };
        if (next.Media is { } media) StartVideo(next, media);
    }

    // An earlier detach owns the drain that a later call returns.
    private Task inputWritten = Task.CompletedTask;

    /// <summary>Releases held keys and buttons while the connection can still send them, then stops sending. The task
    /// completes once the input queued before detaching is written.</summary>
    public Task Detach()
    {
        if (sender is null) return inputWritten;
        detachEvents?.Invoke();
        detachEvents = null;
        drop?.Detach();
        drop = null;
        // Queued and running copies end as Disconnected; their card closes with the final state.
        transfers?.Detach();
        EndVideo(null);
        ReleaseInput();
        modifierTimer.Stop();
        inputWritten = sender.Close();
        sender = null;
        session = null;
        Cursor = null;
        return inputWritten;
    }

    /// <summary>What the view shows: the video canvas or the framebuffer, the part of the Mac's desktop it covers,
    /// and its size in pixels. Pointer coordinates map through the region, so both sources address the same desktop.</summary>
    private (PresentationRegion Region, int Width, int Height, bool Video) Presentation
    {
        get
        {
            lock (videoGate)
            {
                if (videoComplete && video is { State: MediaState.Active } && session is { } current)
                    return (current.Layout is { } layout ? current.PresentedVideoRegion(layout, (videoWidth, videoHeight))
                        : new(new(0, 0, videoWidth, videoHeight), videoWidth, videoHeight), videoWidth, videoHeight, true);
            }
            var region = FramebufferRegion;
            return (region, region.Pixels.Width, region.Pixels.Height, false);
        }
    }

    private PresentationRegion Region => Presentation.Region;

    /// <summary>The part of the framebuffer this session shows, in pixels and in logical desktop points.</summary>
    private PresentationRegion FramebufferRegion
    {
        get
        {
            int width, height;
            lock (gate) (width, height) = (stagingWidth, stagingHeight);
            if (session?.Layout?.FramebufferRegion is { LogicalWidth: > 0, LogicalHeight: > 0 } region &&
                region.Pixels is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } pixels &&
                pixels.X + pixels.Width <= width && pixels.Y + pixels.Height <= height)
                return region;
            return new(new(0, 0, width, height), width, height);
        }
    }

    private double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private Viewport View() => View(Presentation);

    private Viewport View((PresentationRegion Region, int Width, int Height, bool Video) shown)
    {
        float dpi = (float)RenderScaling;
        return Viewport.Create(SurfaceSize.FromDips(Bounds.Width, Bounds.Height, dpi, dpi), shown.Region, scale, 0, 0,
            (shown.Width, shown.Height));
    }

    private void Copy(FrameUpdate update)
    {
        var framebuffer = update.Framebuffer;
        var source = framebuffer.Bgra.Span;
        lock (gate)
        {
            if (staging is null || stagingWidth != framebuffer.Width || stagingHeight != framebuffer.Height)
            {
                staging = new byte[framebuffer.Width * framebuffer.Height * 4];
                (stagingWidth, stagingHeight) = (framebuffer.Width, framebuffer.Height);
                source[..staging.Length].CopyTo(staging);
                dirty = new(0, 0, stagingWidth, stagingHeight);
            }
            else
            {
                foreach (var region in update.Regions)
                    if (ClipToPicture(region, stagingWidth, stagingHeight) is { } area)
                    {
                        CopyRows(source, staging, stagingWidth, area);
                        dirty = dirty is { } known ? Union(known, area) : area;
                    }
            }
            if (flushPosted || dirty is null) return;
            flushPosted = true;
        }
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    private void Flush()
    {
        lock (gate)
        {
            flushPosted = false;
            if (staging is null || dirty is not { } area) return;
            var size = new PixelSize(stagingWidth, stagingHeight);
            if (picture is null || picture.PixelSize != size)
            {
                Retire(picture);
                picture = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                area = new(0, 0, size.Width, size.Height);
            }
            using (var buffer = picture.Lock())
            {
                for (int y = area.Y; y < area.Y + area.Height; y++)
                    Marshal.Copy(staging, (y * stagingWidth + area.X) * 4, buffer.Address + y * buffer.RowBytes + area.X * 4, area.Width * 4);
            }
            dirty = null;
        }
        InvalidateVisual();
    }

    private static Rectangle? ClipToPicture(Rectangle r, int width, int height)
    {
        int left = Math.Max(0, r.X), top = Math.Max(0, r.Y);
        int right = Math.Min(width, r.X + r.Width), bottom = Math.Min(height, r.Y + r.Height);
        return right > left && bottom > top ? new(left, top, right - left, bottom - top) : null;
    }

    private static Rectangle Union(Rectangle a, Rectangle b)
    {
        int left = Math.Min(a.X, b.X), top = Math.Min(a.Y, b.Y);
        return new(left, top, Math.Max(a.X + a.Width, b.X + b.Width) - left, Math.Max(a.Y + a.Height, b.Y + b.Height) - top);
    }

    private static void CopyRows(ReadOnlySpan<byte> source, byte[] target, int width, Rectangle area)
    {
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            int offset = (y * width + area.X) * 4;
            source.Slice(offset, area.Width * 4).CopyTo(target.AsSpan(offset));
        }
    }

    /// <summary>Match window is about to change the Mac's resolution: keep the picture for a resize transition.</summary>
    internal void ExpectResize(bool animate) => transition.Expect(Stopwatch.GetTimestamp(), animate);

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        var shown = Presentation;
        var bitmap = shown.Video ? videoPicture : picture;
        var view = View(shown);
        if (view.Scale <= 0) return;
        // The video canvas is the presented region itself; the framebuffer holds every display.
        var source = shown.Video ? new Rect(0, 0, shown.Width, shown.Height)
            : new Rect(shown.Region.Pixels.X, shown.Region.Pixels.Y, shown.Width, shown.Height);
        // While video is coming, the framebuffer is only a stale stand-in.
        bool ready = bitmap is not null && (shown.Video || !WaitingForVideo);
        var step = transition.Next(Stopwatch.GetTimestamp(), (shown.Width, shown.Height), ready, view, scale);
        if (!transition.HasSnapshot) ReleaseSnapshot();
        if (snapshot is null || step.Stage == TransitionStage.None)
        {
            if (bitmap is not null) DrawPicture(context, bitmap, source, step.Rect, 1);
        }
        else
        {
            DrawPicture(context, snapshot, snapshotSource, step.Rect, 1);
            if (step.Stage == TransitionStage.Morph && bitmap is not null) DrawPicture(context, bitmap, source, step.Rect, step.Opacity);
        }
        if (step.Capture && bitmap is not null)
        {
            if (!ReferenceEquals(snapshot, bitmap)) ReleaseSnapshot();
            (snapshot, snapshotSource) = (bitmap, source);
            transition.Captured((shown.Width, shown.Height), step.Rect);
        }
        // A transition depends on the time, so it draws every frame until it ends.
        if (step.Animating) TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => InvalidateVisual());
    }

    private bool WaitingForVideo { get { lock (videoGate) return feed is not null; } }

    private void DrawPicture(DrawingContext context, IImage bitmap, Rect source, PictureRect rect, double opacity)
    {
        double dpi = RenderScaling;
        var target = new Rect(rect.Left / dpi, rect.Top / dpi, rect.Width / dpi, rect.Height / dpi);
        using (context.PushOpacity(opacity)) context.DrawImage(bitmap, source, target);
    }

    /// <summary>Disposes a picture that a new size replaced, unless it's the snapshot a transition still draws.</summary>
    private void Retire(WriteableBitmap? old)
    {
        if (!ReferenceEquals(old, snapshot)) old?.Dispose();
    }

    private void ReleaseSnapshot()
    {
        if (!ReferenceEquals(snapshot, picture) && !ReferenceEquals(snapshot, videoPicture)) snapshot?.Dispose();
        snapshot = null;
    }

    // Raised on the session reader for each media negotiation, including retries after a failure.
    private void StartVideo(RfbSession owner, MediaSession media)
    {
        lock (videoGate)
        {
            if (session != owner || media == video) return;
            EndVideoLocked();
            if (media.State is MediaState.Unavailable or MediaState.Failed) return;
            video = media;
            var framebuffer = owner.Framebuffer;
            feed = new VideoFeed(media, (framebuffer.Width, framebuffer.Height), VideoChanged);
            videoState = state => { if (state == MediaState.Failed) EndVideo(media); };
            media.StateChanged += videoState;
            if (media.State == MediaState.Failed) EndVideoLocked();
        }
    }

    /// <summary>Ends <paramref name="media"/>'s video, or any video when null, and shows the framebuffer again.</summary>
    private void EndVideo(MediaSession? media)
    {
        lock (videoGate)
        {
            if (media is not null && media != video) return;
            EndVideoLocked();
        }
        Dispatcher.UIThread.Post(InvalidateVisual);
    }

    private void EndVideoLocked()
    {
        if (video is null) return;
        video.StateChanged -= videoState;
        var ended = feed;
        (video, feed, videoState, videoComplete) = (null, null, null, false);
        covered = [];
        // Disposing waits for the decode worker, which may be waiting to report a change; never under videoGate.
        if (ended is not null) Task.Run(ended.Dispose);
    }

    // Called by the decode worker and the feed's release timer, sometimes while the feed holds its own lock.
    private void VideoChanged()
    {
        if (Interlocked.Exchange(ref videoPending, 1) == 0) ThreadPool.QueueUserWorkItem(_ => ConvertVideo());
    }

    private void ConvertVideo()
    {
        lock (convertGate)
        {
            Volatile.Write(ref videoPending, 0);
            VideoFeed? current;
            lock (videoGate) current = feed;
            if (current?.Take() is not { } batch) return;
            bool post;
            try
            {
                lock (videoGate)
                {
                    if (feed != current) return;
                    ApplyBatch(batch);
                    post = videoDirty is not null && !videoFlushPosted;
                    if (post) videoFlushPosted = true;
                }
            }
            finally
            {
                foreach (var strip in batch.Pictures) strip.Picture.Dispose();
            }
            if (post) Dispatcher.UIThread.Post(FlushVideo, DispatcherPriority.Render);
        }
    }

    /// <summary>Converts each strip into its rows of the canvas: strip i starts at row i × strip height.</summary>
    private void ApplyBatch(DecodedStripBatch batch)
    {
        var first = batch.Pictures[0].Picture;
        if ((first.Width, batch.CanvasHeight, first.Height) != (videoWidth, videoHeight, stripHeight) || videoStaging is null)
        {
            (videoWidth, videoHeight, stripHeight) = (first.Width, batch.CanvasHeight, first.Height);
            videoStaging = new byte[videoWidth * videoHeight * 4];
            covered = new bool[(videoHeight + stripHeight - 1) / stripHeight];
            videoComplete = false;
        }
        foreach (var strip in batch.Pictures)
        {
            if ((uint)strip.Strip >= covered.Length || (strip.Picture.Width, strip.Picture.Height) != (videoWidth, stripHeight)) continue;
            int top = strip.Strip * stripHeight, rows = Math.Min(stripHeight, videoHeight - top);
            if (strip.Picture.IsHardware)
            {
                using var host = strip.Picture.Download();
                YuvToBgra.Convert(host, videoStaging, videoWidth * 4, top, rows);
            }
            else YuvToBgra.Convert(strip.Picture, videoStaging, videoWidth * 4, top, rows);
            covered[strip.Strip] = true;
            videoDirty = videoDirty is { } known ? (Math.Min(known.Top, top), Math.Max(known.Bottom, top + rows)) : (top, top + rows);
        }
        if (!videoComplete && covered.Length > 0 && Array.TrueForAll(covered, c => c)) videoComplete = true;
    }

    private void FlushVideo()
    {
        lock (videoGate)
        {
            videoFlushPosted = false;
            if (videoStaging is null || videoDirty is not { } rows) return;
            var size = new PixelSize(videoWidth, videoHeight);
            if (videoPicture is null || videoPicture.PixelSize != size)
            {
                Retire(videoPicture);
                videoPicture = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                rows = (0, videoHeight);
            }
            using (var buffer = videoPicture.Lock())
            {
                int rowBytes = videoWidth * 4;
                for (int y = rows.Top; y < rows.Bottom; y++)
                    Marshal.Copy(videoStaging, y * rowBytes, buffer.Address + y * buffer.RowBytes, rowBytes);
            }
            videoDirty = null;
        }
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
        Pointer(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e) => Pointer(e);

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        e.Handled = true;
        Pointer(e);
        if (buttons == PointerButtons.None) e.Pointer.Capture(null);
    }

    private void Pointer(PointerEventArgs e)
    {
        if (sender is null) return;
        var point = e.GetCurrentPoint(this);
        var next = Buttons(point.Properties);
        var view = View();
        // A held button keeps its drag on the Mac even outside the picture, so a release always arrives.
        bool held = next != PointerButtons.None || buttons != PointerButtons.None;
        if (!view.Map(point.Position.X, point.Position.Y, clamp: held, out int x, out int y)) return;
        if (next != buttons) keys.FlushModifiers(SendKey);
        sender.Queue.Add(InputMessage.Pointer(x, y, next, move: next == buttons) with { Region = view.Region });
        (buttons, lastX, lastY, lastRegion) = (next, x, y, view.Region);
    }

    private static PointerButtons Buttons(PointerPointProperties properties) =>
        (properties.IsLeftButtonPressed ? PointerButtons.Left : 0) |
        (properties.IsRightButtonPressed ? PointerButtons.Right : 0) |
        (properties.IsMiddleButtonPressed ? PointerButtons.Middle : 0);

    /// <summary>Avalonia gives wheel notches as ±1 and touchpad motion as fractions; positive X means left.
    /// The shared accumulator takes Windows-style deltas of 120 per notch, positive for up and right.</summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        e.Handled = true;
        if (sender is null) return;
        var position = e.GetPosition(this);
        var view = View();
        if (!view.Map(position.X, position.Y, clamp: false, out int x, out int y)) return;
        bool touchpad = e.Delta.X % 1 != 0 || e.Delta.Y % 1 != 0;
        var vertical = wheel.Add((int)Math.Round(e.Delta.Y * WheelNotch), LinesPerNotch, horizontal: false, touchpad);
        var horizontal = wheel.Add((int)Math.Round(-e.Delta.X * WheelNotch), LinesPerNotch, horizontal: true, touchpad);
        foreach (var scroll in new[] { vertical, horizontal })
            if (scroll is { } delta) sender.Queue.Add(InputMessage.Wheel(x, y, buttons, delta) with { Region = view.Region });
    }

    protected override void OnKeyDown(KeyEventArgs e) => Key(e, down: true);
    protected override void OnKeyUp(KeyEventArgs e) => Key(e, down: false);

    private void Key(KeyEventArgs e, bool down)
    {
        int code = KeyCodes.Set1(e.PhysicalKey);
        if (code == 0 || sender is null) return;
        e.Handled = true;
        if (keys.Change(code, down, Modifiers, SendKey, buttons != PointerButtons.None) is { } command) LocalCommand?.Invoke(command);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseInput();
    }

    /// <summary>Releases every key and button the Mac thinks is held, e.g. when the window loses focus.</summary>
    public void ReleaseInput()
    {
        keys.Blur(SendKey);
        wheel.Clear();
        if (buttons != PointerButtons.None && sender is not null)
            sender.Queue.Add(InputMessage.Pointer(lastX, lastY, PointerButtons.None) with { Region = lastRegion });
        buttons = PointerButtons.None;
    }

    /// <summary>Runs before Command+V reaches the Mac, so the latest Linux copy is there to paste.</summary>
    internal Func<CancellationToken, Task>? BeforePaste { get; set; }

    private void SendKey(uint symbol, bool down) => sender?.Queue.Add(InputMessage.Key(symbol, down,
        keys.IsPaste(symbol, down) ? BeforePaste : null));

    public void CancelTransfers() => transfers?.Cancel();

    private void OnDragEnter(object? source, DragEventArgs e)
    {
        dragGeneration++;
        e.DragEffects = DragDropEffects.None;
        if (drop is null || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items) return;
        if (session?.CanReceiveFiles != true)
        {
            DropRefused?.Invoke();
            return;
        }
        // Only files on this computer can be read; items from a remote or virtual location have no path.
        var paths = items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length == 0 || !drop.Enter(paths)) return;
        DragAt(e);
    }

    private void OnDragOver(object? source, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        if (drop is { Accepting: true }) DragAt(e);
    }

    private void DragAt(DragEventArgs e)
    {
        var position = e.GetPosition(this);
        var view = View();
        bool inside = view.Map(position.X, position.Y, clamp: false, out int x, out int y);
        e.DragEffects = inside ? DragDropEffects.Copy : DragDropEffects.None;
        drop!.Over(inside, x, y, view.Region);
    }

    private void OnDrop(object? source, DragEventArgs e)
    {
        dragGeneration++;
        if (drop is null) return;
        var position = e.GetPosition(this);
        var view = View();
        bool inside = view.Map(position.X, position.Y, clamp: false, out int x, out int y);
        e.DragEffects = inside && drop.Accepting ? DragDropEffects.Copy : DragDropEffects.None;
        drop.Drop(inside, x, y, view.Region);
    }

    /// <summary>The Mac draws no pointer into the framebuffer; it sends the pointer image with straight alpha.</summary>
    private void SetCursor(CursorShape shape)
    {
        var r = shape.Geometry;
        if (r.Width <= 0 || r.Height <= 0 || shape.Bgra.Length < r.Width * r.Height * 4)
        {
            Cursor = new Cursor(StandardCursorType.None);
            return;
        }
        var bitmap = new WriteableBitmap(new PixelSize(r.Width, r.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var buffer = bitmap.Lock())
        {
            byte[] pixels = shape.Bgra.ToArray();
            for (int y = 0; y < r.Height; y++)
                Marshal.Copy(pixels, y * r.Width * 4, buffer.Address + y * buffer.RowBytes, r.Width * 4);
        }
        Cursor = new Cursor(bitmap, new PixelPoint(Math.Clamp(r.X, 0, r.Width - 1), Math.Clamp(r.Y, 0, r.Height - 1)));
        cursorBitmap?.Dispose();
        cursorBitmap = bitmap;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseSnapshot();
        picture?.Dispose();
        picture = null;
        lock (videoGate)
        {
            videoPicture?.Dispose();
            videoPicture = null;
        }
        cursorBitmap?.Dispose();
        cursorBitmap = null;
    }
}
