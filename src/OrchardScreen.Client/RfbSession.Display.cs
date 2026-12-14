using System.Diagnostics;

namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private volatile DisplayLayout? displayLayout;
    private readonly DisplayLayout requestedLayout = new(options.LogicalWidth, options.LogicalHeight,
        options.RenderWidth ?? options.LogicalWidth, options.RenderHeight ?? options.LogicalHeight, uint.MaxValue, 0, []);
    public DisplayLayout DesktopLayout => displayLayout ?? requestedLayout;
    public event Action<DisplayLayout>? LayoutChanged;
    public DisplayLayout? Layout => displayLayout;
    public bool DisplayRequestPending { get { lock (lifetime) return initialLayoutPending || layoutRequests.Any(request => request.ResizeTime.HasValue); } }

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

    private async ValueTask<bool> ReadLayout(Rectangle area, CancellationToken ct)
    {
        // A resize or selection sent while this rectangle is being read belongs to a later reply.
        bool initialLayout;
        LinkedListNode<LayoutRequest>? reply;
        lock (lifetime)
        {
            initialLayout = initialLayoutPending;
            reply = initialLayout ? null : layoutRequests.First;
        }
        var layout = Metadata.Layout(await Blob16(ct), area);
        // A layout without usable geometry still rearms and settles requests below.
        bool adopted = layout is { Width: > 0, Height: > 0, LogicalWidth: > 0, LogicalHeight: > 0 };
        bool replaced = false;
        if (adopted)
        {
            uint? previousDisplay;
            ValueTask selecting = default;
            lock (lifetime)
            {
                previousDisplay = displayLayout?.SelectedDisplayId;
                if (layout.Displays.Count == 0 && displayLayout is { } previous)
                    layout = layout with { Displays = previous.Displays };
                foreach (var display in layout.Displays) lastDisplayBounds[display.Id] = display.GlobalBounds;
                if (layout.Find(selectedDisplayId) == null) selectedDisplayId = null;

                uint? reportedId = previousDisplay;
                if (reply?.Value is { ResizeTime: null } selection)
                {
                    if (layout.ReportsSelectionSize(selection.DisplayId)) reportedId = selection.DisplayId;
                    else reply = null;
                }
                displayLayout = layout = layout with { SelectedDisplayId = layout.Find(reportedId)?.Id };
                if (heldGlobal is { } held && layout.DisplayAt(held.Point) == null)
                    selecting = ReleaseGlobal(held.Point, held, ct);
                // ServerInit has no display IDs. The first 0x451 completes RFB-only setup.
                if (!options.Media || pixelsBeforeMedia || media is { State: MediaState.Unavailable or MediaState.Failed })
                    selecting = SentBoth(selecting, SelectFramebufferDisplay(ct));
            }
            await selecting;
            // An answer that arrived before the first layout is bound to its display now.
            if (media is { State: MediaState.Negotiating or MediaState.Active } &&
                videoTarget is { DisplayId: null, Canvas: { } answerCanvas } target &&
                layout.PresentedRegion(answerCanvas) is { DisplayId: not null } confirmed)
            {
                videoTarget = target with { DisplayId = confirmed.DisplayId };
                OfferedRegion = confirmed;
            }
            if (media is { State: MediaState.Negotiating } starting)
                starting.SetCanvasSize(VideoRegion(layout).PixelSize);
            if (Framebuffer.Width != layout.Width || Framebuffer.Height != layout.Height || previousDisplay != layout.SelectedDisplayId)
            {
                framebuffer = new(layout.Width, layout.Height);
                replaced = true;
            }
        }
        Report($"Display layout logical={layout.LogicalWidth}x{layout.LogicalHeight} framebuffer={layout.Width}x{layout.Height}" +
            string.Concat(layout.Displays.Select(display => $" [id={display.Id} global={display.GlobalBounds} scaled={display.ScaledBounds} flags=0x{display.Flags:x}]")));
        if (!adopted && reply?.Value is { ResizeTime: null }) reply = null;
        bool requestedLayout = reply?.Value.ResizeTime.HasValue == true;
        await RearmFramebuffer(ct);
        if (requestedLayout && media is { State: MediaState.Active })
            reofferRequested = true;
        await ReofferIfChanged(ct);
        lock (lifetime)
        {
            if (initialLayout) initialLayoutPending = false;
            if (reply?.List != null) layoutRequests.Remove(reply);
        }
        reply?.Value.Confirmation?.TrySetResult(layout);
        if (adopted) LayoutChanged?.Invoke(layout);
        MediaOrDisplaySettled?.Invoke();
        return replaced;
    }
}
