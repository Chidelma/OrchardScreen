using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using OrchardScreen.Client;
using OrchardScreen.Diagnostics;

namespace OrchardScreen.Viewer.Diagnostics;

internal sealed record AudioPlaybackSnapshot(long Underruns, double ConcealedMs, long CatchUpCuts, double CutMs,
    List<double> QueueSamples, double? EndpointMs, int? DeviceLatencyMs, bool? LowLatency, double OverflowMs = 0);

internal sealed class SessionMetrics : IDisposable
{
    private static readonly Guid? BuildId = Assembly.GetEntryAssembly()?.ManifestModule.ModuleVersionId;
    private readonly RfbSession session;
    private readonly MetricFiles files;
    private readonly Action<string> reportError;
    private readonly Lock recording = new(), sampling = new();
    private readonly PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
    private readonly long started = Stopwatch.GetTimestamp();
    private long previous, previousBytes, rfbBytes;
    private int rfbPainted, hevcFrames;
    private (int Width, int Height)? lastHevcCanvas;
    private string path = "none";
    private string? decoderBackend, decoderFallbackReason;
    private Samples decoded = new(), presented = new(), requested = new();
    private Samples audioReorder = new(), audioToQueue = new();
    private long? audioDecodeFailures;
    private Func<AudioPlaybackSnapshot?>? samplePlayback;
    private volatile bool closed;

    public SessionMetrics(RfbSession session, string directory, Action<string> reportError)
    {
        this.session = session;
        this.reportError = reportError;
        files = new(directory);
        previous = started;
        session.UpdateMeasured += Update;
        _ = Run();
    }

    internal void Update(UpdateStats update)
    {
        if (closed || update.Pixels + update.Copied == 0) return;
        lock (recording)
        {
            rfbPainted++;
            rfbBytes += update.Bytes;
            if (update.Latency >= TimeSpan.Zero) requested.Add(update.Latency.TotalMilliseconds);
        }
    }

    public void SetDecoderBackend(string backend, string? fallbackReason)
    {
        lock (recording) (decoderBackend, decoderFallbackReason) = (backend, fallbackReason);
    }

    public void SetAudioPlaybackSource(Func<AudioPlaybackSnapshot?> takeSnapshot)
    {
        lock (recording) samplePlayback = takeSnapshot;
    }

    public void AudioWritten(long arrived, long released, long written)
    {
        if (closed) return;
        lock (recording)
        {
            audioDecodeFailures ??= 0;
            audioReorder.Add(Stopwatch.GetElapsedTime(arrived, released).TotalMilliseconds);
            audioToQueue.Add(Stopwatch.GetElapsedTime(arrived, written).TotalMilliseconds);
        }
    }

    public void AudioDecodeFailed(long arrived, long released)
    {
        if (closed) return;
        lock (recording)
        {
            audioDecodeFailures = (audioDecodeFailures ?? 0) + 1;
            audioReorder.Add(Stopwatch.GetElapsedTime(arrived, released).TotalMilliseconds);
        }
    }

    public void Decoded(long arrived, long completed)
    {
        if (closed) return;
        lock (recording) decoded.Add(Stopwatch.GetElapsedTime(arrived, completed).TotalMilliseconds);
    }

    public void Presented((int Width, int Height)? hevcCanvas, Dictionary<int, long>? stripArrivals, long submitted)
    {
        if (closed) return;
        lock (recording)
        {
            path = hevcCanvas.HasValue ? "hevc" : "rfb";
            if (hevcCanvas is null) return;
            lastHevcCanvas = hevcCanvas;
            if (stripArrivals is { Count: > 0 })
            {
                hevcFrames++;
                foreach (long arrived in stripArrivals.Values)
                    presented.Add(Stopwatch.GetElapsedTime(arrived, submitted).TotalMilliseconds);
            }
        }
    }

    private async Task Run()
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            lock (sampling)
            {
                if (closed || !WriteSample(final: false)) return;
            }
    }

    private bool WriteSample(bool final)
    {
        var media = session.Media;
        var row = TakeSample(media?.TransportStats, media?.State, media?.EndReason, media?.Stats, final);
        try
        {
            files.Write(JsonSerializer.SerializeToUtf8Bytes(row, SessionMetricJson.Default.SessionMetricRow));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            closed = true;
            CloseFiles();
            reportError(ex.Message);
            return false;
        }
    }

    internal SessionMetricRow TakeSample(MediaTransportStats? transport, MediaState? state, MediaEndReason? reason,
        MediaStats? stats, bool final)
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(previous, now).TotalSeconds;
        var rtp = transport is { ReceivedPackets: > 0 } ? transport : null;
        long videoBytes = rtp?.VideoRtpBytes ?? 0;
        double? AgeMs(long? stamp) => stamp.HasValue
            ? Math.Max(0, Stopwatch.GetElapsedTime(stamp.Value, now).TotalMilliseconds) : null;
        double? Mbps(long bytes) => seconds > 0 ? bytes * 8.0 / (1e6 * seconds) : null;

        string display;
        string? backend, fallback;
        (int Width, int Height)? canvas;
        Samples strips, submitted, latency, reorder, toQueue;
        long? decodeFailures;
        Func<AudioPlaybackSnapshot?>? takePlayback;
        long bytes;
        int painted, frames;
        lock (recording)
        {
            (reorder, audioReorder) = (audioReorder, new());
            (toQueue, audioToQueue) = (audioToQueue, new());
            decodeFailures = audioDecodeFailures;
            takePlayback = samplePlayback;
            display = path;
            (backend, fallback) = (decoderBackend, decoderFallbackReason);
            canvas = lastHevcCanvas;
            (strips, decoded) = (decoded, new());
            (submitted, presented) = (presented, new());
            (latency, requested) = (requested, new());
            (painted, rfbPainted) = (rfbPainted, 0);
            (frames, hevcFrames) = (hevcFrames, 0);
            (bytes, rfbBytes) = (rfbBytes, 0);
        }
        var playback = takePlayback?.Invoke();
        var buffered = playback is null ? null : new Samples(playback.QueueSamples);
        var framebuffer = session.Framebuffer;
        var input = session.InputSize;
        var row = new SessionMetricRow(
            Schema: 1, SessionId: files.SessionId, Utc: DateTimeOffset.UtcNow,
            ElapsedMs: Stopwatch.GetElapsedTime(started, now).TotalMilliseconds, IntervalMs: seconds * 1000,
            Final: final, Path: display, MediaState: state?.ToString(), MediaEndReason: reason?.ToString(),
            TcpRttMs: session.GetTcpRoundTripTimeMs(), VideoMbps: rtp.HasValue && (state == MediaState.Active || videoBytes > previousBytes)
                ? Mbps(videoBytes - previousBytes) : null,
            RtpBytes: rtp?.VideoRtpBytes, ReceivedPackets: rtp?.ReceivedPackets,
            ExpectedPackets: rtp?.ExpectedPackets, MissingPackets: rtp?.MissingPackets,
            ReorderedPackets: rtp?.ReorderedPackets, MaxJitterMs: rtp?.MaxJitterMs,
            RtcpReceived: transport?.RtcpReceived, RtcpSent: transport?.RtcpSent, PictureAcksSent: transport?.PictureAcksSent,
            ReportedRateKbps: transport?.ReportedRateKbps, ReportedQueueMs: transport?.ReportedQueueMs,
            LastVideoPacketAgeMs: AgeMs(transport?.LastVideoPacketTimestamp),
            RateSampleAgeMs: AgeMs(transport?.LastRateSampleTimestamp), AuthFailures: stats?.AuthFailures,
            DecodedStrips: strips.Count, PacketToDecodedP95Ms: strips.Percentile(95),
            PresentedStrips: submitted.Count, PacketToPresentP95Ms: submitted.Percentile(95),
            RfbPaintedUpdates: painted, RfbUpdateBytes: bytes, RfbUpdateMbps: Mbps(bytes),
            RfbRequestToFirstByteP95Ms: latency.Percentile(95),
            BackingWidth: framebuffer?.Width, BackingHeight: framebuffer?.Height, BuildId: BuildId,
            RecoveryAttempts: transport?.RecoveryAttempts, CompletedRecoveries: transport?.CompletedRecoveries,
            RefreshRequestsSent: transport?.RefreshRequestsSent,
            HevcPresentedFrames: frames > 0 || display == "hevc" ? frames : null,
            LastHevcCanvasWidth: canvas?.Width, LastHevcCanvasHeight: canvas?.Height,
            InputWidth: input.Width, InputHeight: input.Height,
            AudioReceiveErrors: stats?.AudioReceiveErrors, AudioSocketReopens: stats?.AudioSocketReopens,
            LastAudioSocketError: (int?)stats?.LastAudioSocketError, VideoOverflows: stats?.Overflows,
            DecoderBackend: backend, DecoderFallbackReason: fallback,
            AudioGapPackets: stats?.AudioGapPackets, AudioLatePackets: stats?.AudioLatePackets, AudioQueueDrops: stats?.AudioQueueDrops,
            AudioDecodeFailures: decodeFailures, AudioUnderruns: playback?.Underruns, AudioConcealedMs: playback?.ConcealedMs,
            AudioCatchUpCuts: playback?.CatchUpCuts, AudioCutMs: playback?.CutMs, AudioReorderWaitP95Ms: reorder.Percentile(95),
            AudioPacketToQueueP95Ms: toQueue.Percentile(95), AudioBufferedMedianMs: buffered?.Percentile(50),
            AudioBufferedP95Ms: buffered?.Percentile(95), AudioEndpointMs: playback?.EndpointMs,
            AudioDeviceLatencyMs: playback?.DeviceLatencyMs, AudioLowLatency: playback?.LowLatency,
            AudioOverflowMs: playback?.OverflowMs);
        previous = now;
        previousBytes = videoBytes;
        return row;
    }

    private void CloseFiles()
    {
        try { files.Dispose(); }
        catch (IOException ex) { reportError(ex.Message); }
    }

    public void Dispose()
    {
        session.UpdateMeasured -= Update;
        timer.Dispose();
        lock (sampling)
        {
            if (!closed) WriteSample(final: true);
            closed = true;
            CloseFiles();
        }
    }
}
