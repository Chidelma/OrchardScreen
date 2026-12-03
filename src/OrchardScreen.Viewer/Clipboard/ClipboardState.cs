using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Clipboard;

internal enum Origin { None, Windows, Mac }
[Flags]
internal enum ClipboardFlavor { None = 0, Text = 1, Png = 2, Dib = 4 }

internal interface IMacClipboard
{
    Task Monitor(bool enabled, CancellationToken ct);
    Task<ClipboardMessage> Fetch(bool formats, CancellationToken ct);
    Task Declare(IReadOnlyList<PasteboardItem> formats, ClipboardDemand demand, CancellationToken ct);
    Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct);
    Task Revoke(CancellationToken ct);
}

// The Mac can report our own write as a local copy. Only this exact flavor identifies that write.
internal sealed class ClipboardWriteMarker
{
    internal PasteboardItem Flavor { get; } = new($"dev.orchardscreen.declaration.{Guid.NewGuid():N}", []);
    internal PasteboardItem DataFlavor => Flavor with { Data = [1] };
    internal bool IsIn(ClipboardMessage formats) =>
        formats.IsPromise && formats.Items.Any(item => item.Any(flavor => flavor.Type == Flavor.Type));
}

internal sealed record WindowsSnapshot(uint Sequence, string? Text, byte[]? Png, long OversizedPngBytes = 0);

internal interface IWindowsClipboard
{
    uint Sequence { get; }
    bool Owned { get; }
    string? Inspect();
    Task<WindowsSnapshot?> ReadAsync(uint expectedSequence);
    bool Publish(ClipboardFlavor formats, bool concealed, uint expectedSequence);
    bool Render(ClipboardFlavor format, WindowsContent content);
    bool RenderAll(ClipboardFlavor formats, WindowsContent content);
    void ClearOwned();
}

// Mutations and all native clipboard calls run on the clipboard window's thread.
// Only format replies are posted back. WM_RENDERFORMAT must return with its data installed.
internal sealed class ClipboardState(IWindowsClipboard windows, Func<PasteboardItem, Task<ClipboardBitmap?>> decode,
    Action<Action> post, Action<CancellationTokenSource, TimeSpan>? scheduleDeadline = null)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private readonly Action<CancellationTokenSource, TimeSpan> armDeadline = scheduleDeadline ?? ((source, delay) => source.CancelAfter(delay));
    // Commit a replacement and retire its predecessor before releasing any queued cmd=3 replies.
    // The transport serializes records, but cannot see the lifetime of a clipboard declaration.
    private readonly SemaphoreSlim writes = new(1, 1);
    private IMacClipboard? mac;
    private CancellationToken disconnected, publications;
    private CancellationTokenSource? generationLifetime;
    internal bool Enabled => enabled;
    private bool CanPublish => enabled && !publications.IsCancellationRequested;
    private CancellationTokenSource? monitoring;
    private Task? stopping;
    private CancellationToken Lifetime => monitoring?.Token ?? disconnected;
    private bool enabled, refreshing, concealed;
    private (long Generation, uint Sequence)? nextRefresh;
    private long generation, refreshNumber;
    private uint? localSequence;
    private ClipboardWriteMarker? lastWrite;
    // The reader can receive cmd=3 while the STA is blocked inside another process's GetClipboardData.
    private sealed class Declaration
    {
        internal readonly CancellationToken Requests;
        private CancellationTokenSource? pending;
        internal Declaration(CancellationToken cycle)
        {
            pending = CancellationTokenSource.CreateLinkedTokenSource(cycle);
            Requests = pending.Token;
        }
        // Only the STA retires declarations; the reader holds the captured token.
        internal void Retire()
        {
            pending?.Cancel();
            pending?.Dispose();
            pending = null;
        }
    }
    private volatile Declaration? outstanding;
    private Task<WindowsContent>? cached;
    private ClipboardFlavor remaining;
    internal Origin Origin { get; private set; }
    public event Action<string>? Notice;

    public void Attach(IMacClipboard session, bool sync, CancellationToken disconnected, CancellationToken publications = default)
    {
        Detach();
        (mac, this.disconnected) = (session, disconnected);
        if (!sync || publications.IsCancellationRequested) return;
        StartMonitoring(publications);
        if (windows.Owned || !WindowsChanged()) MacChanged();
    }

    public void Enable(CancellationToken publications = default)
    {
        if (CanPublish || mac == null) return;
        StartMonitoring(publications);
        if (outstanding == null) localSequence = windows.Sequence;
    }

    private void StartMonitoring(CancellationToken publications)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(disconnected, publications);
        armDeadline(limit, Budget);
        if (stopping is { } stop)
        {
            Wait(stop, limit.Token);
            MonitoringStopped();
        }
        mac!.Monitor(true, limit.Token).GetAwaiter().GetResult();
        monitoring ??= CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        this.publications = publications;
        enabled = true;
    }

    // A supported Windows copy takes precedence at attach, even when its data exceeds the limit.
    public bool WindowsChanged()
    {
        if (!CanPublish || mac == null || windows.Owned || windows.Sequence == localSequence) return false;
        var sequence = windows.Sequence;
        var type = windows.Inspect();
        if (windows.Owned || windows.Sequence != sequence) return false;
        using var limit = Deadline(publishing: true);
        // Preserve an existing obligation if the writer lock times out. A later cmd=3 must
        // still get an empty answer for that older sequence. Once started, these writes finish.
        if (type == PasteboardTypes.Utf8Text)
        {
            var read = windows.ReadAsync(sequence).WaitAsync(limit.Token).GetAwaiter().GetResult();
            if (read?.Text == null || windows.Owned || windows.Sequence != read.Sequence) return true;
            sequence = read.Sequence;
            var (flavors, notice) = ClipboardFormats.ToMac(read.Text, null);
            if (notice != null) Notice?.Invoke(notice);
            if (flavors.Count != 0)
            {
                SendLocal(mac, sequence, flavors, LocalWrite.Publish, limit.Token);
                return true;
            }
        }
        else if (type != null)
        {
            SendLocal(mac, sequence, [new(type, [])], LocalWrite.Declare, limit.Token);
            return true;
        }
        if (Origin == Origin.Windows) SendLocal(mac, sequence, [], LocalWrite.Declare, limit.Token);
        else { ResetOrigin(); localSequence = sequence; }
        return type != null;
    }

    private enum LocalWrite { Declare, Publish, PublishAndStop }

    private void SendLocal(IMacClipboard session, uint sequence, IReadOnlyList<PasteboardItem> flavors,
        LocalWrite kind, CancellationToken ct)
    {
        var marker = flavors.Count == 0 ? null : new ClipboardWriteMarker();
        PasteboardItem[] board = marker == null ? [] : [.. flavors, kind == LocalWrite.Declare ? marker.Flavor : marker.DataFlavor];
        writes.Wait(ct);
        try
        {
            var next = kind == LocalWrite.Declare && marker != null ? new Declaration(Lifetime) : null;
            try
            {
                if (kind != LocalWrite.Declare) session.Publish(board, kind == LocalWrite.Publish, ct).GetAwaiter().GetResult();
                else if (next != null) session.Declare(board, (reply, expires) => DataRequested(next, reply, expires), ct).GetAwaiter().GetResult();
                else session.Revoke(ct).GetAwaiter().GetResult();
            }
            catch { next?.Retire(); throw; }
            ResetOrigin(next);
            localSequence = sequence;
            lastWrite = marker;
            if (marker != null) Origin = Origin.Windows;
        }
        finally { writes.Release(); }
    }

    public void MacChanged()
    {
        if (!CanPublish || mac == null) return;
        if (refreshing) { nextRefresh = (generation, windows.Sequence); return; }
        refreshing = true;
        var number = ++refreshNumber;
        var stamp = generation;
        var sequence = windows.Sequence;
        _ = Refresh(mac, number, stamp, sequence);
    }

    private async Task Refresh(IMacClipboard session, long number, long stamp, uint sequence)
    {
        ClipboardMessage? reply = null;
        using var limit = Deadline();
        try { reply = await session.Fetch(true, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception error) when (ClipboardFailure(error)) { }
        post(() =>
        {
            if (refreshNumber != number || !CanPublish) return;
            refreshing = false;
            // A newer Windows copy wins, including one whose notification is still in the message queue.
            uint currentSequence = windows.Sequence;
            if (nextRefresh is { } latest)
            {
                nextRefresh = null;
                if (generation == latest.Generation && (currentSequence == latest.Sequence || windows.Owned)) MacChanged();
                return;
            }
            if (generation != stamp || (currentSequence != sequence && !windows.Owned)) return;
            if (reply == null || !reply.IsPromise) return;
            if (lastWrite is { } marker)
            {
                if (marker.IsIn(reply)) return;
                ResetOrigin(); // The Mac replaced the declaration, even if Windows is busy and publication fails.
            }
            var item = reply.Items.FirstOrDefault() ?? [];
            bool has(string type) => item.Any(f => f.Type == type);
            var formats = has(PasteboardTypes.Utf8Text) || has(PasteboardTypes.Utf16Text) ? ClipboardFlavor.Text :
                has(PasteboardTypes.Png) || has(PasteboardTypes.Tiff) ? ClipboardFlavor.Png | ClipboardFlavor.Dib : ClipboardFlavor.None;
            bool sensitive = reply.Items.Any(i => i.Any(f => f.Type == PasteboardTypes.Concealed));
            if (formats == ClipboardFlavor.None)
            {
                if (Origin == Origin.Mac) windows.ClearOwned();
                ResetOrigin();
            }
            else if (windows.Publish(formats, sensitive, currentSequence))
            {
                ResetOrigin();
                remaining = formats;
                concealed = sensitive;
                Origin = Origin.Mac;
            }
        });
    }

    public void OwnershipLost()
    {
        if (Origin == Origin.Mac) ResetOrigin();
    }

    private void ResetOrigin(Declaration? declaration = null)
    {
        if (!ReferenceEquals(outstanding, declaration)) outstanding?.Retire();
        outstanding = declaration;
        lastWrite = null;
        generation++;
        Origin = Origin.None;
        remaining = ClipboardFlavor.None;
        generationLifetime?.Cancel();
        generationLifetime?.Dispose();
        generationLifetime = null;
        cached = null;
    }

    private CancellationTokenSource Deadline(bool publishing = false)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, publishing ? publications : default);
        armDeadline(limit, Budget);
        return limit;
    }

    private static bool ClipboardFailure(Exception ex) => ex is OperationCanceledException or IOException
        or ObjectDisposedException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception
        or System.Runtime.InteropServices.COMException or InvalidDataException or ArgumentException or OverflowException;

    private static void Wait(Task operation, CancellationToken ct) => operation.WaitAsync(ct).GetAwaiter().GetResult();

    private async Task<WindowsContent> FetchContent(IMacClipboard session, bool publishedConcealed, CancellationToken ct)
    {
        var message = await session.Fetch(false, ct).ConfigureAwait(false);
        // The Mac can copy again between publishing its formats and responding to a read.
        // Do not render a newly concealed copy into a history-enabled Windows declaration.
        if (!publishedConcealed && message.Items.Any(i => i.Any(f => f.Type == PasteboardTypes.Concealed)))
            return new(null, null);
        var (result, notice) = await ClipboardFormats.FromMacAsync(message.Items.FirstOrDefault() ?? [], decode).ConfigureAwait(false);
        if (notice != null) Notice?.Invoke(notice);
        return result;
    }

    public void Render(ClipboardFlavor format) => Render(format, false, null);

    private void Render(ClipboardFlavor format, bool all, CancellationToken? deadline)
    {
        if (mac == null || Origin != Origin.Mac || !windows.Owned || (remaining & format) == 0) return;
        using var limit = Deadline();
        var ct = deadline ?? limit.Token;
        var stamp = generation;
        try
        {
            generationLifetime ??= CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
            cached ??= FetchContent(mac, concealed, generationLifetime.Token);
            var content = cached.WaitAsync(ct).GetAwaiter().GetResult();
            if (content.IsEmpty || generation != stamp || !windows.Owned) return;
            if (all ? windows.RenderAll(remaining, content) : windows.Render(format, content))
                remaining &= all ? ClipboardFlavor.None : ~format;
        }
        catch (Exception error) when (ClipboardFailure(error)) { }
    }

    public void RenderAll() => Render(remaining, true, null);

    // Called directly by the session reader. Start the fallback timer at receipt, even if the STA
    // is busy. Only the clipboard read is posted; writing the reply never needs the UI or the STA.
    private async Task DataRequested(Declaration declaration, ClipboardReply reply, CancellationToken expires)
    {
        using var valid = CancellationTokenSource.CreateLinkedTokenSource(declaration.Requests, expires);
        var cycle = valid.Token;
        if (cycle.IsCancellationRequested) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cycle);
        armDeadline(limit, Budget);
        var ct = limit.Token;
        var snapshot = new TaskCompletionSource<IReadOnlyList<PasteboardItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            try { snapshot.TrySetResult(ReadImage(declaration, ct)); }
            catch (Exception error) when (ClipboardFailure(error)) { snapshot.TrySetResult([]); }
        });
        try
        {
            var flavors = await snapshot.Task.WaitAsync(ct).ConfigureAwait(false);
            await SendReply(flavors, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is ArgumentException or OperationCanceledException)
        {
            // Encoding or waiting for a write can fail before the token is spent.
            if (!cycle.IsCancellationRequested)
            {
                try { await SendReply([], cycle).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cycle.IsCancellationRequested) { }
            }
        }

        async Task SendReply(IReadOnlyList<PasteboardItem> flavors, CancellationToken token)
        {
            await writes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                await reply(flavors, token).ConfigureAwait(false);
            }
            finally { writes.Release(); }
        }
    }

    private IReadOnlyList<PasteboardItem> ReadImage(Declaration declaration, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ReferenceEquals(outstanding, declaration) ||
            localSequence is not { } sequence || windows.Owned || windows.Sequence != sequence) return [];
        var read = windows.ReadAsync(sequence).WaitAsync(ct).GetAwaiter().GetResult();
        if (read == null || windows.Owned || windows.Sequence != read.Sequence) return [];
        localSequence = read.Sequence;
        var mapped = ClipboardFormats.ToMac(null, read.Png, read.OversizedPngBytes);
        if (mapped.Notice != null) Notice?.Invoke(mapped.Notice);
        return mapped.Items;
    }

    // The power callback's deadline includes waiting for the STA. A native GetClipboardData call
    // or a record already on the wire cannot be interrupted; neither holds up the power callback.
    public async Task SuspendAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        armDeadline(deadline, TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            try
            {
                SuspendOnClipboardThread(token);
                done.TrySetResult();
            }
            catch (Exception error) when (ClipboardFailure(error)) { done.TrySetResult(); }
            catch (Exception error) { done.TrySetException(error); }
        });
        try { await done.Task.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void SuspendOnClipboardThread(CancellationToken ct)
    {
        if (!CanPublish || mac == null || ct.IsCancellationRequested) return;
        if (outstanding is { } declaration)
        {
            using var permit = CancellationTokenSource.CreateLinkedTokenSource(ct, publications);
            SettleImage(mac, declaration, LocalWrite.Publish, permit.Token);
        }
        else if (Origin == Origin.Mac) Render(remaining, true, ct);
    }

    private bool SettleImage(IMacClipboard session, Declaration declaration, LocalWrite kind, CancellationToken ct)
    {
        var data = ReadImage(declaration, ct);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(outstanding, declaration) || localSequence is not { } sequence) return false;
        try { SendLocal(session, sequence, data, kind, ct); }
        catch (ArgumentException) { SendLocal(session, sequence, [], kind, ct); }
        return true;
    }

    public void Settle(CancellationToken ct)
    {
        if (mac == null || !enabled) return;
        publications = new CancellationToken(true);
        if (stopping != null) return;
        ++refreshNumber;
        refreshing = false;
        nextRefresh = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime);
        armDeadline(limit, Budget);
        ct = limit.Token;
        try
        {
            if (outstanding is { } declaration && SettleImage(mac, declaration, LocalWrite.PublishAndStop, ct))
            {
                MonitoringStopped();
                return;
            }
            if (Origin == Origin.Mac) Render(remaining, true, ct);
        }
        catch (Exception error) when (ClipboardFailure(error)) { }

        // Even if rendering used the whole budget, queue selector=2. Keep the old
        // obligations until it actually goes out. A subsequent enable waits for this stop.
        var cycle = monitoring;
        Task stop;
        try { stopping = stop = mac.Monitor(false, Lifetime); }
        catch (Exception error) when (ClipboardFailure(error)) { return; }
        try { Wait(stop, ct); MonitoringStopped(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _ = FinishStop(); }
        catch (Exception error) when (ClipboardFailure(error)) { stopping = null; }

        async Task FinishStop()
        {
            try { await stop.ConfigureAwait(false); }
            catch (Exception error) when (ClipboardFailure(error)) { }
            post(() =>
            {
                if (monitoring != cycle || stopping != stop) return;
                if (stop.IsCompletedSuccessfully) MonitoringStopped();
                else stopping = null;
            });
        }
    }

    private void MonitoringStopped()
    {
        stopping = null;
        enabled = false;
        DetachFormats();
        EndMonitoringCycle();
    }

    private void DetachFormats()
    {
        ++refreshNumber;
        refreshing = false;
        nextRefresh = null;
        if (Origin == Origin.Mac && remaining != 0 && windows.Owned)
        {
            if (cached is not { IsCompletedSuccessfully: true } || cached.Result.IsEmpty || !windows.RenderAll(remaining, cached.Result))
                windows.ClearOwned();
        }
        ResetOrigin();
    }

    private void EndMonitoringCycle()
    {
        monitoring?.Cancel();
        monitoring?.Dispose();
        monitoring = null;
    }

    public void Detach()
    {
        stopping = null;
        EndMonitoringCycle();
        DetachFormats();
        mac = null;
        localSequence = null;
        enabled = false;
    }
}
