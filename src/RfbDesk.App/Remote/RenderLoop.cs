using System.Diagnostics;
using System.Runtime.InteropServices;
using RfbDesk.Protocol;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.DXGI;

namespace RfbDesk.App.Remote;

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
    private long pendingBytes; // guarded by inbox
    private readonly Action notifyBinding;
    private readonly Action<Exception> reportFailure;
    private nint published;
    private bool closed;
    private int width, height, layout, dimensions;
    private SurfaceSize surface;
    private ScaleMode mode;
    private double panX, panY;

    public RenderLoop(RfbSession session, PerfLog? log, Action notifyBinding, Action<Exception> reportFailure)
    {
        this.session = session;
        this.log = log;
        perf = log?.Counters;
        (width, height) = (session.Framebuffer.Width, session.Framebuffer.Height);
        this.reportFailure = reportFailure;
        this.notifyBinding = notifyBinding;
        thread = new Thread(Run) { Name = "RfbDesk D3D11", IsBackground = true };
        session.FrameUpdated += Frame;
        session.LayoutChanged += Layout;
        thread.Start();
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
            layout++;
            changed.Set();
        }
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
        lock (binding) bind(published);
    }

    private void Publish(nint chain)
    {
        lock (binding) published = chain;
        notifyBinding();
    }

    private void Run()
    {
        FrameRenderer? gpu = null;
        CompositionTarget? target = null;
        CpuFrameSource? source = null;
        int sourceDimensions = -1, sourceLayout = -1;
        // The shadow can collect batches across several Ready wakes before one Present.
        List<BatchTiming>? toPresent = perf is null ? null : [];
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

        bool needsPresent = false, hasPermit = false;
        WaitHandle[] work = [stop, changed];
        WaitHandle[]? display = null;
        try
        {
            while (true)
            {
                List<DirtyBatch>? batches = null;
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

                    Viewport view;
                    int generation, sizeGeneration;
                    lock (inbox)
                    {
                        if (closed) break;
                        batches = pending;
                        pending = [];
                        ResetPending();
                        view = Viewport.Create(surface, width, height, mode, panX, panY);
                        (generation, sizeGeneration) = (layout, dimensions);
                    }
                    if (sourceDimensions != sizeGeneration)
                    {
                        source?.Dispose();
                        source = new(view.FrameWidth, view.FrameHeight);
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
                    if (view.Scale <= 0)
                    {
                        source!.Dispose(); // retain shadow while the panel has no drawable area
                        dirty.Clear();
                        needsPresent = false;
                        continue;
                    }
                    if (gpu is null)
                    {
                        gpu = new FrameRenderer(DriverType.Hardware);
                        if (log is not null)
                        {
                            using var device = gpu.Device.QueryInterface<IDXGIDevice>();
                            using var adapter = device.GetAdapter();
                            log.Adapter = adapter.Description.Description;
                        }
                    }

                    if (target is null)
                    {
                        target = new CompositionTarget(gpu, view.Surface);
                        display = [stop, target.Ready, changed];
                        Publish(target.Chain.NativePointer);
                    }
                    else target.Resize(gpu, view.Surface);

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
                        perf?.Uploaded((long)view.FrameWidth * view.FrameHeight * 4);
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
                    gpu.Draw(target.Target, source.View!, view);
                    long presentStart = perf is null ? 0 : Stopwatch.GetTimestamp();
                    target.Chain.Present(1, PresentFlags.None).CheckError();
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
                    gpu.Dispose();
                    gpu = null;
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
            gpu?.Dispose();
        }
    }

    private static bool IsDeviceLost(int hr) => (uint)hr is 0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020;

    public void Dispose()
    {
        session.FrameUpdated -= Frame;
        session.LayoutChanged -= Layout;
        lock (inbox)
        {
            closed = true;
            foreach (var batch in pending) batch.Dispose();
            pending.Clear();
            stop.Set();
        }
        thread.Join();
        changed.Dispose();
        stop.Dispose();
    }
}
