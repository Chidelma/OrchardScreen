using OrchardScreen.Client;
using OrchardScreen.Desktop.Diagnostics;
using OrchardScreen.Media.Audio;

namespace OrchardScreen.Desktop.Sessions;

// The viewer starts playback and calls CloseAsync on the UI thread. Detach and the start of audio disposal
// are synchronous so the old session cannot receive more input after CloseAsync returns.
internal sealed class SessionScope(RfbSession session) : IAsyncDisposable
{
    private readonly CancellationTokenSource reading = new();
    private readonly MediaRetryController? retry = session.MediaRequested ? new(session) : null;
    internal RfbSession Session => session;
    internal MetricsRecorder? Metrics { get; set; }
    internal IAsyncDisposable? Audio { get; set; }
    /// <summary>Detaches input and rendering. The task completes once the input queued before detaching is written.</summary>
    internal Func<Task>? Detach { get; set; }
    // Long enough for key releases queued behind one in-flight message on a working link. A write the Mac
    // never reads would otherwise hold the close; closing the socket ends it.
    internal static readonly TimeSpan InputDrain = TimeSpan.FromSeconds(1);
    private Task reader = Task.CompletedTask;
    private Task? closing;

    internal void StartAudio(Action<Exception> report, AudioOutputFactory output) =>
        Audio = new SessionAudio(session, report, Metrics, output);

    internal void StartReader(Func<CancellationToken, Task> read) =>
        reader = Task.Run(() => read(reading.Token));

    internal void ReadUntilDisconnected(Action<Exception> report) => StartReader(async token =>
    {
        try
        {
            while (true) await session.ReadMessageAsync(token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) report(error);
        }
    });

    internal Task CloseAsync() => closing ??= CloseCoreAsync();
    public ValueTask DisposeAsync() => new(CloseAsync());

    // 1. Detach input and rendering while the connection can still send key releases.
    // 2. Freeze the connection's values for the final row, then stop audio and the reader.
    // 3. Wait for audio, whose last packet and retired device belong in the final row,
    //    and up to InputDrain for the input queued before detaching.
    // 4. Release the connection. Closing its socket also ends a reader or input write blocked on the socket.
    // 5. Write the final row once nothing can record any more.
    private async Task CloseCoreAsync()
    {
        var stoppingRetry = retry?.DisposeAsync() ?? ValueTask.CompletedTask;
        using var stop = reading;
        await using var recorder = Metrics;
        Task input = Task.CompletedTask;
        try { input = Detach?.Invoke().WaitAsync(InputDrain) ?? Task.CompletedTask; }
        finally
        {
            Metrics?.FreezeConnection();
            ValueTask audio = default;
            try { audio = Audio?.DisposeAsync() ?? ValueTask.CompletedTask; }
            finally { stop.Cancel(); }
            try
            {
                try { await audio.ConfigureAwait(false); }
                finally
                {
                    try { await input.ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
            }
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
