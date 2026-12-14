namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private sealed class Fetch(uint id, bool promises)
    {
        internal uint Id => id;
        internal bool Promises => promises;
        internal readonly TaskCompletionSource<ClipboardMessage> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly LinkedList<Fetch> fetches = new();
    private readonly SemaphoreSlim fetchWriter = new(1);
    public event Action? ClipboardChanged;
    private int nextClipboardId;
    public event Action<ClipboardMessage>? UnsolicitedClipboardReceived;
    internal event Action<bool, ReadOnlyMemory<byte>>? ClipboardHeader;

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

    public ValueTask SetAutoPasteboardAsync(bool enabled, CancellationToken ct = default) =>
        SendClipboardRecords([Messages.AutoPasteboard(enabled)], ct);

    /// <summary>Replace the Mac pasteboard directly, optionally restarting automatic monitoring.</summary>
    public async ValueTask PublishClipboardAsync(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct = default)
    {
        byte[] data = await Task.Run(() => Pasteboard.Message(flavors), ct).ConfigureAwait(false);
        byte[] off = Messages.AutoPasteboard(false);
        byte[][] records = resumeMonitoring ? [off, data, Messages.AutoPasteboard(true)] : [off, data];
        await SendClipboardRecords(records, ct).ConfigureAwait(false);
    }

    private async ValueTask SendClipboardRecords(byte[][] records, CancellationToken ct)
    {
        EnsureReady();
        await io.SendBatch("Clipboard", records, ct, finishWrite: true).ConfigureAwait(false);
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

    // Called under lifetime so no new fetch can slip in after disposal.
    private void FailClipboardRequests()
    {
        foreach (var pending in fetches) pending.Reply.TrySetException(new ObjectDisposedException(nameof(RfbSession)));
        fetches.Clear();
    }
}
