using System.Collections.Concurrent;
using System.Threading.Channels;
using OrchardScreen.Client;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Desktop.Tests;

public class FileTransfersTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    private UploadSource Source(string name)
    {
        string path = Path.Combine(root.FullName, name);
        File.WriteAllBytes(path, [42]);
        return Assert.Single(UploadSources.Select([path]));
    }

    private sealed class TimerClock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
        public readonly TaskCompletionSource<(TimeSpan Due, Action Fire)> Timer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            Timer.TrySetResult((due, () => callback(state)));
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task TargetBeforeReleaseNotificationStillMatchesAfterLongQueueWait()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new TimerClock();
        var transfers = new FileTransfers((_, _, _, _) => Task.FromResult(new UploadResult(UploadStatus.Success)), clock);
        var finished = new TaskCompletionSource<FileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        transfers.Completed += result => finished.SetResult(result);
        transfers.Register(1, [Source("item")]);
        Interlocked.Add(ref clock.Now, TimeSpan.FromMinutes(1).Ticks);
        transfers.OnTarget(1, "/drop");
        transfers.OnRelease(1, written: true);
        Assert.Equal(FileTransferOutcome.Success, (await finished.Task.WaitAsync(ct)).Outcome);
        Assert.False(clock.Timer.Task.IsCompleted);
        transfers.Detach();
        await transfers.Completion.WaitAsync(ct);
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAfterSuccessfulItemDependsOnUnstartedItems(bool anotherItem)
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfers = new FileTransfers(async (_, _, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return new(UploadStatus.Success);
        }, TimeProvider.System);
        var finished = new TaskCompletionSource<FileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        transfers.Completed += result => finished.SetResult(result);
        transfers.Register(1, anotherItem ? [Source("item"), Source("later")] : [Source("item")]);
        transfers.OnTarget(1, "/drop");
        await started.Task.WaitAsync(ct);
        transfers.Cancel();
        var batch = await finished.Task.WaitAsync(ct);
        Assert.Equal(anotherItem ? FileTransferOutcome.Cancelled : FileTransferOutcome.Success, batch.Outcome);
        Assert.Equal(UploadStatus.Success, Assert.Single(batch.Items).Result.Status);
        transfers.Detach();
        await transfers.Completion.WaitAsync(ct);
    }

    [Fact(Timeout = 5000)]
    public async Task ExpiryRejectsOnceAndLateTargetCannotStartUpload()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new TimerClock();
        var transfers = new FileTransfers((_, _, _, _) => throw new InvalidOperationException("Unexpected upload"), clock);
        var results = Channel.CreateUnbounded<FileTransferResult>();
        transfers.Completed += r => results.Writer.TryWrite(r);
        transfers.Register(8, [Source("item")]);
        Interlocked.Add(ref clock.Now, TimeSpan.FromMinutes(1).Ticks);
        transfers.OnRelease(8, written: true);
        var (due, expire) = await clock.Timer.Task.WaitAsync(ct);
        Assert.Equal(TimeSpan.FromSeconds(10), due);
        expire();
        Assert.Equal(FileTransferOutcome.NotAccepted, (await results.Reader.ReadAsync(ct)).Outcome);
        transfers.OnTarget(8, "/late");
        expire();
        transfers.Detach();
        await transfers.Completion.WaitAsync(ct);
        Assert.False(results.Reader.TryRead(out _));
    }

    [Fact(Timeout = 5000)]
    public async Task MatchesOnceSerializesSourcesAndBatchesAndReportsPartialFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ConcurrentQueue<FileTransferState>();
        var calls = new List<(string, string)>();
        var transfers = new FileTransfers(async (directory, entries, progress, token) =>
        {
            string name = entries[0].Name;
            calls.Add((directory, name));
            if (name == "a") { firstStarted.SetResult(); await release.Task.WaitAsync(token); }
            progress(new(1, 1));
            return name == "b" ? new(UploadStatus.MacError, MacError: -54) : new(UploadStatus.Success, name + " 2");
        }, TimeProvider.System);
        transfers.StateChanged += s =>
        {
            if (s == null) return;
            states.Enqueue(s);
            if (s.QueuedCount == 1) queued.TrySetResult();
        };
        var results = Channel.CreateUnbounded<FileTransferResult>();
        transfers.Completed += r => results.Writer.TryWrite(r);
        transfers.Register(11, [Source("a"), Source("b")]);
        transfers.Register(22, [Source("c")]);
        transfers.OnTarget(33, "/wrong");
        transfers.OnTarget(11, "/one");
        await firstStarted.Task.WaitAsync(ct);
        transfers.OnTarget(11, "/again");
        transfers.OnTarget(22, "/two");
        await queued.Task.WaitAsync(ct);
        Assert.Equal([("/one", "a")], calls);
        release.SetResult();
        var first = await results.Reader.ReadAsync(ct);
        var second = await results.Reader.ReadAsync(ct);
        transfers.Detach();
        await transfers.Completion.WaitAsync(ct);
        Assert.Equal([("/one", "a"), ("/one", "b"), ("/two", "c")], calls);
        Assert.Equal(FileTransferOutcome.PartialFailure, first.Outcome);
        Assert.Equal(("b", (short?)-54), (first.Items[1].Name, first.Items[1].Result.MacError));
        Assert.Equal(FileTransferOutcome.Success, second.Outcome);
        Assert.Equal("c 2", second.Items[0].Result.FinalName);
        Assert.Contains(states, s => s.BatchName == "a" && s.TotalBytes == null);
        Assert.Contains(states, s => s.BatchName == "a" && s.ItemIndex == 2 && s.ItemCount == 2 && s.BytesSent == 2 && s.TotalBytes == 2);
    }

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelOrDetachDrainsActiveQueuedAndUnmatchedBatches(bool detach)
    {
        var ct = TestContext.Current.CancellationToken;
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfers = new FileTransfers(async (_, entries, _, token) =>
        {
            Assert.Equal("active", entries[0].Name);
            running.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(UploadStatus.Success);
        }, TimeProvider.System);
        var results = Channel.CreateUnbounded<FileTransferResult>();
        transfers.Completed += r => results.Writer.TryWrite(r);
        transfers.Register(1, [Source("active")]);
        transfers.OnTarget(1, "/one");
        await running.Task.WaitAsync(ct);
        transfers.Register(2, [Source("queued")]);
        transfers.OnTarget(2, "/two");
        transfers.Register(3, [Source("waiting")]);
        if (detach) transfers.Detach(); else transfers.Cancel();
        var received = new List<FileTransferResult>();
        for (int i = 0; i < 3; i++) received.Add(await results.Reader.ReadAsync(ct));
        Assert.Equal(["active", "queued", "waiting"], received.Select(r => r.BatchName).Order());
        Assert.All(received, r => Assert.Equal(detach ? FileTransferOutcome.Disconnected : FileTransferOutcome.Cancelled, r.Outcome));
        transfers.OnTarget(3, "/late");
        transfers.Detach();
        await transfers.Completion.WaitAsync(ct);
        Assert.False(results.Reader.TryRead(out _));
    }

    [Fact(Timeout = 5000)]
    public async Task EnumerationFailureKeepsOtherSourcesTransferable()
    {
        var ct = TestContext.Current.CancellationToken;
        var gone = Source("gone");
        File.Delete(gone.Path);
        var transfers = new FileTransfers((_, entries, _, _) =>
        {
            Assert.Equal("ok", entries[0].Name);
            return Task.FromResult(new UploadResult(UploadStatus.Success));
        }, TimeProvider.System);
        var finished = new TaskCompletionSource<FileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        transfers.Completed += r => finished.TrySetResult(r);
        transfers.Register(1, [gone, Source("ok")]);
        transfers.OnTarget(1, "/d");
        var result = await finished.Task.WaitAsync(ct);
        Assert.Equal(FileTransferOutcome.PartialFailure, result.Outcome);
        Assert.Equal([UploadStatus.LocalError, UploadStatus.Success], result.Items.Select(i => i.Result.Status));
        transfers.Detach();
        await transfers.Completion.WaitAsync(ct);
    }
}
