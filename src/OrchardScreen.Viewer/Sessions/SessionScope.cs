using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Viewer.Sessions;

// The viewer calls Start and CloseAsync on the UI thread. Detach and the start of audio disposal
// are synchronous so the old session cannot receive more input after CloseAsync returns.
internal sealed class SessionScope(RfbSession session) : IAsyncDisposable
{
    private readonly CancellationTokenSource reading = new();
    private readonly MediaRetryController? retry = session.MediaRequested ? new(session) : null;
    internal RfbSession Session => session;
    internal MetricsRecorder? Metrics { get; set; }
    internal IAsyncDisposable? Audio { get; set; }
    internal Action? Detach { get; set; }
    private Task reader = Task.CompletedTask;
    private Task? closing;

    internal void StartReader(Func<CancellationToken, Task> read) =>
        reader = Task.Run(() => read(reading.Token));

    internal Task CloseAsync() => closing ??= CloseCoreAsync();
    public ValueTask DisposeAsync() => new(CloseAsync());

    // 1. Detach input and rendering while the connection can still send key releases.
    // 2. Freeze the connection's values for the final row, then stop audio and the reader.
    // 3. Wait for audio, whose last packet and retired device belong in the final row.
    // 4. Release the connection. Closing its socket also ends a reader blocked on a write.
    // 5. Write the final row once nothing can record any more.
    private async Task CloseCoreAsync()
    {
        var stoppingRetry = retry?.DisposeAsync() ?? ValueTask.CompletedTask;
        using var stop = reading;
        await using var recorder = Metrics;
        try { Detach?.Invoke(); }
        finally
        {
            Metrics?.FreezeConnection();
            ValueTask audio = default;
            try { audio = Audio?.DisposeAsync() ?? ValueTask.CompletedTask; }
            finally { stop.Cancel(); }
            try { await audio.ConfigureAwait(false); }
            finally
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    try { await reader.ConfigureAwait(false); }
                    finally { await stoppingRetry.ConfigureAwait(false); }
                }
            }
        }
    }
}
