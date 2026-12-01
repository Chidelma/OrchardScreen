using System.IO;
using System.Net.Sockets;
using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Clipboard;

internal interface IMacClipboard
{
    Task<IReadOnlyList<PasteboardItem>> FetchAsync();
    ValueTask SendAsync(IReadOnlyList<PasteboardItem> items);
}

internal sealed record WindowsSnapshot(uint Sequence, string? Text, byte[]? Png, long OversizedPngBytes = 0);

internal interface IWindowsClipboard
{
    uint Sequence { get; }
    Task<WindowsSnapshot?> ReadAsync();
    uint? TryWrite(WindowsContent content);
}

// Entry points and continuations run on the viewer's UI thread. Each attachment or
// enable starts a fresh pair of baselines. A queued operation owns only its generation.
internal sealed class ClipboardState(IWindowsClipboard windows, Func<PasteboardItem, Task<ClipboardBitmap?>> decode)
{
    private sealed class Generation(IMacClipboard mac, uint sequence)
    {
        public readonly IMacClipboard Mac = mac;
        public readonly CancellationTokenSource Lifetime = new();
        public uint Sequence = sequence;
        public IReadOnlyList<PasteboardItem>? Baseline;
    }

    private IMacClipboard? mac;
    private Generation? current;
    private bool active, enabled = true;
    public Task Pending { get; private set; } = Task.CompletedTask;
    public event Action<string>? Notice;

    public bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value) return;
            enabled = value;
            Reset();
        }
    }

    public void Attach(IMacClipboard session) { mac = session; Reset(); }
    public void Detach() { mac = null; Reset(); }

    private void Reset()
    {
        if (current != null)
        {
            current.Lifetime.Cancel();
            current.Lifetime.Dispose();
            current = null;
        }
        if (!enabled || mac == null) return;
        current = new(mac, windows.Sequence);
        Enqueue(async (g, ct) => g.Baseline = await g.Mac.FetchAsync().WaitAsync(ct));
    }

    public void Activated() { active = true; Enqueue(Push); }
    public void ClipboardUpdated() { if (active) Enqueue(Push); }
    public void Deactivated()
    {
        active = false;
        // A Windows copy made after leaving the viewer outranks the Mac content fetched for it.
        uint left = windows.Sequence;
        Enqueue((g, ct) => Pull(g, ct, left));
    }

    private void Enqueue(Func<Generation, CancellationToken, Task> operation)
    {
        if (current is { } g)
            Pending = Run(Pending, g, g.Lifetime.Token, operation);
    }

    private static async Task Run(Task previous, Generation g, CancellationToken ct,
        Func<Generation, CancellationToken, Task> operation)
    {
        // Install the tail before any native clipboard call can re-enter the window proc.
        await Task.Yield();
        await previous;
        if (ct.IsCancellationRequested) return;
        try { await operation(g, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            // The session reader reports disconnects.
        }
    }

    private async Task Push(Generation g, CancellationToken ct)
    {
        if (windows.Sequence == g.Sequence) return;
        var snapshot = await windows.ReadAsync();
        if (snapshot == null || ct.IsCancellationRequested) return;
        g.Sequence = snapshot.Sequence;
        var (items, notice) = ClipboardFormats.ToMac(snapshot.Text, snapshot.Png, snapshot.OversizedPngBytes);
        if (items.Count == 0)
        {
            if (notice != null) Notice?.Invoke(notice);
            return;
        }

        // Cancelling a partially written RFB record would invalidate the session.
        await g.Mac.SendAsync(items);
        ct.ThrowIfCancellationRequested();
        g.Baseline = null;
        var readBack = await g.Mac.FetchAsync().WaitAsync(ct);
        // The read-back adds the Mac's derived flavors. If the Mac was copied to in between,
        // keep what was sent instead, so the next pull still delivers the newer copy.
        g.Baseline = ClipboardFormats.Contains(readBack, items) ? readBack : items;
    }

    private async Task Pull(Generation g, CancellationToken ct, uint left)
    {
        var items = await g.Mac.FetchAsync().WaitAsync(ct);
        if (ct.IsCancellationRequested) return;
        if (g.Baseline == null || ClipboardFormats.Same(g.Baseline, items))
        {
            g.Baseline = items;
            return;
        }

        var (content, notice) = await ClipboardFormats.FromMacAsync(items, decode);
        if (ct.IsCancellationRequested) return;
        if (!content.IsEmpty && windows.Sequence != left)
        {
            g.Baseline = items;
            return;
        }
        if (!content.IsEmpty)
        {
            // A busy clipboard leaves both baselines available for the next focus cycle.
            if (windows.TryWrite(content) is not { } sequence) return;
            g.Sequence = sequence;
        }
        g.Baseline = items;
        if (notice != null) Notice?.Invoke(notice);
    }
}
