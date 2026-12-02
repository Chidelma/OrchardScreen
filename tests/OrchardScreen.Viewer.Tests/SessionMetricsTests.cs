using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using OrchardScreen.Client;
using OrchardScreen.Diagnostics;
using OrchardScreen.Viewer.Diagnostics;

namespace OrchardScreen.Viewer.Tests;

public class SessionMetricsTests
{
    private static long Tick(int ms) => ms * Stopwatch.Frequency / 1000;
    private static SessionMetricRow[] ReadRows(string directory)
    {
        var result = new List<SessionMetricRow>();
        foreach (var path in Directory.GetFiles(directory, "session-*.jsonl"))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
                result.Add(JsonSerializer.Deserialize(line, SessionMetricJson.Default.SessionMetricRow)!);
        }
        return result.ToArray();
    }

    [Fact]
    public async Task ShortSessionFlushesLastPathAndOnlyTimesPaintedUpdatesAndPresentedStrips()
    {
        using var dir = new TemporaryDirectory();
        await using var session = new RfbSession(new("private-host", "private-user", LogicalWidth: 3840, LogicalHeight: 2160));
        var errors = new List<string>();
        using (var metrics = new SessionMetrics(session, dir.Path, errors.Add))
        {
            metrics.Update(new(TimeSpan.FromSeconds(3), default, default, default, 777, 0, 0, 1));
            metrics.Update(new(TimeSpan.FromMilliseconds(43), default, default, default, 51, 0, 24, 1));
            metrics.SetDecoderBackend("nvdec", null);
            metrics.Decoded(Tick(1), Tick(7));
            metrics.Decoded(Tick(2), Tick(9));
            metrics.Presented(null, new() { [0] = Tick(1) }, Tick(12));
            metrics.Presented((1920, 1080), new() { [0] = Tick(2), [1] = Tick(5) }, Tick(14));
            metrics.Presented((1920, 1080), new(), Tick(16)); // A redraw without a new strip.
        }
        var sample = Assert.Single(ReadRows(dir.Path));
        Assert.True(sample.Final);
        Assert.Equal(Assembly.GetEntryAssembly()!.ManifestModule.ModuleVersionId, sample.BuildId);
        Assert.Null(sample.BackingWidth);
        Assert.Null(sample.BackingHeight);
        Assert.Equal((3840, 2160), (sample.InputWidth, sample.InputHeight));
        Assert.Equal((1920, 1080), (sample.LastHevcCanvasWidth, sample.LastHevcCanvasHeight));
        Assert.Equal(("hevc", 2, 2), (sample.Path, sample.DecodedStrips, sample.PresentedStrips));
        Assert.Equal("nvdec", sample.DecoderBackend);
        Assert.Null(sample.DecoderFallbackReason);
        Assert.Equal(1, sample.HevcPresentedFrames);
        Assert.Equal(7, sample.PacketToDecodedP95Ms!.Value, 3);
        Assert.Equal(12, sample.PacketToPresentP95Ms!.Value, 3);
        Assert.Equal(43, sample.RfbRequestToFirstByteP95Ms);
        Assert.Equal((51L, 1), (sample.RfbUpdateBytes, sample.RfbPaintedUpdates));
        Assert.Null(sample.ReceivedPackets);
        var raw = File.ReadAllText(Assert.Single(Directory.GetFiles(dir.Path)));
        Assert.DoesNotContain("private-", raw);
        Assert.DoesNotContain("\"audio", raw);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task AudioCountersPersistAndLatencySamplesBelongToOneInterval()
    {
        using var dir = new TemporaryDirectory();
        await using var session = new RfbSession(new("host", "user"));
        using var metrics = new SessionMetrics(session, dir.Path, Assert.Fail);
        MediaStats stats = default(MediaStats) with { AudioGapPackets = 8, AudioLatePackets = 2, AudioQueueDrops = 3 };
        SessionMetricRow Sample() => metrics.TakeSample(null, null, null, stats, final: false);
        AudioPlaybackSnapshot? playback = null;
        metrics.SetAudioPlaybackSource(() => playback);
        metrics.AudioDecodeFailed(Tick(1), Tick(10));
        var failed = Sample();
        Assert.Equal(1, failed.AudioDecodeFailures);
        Assert.Equal(9, failed.AudioReorderWaitP95Ms);
        Assert.Null(failed.AudioPacketToQueueP95Ms);
        Assert.Null(failed.AudioUnderruns);

        metrics.AudioWritten(Tick(10), Tick(11), Tick(24));
        metrics.AudioWritten(Tick(20), Tick(26), Tick(29));
        playback = new(5, 10.5, 2, 31.5, [15, 25, 5], 4.25, 10, false, 7.5);
        var row = Sample();
        Assert.Equal((8L, 2L, 3L, 1L), (row.AudioGapPackets, row.AudioLatePackets, row.AudioQueueDrops, row.AudioDecodeFailures));
        Assert.Equal((5L, 10.5, 2L, 31.5), (row.AudioUnderruns, row.AudioConcealedMs, row.AudioCatchUpCuts, row.AudioCutMs));
        Assert.Equal((6d, 14d), (row.AudioReorderWaitP95Ms, row.AudioPacketToQueueP95Ms));
        Assert.Equal((15d, 25d), (row.AudioBufferedMedianMs, row.AudioBufferedP95Ms));
        Assert.Equal((4.25, 10, false, 7.5), (row.AudioEndpointMs, row.AudioDeviceLatencyMs, row.AudioLowLatency, row.AudioOverflowMs));

        playback = playback with { QueueSamples = [], EndpointMs = 0 };
        var idle = Sample();
        Assert.Null(idle.AudioReorderWaitP95Ms);
        Assert.Null(idle.AudioPacketToQueueP95Ms);
        Assert.Null(idle.AudioBufferedMedianMs);
        Assert.Null(idle.AudioBufferedP95Ms);
        Assert.Equal(1, idle.AudioDecodeFailures);
        Assert.Equal(0, idle.AudioEndpointMs);
    }

    [Fact]
    public async Task IdleHevcCountsZeroAndFallbackRetainsFramesPresentedEarlierInTheInterval()
    {
        using var dir = new TemporaryDirectory();
        await using var session = new RfbSession(new("host", "user"));
        using var metrics = new SessionMetrics(session, dir.Path, Assert.Fail);
        SessionMetricRow Sample() => metrics.TakeSample(null, null, null, null, final: false);

        metrics.Presented((1920, 1080), new() { [0] = Tick(1) }, Tick(2));
        Assert.Equal(1, Sample().HevcPresentedFrames);
        Assert.Equal(0, Sample().HevcPresentedFrames);
        metrics.Presented((3840, 2160), new() { [0] = Tick(3) }, Tick(4));
        metrics.Presented(null, null, Tick(5));
        var mixed = Sample();
        Assert.Equal("rfb", mixed.Path);
        Assert.Equal((3840, 2160), (mixed.LastHevcCanvasWidth, mixed.LastHevcCanvasHeight));
        Assert.Equal(1, mixed.HevcPresentedFrames);
        Assert.Null(Sample().HevcPresentedFrames);
    }

    [Fact]
    public async Task MissingVideoMeasurementsStayAbsentWhenOnlyControlPacketsArrive()
    {
        using var dir = new TemporaryDirectory();
        await using var session = new RfbSession(new("host", "user"));
        var errors = new List<string>();
        using var metrics = new SessionMetrics(session, dir.Path, errors.Add);
        metrics.SetDecoderBackend("software", "CUDA device unavailable (-19)");
        MediaTransportStats controlOnly = default;
        var sample = metrics.TakeSample(controlOnly with { RtcpReceived = 3, RecoveryAttempts = 1, RefreshRequestsSent = 1 }, MediaState.Failed,
            MediaEndReason.FirstPictureTimeout, default(MediaStats) with
            {
                AuthFailures = 2, Overflows = 3, AudioReceiveErrors = 1, AudioSocketReopens = 1,
                LastAudioSocketError = System.Net.Sockets.SocketError.OperationAborted,
            }, final: false);
        Assert.Null(sample.VideoMbps);
        Assert.Null(sample.ReceivedPackets);
        Assert.Null(sample.MissingPackets);
        Assert.Null(sample.MaxJitterMs);
        Assert.Equal(3, sample.RtcpReceived);
        Assert.Equal(1, sample.RecoveryAttempts);
        Assert.Equal(1, sample.RefreshRequestsSent);
        Assert.Equal(0, sample.CompletedRecoveries);
        Assert.Equal(2, sample.AuthFailures);
        Assert.Equal(3, sample.VideoOverflows);
        Assert.Equal("software", sample.DecoderBackend);
        Assert.Equal("CUDA device unavailable (-19)", sample.DecoderFallbackReason);
        Assert.Equal(1, sample.AudioReceiveErrors);
        Assert.Equal(1, sample.AudioSocketReopens);
        Assert.Equal((int)System.Net.Sockets.SocketError.OperationAborted, sample.LastAudioSocketError);
        Assert.Equal("FirstPictureTimeout", sample.MediaEndReason);
    }

    [Fact]
    public async Task InactiveViewerWritesIdleSamplesAndKeepsOtherSessions()
    {
        using var dir = new TemporaryDirectory();
        await using var session = new RfbSession(new("host", "user"));
        var errors = new List<string>();
        using (var metrics = new SessionMetrics(session, dir.Path, errors.Add))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (ReadRows(dir.Path).Length == 0) await Task.Delay(50, timeout.Token);
        }
        using (var metrics = new SessionMetrics(session, dir.Path, errors.Add)) { }
        var rows = ReadRows(dir.Path);
        Assert.Equal(2, rows.Select(sample => sample.SessionId).Distinct().Count());
        Assert.Equal(2, rows.Count(sample => sample.Final));
        Assert.Contains(rows, row => !row.Final && row.IntervalMs > 0);
        Assert.All(rows, row =>
        {
            Assert.Equal("none", row.Path);
            Assert.Null(row.LastHevcCanvasWidth);
            Assert.Null(row.LastHevcCanvasHeight);
            Assert.Null(row.PacketToPresentP95Ms);
            Assert.Null(row.RfbRequestToFirstByteP95Ms);
            Assert.Equal(0, row.RfbPaintedUpdates);
            Assert.Null(row.HevcPresentedFrames);
        });
        Assert.Empty(errors);
    }

    [Fact]
    public void RotatingSegmentsPrunesOnlyOlderMetrics()
    {
        using var dir = new TemporaryDirectory();
        string unrelated = Path.Combine(dir.Path, "keep.jsonl");
        File.WriteAllText(unrelated, "keep");
        using (var files = new MetricFiles(dir.Path, segmentBytes: 16, budgetBytes: 32))
            for (int i = 0; i < 10; i++) files.Write("12345678901"u8);
        var retained = Directory.GetFiles(dir.Path, "session-*.jsonl");
        Assert.Equal(2, retained.Length);
        Assert.Contains(retained, path => path.EndsWith("-0009.jsonl", StringComparison.Ordinal));
        Assert.All(retained, path => Assert.Equal("12345678901\n", File.ReadAllText(path)));
        Assert.True(File.Exists(unrelated));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
        public string Path => dir.FullName;
        public void Dispose() => dir.Delete(recursive: true);
    }
}
