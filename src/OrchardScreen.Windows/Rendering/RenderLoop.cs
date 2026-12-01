using System.Diagnostics;
using System.Runtime.InteropServices;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Windows.Video;
using SharpGen.Runtime;
using Vortice.DXGI;
using Vortice.Direct3D;

namespace OrchardScreen.Windows.Rendering;

internal sealed class RenderLoop : IDisposable
{
    private readonly Lock inbox = new(), binding = new();
    private List<DirtyBatch> pending = [];
    private readonly AutoResetEvent changed = new(false);
    private readonly ManualResetEvent stop = new(false);
    private readonly Thread thread;
    private readonly RfbSession session;
    private readonly PerfLog? log;
    private readonly PerfCounters? perf;
    private readonly SessionMetrics? metrics;
    private long pendingBytes; // guarded by inbox
    private readonly Action notifyBinding, notifySourceSize;
    private readonly Action<Exception> reportFailure;
    private nint published;
    private bool bound;
    private Viewport presentedView;
    private bool closed;
    private int width, height, layout, dimensions;
    private (int Width, int Height) inputSize;
    // Guarded by inbox. The feed of the media session being shown, and one that stopped and waits for
    // the render thread to dispose it.
    private VideoFeed? feed, endedFeed;
    private MediaSession? video, subscribed;
    private FrameSourceSelection sources; // guarded by inbox, snapshotted with pending
    private SurfaceSize surface;
    private ScaleMode mode;
    private double panX, panY;

    public RenderLoop(RfbSession session, PerfLog? log, SessionMetrics? metrics, Action notifyBinding, Action notifySourceSize, Action<Exception> reportFailure)
    {
        this.session = session;
        this.log = log;
        this.metrics = metrics;
        perf = log?.Counters;
        this.reportFailure = reportFailure;
        this.notifyBinding = notifyBinding;
        this.notifySourceSize = notifySourceSize;
        thread = new Thread(Run) { Name = "OrchardScreen D3D11", IsBackground = true };
        lock (inbox)
        {
            session.FrameUpdated += Frame;
            session.LayoutChanged += Layout;
            var framebuffer = session.Framebuffer;
            (width, height) = (framebuffer.Width, framebuffer.Height);
            inputSize = session.InputSize;
        }
        session.MediaStarted += Media;
        thread.Start();
        if (session.Media is { } media) Media(media);
    }

    public void SetSurface(SurfaceSize size, ScaleMode scale, double x, double y)
    {
        lock (inbox)
        {
            if (closed || (surface, mode, panX, panY) == (size, scale, x, y)) return;
            (surface, mode, panX, panY) = (size, scale, x, y);
            changed.Set();
        }
    }

    private void Layout(DisplayLayout next)
    {
        lock (inbox)
        {
            if (closed) return;
            if ((width, height) != (next.Width, next.Height))
            {
                dimensions++;
                foreach (var batch in pending) batch.Dispose();
                pending.Clear();
                ResetPending();
            }
            (width, height) = (next.Width, next.Height);
            inputSize = session.InputSize;
            layout++;
            changed.Set();
        }
    }

    // Raised on the session reader. Video shows once the canvas holds every strip.
    private void Media(MediaSession media)
    {
        lock (inbox)
        {
            if (closed || subscribed is not null || media.State is MediaState.Unavailable or MediaState.Failed) return;
            subscribed = video = media;
            var framebuffer = session.Framebuffer;
            sources = new(framebuffer);
            feed = new VideoFeed(media, (framebuffer.Width, framebuffer.Height), () => changed.Set(), metrics);
            media.StateChanged += VideoStateChanged;
            // A failure raised before the subscription was missed.
            if (media.State == MediaState.Failed) EndVideo();
        }
    }

    // Raised on whichever thread stopped media, possibly the render thread itself.
    private void VideoStateChanged(MediaState state)
    {
        if (state != MediaState.Failed) return;
        lock (inbox)
        {
            if (!closed && video is not null) EndVideo();
        }
    }

    private void EndVideo()
    {
        (endedFeed, feed, video) = (feed, null, null);
        changed.Set();
    }

    private void StopVideo(string reason, MediaEndReason endReason)
    {
        MediaSession? current;
        lock (inbox) current = video;
        current?.Stop(reason, endReason);
    }

    private void Frame(FrameUpdate update)
    {
        var fb = update.Framebuffer;
        var batch = DirtyBatch.Copy(fb.Bgra.Span, fb.Width, update.Regions);
        lock (inbox)
        {
            if (closed || (width, height) != (fb.Width, fb.Height)) batch.Dispose();
            else
            {
                sources = video is { State: not MediaState.Failed } ? new(fb) : sources.FramebufferUpdated(fb, fb.IsComplete);
                pending.Add(batch);
                if (perf is not null)
                {
                    batch.Timing = new(Stopwatch.GetTimestamp(), batch.ByteCount > 0 ? update.Arrived : 0);
                    pendingBytes += batch.ByteCount;
                    perf.Pending(pending.Count, pendingBytes);
                }
                changed.Set();
            }
        }
    }

    private void ResetPending()
    {
        if (perf is null) return;
        pendingBytes = 0;
        perf.Pending(0, 0);
    }

    // Native binding must run on the panel's UI thread. A queued notification
    // borrows only the currently published chain, never a stale COM pointer.
    public void BindOnUI(Action<nint> bind)
    {
        lock (binding)
        {
            bind(published);
            bound = published != 0;
        }
    }

    public Viewport PresentedView
    {
        get { lock (binding) return bound ? presentedView : default; }
    }

    // Only the render thread writes the snapshot. Pointer events can read a new transform
    // immediately, including while the UI is processing a resize or a scrollbar change.
    private void PublishView(Viewport next)
    {
        var previous = presentedView;
        if (previous == next) return;
        lock (binding) presentedView = next;
        if (previous.SourceWidth != next.SourceWidth || previous.SourceHeight != next.SourceHeight)
            notifySourceSize();
    }

    private void Publish(nint chain)
    {
        if (chain == 0) PublishView(default);
        lock (binding)
        {
            published = chain;
            bound = false;
        }
        notifyBinding();
    }

    private void Run()
    {
        FrameRenderer? gpu = null;
        CompositionTarget? target = null;
        CpuFrameSource? source = null;
        VideoCanvas? canvas = null;
        int sourceDimensions = -1, sourceLayout = -1;
        // The shadow can collect batches across several Ready wakes before one Present.
        List<BatchTiming>? toPresent = perf is null ? null : [];
        // A newer upload to the same strip replaces it before presentation.
        Dictionary<int, long>? stripArrivals = metrics is null ? null : [];
        var dirty = new List<Rectangle>();
        long readyWait = 0;
        // A changed wake or timeout only interrupts this wait. Charge blocked time (excluding
        // uploads/drawing between wakes) once, when Ready grants the slot.
        void RecordReadyWait(long start, bool granted)
        {
            if (perf is null) return;
            readyWait += Stopwatch.GetTimestamp() - start;
            if (!granted) return;
            perf.Ready(readyWait);
            readyWait = 0;
        }

        bool needsPresent = false, hasPermit = false, holdLastPresent = false;
        WaitHandle[] work = [stop, changed];
        WaitHandle[]? display = null;
        try
        {
            while (true)
            {
                List<DirtyBatch>? batches = null;
                bool consumedVideo = false;
                try
                {
                    // Keep consuming patches while the compositor is busy or occluded.
                    // Once DXGI grants a presentation slot, take the newest complete batch.
                    if (needsPresent && !hasPermit)
                    {
                        long waitStart = perf is null ? 0 : Stopwatch.GetTimestamp();
                        int signal = WaitHandle.WaitAny(display!, 500);
                        RecordReadyWait(waitStart, signal == 1);
                        if (signal == 0) break;
                        if (signal == WaitHandle.WaitTimeout)
                        {
                            gpu!.Device.DeviceRemovedReason.CheckError();
                            continue;
                        }
                        hasPermit = signal == 1;
                    }
                    else if (!needsPresent && WaitHandle.WaitAny(work) == 0) break;

                    SurfaceSize size;
                    int frameWidth, frameHeight, generation, sizeGeneration;
                    (int Width, int Height) input;
                    ScaleMode scale;
                    double scrollX, scrollY;
                    VideoFeed? frames, ended;
                    FrameSourceSelection selection;
                    lock (inbox)
                    {
                        if (closed) break;
                        batches = pending;
                        pending = [];
                        ResetPending();
                        (size, frameWidth, frameHeight) = (surface, width, height);
                        input = inputSize;
                        (scale, scrollX, scrollY) = (mode, panX, panY);
                        (generation, sizeGeneration) = (layout, dimensions);
                        (ended, endedFeed, frames) = (endedFeed, null, feed);
                        selection = sources;
                    }
                    ended?.Dispose();
                    bool dimensionsChanged = sourceDimensions != sizeGeneration;
                    if (canvas is not null &&
                        selection.SelectVideoCanvas(frames is not null, canvas.Complete) == VideoCanvasUse.Discard)
                    {
                        canvas.Dispose();
                        canvas = null;
                        stripArrivals?.Clear();
                    }
                    if (dimensionsChanged)
                    {
                        source?.Dispose();
                        source = new(frameWidth, frameHeight);
                        dirty.Clear();
                        toPresent?.Clear();
                        sourceDimensions = sizeGeneration;
                    }
                    foreach (var batch in batches)
                    {
                        source!.Remember(batch);
                        foreach (var patch in batch.Patches) dirty.Add(patch.Area);
                        toPresent?.Add(batch.Timing);
                    }
                    if (size.Width <= 0 || size.Height <= 0 || frameWidth <= 0 || frameHeight <= 0)
                    {
                        PublishView(default);
                        source!.Dispose(); // retain shadow while the panel has no drawable area
                        dirty.Clear();
                        needsPresent = false;
                        continue;
                    }
                    if (gpu is null)
                    {
                        gpu = new FrameRenderer(DriverType.Hardware, preferNvdecAdapter: session.MediaRequested);
                        if (log is not null)
                        {
                            using var device = gpu.Device.QueryInterface<IDXGIDevice>();
                            using var adapter = device.GetAdapter();
                            log.Adapter = adapter.Description.Description;
                        }
                    }

                    if (target is null)
                    {
                        target = new CompositionTarget(gpu, size);
                        display = [stop, target.Ready, changed];
                        Publish(target.Chain.NativePointer);
                    }
                    else target.Resize(gpu, size);

                    if (frames?.Take() is { } decoded)
                    {
                        consumedVideo = true;
                        try
                        {
                            if (!VideoCanvas.Upload(gpu, decoded, ref canvas,
                                reason => frames.RequestSoftwareFallback(decoded.Generation, reason)))
                                StopVideo("The decoded strips do not cover the video canvas.", MediaEndReason.PictureSizeChanged);
                            else
                            {
                                holdLastPresent = false;
                                foreach (var strip in decoded.Pictures)
                                {
                                    toPresent?.Add(new(strip.Decoded, strip.Arrived));
                                    if (stripArrivals is not null && strip.Strip * (long)strip.Picture.Height < decoded.CanvasHeight)
                                        stripArrivals[strip.Strip] = strip.Arrived;
                                }
                            }
                        }
                        catch (VideoUploadException)
                        {
                            // The host copy also failed. A partially written texture must not reach
                            // Present. The fallback has already requested a complete software generation.
                            holdLastPresent = canvas is not null;
                            stripArrivals?.Clear();
                        }
                        finally { foreach (var strip in decoded.Pictures) strip.Picture.Dispose(); }
                    }

                    if (holdLastPresent && selection.SelectVideoCanvas(frames is not null, complete: true) == VideoCanvasUse.Present)
                    {
                        needsPresent = false;
                        continue;
                    }
                    holdLastPresent = false;
                    needsPresent = true;
                    if (!hasPermit)
                    {
                        long waitStart = perf is null ? 0 : Stopwatch.GetTimestamp();
                        hasPermit = target.Ready.WaitOne(0);
                        RecordReadyWait(waitStart, hasPermit);
                    }
                    if (!hasPermit) continue;
                    lock (inbox)
                    {
                        if (generation != layout || closed) continue;
                    }
                    if (source!.View is null || sourceLayout != generation)
                    {
                        source.Bind(gpu);
                        perf?.Uploaded((long)frameWidth * frameHeight * 4);
                        sourceLayout = generation;
                        dirty.Clear();
                    }
                    else if (dirty.Count > 0)
                    {
                        DirtyRegion.Coalesce(dirty);
                        long uploaded = source.Upload(gpu, CollectionsMarshal.AsSpan(dirty));
                        perf?.Uploaded(uploaded);
                        dirty.Clear();
                    }
                    var presentedCanvas = selection.SelectVideoCanvas(frames is not null, canvas is { Complete: true }) == VideoCanvasUse.Present
                        ? canvas : null;
                    (int Width, int Height)? videoSize = presentedCanvas is null ? null : (presentedCanvas.Width, presentedCanvas.Height);
                    var view = Viewport.Create(size, input.Width, input.Height, scale, scrollX, scrollY,
                        videoSize ?? (frameWidth, frameHeight));
                    if (presentedCanvas is not null) gpu.DrawYuv(target.Target, presentedCanvas, view);
                    else gpu.Draw(target.Target, source.View!, view);
                    long presentStart = perf is null && metrics is null ? 0 : Stopwatch.GetTimestamp();
                    target.Chain.Present(1, PresentFlags.None).CheckError();
                    PublishView(view);
                    metrics?.Presented(videoSize, stripArrivals, presentStart);
                    if (presentedCanvas is not null) stripArrivals?.Clear();
                    perf?.Presented(toPresent!, presentStart, Stopwatch.GetTimestamp());
                    toPresent?.Clear();
                    hasPermit = needsPresent = false;
                }
                catch (SharpGenException ex) when (gpu is not null &&
                    (IsDeviceLost(ex.ResultCode.Code) || gpu.Device.DeviceRemovedReason.Failure))
                {
                    Publish(0);
                    target?.Dispose();
                    target = null;
                    source?.Dispose();
                    ReleaseVideoOnDeviceReset(ref canvas, consumedVideo, StopVideo);
                    stripArrivals?.Clear();
                    gpu.Dispose();
                    gpu = null;
                    holdLastPresent = false;
                    dirty.Clear();
                    readyWait = 0;
                    hasPermit = needsPresent = false;
                    changed.Set();
                }
                finally
                {
                    if (batches is not null) foreach (var batch in batches) batch.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            lock (inbox) closed = true;
            reportFailure(ex);
        }
        finally
        {
            Publish(0);
            target?.Dispose();
            source?.Dispose();
            canvas?.Dispose();
            gpu?.Dispose();
        }
    }

    internal static void ReleaseVideoOnDeviceReset(ref VideoCanvas? canvas, bool consumedVideo, Action<string, MediaEndReason> stopVideo)
    {
        if (canvas is null && !consumedVideo) return;
        // Release CUDA registrations while the D3D device is still alive. The Mac sends
        // only dirty strips, so the new graphics device needs a full replacement frame.
        canvas?.Dispose();
        canvas = null;
        stopVideo("The graphics device was reset.", MediaEndReason.GraphicsDeviceReset);
    }

    private static bool IsDeviceLost(int hr) => (uint)hr is 0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020;

    public void Dispose()
    {
        session.FrameUpdated -= Frame;
        session.LayoutChanged -= Layout;
        session.MediaStarted -= Media;
        lock (inbox)
        {
            closed = true;
            foreach (var batch in pending) batch.Dispose();
            pending.Clear();
            stop.Set();
        }
        thread.Join();
        if (subscribed is not null) subscribed.StateChanged -= VideoStateChanged;
        feed?.Dispose();
        endedFeed?.Dispose();
        changed.Dispose();
        stop.Dispose();
    }
}
