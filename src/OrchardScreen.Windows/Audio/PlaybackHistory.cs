using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Windows.Audio;

// SessionAudio serializes sampling with retirement. A retired buffer can still have
// device reads from the current interval, including reads made while WASAPI stopped.
internal sealed class PlaybackHistory
{
    private AudioPlaybackSnapshot? retired;

    internal void Retire(PcmPlaybackBuffer buffer) => retired = TakeSnapshot(buffer);

    internal AudioPlaybackSnapshot? TakeSnapshot(PcmPlaybackBuffer? buffer, double? endpointMs = null,
        int? deviceLatencyMs = null, bool? lowLatency = null)
    {
        if (buffer is null && retired is null) return null;
        var queue = buffer?.TakeQueueSamples() ?? [];
        if (retired?.QueueSamples is { Count: > 0 } pending)
        {
            pending.AddRange(queue.Take(PcmPlaybackBuffer.MaxQueueSamples - pending.Count));
            queue = pending;
            retired = retired with { QueueSamples = [] };
        }

        var stats = buffer?.Stats ?? default;
        double Ms(long frames) => buffer is null ? 0 : frames * 1000.0 / buffer.WaveFormat.SampleRate;
        return new((retired?.Underruns ?? 0) + stats.Underruns, (retired?.ConcealedMs ?? 0) + Ms(stats.ConcealedFrames),
            (retired?.CatchUpCuts ?? 0) + stats.CatchUpCuts, (retired?.CutMs ?? 0) + Ms(stats.CutFrames),
            queue, endpointMs, deviceLatencyMs, lowLatency, (retired?.OverflowMs ?? 0) + Ms(stats.OverflowFrames));
    }
}
