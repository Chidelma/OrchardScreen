namespace OrchardScreen.Media.Audio;

/// <summary>One remote audio stream on the platform's default output. The decoder worker owns Write and Dispose;
/// the platform reads <see cref="Buffer"/> on its own thread.</summary>
internal interface IAudioOutput : IDisposable
{
    PcmPlaybackBuffer Buffer { get; }
    int DeviceLatencyMs { get; }
    bool LowLatency { get; }
    string? LowLatencyUnavailableReason { get; }
    /// <summary>The device's current latency, or null before playback starts or when it can't be read.</summary>
    double? EndpointMs { get; }
    /// <summary>Queues PCM and returns the Stopwatch timestamp of the write.</summary>
    long Write(ReadOnlySpan<short> samples);
}

/// <summary>Opens the output for a sample rate and channel count; true records the queue depth for metrics.</summary>
internal delegate IAudioOutput AudioOutputFactory(int sampleRate, int channels, bool recordQueueDepth);
