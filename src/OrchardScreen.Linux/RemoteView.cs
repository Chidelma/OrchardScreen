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
    private readonly KeyboardState keys = new(LinuxKeyboard.Character);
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
    // Track completeness alongside the pixels. The reader can finish a frame before the UI flushes it.
    private Framebuffer? completeStaging, completePicture;
    private WriteableBitmap? cursorBitmap;
    // Linux always fits the picture to the window.
    private const ScaleMode scale = ScaleMode.Fit;
    private PointerButtons buttons;
    // Pressed while no picture took input, so never sent: left out until released, as on Windows.
    private PointerButtons ignored;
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
    // Which picture to show, by the rules Windows uses: after video stops, its last picture stays until a complete
    // framebuffer replaces it. Both guarded by videoGate.
    private FrameSourceSelection sources;
    private PresentationRegion? videoRegion;

    // Match window: the picture last captured for a resize transition. It is the framebuffer or video bitmap
    // itself, kept instead of disposed when a new size replaces it, so capturing never copies pixels.
    private readonly ResizeTransition transition = new();
    private WriteableBitmap? snapshot;
    private Rect snapshotSource;

    public ModifierLayout Modifiers { get; set; }


    /// <summary>A viewer shortcut (Ctrl+Alt+Shift with F, M, G or P) that stays on this PC.</summary>
    public event Action<LocalCommand>? LocalCommand;

    // File copy: dropped files and folders go to where they land on the Mac, through the shared upload queue.
    private DropDrag? drop;
    // The files of the drag now over the view, still being read; X11 learns whether a drop is welcome only from
    // the answer to each position, so the view says yes while they're read and the drop waits for them.
    private Task<UploadSource[]>? selecting;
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
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { dragGeneration++; selecting = null; drop?.Leave(); });
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public void Attach(RfbSession next)
    {
        session = next;
        var copies = new FileTransfers(next);
        sender = new InputSender(next, () => Region, copies);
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
                bool receiving = video is { State: MediaState.Active };
                bool complete = receiving ? videoComplete : videoRegion.HasValue;
                if (session is { } current && videoPicture is not null &&
                    sources.SelectVideoCanvas(receiving, complete) == VideoCanvasUse.Present)
                {
                    var (width, height) = receiving ? (videoWidth, videoHeight) : (videoPicture.PixelSize.Width, videoPicture.PixelSize.Height);
                    var shown = current.Layout is { } layout ? current.PresentedVideoRegion(layout, (width, height))
                        : new(new(0, 0, width, height), width, height);
                    videoRegion = FrameSourceSelection.CanvasRegion(shown, (width, height), videoRegion, receiving);
                    return (videoRegion.Value, width, height, true);
                }
                videoRegion = null;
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

    // False while a resize transition draws the old picture: it no longer matches the Mac's coordinates.
    private bool interactive = true;

    /// <summary>Where pointer and drop positions map; nothing while a resize transition shows the old picture, or
    /// while the last video picture shows a display the Mac no longer has where it was.</summary>
    private Viewport InputView()
    {
        if (!interactive || session is not { } current) return default;
        var shown = Presentation;
        bool retained;
        lock (videoGate) retained = shown.Video && video is not { State: MediaState.Active };
        return retained && !current.DesktopLayout.StillMapsVideo(shown.Region) ? default : View(shown);
    }

    private Viewport View((PresentationRegion Region, int Width, int Height, bool Video) shown)
    {
        float dpi = (float)RenderScaling;
        return Viewport.Create(SurfaceSize.FromDips(Bounds.Width, Bounds.Height, dpi, dpi), shown.Region, scale, 0, 0,
            (shown.Width, shown.Height));
    }

    internal void Copy(FrameUpdate update)
    {
        var framebuffer = update.Framebuffer;
        lock (videoGate)
            sources = video is { State: not MediaState.Failed } ? new(framebuffer) : sources.FramebufferUpdated(framebuffer, framebuffer.IsComplete);
        var source = framebuffer.Bgra.Span;
        lock (gate)
        {
            completeStaging = framebuffer.IsComplete ? framebuffer : null;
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
            completePicture = completeStaging;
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
        interactive = snapshot is null || step.Stage == TransitionStage.None;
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

    /// <summary>Copies the visible BGRA rows on the UI thread so the worker can shrink them after unlocking.</summary>
    internal (int Width, int Height, byte[] Pixels)? CapturePicture()
    {
        var shown = Presentation;
        var bitmap = shown.Video ? videoPicture : picture;
        if (bitmap is null || !interactive || shown.Width <= 0 || shown.Height <= 0) return null;
        // A new video size is known before the UI thread flushes its first frame into a bitmap of that size.
        if (shown.Video && bitmap.PixelSize != new PixelSize(shown.Width, shown.Height)) return null;
        if (!shown.Video && (WaitingForVideo || completePicture is not { IsComplete: true } ||
            session is not null && session.Framebuffer != completePicture)) return null;
        int x = shown.Video ? 0 : shown.Region.Pixels.X, y = shown.Video ? 0 : shown.Region.Pixels.Y;
        using var locked = bitmap.Lock();
        if (x < 0 || y < 0 || x + shown.Width > locked.Size.Width || y + shown.Height > locked.Size.Height) return null;
        int stride = checked(shown.Width * 4);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(stride * shown.Height));
        for (int row = 0; row < shown.Height; row++)
            Marshal.Copy(locked.Address + (y + row) * locked.RowBytes + x * 4, pixels, row * stride, stride);
        return (shown.Width, shown.Height, pixels);
    }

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
            sources = new(framebuffer);
            // Software only: there is no GPU interop path to draw an NVDEC frame without downloading it.
            feed = new VideoFeed(media, (framebuffer.Width, framebuffer.Height), VideoChanged, backend: DecoderBackend.Software);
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
        // The next feed starts a new canvas even at the same size: ApplyBatch rebuilds it when the staging is gone.
        (covered, videoStaging, videoDirty) = ([], null, null);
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
            YuvToBgra.Convert(strip.Picture, videoStaging, videoWidth * 4, top, rows);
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
        var pressed = Buttons(point.Properties);
        ignored &= pressed;
        var view = InputView();
        if (view.Scale <= 0)
        {
            // No picture takes input, e.g. during a resize transition. A press already sent still gets its release
            // where the user aimed; a new press never reaches the Mac.
            ignored |= pressed & ~buttons;
            var kept = pressed & ~ignored;
            if (kept == buttons) return;
            sender.Queue.Add(InputMessage.Pointer(lastX, lastY, kept, move: false) with { Region = lastRegion });
            buttons = kept;
            return;
        }
        var next = pressed & ~ignored;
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
        var view = InputView();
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

    private async void OnDragEnter(object? source, DragEventArgs e)
    {
        int generation = ++dragGeneration;
        selecting = null;
        e.DragEffects = DragDropEffects.None;
        if (drop is null || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items) return;
        if (session?.CanReceiveFiles != true)
        {
            DropRefused?.Invoke();
            return;
        }
        var target = drop;
        // Only files on this computer can be read; items from a remote or virtual location have no path.
        var paths = items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length == 0) return;
        // A slow or sleeping drive must not stall the UI thread.
        var pending = selecting = SelectAsync(paths);
        e.DragEffects = Inside(e) ? DragDropEffects.Copy : DragDropEffects.None;
        var selected = await pending;
        // A newer drag, a drop, or a detach and reattach happened meanwhile.
        if (generation != dragGeneration || target != drop) return;
        selecting = null;
        target.Enter(selected);
    }

    private static async Task<UploadSource[]> SelectAsync(string[] paths)
    {
        try { return await Task.Run(() => UploadSources.Select(paths)); }
        catch (Exception error) when (UploadSources.IsSourceError(error)) { return []; }
    }

    private bool Inside(DragEventArgs e)
    {
        var position = e.GetPosition(this);
        return InputView().Map(position.X, position.Y, clamp: false, out _, out _);
    }

    private void OnDragOver(object? source, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        if (drop is { Accepting: true }) DragAt(e);
        else if (selecting is not null && Inside(e)) e.DragEffects = DragDropEffects.Copy;
    }

    private void DragAt(DragEventArgs e)
    {
        var position = e.GetPosition(this);
        var view = InputView();
        bool inside = view.Map(position.X, position.Y, clamp: false, out int x, out int y);
        e.DragEffects = inside ? DragDropEffects.Copy : DragDropEffects.None;
        drop!.Over(inside, x, y, view.Region);
    }

    private async void OnDrop(object? source, DragEventArgs e)
    {
        int generation = ++dragGeneration;
        var pending = selecting;
        selecting = null;
        if (drop is not { } target) return;
        var position = e.GetPosition(this);
        var view = InputView();
        bool inside = view.Map(position.X, position.Y, clamp: false, out int x, out int y);
        if (target.Accepting || pending is null || !inside)
        {
            e.DragEffects = inside && target.Accepting ? DragDropEffects.Copy : DragDropEffects.None;
            target.Drop(inside, x, y, view.Region);
            return;
        }
        // Dropped before the files were read: send the drop where it landed once they are.
        e.DragEffects = DragDropEffects.Copy;
        var selected = await pending;
        if (generation != dragGeneration || target != drop) return;
        if (target.Enter(selected)) target.Drop(true, x, y, view.Region);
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
