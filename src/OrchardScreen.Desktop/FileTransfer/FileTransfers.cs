using System.Diagnostics;
using System.Threading.Channels;
using OrchardScreen.Client;

namespace OrchardScreen.Desktop.FileTransfer;

internal sealed record FileTransferState(string BatchName, int ItemIndex, int ItemCount,
    long BytesSent, long? TotalBytes, int QueuedCount);
internal enum FileTransferOutcome { Success, PartialFailure, Cancelled, NotAccepted, Disconnected }
internal sealed record FileTransferItemResult(string Name, UploadResult Result);
internal sealed record FileTransferResult(string BatchName, FileTransferOutcome Outcome,
    IReadOnlyList<FileTransferItemResult> Items);

// Reader, UI, timer and upload worker post short transitions to one background consumer.
// Filesystem operations and network waits never occupy that consumer or the RFB reader.
internal sealed class FileTransfers
{
    private sealed record Batch(uint Id, IReadOnlyList<UploadSource> Sources)
    {
        internal string Name => Sources[0].Item.Name;
        internal string Directory { get; set; } = "";
        internal ITimer? Expiry { get; set; }
        internal long? Released { get; set; }
    }

    private readonly Channel<Action> commands = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly Dictionary<uint, Batch> pending = [];
    private readonly Queue<Batch> queue = [];
    private readonly Func<string, IReadOnlyList<UploadEntry>, Action<UploadProgress>, CancellationToken, Task<UploadResult>> upload;
    private readonly TimeProvider clock;
    private readonly RfbSession? session;
    private Batch? current;
    private CancellationTokenSource? stop;
    private FileTransferState? state;
    private int detaching;
    private bool closed;
    private static readonly TimeSpan TargetTimeout = TimeSpan.FromSeconds(10);

    public event Action<FileTransferState?>? StateChanged;
    public event Action<FileTransferResult>? Completed;

    public FileTransfers(RfbSession session) : this(session.UploadAsync, TimeProvider.System)
    {
        this.session = session;
        session.DropTargetReceived += OnTarget;
    }

    internal FileTransfers(Func<string, IReadOnlyList<UploadEntry>, Action<UploadProgress>, CancellationToken,
        Task<UploadResult>> upload, TimeProvider clock)
    {
        this.upload = upload;
        this.clock = clock;
        Completion = Task.Run(async () =>
        {
            await foreach (var command in commands.Reader.ReadAllAsync()) command();
        });
    }

    internal Task Completion { get; }

    internal void Register(uint id, IReadOnlyList<UploadSource> sources) => Post(() =>
    {
        if (!closed && sources.Count != 0) pending.Add(id, new(id, sources));
    });

    internal void OnRelease(uint id, bool written)
    {
        long released = clock.GetTimestamp();
        Post(() =>
        {
            if (!pending.TryGetValue(id, out var batch)) return;
            if (!written) { Expire(batch); return; }
            batch.Released = released;
            var remaining = TargetTimeout - clock.GetElapsedTime(released);
            batch.Expiry = clock.CreateTimer(_ => Post(() => Expire(batch)), null,
                remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        });
    }

    private bool Detached => Volatile.Read(ref detaching) != 0;
    private void Post(Action action) => commands.Writer.TryWrite(action);

    private void Expire(Batch batch)
    {
        if (closed || !pending.TryGetValue(batch.Id, out var waiting) || !ReferenceEquals(batch, waiting)) return;
        pending.Remove(batch.Id);
        batch.Expiry?.Dispose();
        Finish(batch, FileTransferOutcome.NotAccepted, []);
    }

    internal void OnTarget(uint id, string directory)
    {
        long arrived = clock.GetTimestamp();
        Post(() =>
        {
            if (closed || !pending.TryGetValue(id, out var batch)) return;
            if (batch.Released is long released && clock.GetElapsedTime(released, arrived) >= TargetTimeout) { Expire(batch); return; }
            pending.Remove(id);
            batch.Expiry?.Dispose();
            batch.Directory = directory;
            queue.Enqueue(batch);
            if (current == null) StartNext();
            else Publish();
        });
    }

    private void StartNext()
    {
        if (Detached || !queue.TryDequeue(out current))
        {
            current = null;
            state = null;
            Publish();
            return;
        }
        var batch = current;
        stop = new();
        var token = stop.Token;
        state = new(batch.Name, 1, batch.Sources.Count, 0, null, queue.Count);
        Publish();
        _ = Task.Run(() => Transfer(batch, token));
    }

    private async Task Transfer(Batch batch, CancellationToken ct)
    {
        var results = new List<FileTransferItemResult>();
        var outcome = FileTransferOutcome.Success;
        try
        {
            var entries = new IReadOnlyList<UploadEntry>?[batch.Sources.Count];
            var errors = new UploadResult?[entries.Length];
            long total = 0, sent = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    entries[i] = UploadSources.Scan(batch.Sources[i], ct);
                    total = checked(total + entries[i]!.Sum(e => e.Length));
                }
                catch (Exception e) when (UploadSources.IsSourceError(e)) { errors[i] = new(UploadStatus.LocalError, Detail: e.Message); }
            }
            for (int i = 0; i < entries.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                int index = i + 1;
                Update(batch, index, sent, total);
                var result = errors[i];
                if (result == null)
                {
                    var listing = entries[i]!;
                    long sourceTotal = listing.Sum(e => e.Length);
                    long otherBytes = total - sourceTotal;
                    long sourceSent = 0, lastUpdate = Stopwatch.GetTimestamp();
                    void Progress(UploadProgress value)
                    {
                        sourceSent = value.BytesSent;
                        total = checked(otherBytes + value.TotalBytes);
                        if (Stopwatch.GetElapsedTime(lastUpdate).TotalMilliseconds < 100) return;
                        lastUpdate = Stopwatch.GetTimestamp();
                        Update(batch, index, sent + sourceSent, total);
                    }
                    result = await upload(batch.Directory, listing, Progress, ct).ConfigureAwait(false);
                    sent += sourceSent;
                    Update(batch, index, sent, total);
                }
                results.Add(new(batch.Sources[i].Item.Name, result));
                if (result.Status == UploadStatus.Disconnected) { outcome = FileTransferOutcome.Disconnected; break; }
                if (result.Status == UploadStatus.Cancelled) { outcome = FileTransferOutcome.Cancelled; break; }
                if (result.Status != UploadStatus.Success) outcome = FileTransferOutcome.PartialFailure;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { outcome = FileTransferOutcome.Cancelled; }
        catch (Exception e) when (e is ObjectDisposedException or System.Net.Sockets.SocketException or IOException)
        {
            outcome = FileTransferOutcome.Disconnected;
        }
        Post(() => EndCurrent(batch, outcome, results));
    }

    private void Update(Batch batch, int index, long sent, long total) => Post(() =>
    {
        if (Detached || current != batch) return;
        state = new(batch.Name, index, batch.Sources.Count, sent, total, queue.Count);
        Publish();
    });

    private void Publish() => StateChanged?.Invoke(state == null ? null : state with { QueuedCount = queue.Count });

    private void EndCurrent(Batch batch, FileTransferOutcome outcome, List<FileTransferItemResult> results)
    {
        if (outcome == FileTransferOutcome.Disconnected) Detach();
        if (Detached) outcome = FileTransferOutcome.Disconnected;
        stop!.Dispose();
        stop = null;
        current = null;
        Finish(batch, outcome, results);
        StartNext();
        if (closed) commands.Writer.TryComplete();
    }

    private void Finish(Batch batch, FileTransferOutcome outcome, IReadOnlyList<FileTransferItemResult> results) =>
        Completed?.Invoke(new(batch.Name, outcome, results));

    public void Cancel() => Post(() => CancelBatches(Detached ? FileTransferOutcome.Disconnected : FileTransferOutcome.Cancelled));

    private void CancelBatches(FileTransferOutcome outcome)
    {
        stop?.Cancel();
        foreach (var batch in pending.Values)
        {
            batch.Expiry?.Dispose();
            Finish(batch, outcome, []);
        }
        pending.Clear();
        while (queue.TryDequeue(out var batch)) Finish(batch, outcome, []);
        Publish();
    }

    public void Detach()
    {
        if (Interlocked.Exchange(ref detaching, 1) != 0) return;
        if (session != null) session.DropTargetReceived -= OnTarget;
        Post(CloseQueue);
    }

    private void CloseQueue()
    {
        closed = true;
        CancelBatches(FileTransferOutcome.Disconnected);
        if (current == null) commands.Writer.TryComplete();
    }
}
