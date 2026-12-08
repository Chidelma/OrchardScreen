using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Diagnostics;

internal sealed record AudioPlaybackSnapshot(long Underruns, double ConcealedMs, long CatchUpCuts, double CutMs,
    List<double> QueueSamples, double? EndpointMs, int? DeviceLatencyMs, bool? LowLatency, double OverflowMs = 0,
    string? LowLatencyUnavailableReason = null);

internal sealed class MetricsRecorder : IAsyncDisposable
{
    private readonly RfbSession session;
    private readonly MetricsSegmentWriter files;
    private readonly Action<string> reportError;
    private readonly TimeProvider clock;
    private readonly Func<MediaSession?, MediaSnapshot?> mediaSnapshot;
    private MediaSession? currentMedia;
    private MediaSnapshot? retired;
    private readonly PeriodicTimer timer;
    private readonly Task loop;
    private readonly Lock recording = new(), sampling = new();
    private readonly long started;
    private long previous, previousBytes;
    private MetricsMeta meta;
    private string? gpuAdapter;
    private Task? closing;
    private PresentationPath path;
    private MetricSize? canvas, presentedInput;
    private DecoderMetrics? decoder;
    private long? decodeFailures;
    private Func<AudioPlaybackSnapshot?>? samplePlayback;
    private Interval interval = new();
    private ConnectionState? frozen;

    /// <summary>Connection values read together; ages of packet timestamps are taken at <paramref name="Read"/>.</summary>
    private readonly record struct ConnectionState(MediaSnapshot? Media, double? TcpRttMs, MetricSize? Backing,
        long Read);
    // After a write fails, producers stop accumulating and no further rows are written.
    private volatile bool failed;

    private sealed class Interval
    {
        internal readonly Samples Decoded = new(), Presented = new(), Requested = new(), Reorder = new(), ToQueue = new();
        internal long RfbBytes;
        internal int Painted, Frames;
        internal WheelCounts Mouse, Touchpad;
    }

    public MetricsRecorder(RfbSession session, string directory, Action<string> reportError, TimeProvider? clock = null,
        long segmentBytes = 4L << 20, long budgetBytes = 64L << 20, Func<MediaSession?, MediaSnapshot?>? mediaSnapshot = null)
    {
        this.session = session;
        this.reportError = reportError;
        this.mediaSnapshot = mediaSnapshot ?? (media => media?.Snapshot);
        this.clock = clock ?? TimeProvider.System;
        started = previous = this.clock.GetTimestamp();
        var assembly = Assembly.GetEntryAssembly()!;
        meta = new(2, Guid.NewGuid(), this.clock.GetUtcNow(),
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            assembly.ManifestModule.ModuleVersionId, RuntimeInformation.OSDescription);
        files = new(directory, meta, segmentBytes, budgetBytes);
        timer = new(TimeSpan.FromSeconds(1), this.clock);
        session.UpdateMeasured += RecordRfbUpdate;
        lock (sampling)
        {
            session.MediaStarted += ObserveMedia;
            if (session.Media is { } media) ObserveMedia(media);
        }
        loop = RunAsync();
    }

    public void SetGpuAdapter(string name)
    {
        lock (recording) gpuAdapter = name;
    }

    public void SetVideoDecoder(string backend, string? fallbackReason)
    {
        lock (recording) decoder = new(backend, fallbackReason);
    }

    public void SetAudioPlaybackSource(Func<AudioPlaybackSnapshot?> source)
    {
        lock (recording) samplePlayback = source;
    }

    public void RecordRfbUpdate(UpdateStats update)
    {
        if (failed || update.Pixels + update.Copied == 0) return;
        lock (recording)
        {
            interval.Painted++;
            interval.RfbBytes += update.Bytes;
            if (update.Latency >= TimeSpan.Zero) interval.Requested.Add(update.Latency.TotalMilliseconds);
        }
    }

    public void RecordWheel(bool touchpad, bool horizontal, int delta, bool step)
    {
        if (failed) return;
        lock (recording)
        {
            ref var counts = ref (touchpad ? ref interval.Touchpad : ref interval.Mouse);
            counts = new(counts.Events + 1, counts.HorizontalEvents + (horizontal ? 1 : 0),
                counts.HorizontalDelta + (horizontal ? delta : 0), counts.Steps + (step ? 1 : 0));
        }
    }

    private static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    public void RecordAudioPacketWritten(long arrived, long released, long written)
    {
        if (failed) return;
        lock (recording)
        {
            decodeFailures ??= 0;
            interval.Reorder.Add(Ms(arrived, released));
            interval.ToQueue.Add(Ms(arrived, written));
        }
    }

    public void RecordAudioDecodeFailed(long arrived, long released)
    {
        if (failed) return;
        lock (recording)
        {
            decodeFailures = decodeFailures.GetValueOrDefault() + 1;
            interval.Reorder.Add(Ms(arrived, released));
        }
    }

    public void RecordStripDecoded(long arrived, long completed)
    {
        if (failed) return;
        lock (recording) interval.Decoded.Add(Ms(arrived, completed));
    }

    public void RecordFramePresented((int Width, int Height)? hevcCanvas, PresentationRegion region, ReadOnlySpan<long> stripArrivals, long submitted)
    {
        if (failed) return;
        lock (recording)
        {
            path = hevcCanvas.HasValue ? PresentationPath.Hevc : PresentationPath.Rfb;
            if (presentedInput?.Width != region.LogicalWidth || presentedInput.Height != region.LogicalHeight)
                presentedInput = new(region.LogicalWidth, region.LogicalHeight);
            if (hevcCanvas is not { } size) return;
            if (canvas?.Width != size.Width || canvas.Height != size.Height) canvas = new(size.Width, size.Height);
            int before = interval.Presented.Count;
            foreach (long arrived in stripArrivals)
                if (arrived != 0) interval.Presented.Add(Ms(arrived, submitted));
            if (interval.Presented.Count != before) interval.Frames++;
        }
    }

    /// <summary>Keeps the connection's media counters, state, RTT and sizes as they were when the viewer
    /// disconnected. Teardown itself then cannot add queue drops or a Disposed end reason to the final row.</summary>
    internal void FreezeConnection()
    {
        lock (sampling) frozen ??= ReadConnection();
    }

    internal void ObserveMedia(MediaSession media)
    {
        lock (sampling)
        {
            if (currentMedia == media) return;
            if (currentMedia is not null) retired = ConnectionMedia();
            currentMedia = media;
        }
    }

    // Only counters used in schema 2 carry over. State, timestamps and link estimates belong to the current stream.
    private MediaSnapshot? ConnectionMedia()
    {
        var snapshot = mediaSnapshot(currentMedia);
        if (snapshot is not { } now || retired is not { } old) return snapshot;
        var t = now.Transport;
        var r = old.Transport;
        var stats = now.Stats;
        var previous = old.Stats;
        static long? Sum(long? x, long? y) => x is null ? y : x + y.GetValueOrDefault();
        return now with
        {
            Transport = t with
            {
                VideoRtpBytes = r.VideoRtpBytes + t.VideoRtpBytes,
                ReceivedPackets = r.ReceivedPackets + t.ReceivedPackets,
                ExpectedPackets = r.ExpectedPackets + t.ExpectedPackets,
                ReorderedPackets = r.ReorderedPackets + t.ReorderedPackets,
                RtcpReceived = r.RtcpReceived + t.RtcpReceived,
                RtcpSent = r.RtcpSent + t.RtcpSent,
                PictureAcksSent = r.PictureAcksSent + t.PictureAcksSent,
                RecoveryAttempts = r.RecoveryAttempts + t.RecoveryAttempts,
                CompletedRecoveries = r.CompletedRecoveries + t.CompletedRecoveries,
                RefreshRequestsSent = r.RefreshRequestsSent + t.RefreshRequestsSent
            },
            Stats = stats with
            {
                VideoPackets = previous.VideoPackets + stats.VideoPackets,
                AuthFailures = previous.AuthFailures + stats.AuthFailures,
                Overflows = previous.Overflows + stats.Overflows,
                AudioGapPackets = Sum(previous.AudioGapPackets, stats.AudioGapPackets),
                AudioLatePackets = Sum(previous.AudioLatePackets, stats.AudioLatePackets),
                AudioQueueDrops = Sum(previous.AudioQueueDrops, stats.AudioQueueDrops),
                AudioReceiveErrors = previous.AudioReceiveErrors + stats.AudioReceiveErrors,
                AudioSocketReopens = previous.AudioSocketReopens + stats.AudioSocketReopens,
                LastAudioSocketError = stats.LastAudioSocketError ?? previous.LastAudioSocketError
            }
        };
    }

    private ConnectionState ReadConnection()
    {
        var fb = session.Framebuffer;
        return new(ConnectionMedia(), session.GetTcpRoundTripTimeMs(), fb is null ? null : new(fb.Width, fb.Height),
            Stopwatch.GetTimestamp());
    }

    private async Task RunAsync()
    {
        try
        {
            files.WriteMeta(meta);
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false)) WriteSample();
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    // Closing at once releases the segment, so rotation in other viewers can delete it.
    private void Fail(Exception error)
    {
        failed = true;
        try { files.Dispose(); }
        catch (IOException) { }
        reportError(error.Message);
    }

    internal void WriteSample(bool final = false)
    {
        lock (sampling)
        {
            var connection = frozen ?? ReadConnection();
            var media = connection.Media;
            long now = clock.GetTimestamp();
            double ms = clock.GetElapsedTime(previous, now).TotalMilliseconds;
            Interval taken;
            PresentationPath displayPath;
            MetricSize? hevc, input;
            DecoderMetrics? backend;
            long? failures;
            Func<AudioPlaybackSnapshot?>? playback;
            string? adapter;
            lock (recording)
            {
                (taken, interval) = (interval, new());
                (displayPath, hevc, backend, failures, playback) = (path, canvas, decoder, decodeFailures, samplePlayback);
                adapter = gpuAdapter;
                input = presentedInput;
            }
            // The device can be recreated on another adapter; each change starts a new meta row.
            if (adapter != meta.GpuAdapter)
            {
                meta = meta with { GpuAdapter = adapter };
                files.WriteMeta(meta);
            }
            var sample = new MetricsSample(clock.GetUtcNow(), Round(clock.GetElapsedTime(started, now).TotalMilliseconds),
                Round(ms), displayPath, final ? true : null, Round(connection.TcpRttMs),
                new(connection.Backing, input, hevc),
                media is { } m ? new(m.State.ToString(), m.EndReason?.ToString()) : null,
                Video(media, backend, taken, displayPath, ms, connection.Read), Audio(media?.Stats, playback?.Invoke(), failures, taken),
                taken.Painted == 0 ? null : new(taken.Painted, taken.RfbBytes, Mbps(taken.RfbBytes, ms), P95(taken.Requested)),
                taken.Mouse.Events + taken.Touchpad.Events == 0 ? null : new(new(
                    taken.Mouse.Events > 0 ? taken.Mouse : null, taken.Touchpad.Events > 0 ? taken.Touchpad : null)));
            files.Write(sample);
            previous = now;
        }
    }

    private static double Round(double value) => Math.Round(value, 3);
    private static double? Round(double? value) => value.HasValue ? Round(value.Value) : null;
    private static double? P95(Samples samples) => Round(samples.Percentile(95));
    private static double Mbps(long bytes, double ms) => ms > 0 ? Round(bytes * 0.008 / ms) : 0;

    private VideoMetrics? Video(MediaSnapshot? media, DecoderMetrics? backend, Interval taken, PresentationPath path, double ms,
        long read)
    {
        var t = media?.Transport ?? default;
        var stats = media?.Stats ?? default;
        bool rtp = t.ReceivedPackets > 0;
        bool traffic = rtp || stats.VideoPackets > 0 || t.RtcpReceived + t.RtcpSent > 0 || t.RecoveryAttempts > 0;
        VideoTotals? totals = traffic ? new(t.RtcpReceived, t.RtcpSent, t.PictureAcksSent, stats.AuthFailures,
            stats.Overflows, t.RecoveryAttempts, t.CompletedRecoveries, t.RefreshRequestsSent, rtp ? t.VideoRtpBytes : null,
            rtp ? t.ReceivedPackets : null, rtp ? t.ExpectedPackets : null, rtp ? t.MissingPackets : null,
            rtp ? t.ReorderedPackets : null) : null;
        // Packet timestamps always come from Stopwatch, including with a test clock.
        double? Age(long? stamp) => stamp.HasValue ? Round(Math.Max(0, Ms(stamp.Value, read))) : null;
        VideoLink? link = new(Round(t.MaxJitterMs), t.ReportedRateKbps, Round(t.ReportedQueueMs),
            Age(t.LastVideoPacketTimestamp), Age(t.LastRateSampleTimestamp));
        if (link == new VideoLink()) link = null;
        double? mbps = rtp && (media?.State == MediaState.Active || t.VideoRtpBytes > previousBytes)
            ? Mbps(t.VideoRtpBytes - previousBytes, ms) : null;
        previousBytes = t.VideoRtpBytes;
        int? frames = taken.Frames > 0 || path == PresentationPath.Hevc ? taken.Frames : null;
        VideoInterval? data = mbps.HasValue || frames.HasValue || taken.Decoded.Count > 0
            ? new(taken.Decoded.Count, taken.Presented.Count, frames, mbps, P95(taken.Decoded), P95(taken.Presented)) : null;
        return backend is null && data is null && totals is null && link is null ? null : new(backend, data, totals, link);
    }

    private static AudioMetrics? Audio(MediaStats? stats, AudioPlaybackSnapshot? p, long? failures, Interval taken)
    {
        // A socket that failed before the first audio packet is still an audio observation.
        if (stats?.AudioGapPackets is null && p is null && failures is null &&
            stats?.AudioReceiveErrors is null or 0 && stats?.AudioSocketReopens is null or 0) return null;
        AudioDevice? device = p is { DeviceLatencyMs: int latency, LowLatency: bool low }
            ? new(latency, low, p.LowLatencyUnavailableReason, Round(p.EndpointMs)) : null;
        var buffered = new Samples(p?.QueueSamples ?? []);
        AudioInterval? data = taken.Reorder.Count + buffered.Count == 0 ? null : new(P95(taken.Reorder),
            P95(taken.ToQueue), Round(buffered.Percentile(50)), P95(buffered));
        return new(device, data, new(stats?.AudioGapPackets, stats?.AudioLatePackets, stats?.AudioQueueDrops, failures,
            p?.Underruns, Round(p?.ConcealedMs), p?.CatchUpCuts, Round(p?.CutMs), Round(p?.OverflowMs),
            stats?.AudioReceiveErrors, stats?.AudioSocketReopens, (int?)stats?.LastAudioSocketError));
    }

    public ValueTask DisposeAsync()
    {
        lock (recording) return new(closing ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        session.UpdateMeasured -= RecordRfbUpdate;
        session.MediaStarted -= ObserveMedia;
        timer.Dispose();
        await loop.ConfigureAwait(false);
        await Task.Run(() =>
        {
            try { if (!failed) WriteSample(final: true); }
            catch (Exception error) { reportError(error.Message); }
            finally
            {
                try { files.Dispose(); }
                catch (IOException error) { reportError(error.Message); }
            }
        }).ConfigureAwait(false);
    }
}
