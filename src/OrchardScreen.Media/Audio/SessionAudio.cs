using System.Threading.Channels;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Sessions;

namespace OrchardScreen.Media.Audio;

/// <summary>Plays system audio for one viewer connection. Device and decoder errors leave video running.</summary>
internal sealed class SessionAudio : IAsyncDisposable
{
    private readonly RfbSession session;
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<MediaSession> announced = Channel.CreateUnbounded<MediaSession>();
    private readonly Task worker;

    private readonly MetricsRecorder? metrics;
    private readonly AudioOutputFactory open;
    private readonly Func<short[], int, int, long> write;
    private readonly Lock playbackLock = new();
    private readonly PlaybackHistory history = new();
    private IAudioOutput? output;
    private PcmPlaybackBuffer? buffer;
    private int latency;
    private bool lowLatency;
    private string? unavailableReason;

    internal SessionAudio(RfbSession session, Action<string> report, MetricsRecorder? metrics,
        AudioOutputFactory open, Func<short[], int, int, long>? write = null)
    {
        this.session = session;
        this.metrics = metrics;
        this.open = open;
        this.write = write ?? WriteSamples;
        metrics?.SetAudioPlaybackSource(TakeSnapshot);
        lock (playbackLock)
        {
            session.MediaStarted += OnMedia;
            if (session.Media is { } media) OnMedia(media);
        }
        worker = Task.Run(() => Play(report));
    }

    internal void OnMedia(MediaSession media)
    {
        lock (playbackLock) announced.Writer.TryWrite(media);
    }

    private async Task Play(Action<string> report)
    {
        try
        {
            MediaSession? previous = null;
            await foreach (var media in announced.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (stop.IsCancellationRequested) return;
                if (media == previous) continue;
                previous = media;
                try { await PlayStream(media).ConfigureAwait(false); }
                catch (Exception error)
                {
                    if (!stop.IsCancellationRequested) report(ViewerText.AudioStopped(error));
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task PlayStream(MediaSession media)
    {
        AacEldDecoder? decoder = null;
        uint source = 0;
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
                long written = write(samples, decoder.SampleRate, decoder.Channels);
                metrics?.RecordAudioPacketWritten(packet.Arrived, packet.Released, written);
            }
        }
        finally
        {
            try { RetireOutput(); }
            finally { decoder?.Dispose(); }
        }
    }

    private long WriteSamples(short[] samples, int rate, int channels)
    {
        if (output is null || output.Buffer.WaveFormat.SampleRate != rate || output.Buffer.WaveFormat.Channels != channels)
        {
            RetireOutput();
            var opened = open(rate, channels, metrics is not null);
            lock (playbackLock)
            {
                output = opened;
                buffer = opened.Buffer;
                latency = opened.DeviceLatencyMs;
                lowLatency = opened.LowLatency;
                unavailableReason = opened.LowLatencyUnavailableReason;
            }
        }
        return output.Write(samples);
    }

    private AudioPlaybackSnapshot? TakeSnapshot()
    {
        lock (playbackLock)
            return history.TakeSnapshot(buffer, output?.EndpointMs, latency, lowLatency, unavailableReason);
    }

    private void RetireOutput()
    {
        IAudioOutput? previous;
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
        announced.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { await worker.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
