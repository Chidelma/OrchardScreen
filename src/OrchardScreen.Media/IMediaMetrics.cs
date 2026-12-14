namespace OrchardScreen.Media;

internal sealed record AudioPlaybackSnapshot(long Underruns, double ConcealedMs, long CatchUpCuts, double CutMs,
    List<double> QueueSamples, double? EndpointMs, int? DeviceLatencyMs, bool? LowLatency, double OverflowMs = 0,
    string? LowLatencyUnavailableReason = null);

// Timing and device observations from the decoder workers. Persistence belongs to the caller.
internal interface IMediaMetrics
{
    void SetVideoDecoder(string backend, string? fallbackReason);
    void RecordStripDecoded(long arrived, long completed);
    void SetAudioPlaybackSource(Func<AudioPlaybackSnapshot?> source);
    void RecordAudioPacketWritten(long arrived, long released, long written);
    void RecordAudioDecodeFailed(long arrived, long released);
}
