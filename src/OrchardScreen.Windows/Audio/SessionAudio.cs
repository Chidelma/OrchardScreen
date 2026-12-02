using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Windows.Audio;

/// <summary>Plays system audio for one viewer connection. Device and decoder errors leave video running.</summary>
internal sealed class SessionAudio : IAsyncDisposable
{
    private readonly RfbSession session;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource<MediaSession> announced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task worker;

    private readonly MetricsRecorder? metrics;
    private readonly Lock playbackLock = new();
    private readonly PlaybackHistory history = new();
    private WasapiPlayback? output;
    private PcmPlaybackBuffer? buffer;
    private int latency;
    private bool lowLatency;
    private string? unavailableReason;

    internal SessionAudio(RfbSession session, Action<string> report, MetricsRecorder? metrics)
    {
        this.session = session;
        this.metrics = metrics;
        metrics?.SetAudioPlaybackSource(TakeSnapshot);
        session.MediaStarted += OnMedia;
        if (session.Media is { } media) OnMedia(media);
        worker = Task.Run(() => Play(report));
    }

    private void OnMedia(MediaSession media) => announced.TrySetResult(media);

    private async Task Play(Action<string> report)
    {
        try
        {
            var media = await announced.Task.WaitAsync(stop.Token).ConfigureAwait(false);
            await PlayStream(media).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested) report($"Mac audio stopped: {error.Message}");
        }
    }

    private async Task PlayStream(MediaSession media)
    {
        AacEldDecoder? decoder = null;
        uint source = 0;
        (int Rate, int Channels) format = default;
        try
        {
            await foreach (var packet in media.Audio.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (stop.IsCancellationRequested || media.State != MediaState.Active) break;
                if (decoder is null || source != packet.Ssrc)
                {
                    var previous = decoder;
                    decoder = new AacEldDecoder();
                    previous?.Dispose();
                    source = packet.Ssrc;
                }
                if (decoder.Decode(packet.Payload) is not { Length: > 0 } samples)
                {
                    metrics?.RecordAudioDecodeFailed(packet.Arrived, packet.Released);
                    continue;
                }
                var next = (decoder.SampleRate, decoder.Channels);
                if (output is null || format != next)
                {
                    RetireOutput();
                    var opened = new WasapiPlayback(next.SampleRate, next.Channels, metrics is not null);
                    lock (playbackLock)
                    {
                        output = opened;
                        buffer = opened.Buffer;
                        latency = opened.DeviceLatencyMs;
                        lowLatency = opened.LowLatency;
                        unavailableReason = opened.LowLatencyUnavailableReason;
                    }
                    format = next;
                }
                long written = output.Write(samples);
                metrics?.RecordAudioPacketWritten(packet.Arrived, packet.Released, written);
            }
        }
        finally
        {
            try { RetireOutput(); }
            finally { decoder?.Dispose(); }
        }
    }

    private AudioPlaybackSnapshot? TakeSnapshot()
    {
        lock (playbackLock)
            return history.TakeSnapshot(buffer, output?.EndpointMs, latency, lowLatency, unavailableReason);
    }

    private void RetireOutput()
    {
        WasapiPlayback? previous;
        lock (playbackLock) (previous, output) = (output, null);
        if (previous is null) return;
        try { previous.Dispose(); }
        finally
        {
            lock (playbackLock)
            {
                if (metrics is not null) history.Retire(previous.Buffer, latency, lowLatency, unavailableReason);
                buffer = null;
            }
        }
    }

    private void Stop()
    {
        session.MediaStarted -= OnMedia;
        stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { await worker.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
