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

    private readonly record struct FrameSnapshot(
        List<DirtyBatch> Batches, FrameSourceSelection Sources, VideoFeed? Feed, VideoFeed? Ended,
        SurfaceSize Surface, int Width, int Height, (int Width, int Height) Input,
        ScaleMode Scale, double PanX, double PanY, int Layout, int Dimensions);

    private FrameSnapshot? TakeFrame()
    {
        lock (inbox)
        {
            if (closed) return null;
            var frame = new FrameSnapshot(pending, sources, feed, endedFeed,
                surface, width, height, inputSize, mode, panX, panY, layout, dimensions);
            pending = [];
            endedFeed = null;
            ResetPending();
            return frame;
        }
    }

    private void Run()
    {
        using var graphics = new GraphicsState(this);
        try
        {
            while (graphics.RenderNextFrame()) { }
        }
        catch (Exception ex)
        {
            lock (inbox) closed = true;
            reportFailure(ex);
        }
    }

    // Lives on the render thread. The CPU shadow and pending timings can span multiple DXGI wakes.
    private sealed class GraphicsState(RenderLoop owner) : IDisposable
    {
        private FrameRenderer? gpu;
        private CompositionTarget? target;
        private CpuFrameSource? source;
        private VideoCanvas? canvas;
        private int sourceDimensions = -1, sourceLayout = -1;
        private readonly List<Rectangle> dirty = [];
        private readonly List<BatchTiming>? toPresent = owner.perf is null ? null : [];
        // A newer upload to the same strip replaces it before presentation.
        private readonly Dictionary<int, long>? stripArrivals = owner.metrics is null ? null : [];
        private readonly WaitHandle[] work = [owner.stop, owner.changed];
        private WaitHandle[]? display;
        private bool needsPresent, hasPermit, holdLastPresent;
        private long readyWait;

        public bool RenderNextFrame()
        {
            FrameSnapshot? snapshot = null;
            bool consumedVideo = false;
            try
            {
                if (!WaitForWork()) return false;
                snapshot = owner.TakeFrame();
                if (snapshot is not { } frame) return false;
                frame.Ended?.Dispose();
                RememberPatches(frame);
                if (frame.Surface.Width <= 0 || frame.Surface.Height <= 0 || frame.Width <= 0 || frame.Height <= 0)
                {
                    owner.PublishView(default);
                    source!.Dispose(); // retain shadow while the panel has no drawable area
                    dirty.Clear();
                    needsPresent = false;
                    return true;
                }

                PrepareTarget(frame.Surface);
                if (frame.Feed?.Take() is { } decoded)
                {
                    consumedVideo = true;
                    UploadVideo(frame.Feed, decoded);
                }
                PresentIfReady(frame);
            }
            catch (SharpGenException ex) when (gpu is not null &&
                (IsDeviceLost(ex.ResultCode.Code) || gpu.Device.DeviceRemovedReason.Failure))
            {
                ReleaseDevice(reset: true, consumedVideo);
                holdLastPresent = hasPermit = needsPresent = false;
                dirty.Clear();
                readyWait = 0;
                owner.changed.Set();
            }
            finally
            {
                if (snapshot is { } frame) foreach (var batch in frame.Batches) batch.Dispose();
            }
            return true;
        }

        private bool WaitForWork()
        {
            if (!needsPresent) return WaitHandle.WaitAny(work) != 0;
            if (hasPermit) return true;
            // Keep consuming patches while DXGI is busy. A timeout only checks device health.
            int signal;
            do
            {
                long start = owner.perf is null ? 0 : Stopwatch.GetTimestamp();
                signal = WaitHandle.WaitAny(display!, 500);
                RecordReadyWait(start, signal == 1);
                if (signal == WaitHandle.WaitTimeout) gpu!.Device.DeviceRemovedReason.CheckError();
            } while (signal == WaitHandle.WaitTimeout);
            hasPermit = signal == 1;
            return signal != 0;
        }

        private void RecordReadyWait(long start, bool granted)
        {
            if (owner.perf is null) return;
            readyWait += Stopwatch.GetTimestamp() - start;
            if (!granted) return;
            owner.perf.Ready(readyWait);
            readyWait = 0;
        }

        private void RememberPatches(FrameSnapshot frame)
        {
            if (canvas is not null &&
                frame.Sources.SelectVideoCanvas(frame.Feed is not null, canvas.Complete) == VideoCanvasUse.Discard)
            {
                canvas.Dispose();
                canvas = null;
                stripArrivals?.Clear();
            }
            if (sourceDimensions != frame.Dimensions)
            {
                source?.Dispose();
                source = new(frame.Width, frame.Height);
                dirty.Clear();
                toPresent?.Clear();
                sourceDimensions = frame.Dimensions;
            }
            foreach (var batch in frame.Batches)
            {
                source!.Remember(batch);
                foreach (var patch in batch.Patches) dirty.Add(patch.Area);
                toPresent?.Add(batch.Timing);
            }
        }

        private void PrepareTarget(SurfaceSize size)
        {
            if (gpu is null)
            {
                gpu = new FrameRenderer(DriverType.Hardware, preferNvdecAdapter: owner.session.MediaRequested);
                if (owner.log is not null)
                {
                    using var device = gpu.Device.QueryInterface<IDXGIDevice>();
                    using var adapter = device.GetAdapter();
                    owner.log.Adapter = adapter.Description.Description;
                }
            }
            if (target is null)
            {
                target = new CompositionTarget(gpu, size);
                display = [owner.stop, target.Ready, owner.changed];
                owner.Publish(target.Chain.NativePointer);
            }
            else target.Resize(gpu, size);
        }

        private void UploadVideo(VideoFeed frames, DecodedStripBatch decoded)
        {
            try
            {
                if (!VideoCanvas.Upload(gpu!, decoded, ref canvas,
                    reason => frames.RequestSoftwareFallback(decoded.Generation, reason)))
                {
                    owner.StopVideo("The decoded strips do not cover the video canvas.", MediaEndReason.PictureSizeChanged);
                    return;
                }
                holdLastPresent = false;
                foreach (var strip in decoded.Pictures)
                {
                    toPresent?.Add(new(strip.Decoded, strip.Arrived));
                    if (stripArrivals is not null && strip.Strip * (long)strip.Picture.Height < decoded.CanvasHeight)
                        stripArrivals[strip.Strip] = strip.Arrived;
                }
            }
            catch (VideoUploadException)
            {
                // The host copy also failed. Hold the old presentation until the software generation arrives.
                holdLastPresent = canvas is not null;
                stripArrivals?.Clear();
            }
            finally { foreach (var strip in decoded.Pictures) strip.Picture.Dispose(); }
        }

        private void PresentIfReady(FrameSnapshot frame)
        {
            if (holdLastPresent && frame.Sources.SelectVideoCanvas(frame.Feed is not null, complete: true) == VideoCanvasUse.Present)
            {
                needsPresent = false;
                return;
            }
            holdLastPresent = false;
            needsPresent = true;
            if (!hasPermit)
            {
                long start = owner.perf is null ? 0 : Stopwatch.GetTimestamp();
                hasPermit = target!.Ready.WaitOne(0);
                RecordReadyWait(start, hasPermit);
            }
            if (!hasPermit) return;
            lock (owner.inbox)
            {
                if (frame.Layout != owner.layout || owner.closed) return;
            }

            UploadPatches(frame);
            var presentedCanvas = frame.Sources.SelectVideoCanvas(frame.Feed is not null, canvas is { Complete: true }) == VideoCanvasUse.Present
                ? canvas : null;
            (int Width, int Height)? videoSize = presentedCanvas is null ? null : (presentedCanvas.Width, presentedCanvas.Height);
            var view = Viewport.Create(frame.Surface, frame.Input.Width, frame.Input.Height, frame.Scale, frame.PanX, frame.PanY,
                videoSize ?? (frame.Width, frame.Height));
            if (presentedCanvas is not null) gpu!.DrawYuv(target!.Target, presentedCanvas, view);
            else gpu!.Draw(target!.Target, source!.View!, view);

            long startPresent = owner.perf is null && owner.metrics is null ? 0 : Stopwatch.GetTimestamp();
            target.Chain.Present(1, PresentFlags.None).CheckError();
            owner.PublishView(view);
            owner.metrics?.Presented(videoSize, stripArrivals, startPresent);
            if (presentedCanvas is not null) stripArrivals?.Clear();
            owner.perf?.Presented(toPresent!, startPresent, Stopwatch.GetTimestamp());
            toPresent?.Clear();
            hasPermit = needsPresent = false;
        }

        private void UploadPatches(FrameSnapshot frame)
        {
            if (source!.View is null || sourceLayout != frame.Layout)
            {
                source.Bind(gpu!);
                owner.perf?.Uploaded((long)frame.Width * frame.Height * 4);
                sourceLayout = frame.Layout;
                dirty.Clear();
            }
            else if (dirty.Count > 0)
            {
                DirtyRegion.Coalesce(dirty);
                long uploaded = source.Upload(gpu!, CollectionsMarshal.AsSpan(dirty));
                owner.perf?.Uploaded(uploaded);
                dirty.Clear();
            }
        }

        private void ReleaseDevice(bool reset, bool consumedVideo)
        {
            owner.Publish(0);
            target?.Dispose();
            target = null;
            display = null;
            source?.Dispose();
            if (reset) ReleaseVideoOnDeviceReset(ref canvas, consumedVideo, owner.StopVideo);
            else canvas?.Dispose();
            stripArrivals?.Clear();
            gpu?.Dispose();
            gpu = null;
        }

        public void Dispose() => ReleaseDevice(reset: false, consumedVideo: false);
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
