using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Media.Video;
using PixelFormat = Avalonia.Platform.PixelFormat;

namespace OrchardScreen.Linux;

/// <summary>Draws the Mac's screen and sends the keyboard, pointer and wheel to the Mac. Framebuffer updates
/// arrive on the session's reader thread; they are copied into a staging buffer there and into the picture on the
/// UI thread, once per rendered frame however many updates arrived. HEVC video, when the Mac sends it, is decoded by
/// the shared <see cref="VideoFeed"/>, converted to BGRA on a worker, and shown once every strip has arrived; when
/// video stops, the framebuffer shows again.</summary>
internal sealed partial class RemoteView : Control
{
    private readonly Lock gate = new();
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
    // Match window: the picture last captured for a resize transition. It is the framebuffer or video bitmap
    // itself, kept instead of disposed when a new size replaces it, so capturing never copies pixels.
    private readonly ResizeTransition transition = new();
    private WriteableBitmap? snapshot;
    private Rect snapshotSource;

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
