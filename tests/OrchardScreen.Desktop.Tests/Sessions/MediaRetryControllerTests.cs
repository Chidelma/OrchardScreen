using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Desktop.Tests;

public class MediaRetryControllerTests
{
    private sealed class RetryClock : TimeProvider
    {
        private long ticks;
        internal readonly Channel<(TimeSpan Delay, Action Fire)> Timers = Channel.CreateUnbounded<(TimeSpan, Action)>();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(TimeSpan time) => Interlocked.Add(ref ticks, time.Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            Timers.Writer.TryWrite((due, () => { Advance(due); callback(state); }));
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public static TheoryData<MediaEndReason> Reasons => new(Enum.GetValues<MediaEndReason>());

    [Theory]
    [MemberData(nameof(Reasons))]
    public async Task OnlyTransientFailuresScheduleARetry(MediaEndReason reason)
    {
        await using var session = new RfbSession(new("fixture", "fixture", Media: true));
        var clock = new RetryClock();
        await using var controller = new MediaRetryController(session, clock);
        using var media = new MediaSession(MediaState.Failed, reason);
        controller.Observe(media);
        Assert.Equal(reason is MediaEndReason.RecoveryTimeout or MediaEndReason.ReceiveFailed or
            MediaEndReason.NegotiationTimeout or MediaEndReason.FirstPictureTimeout, clock.Timers.Reader.TryRead(out _));
    }

    [Fact(Timeout = 5000)]
    public async Task BackoffRepeatsAtFiveMinutesAndResetsAfterSixtySecondsActive()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = new RfbSession(new("fixture", "fixture", Media: true));
        var clock = new RetryClock();
        var retries = Channel.CreateUnbounded<bool>();
        await using var controller = new MediaRetryController(session, clock, _ => Task.FromResult(retries.Writer.TryWrite(true)));
        foreach (var (seconds, active) in new[] { (15, 0), (30, 1), (60, 59), (120, 0), (300, 1), (300, 59), (15, 60) })
        {
            using var media = new MediaSession(IPAddress.Loopback, 0, 0);
            controller.Observe(media);
            media.Answered(Stopwatch.GetTimestamp());
            clock.Advance(TimeSpan.FromSeconds(active));
            media.Stop("fixture", MediaEndReason.ReceiveFailed);
            var timer = await clock.Timers.Reader.ReadAsync(ct);
            Assert.Equal(TimeSpan.FromSeconds(seconds), timer.Delay);
            timer.Fire();
            Assert.True(await retries.Reader.ReadAsync(ct));
        }
    }

    [Fact(Timeout = 5000)]
    public async Task BusyReservationsDeferTheDueAttemptAndClosingCancelsTheNextTimer()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new RetryClock();
        await using var session = new RfbSession(new("fixture", "fixture", Media: true));
        var calls = Channel.CreateUnbounded<bool>();
        bool displayPending = true, negotiating = true;
        var controller = new MediaRetryController(session, clock, _ =>
        {
            bool reserved = !Volatile.Read(ref displayPending) && !Volatile.Read(ref negotiating);
            calls.Writer.TryWrite(reserved);
            return Task.FromResult(reserved);
        });
        using var failed = new MediaSession(MediaState.Failed, MediaEndReason.FirstPictureTimeout);
        controller.Observe(failed);
        (await clock.Timers.Reader.ReadAsync(ct)).Fire();
        Assert.False(await calls.Reader.ReadAsync(ct));
        Volatile.Write(ref displayPending, false);
        controller.Settled();
        Assert.False(await calls.Reader.ReadAsync(ct));
        Volatile.Write(ref negotiating, false);
        controller.Settled();
        Assert.True(await calls.Reader.ReadAsync(ct));

        using var next = new MediaSession(MediaState.Failed, MediaEndReason.RecoveryTimeout);
        controller.Observe(next);
        var pending = await clock.Timers.Reader.ReadAsync(ct);
        await controller.DisposeAsync();
        pending.Fire();
        Assert.False(calls.Reader.TryRead(out _));
    }
}
