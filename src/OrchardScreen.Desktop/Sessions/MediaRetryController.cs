using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Sessions;

/// <summary>One backoff sequence per viewer connection. Only a transient media failure arms a timer.</summary>
internal sealed class MediaRetryController : IAsyncDisposable
{
    private static readonly int[] Delays = [15, 30, 60, 120, 300];
    private readonly RfbSession session;
    private readonly TimeProvider clock;
    private readonly Func<CancellationToken, Task<bool>> retry;
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private Task pending = Task.CompletedTask;
    private MediaSession? current;
    private long? activeSince;
    private bool ended;
    private int step;
    private TaskCompletionSource? settled;

    internal MediaRetryController(RfbSession session, TimeProvider? clock = null,
        Func<CancellationToken, Task<bool>>? retry = null)
    {
        this.session = session;
        this.clock = clock ?? TimeProvider.System;
        this.retry = retry ?? session.RetryMediaAsync;
        lock (gate)
        {
            session.MediaStarted += Observe;
            session.MediaOrDisplaySettled += Settled;
            if (session.Media is { } media) Observe(media);
        }
    }

    internal void Observe(MediaSession media)
    {
        lock (gate)
        {
            if (stop.IsCancellationRequested || current == media) return;
            if (current is not null) current.StateChanged -= StateChanged;
            current = media;
            ended = false;
            activeSince = null;
            media.StateChanged += StateChanged;
            StateChanged(media.State);
        }
    }

    private void StateChanged(MediaState _)
    {
        lock (gate)
        {
            settled?.TrySetResult();
            // A callback already dispatched by the previous session can still arrive.
            if (ended || stop.IsCancellationRequested || current is not { } media) return;
            if (media.State == MediaState.Active) activeSince ??= clock.GetTimestamp();
            if (media.State != MediaState.Failed) return;
            ended = true;
            if (media.EndReason is not (MediaEndReason.RecoveryTimeout or MediaEndReason.FirstPictureTimeout
                or MediaEndReason.NegotiationTimeout or MediaEndReason.ReceiveFailed)) return;
            if (activeSince is long start && clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(60)) step = 0;
            var delay = TimeSpan.FromSeconds(Delays[step]);
            step = Math.Min(step + 1, Delays.Length - 1);
            pending = RetryAfter(media, delay, stop.Token);
        }
    }

    private async Task RetryAfter(MediaSession failed, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, clock, ct).ConfigureAwait(false);
            while (true)
            {
                Task idle;
                lock (gate)
                {
                    if (ct.IsCancellationRequested || failed != current) return;
                    // Arm the wake before reserving the ports: a 0x451 may race the rejected reservation.
                    settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    idle = settled.Task;
                }
                if (await retry(ct).ConfigureAwait(false)) return;
                await idle.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { /* A failed control write also terminates the reader. */ }
        catch (ObjectDisposedException) { /* The reader closed the connection. */ }
    }

    internal void Settled()
    {
        lock (gate) settled?.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        Task finishing;
        lock (gate)
        {
            stop.Cancel();
            session.MediaStarted -= Observe;
            session.MediaOrDisplaySettled -= Settled;
            if (current is not null) current.StateChanged -= StateChanged;
            finishing = pending;
        }
        await finishing.ConfigureAwait(false);
        stop.Dispose();
    }
}
