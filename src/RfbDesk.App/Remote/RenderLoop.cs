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
    private readonly Action notifyBinding;
    private readonly Action<Exception> reportFailure;
    private nint published;
    private bool closed;
    private int width, height, layout, dimensions;
    private SurfaceSize surface;
    private ScaleMode mode;
    private double panX, panY;

    public RenderLoop(RfbSession session, Action notifyBinding, Action<Exception> reportFailure)
    {
        this.session = session;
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
            else { pending.Add(batch); changed.Set(); }
        }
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
                        int signal = WaitHandle.WaitAny(display!, 500);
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
                        view = Viewport.Create(surface, width, height, mode, panX, panY);
                        (generation, sizeGeneration) = (layout, dimensions);
                    }
                    if (sourceDimensions != sizeGeneration)
                    {
                        source?.Dispose();
                        source = new(view.FrameWidth, view.FrameHeight);
                        sourceDimensions = sizeGeneration;
                    }
                    foreach (var batch in batches) source!.Remember(batch);
                    if (view.Scale <= 0)
                    {
                        source!.Dispose(); // retain shadow while the panel has no drawable area
                        needsPresent = false;
                        continue;
                    }
                    gpu ??= new FrameRenderer(DriverType.Hardware);
                    if (source!.View is null || sourceLayout != generation)
                    {
                        source.Bind(gpu);
                        sourceLayout = generation;
                    }
                    else foreach (var batch in batches) source.Upload(gpu, batch);

                    if (target is null)
                    {
                        target = new CompositionTarget(gpu, view.Surface);
                        display = [stop, target.Ready, changed];
                        Publish(target.Chain.NativePointer);
                    }
                    else target.Resize(gpu, view.Surface);

                    needsPresent = true;
                    hasPermit = hasPermit || target.Ready.WaitOne(0);
                    if (!hasPermit) continue;
                    lock (inbox)
                    {
                        if (generation != layout || closed) continue;
                    }
                    gpu.Draw(target.Target, source.View!, view);
                    target.Chain.Present(1, PresentFlags.None).CheckError();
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
