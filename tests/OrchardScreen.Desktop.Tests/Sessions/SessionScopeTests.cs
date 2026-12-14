using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Diagnostics;
using OrchardScreen.Desktop.Sessions;
using OrchardScreen.Diagnostics;
using OrchardScreen.Media;

namespace OrchardScreen.Desktop.Tests;

public class SessionScopeTests
{
    private sealed class FinishingAudio(MetricsRecorder recorder) : IAsyncDisposable
    {
        internal bool Stopped { get; private set; }
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            Stopped = true;
            await Release.Task;
            long arrived = Stopwatch.GetTimestamp();
            recorder.RecordAudioPacketWritten(arrived, arrived, arrived + Stopwatch.Frequency / 100);
        }
    }

    // An unconnected session throws InvalidOperationException from ReadMessageAsync until it is disposed.
    private static bool Disposed(RfbSession session)
    {
        try { session.ReadMessageAsync().GetAwaiter().GetResult(); }
        catch (ObjectDisposedException) { return true; }
        catch (InvalidOperationException) { }
        return false;
    }

    // The session's media reports Disposed once the session is released, as a live MediaSession does.
    private static MediaSnapshot? MediaOf(RfbSession session) => Disposed(session)
        ? new(MediaState.Failed, MediaEndReason.Disposed, new MediaStats { AudioQueueDrops = 8 }, default, false)
        : new(MediaState.Active, null, new MediaStats { AudioQueueDrops = 0 }, default, false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalWaitsForAudioAndReaderAndKeepsTheConnectionAsDisconnected(bool showEnded)
    {
        using var dir = new MetricsDirectoryFixture();
        var session = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(session);
        var scope = connection.Scope!;
        scope.Metrics = new(session, dir.Path, Assert.Fail, new MetricsClock(), mediaSnapshot: _ => MediaOf(session));
        var audio = new FinishingAudio(scope.Metrics);
        scope.Audio = audio;
        bool detachedBeforeStop = false;
        scope.Detach = () =>
        {
            detachedBeforeStop = !audio.Stopped;
            return Task.CompletedTask;
        };
        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.StartReader(async token =>
        {
            using var registration = token.Register(() => readerStopped.SetResult());
            readerStarted.SetResult();
            await releaseReader.Task;
            scope.Metrics.RecordWheel(false, true, 120, true);
        });
        bool? disposedAtFinal = null;
        scope.Metrics.SetAudioPlaybackSource(() =>
        {
            disposedAtFinal = Disposed(session);
            return null;
        });
        await readerStarted.Task;
        var closing = showEnded ? connection.EndSession() : connection.DisposeAsync().AsTask();
        bool synchronouslyStopped = detachedBeforeStop && audio.Stopped && readerStopped.Task.IsCompleted;
        bool waiting = !closing.IsCompleted;
        var windowClosed = connection.DisposeAsync().AsTask();
        audio.Release.SetResult();
        bool beforeReaderExit = dir.ReadOne().Samples.Count == 0;
        releaseReader.SetResult();
        await Task.WhenAll(closing, windowClosed);
        Assert.True(synchronouslyStopped);
        Assert.True(waiting);
        Assert.True(beforeReaderExit);
        var final = Assert.Single(dir.ReadOne().Samples);
        Assert.True(final.Final);
        Assert.Equal(10, final.Audio!.Interval!.PacketToQueueP95Ms);
        Assert.Equal(1, final.Input!.Wheel.Mouse!.Value.Steps);
        // The final row describes the connection when the viewer disconnected, not its teardown.
        Assert.True(disposedAtFinal);
        Assert.Equal("Active", final.Media!.State);
        Assert.Null(final.Media.EndReason);
        Assert.Equal(0, final.Audio!.Totals!.QueueDrops);
    }

    [Fact]
    public async Task ReleasingTheSessionEndsAReaderThatIgnoresCancellation()
    {
        using var dir = new MetricsDirectoryFixture();
        var session = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(session);
        var scope = connection.Scope!;
        scope.Metrics = new(session, dir.Path, Assert.Fail, new MetricsClock());
        // Like a write with CancellationToken.None, this ends only when the socket closes.
        // The fallback lets a failing run end instead of hanging.
        using var fallback = new CancellationTokenSource();
        scope.StartReader(async _ =>
        {
            while (!Disposed(session) && !fallback.IsCancellationRequested) await Task.Delay(1);
        });
        var closing = connection.EndSession();
        bool closed = await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)) == closing;
        fallback.Cancel();
        Assert.True(closed);
        Assert.True(dir.ReadOne().Complete);
    }

    [Fact]
    public async Task QueuedInputIsWrittenBeforeTheConnectionIsReleased()
    {
        var session = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(session);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Scope!.Detach = () => written.Task;
        var closing = connection.EndSession();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        bool heldOpen = !closing.IsCompleted && !Disposed(session);
        written.SetResult();
        await closing;
        Assert.True(heldOpen);
        Assert.True(Disposed(session));
    }

    [Fact]
    public async Task InputBlockedOnTheSocketDoesNotHoldTheClose()
    {
        var session = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(session);
        // Like an input write queued behind a message the Mac never reads: it ends only when the socket closes.
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Scope!.Detach = () => written.Task;
        var closing = connection.EndSession();
        bool closed = await Task.WhenAny(closing, Task.Delay(SessionScope.InputDrain * 5, TestContext.Current.CancellationToken)) == closing;
        written.TrySetResult();
        Assert.True(closed);
        Assert.True(Disposed(session));
    }

    [Fact]
    public async Task AFailedCloseIsReportedOnceAndDoesNotBlockTheNextReconnect()
    {
        var first = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(first);
        connection.Scope!.Detach = () => throw new InvalidOperationException("unbind failed");
        _ = connection.EndSession();
        var failed = new RfbSession(new("host", "user"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connection.ReconnectAsync(failed, _ => Task.CompletedTask, _ => { }));
        Assert.Equal("unbind failed", error.Message);
        Assert.True(Disposed(failed));
        var next = new RfbSession(new("host", "user"));
        bool started = false;
        await connection.ReconnectAsync(next, _ => Task.CompletedTask, _ => started = true);
        Assert.True(started);
    }

    [Fact]
    public async Task ReconnectWaitsForFinalAndIsolatesRecorderIdentityAndCounters()
    {
        using var dir = new MetricsDirectoryFixture();
        var first = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(first);
        var scope = connection.Scope!;
        scope.Metrics = new(first, dir.Path, Assert.Fail, new MetricsClock());
        var audio = new FinishingAudio(scope.Metrics);
        scope.Audio = audio;
        var ending = connection.EndSession();
        var next = new RfbSession(new("host", "user"));
        MetricsSummary? atHandshake = null;
        var reconnect = connection.ReconnectAsync(next, _ =>
        {
            atHandshake = dir.ReadOne();
            return Task.CompletedTask;
        }, accepted =>
        {
            var metrics = new MetricsRecorder(accepted, dir.Path, Assert.Fail, new MetricsClock());
            connection.Scope!.Metrics = metrics;
            metrics.RecordWheel(false, true, 120, true);
        });
        bool waiting = atHandshake is null && !reconnect.IsCompleted;
        audio.Release.SetResult();
        await Task.WhenAll(ending, reconnect);
        Assert.True(waiting);
        Assert.True(atHandshake!.Complete);
        await connection.DisposeAsync();
        var read = MetricsReader.Read(dir.Path);
        Assert.Equal(0, read.Skipped);
        Assert.Equal(2, read.Sessions.Count);
        var old = Assert.Single(read.Sessions, s => s.Meta.SessionId == atHandshake.Meta.SessionId);
        var current = Assert.Single(read.Sessions, s => s.Meta.SessionId != old.Meta.SessionId);
        Assert.Null(old.Last.Input);
        Assert.Equal(10, old.Last.Audio!.Interval!.PacketToQueueP95Ms);
        Assert.Null(current.Last.Audio);
        Assert.Equal(1, current.Last.Input!.Wheel.Mouse!.Value.Events);
        Assert.True(current.Complete);
    }
}
