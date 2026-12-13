using System.Diagnostics;
using System.Globalization;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Resources;

namespace OrchardScreen.Viewer.Clipboard;

internal enum Origin { None, Windows, Mac }
[Flags]
internal enum ClipboardFlavor { None = 0, Text = 1, Png = 2, Dib = 4 }

internal interface IMacClipboard
{
    Task Monitor(bool enabled, CancellationToken ct);
    Task<ClipboardMessage> Fetch(bool formats, CancellationToken ct);
    Task Publish(IReadOnlyList<PasteboardItem> flavors, bool resumeMonitoring, CancellationToken ct);
}

// The Mac can report our own write as a local copy. Only this exact flavor identifies that write.
internal sealed class ClipboardWriteMarker
{
    internal PasteboardItem Flavor { get; } = new($"dev.orchardscreen.declaration.{Guid.NewGuid():N}", []);
    internal PasteboardItem DataFlavor => Flavor with { Data = [1] };
    internal bool IsIn(ClipboardMessage formats) =>
        formats.IsPromise && formats.Items.Any(item => item.Any(flavor => flavor.Type == Flavor.Type));
}

internal enum ClipboardClass { Text, Image, Secret, Unsupported, Empty }
internal sealed record WindowsSnapshot(uint Sequence, ClipboardClass Class, string? Text = null, byte[]? Png = null,
    byte[]? Dib = null, long OversizedPngBytes = 0);

internal interface IWindowsClipboard
{
    uint Sequence { get; }
    bool Owned { get; }
    WindowsSnapshot? Read(uint expectedSequence);
    bool Publish(ClipboardFlavor formats, bool concealed, uint expectedSequence);
    bool Render(ClipboardFlavor format, WindowsContent content);
    bool RenderAll(ClipboardFlavor formats, WindowsContent content);
    void ClearOwned();
}

// Mutations and all native clipboard calls run on the clipboard window's thread.
// Push results and format replies return to this thread. WM_RENDERFORMAT installs data synchronously.
internal sealed class ClipboardState(IWindowsClipboard windows, Func<PasteboardItem, Task<ClipboardBitmap?>> decode,
    Func<byte[], Task<byte[]?>> encodeDib, Action<Action> post, Action<CancellationTokenSource, TimeSpan>? scheduleDeadline = null)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private readonly Action<CancellationTokenSource, TimeSpan> armDeadline = scheduleDeadline ?? ((source, delay) => source.CancelAfter(delay));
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
    private uint? syncedSequence;
    private ClipboardWriteMarker? lastWrite;
    private Task<PushResult>? pushing;
    private uint pushingSequence;
    private bool pushInvalidated, reconcileAfterPush;
    // The Windows sequence when a Mac change arrived during a push; that Mac copy is newer than it.
    private uint? deferredMac;
    private TaskCompletionSource? pasteReady;
    private sealed record PushResult(bool Sent, ClipboardWriteMarker? Marker = null, string? Notice = null);
    private Task<WindowsContent>? cached;
    private ClipboardFlavor remaining;
    internal Origin Origin { get; private set; }
    public event Action<string>? Notice;

    internal static string ErrorNotice(Exception error) =>
        string.Format(CultureInfo.CurrentCulture, Strings.ClipboardError, error.Message);

    public void Attach(IMacClipboard session, bool sync, CancellationToken disconnected, CancellationToken publications = default)
    {
        Detach();
        (mac, this.disconnected) = (session, disconnected);
        if (!sync || publications.IsCancellationRequested) return;
        StartMonitoring(publications);
        if (windows.Owned || windows.Sequence == syncedSequence) MacChanged();
        else Reconcile();
    }

    public void Enable(CancellationToken publications = default)
    {
        if (CanPublish || mac == null) return;
        StartMonitoring(publications);
        syncedSequence = null;
        Reconcile();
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

    public void UserSessionChanged()
    {
        syncedSequence = null;
        pushInvalidated = pushing != null;
        reconcileAfterPush = false;
        deferredMac = null;
        ++refreshNumber;
        refreshing = false;
        nextRefresh = null;
    }

    public Task BeforePaste()
    {
        Reconcile();
        if (!CanPublish || windows.Owned || windows.Sequence == syncedSequence) return Task.CompletedTask;
        pasteReady ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return pasteReady.Task;
    }

    public void Reconcile()
    {
        long start = Stopwatch.GetTimestamp();
        uint sequence = windows.Sequence;
        if (!CanPublish || mac == null || windows.Owned || sequence == syncedSequence || pushing != null)
        {
            if (pushing != null) reconcileAfterPush = true;
            Log(sequence, null, "skipped", 0, start);
            return;
        }
        WindowsSnapshot? snapshot;
        try { snapshot = windows.Read(sequence); }
        catch (Exception error) when (ClipboardFailure(error)) { snapshot = null; }
        if (snapshot == null || snapshot.Sequence != sequence || windows.Sequence != sequence || windows.Owned)
        {
            Log(sequence, snapshot?.Class, "read-failed", 0, start);
            return;
        }

        if (!CanPublish)
        {
            Log(sequence, snapshot.Class, "skipped", 0, start);
            return;
        }
        var session = mac;
        // The budget covers the write, not the image encoding; Push arms it.
        var limit = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        pushingSequence = sequence;
        var work = pushing = Task.Run(() => Push(session, snapshot, start, limit));
        _ = CompletePush(work);
    }

    private static void Log(uint sequence, ClipboardClass? kind, string action, long bytes, long start) =>
        Trace.WriteLine($"Clipboard sequence={sequence} class={kind?.ToString() ?? "unknown"} action={action} bytes={bytes} elapsedMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}");

    private async Task<PushResult> Push(IMacClipboard session, WindowsSnapshot snapshot, long start, CancellationTokenSource limit)
    {
        long bytes = snapshot.OversizedPngBytes;
        try
        {
            var png = snapshot.Png;
            if (snapshot.Dib != null)
            {
                png = await encodeDib(snapshot.Dib).ConfigureAwait(false);
                if (png == null)
                {
                    Log(snapshot.Sequence, snapshot.Class, "read-failed", snapshot.Dib.Length, start);
                    return new(false);
                }
            }
            var mapped = ClipboardFormats.ToMac(snapshot.Text, png, snapshot.OversizedPngBytes);
            bytes = mapped.Bytes;
            var marker = mapped.Items.Count == 0 ? null : new ClipboardWriteMarker();
            PasteboardItem[] board = marker == null ? [] : [.. mapped.Items, marker.DataFlavor];
            armDeadline(limit, Budget);
            await writes.WaitAsync(limit.Token).ConfigureAwait(false);
            try { await session.Publish(board, true, limit.Token).ConfigureAwait(false); }
            finally { writes.Release(); }
            string action = marker != null ? "pushed" : mapped.Notice != null ? "over-limit" : "cleared";
            Log(snapshot.Sequence, snapshot.Class, action, bytes, start);
            return new(true, marker, snapshot.Class == ClipboardClass.Unsupported ? Strings.ClipboardFiles : mapped.Notice);
        }
        catch (Exception error)
        {
            Log(snapshot.Sequence, snapshot.Class, "push-failed", bytes, start);
            return new(false, Notice: error is OperationCanceledException ? null : ErrorNotice(error));
        }
        finally { limit.Dispose(); }
    }

    private async Task CompletePush(Task<PushResult> work)
    {
        await work.ConfigureAwait(false);
        post(() => FinishPush(work));
    }

    private void FinishPush(Task<PushResult> work)
    {
        if (pushing != work) return;
        pushing = null;
        var result = work.GetAwaiter().GetResult();
        if (result.Sent)
        {
            // Keep the marker even after cmd=11, so the Mac's echo of this write is still recognized.
            ResetOrigin();
            if (!pushInvalidated) syncedSequence = pushingSequence;
            lastWrite = result.Marker;
            if (lastWrite != null) Origin = Origin.Windows;
        }
        if (!pushInvalidated && result.Notice != null) Notice?.Invoke(result.Notice);
        bool follow = reconcileAfterPush || !pushInvalidated && windows.Sequence != pushingSequence;
        pushInvalidated = reconcileAfterPush = false;
        if (follow && CanPublish) Reconcile();
        if (pushing != null) return;
        if (windows.Owned || syncedSequence == windows.Sequence || !CanPublish) ReleasePaste();
        // The marker check in Refresh drops the Mac's echo of this push; a real Mac copy is newer and wins.
        if (deferredMac is { } since)
        {
            deferredMac = null;
            MacChanged(since);
        }
    }

    private void ReleasePaste()
    {
        pasteReady?.TrySetResult();
        pasteReady = null;
    }

    public void MacChanged() => MacChanged(null);

    // since: the Windows sequence when the Mac reported the change, if it was deferred.
    private void MacChanged(uint? since)
    {
        if (!CanPublish || mac == null) return;
        var sequence = since ?? windows.Sequence;
        if (pushing != null) { deferredMac = sequence; return; }
        if (refreshing) { nextRefresh = (generation, sequence); return; }
        refreshing = true;
        var number = ++refreshNumber;
        var stamp = generation;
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
            if (pushing != null) { deferredMac = sequence; return; }
            if (generation != stamp || (currentSequence != sequence && !windows.Owned)) return;
            if (reply == null || !reply.IsPromise) return;
            if (lastWrite is { } marker)
            {
                if (marker.IsIn(reply)) return;
                ResetOrigin(); // The Mac replaced our copy, even if Windows is busy and publication fails.
            }
            // This Mac copy is newer than a Windows copy not yet pushed, even if Windows is busy below.
            if (!windows.Owned) syncedSequence = currentSequence;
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
                ReleasePaste();
            }
        });
    }

    public void OwnershipLost()
    {
        if (Origin == Origin.Mac) ResetOrigin();
    }

    private void ResetOrigin()
    {
        lastWrite = null;
        generation++;
        Origin = Origin.None;
        remaining = ClipboardFlavor.None;
        generationLifetime?.Cancel();
        generationLifetime?.Dispose();
        generationLifetime = null;
        cached = null;
    }

    private CancellationTokenSource Deadline()
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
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
        if (pushing != null) Wait(pushing, ct);
        if (Origin == Origin.Mac) Render(remaining, true, ct);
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
            if (pushing is { } work)
            {
                Wait(work, ct);
                FinishPush(work);
            }
            if (Origin == Origin.Mac) Render(remaining, true, ct);
        }
        catch (Exception error) when (ClipboardFailure(error)) { }

        // Even after the deadline, selector=2 must follow any push that resumes monitoring.
        var cycle = monitoring;
        var stop = stopping = StopAfterPush(mac, pushing, Lifetime);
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

    private static async Task StopAfterPush(IMacClipboard session, Task? push, CancellationToken ct)
    {
        if (push != null) await push.ConfigureAwait(false);
        await session.Monitor(false, ct).ConfigureAwait(false);
    }

    private void MonitoringStopped()
    {
        stopping = null;
        enabled = false;
        if (pushing is { IsCompleted: true } work) FinishPush(work);
        ReleasePaste();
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
        enabled = false;
        // A push that reached the Mac before the disconnect still counts; the reconnect must not repeat it.
        if (pushing is { IsCompleted: true } done) FinishPush(done);
        EndMonitoringCycle();
        var marker = lastWrite;
        DetachFormats();
        lastWrite = marker;
        pushing = null;
        pushInvalidated = reconcileAfterPush = false;
        deferredMac = null;
        ReleasePaste();
        mac = null;
    }
}
