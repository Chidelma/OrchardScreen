using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Diagnostics;
using OrchardScreen.Diagnostics;
using OrchardScreen.Media;

namespace OrchardScreen.Desktop.Tests;

internal sealed class MetricsDirectoryFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    internal string Path => directory.FullName;
    internal string[] Files => Directory.GetFiles(Path, "session-*.jsonl").Order(StringComparer.Ordinal).ToArray();
    internal MetricsSummary ReadOne()
    {
        var result = MetricsReader.Read(Path);
        Assert.Equal(0, result.Skipped);
        return Assert.Single(result.Sessions);
    }
    public void Dispose() => directory.Delete(recursive: true);
}

// Advance sampling time explicitly. Packet arrivals remain in the producer's Stopwatch domain.
internal sealed class MetricsClock : TimeProvider
{
    private long ticks;
    internal void Advance(int ms) => ticks += ms * TimeSpan.TicksPerMillisecond;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period) =>
        base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
}

public class MetricsRecorderTests
{
    private static long Tick(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Fact]
    public async Task RealSegmentsRoundTripAcrossHevcRecoveryAndRfbFallback()
    {
        using var dir = new MetricsDirectoryFixture();
        await using var session = new RfbSession(new("private-host", "private-user"));
        var clock = new MetricsClock();
        long now = Stopwatch.GetTimestamp();
        var transport = new MediaTransportStats(125000, 42, 45, 2, 4.123456, now - Tick(500),
            7, 8, 6, 1200, 1.234567, now - Tick(1000), 3, 2, 4);
        var stats = new MediaStats(43, 22, 1, 6, 0, 0, 0, 0, 0, 0, 5) with
        {
            AudioGapPackets = 3, AudioLatePackets = 2, AudioQueueDrops = 4,
            AudioReceiveErrors = 2, AudioSocketReopens = 1, LastAudioSocketError = SocketError.NetworkDown
        };
        var media = new MediaSnapshot(MediaState.Active, null, stats, transport, false);
        await using (var recorder = new MetricsRecorder(session, dir.Path, Assert.Fail, clock, segmentBytes: 1500,
            mediaSnapshot: _ => media))
        {
            recorder.SetVideoDecoder("nvdec", null);
            recorder.RecordStripDecoded(Tick(10), Tick(20.12345));
            var region = new PresentationRegion(new(3840, 0, 1920, 1080), 960, 540, 81);
            recorder.RecordFramePresented(region.PixelSize, region, [Tick(10), 0, Tick(12)], Tick(30));
            recorder.RecordFramePresented(region.PixelSize, region, [], Tick(31));
            recorder.RecordWheel(true, true, -17, true);
            recorder.RecordWheel(true, false, 2, false);
            recorder.RecordWheel(false, true, 120, true);
            recorder.RecordAudioPacketWritten(Tick(1), Tick(8), Tick(12));
            recorder.RecordAudioDecodeFailed(Tick(1), Tick(12));
            var playback = new AudioPlaybackSnapshot(2, 10.123456, 3, 2.333333, [5, 25], 1.777777, 20, false, 1.123456, "Resampling");
            recorder.SetAudioPlaybackSource(() => playback);
            clock.Advance(1000);
            recorder.WriteSample();
            playback = playback with { QueueSamples = [], EndpointMs = null };
            recorder.SetGpuAdapter("GPU adapter A");
            recorder.SetVideoDecoder("software", "NVDEC upload failed");
            recorder.RecordRfbUpdate(new(TimeSpan.FromMilliseconds(41), default, default, 777, 0, 0, 1));
            recorder.RecordRfbUpdate(new(TimeSpan.FromMilliseconds(14), default, default, 2500, 1, 0, 1));
            recorder.RecordFramePresented(null, session.DesktopLayout.FramebufferRegion, [], Tick(35));
            media = media with
            {
                State = MediaState.Failed, EndReason = MediaEndReason.RecoveryTimeout,
                Transport = transport with { ReceivedPackets = 43, ReorderedPackets = 3 }
            };
            clock.Advance(1000);
            recorder.WriteSample();
            clock.Advance(25);
        }

        var full = dir.ReadOne();
        Assert.True(full.Complete);
        Assert.False(full.MissingStart);
        Assert.Equal(3, full.Samples.Count);
        var first = full.Samples[0];
        Assert.Equal(PresentationPath.Hevc, first.Path);
        Assert.Equal(new MetricSize(960, 540), first.Display!.Input);
        Assert.Equal(new MetricSize(1920, 1080), full.Samples[1].Display!.Input);
        Assert.Equal((1, 2, 1, 1d, 10.123, 20d), (first.Video!.Interval!.DecodedStrips,
            first.Video.Interval.PresentedStrips, first.Video.Interval.PresentedFrames, first.Video.Interval.Mbps,
            first.Video.Interval.DecodeP95Ms, first.Video.Interval.PresentP95Ms));
        Assert.Equal((4.123, 1.235), (first.Video.Link!.MaxJitterMs, first.Video.Link.ReportedQueueMs));
        Assert.True(first.Video.Link.LastPacketAgeMs >= 500);
        Assert.True(first.Video.Link.RateSampleAgeMs >= 1000);
        Assert.Equal(new AudioInterval(11, 11, 5, 25), first.Audio!.Interval);
        Assert.Equal(10.123, first.Audio.Totals!.ConcealedMs);
        Assert.Equal(new WheelCounts(2, 1, -17, 1), first.Input!.Wheel.Touchpad);
        Assert.Equal(new WheelCounts(1, 1, 120, 1), first.Input.Wheel.Mouse);
        Assert.Null(first.Final);
        Assert.Equal(3, first.Video.Totals!.MissingPackets);
        Assert.Equal(2, full.Samples[1].Video!.Totals!.MissingPackets);
        Assert.Equal(new RfbMetrics(1, 2500, 0.02, 14), full.Samples[1].Rfb);
        Assert.Null(full.Last.Rfb);
        Assert.Null(full.Last.Input);
        Assert.Null(full.Last.Audio!.Interval);
        Assert.Equal(Assembly.GetEntryAssembly()!.ManifestModule.ModuleVersionId, full.Meta.BuildId);
        Assert.Equal("GPU adapter A", full.Meta.GpuAdapter);
        Assert.Equal(2025, full.Last.ElapsedMs);
        var report = MetricsFormatter.Format(full, timeline: true);
        foreach (string expected in new[] { "complete", "GPU adapter A", "NVDEC upload failed", "2/3 completed",
            "5 queue overflows", "3 gap packets", "2 underruns", "1 socket reopens", "2 receive errors", "last socket error",
            "Resampling", "1 painted updates", "Wheel Mouse", "Wheel Touchpad", "Highest HEVC decode", "Max jitter 4.12",
            "auth failures: 1", "RecoveryTimeout", "buffered P50", "00:00:01.000 | hevc | 1 | 1" })
            Assert.Contains(expected, report);
        Assert.Equal(MetricsFormatter.Format(full), MetricsReader.LatestSummary(dir.Path));

        Assert.True(dir.Files.Length >= 2);
        foreach (string file in dir.Files)
        {
            var lines = File.ReadAllLines(file);
            Assert.StartsWith("{\"kind\":\"meta\",\"schema\":2,", lines[0]);
            Assert.DoesNotContain("private-", string.Join('\n', lines));
        }
        File.Delete(dir.Files[0]);
        var tail = dir.ReadOne();
        Assert.True(tail.MissingStart);
        Assert.True(tail.Complete);
        Assert.Equal("GPU adapter A", tail.Meta.GpuAdapter);
        Assert.Contains("Earlier segments removed", MetricsFormatter.Format(tail));
    }

    [Fact]
    public async Task ReplacementCarriesFinalCountersIncludingTrafficBetweenSamples()
    {
        using var dir = new MetricsDirectoryFixture();
        await using var session = new RfbSession(new("host", "user", Media: true));
        using var first = new MediaSession(MediaState.Failed, MediaEndReason.ReceiveFailed);
        using var second = new MediaSession(System.Net.IPAddress.Loopback, 0, 0);
        var clock = new MetricsClock();
        MediaSnapshot snapshot = new(MediaState.Active, null, new() { AudioGapPackets = 2 },
            new() { VideoRtpBytes = 125000, ReceivedPackets = 8, ExpectedPackets = 9 }, false);
        var next = new MediaSnapshot(MediaState.Negotiating, null, default, default, false);
        await using (var recorder = new MetricsRecorder(session, dir.Path, Assert.Fail, clock,
            mediaSnapshot: media => media == first ? snapshot : next))
        {
            recorder.ObserveMedia(first);
            clock.Advance(1000);
            recorder.WriteSample();
            snapshot = snapshot with { State = MediaState.Failed, EndReason = MediaEndReason.ReceiveFailed,
                Transport = snapshot.Transport with { VideoRtpBytes = 130000 } };
            recorder.ObserveMedia(second);
            recorder.ObserveMedia(second);
            clock.Advance(1000);
            recorder.WriteSample();
            next = new(MediaState.Active, null, new() { AudioGapPackets = 3 },
                new() { VideoRtpBytes = 25000, ReceivedPackets = 4, ExpectedPackets = 6 }, false);
            clock.Advance(1000);
            recorder.WriteSample();
        }
        var summary = dir.ReadOne();
        Assert.Equal(2, summary.Meta.Schema);
        Assert.Equal(new double?[] { 1, 0.04, 0.2, 0 }, summary.Samples.Select(s => s.Video!.Interval!.Mbps));
        Assert.Equal(155000, summary.Last.Video!.Totals!.RtpBytes);
        var report = MetricsFormatter.Format(summary);
        Assert.Contains("latest gaps 3/15", report);
        Assert.Contains("5 gap packets", report);
    }

    [Fact]
    public async Task LateGpuAppendsMetaAndNoAudioObservationOmitsAudio()
    {
        using var dir = new MetricsDirectoryFixture();
        Assert.Null(MetricsReader.LatestSummary(dir.Path));
        await using var session = new RfbSession(new("host", "user"));
        await using (var recorder = new MetricsRecorder(session, dir.Path, Assert.Fail, new MetricsClock(),
            mediaSnapshot: _ => new(MediaState.Negotiating, null, default, default, false)))
        {
            Assert.Contains("incomplete", MetricsReader.LatestSummary(dir.Path)!);
            Assert.Empty(dir.ReadOne().Samples);
            recorder.WriteSample();
            Assert.False(dir.ReadOne().Complete);
            recorder.SetGpuAdapter("late GPU");
        }
        var lines = File.ReadAllLines(Assert.Single(dir.Files));
        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain("gpuAdapter", lines[0]);
        Assert.Contains("\"gpuAdapter\":\"late GPU\"", lines[2]);
        var summary = dir.ReadOne();
        Assert.Equal("late GPU", summary.Meta.GpuAdapter);
        Assert.Null(summary.Last.Audio);
        Assert.Null(summary.Last.Video);
        Assert.Null(summary.Last.Rfb);
        Assert.DoesNotContain("\"audio\"", lines[^1]);
    }

    [Fact]
    public async Task InvalidUnsupportedAndUnownedSamplesCountAsSkipped()
    {
        using var dir = new MetricsDirectoryFixture();
        await using var session = new RfbSession(new("host", "user"));
        await using (var recorder = new MetricsRecorder(session, dir.Path, Assert.Fail, new MetricsClock())) { }
        var path = Assert.Single(dir.Files);
        var good = File.ReadAllLines(path);
        File.AppendAllLines(path, ["""{"schema":1}""", """{"kind":"other"}""", "{", """{"kind":"sample"}""",
            good[0].Replace("\"schema\":2", "\"schema\":1"), good[1]]);
        var result = MetricsReader.Read(path);
        Assert.Single(Assert.Single(result.Sessions).Samples);
        Assert.Equal(6, result.Skipped);
    }

    [Fact]
    public void RotationPrunesClosedSegmentsWithinBudgetAndRepeatsMeta()
    {
        using var dir = new MetricsDirectoryFixture();
        var meta = new MetricsMeta(2, Guid.NewGuid(), DateTimeOffset.UnixEpoch, "v2", Guid.NewGuid(), "test OS");
        var keep = Path.Combine(dir.Path, "unrelated.jsonl");
        File.WriteAllText(keep, "keep");
        using (var writer = new MetricsSegmentWriter(dir.Path, meta, segmentBytes: 400, budgetBytes: 1200))
            for (int i = 1; i <= 20; i++)
                writer.Write(new(meta.Utc.AddSeconds(i), i * 1000, 1000, PresentationPath.Rfb, i == 20 ? true : null));
        Assert.True(File.Exists(keep));
        Assert.True(dir.Files.Length > 1);
        Assert.True(dir.Files.Sum(f => new FileInfo(f).Length) <= 1200);
        var summary = dir.ReadOne();
        Assert.True(summary.MissingStart);
        Assert.True(summary.Complete);
        Assert.Equal(meta, summary.Meta);
        Assert.Equal(20000, summary.Last.ElapsedMs);
    }

    [Fact]
    public void RotationSkipsAnOpenSegmentAndDeletesClosedSegmentsByModificationTime()
    {
        using var dir = new MetricsDirectoryFixture();
        var meta = new MetricsMeta(2, Guid.NewGuid(), DateTimeOffset.UnixEpoch, "v2", Guid.NewGuid(), "OS");
        string Segment(string name, int day)
        {
            string path = Path.Combine(dir.Path, $"session-{name}.jsonl");
            File.WriteAllBytes(path, new byte[400]);
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(day));
            return path;
        }
        var newest = Segment("a", 4);
        var older = Segment("b", 3);
        var oldest = Segment("z", 2);
        var active = Segment("active", 1);
        using var otherViewer = File.Open(active, FileMode.Open, FileAccess.Write, FileShare.Read);
        using var writer = new MetricsSegmentWriter(dir.Path, meta, segmentBytes: 400, budgetBytes: 1200);
        writer.Write(new(meta.Utc, 0, 0, PresentationPath.None));
        Assert.True(File.Exists(active));
        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(older));
        Assert.True(File.Exists(newest));

        for (int i = 1; i <= 8; i++)
            writer.Write(new(meta.Utc.AddSeconds(i), i * 1000, 1000, PresentationPath.Rfb));
        Assert.True(File.Exists(active));
        Assert.False(File.Exists(newest));
        string last = Directory.GetFiles(dir.Path, $"session-*-{meta.SessionId:N}-*.jsonl").Order().Last();
        Assert.True(int.Parse(Path.GetFileNameWithoutExtension(last)[^4..]) >= 2);
        using var live = new FileStream(last, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(live);
        Assert.Contains("\"elapsedMs\":8000", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(1250)]
    [InlineData(25)]
    public void ReportUsesNearestRankAcrossRetainedIntervalsAndExcludesPartialFpsFromPeak(int finalMs)
    {
        var session = new MetricsSummary(new(2, Guid.NewGuid(), DateTimeOffset.UnixEpoch, "test", Guid.NewGuid(), "OS"));
        void Add(double rtt, int frames, bool final) => session.Samples.Add(new(DateTimeOffset.UnixEpoch,
            final ? 1250 + finalMs : 1250, final ? finalMs : 1250,
            PresentationPath.Hevc, final ? true : null, rtt, Video: new(Interval: new(60, 60, frames)),
            Audio: new(Interval: new(BufferedP50Ms: rtt), Totals: new(Underruns: 0))));
        Add(10, 30, false);
        Add(50, 100, true);
        string report = MetricsFormatter.Format(session);
        Assert.Contains("p50 10.00 ms, p95 50.00 ms", report);
        Assert.Contains("10 ms buffered p50", report);
        Assert.Contains("Peak HEVC presentation rate 24.00 frames/s", report);
    }

    [Fact]
    public void FullSampleMatchesGoldenJson()
    {
        var sample = new MetricsSample(DateTimeOffset.UnixEpoch, 1200, 200, PresentationPath.Hevc, true, 1.25,
            new(new(3840, 2160), new(1920, 1080), new(1280, 720)), new("Failed", "RecoveryTimeout"),
            new(new("software", "NVDEC"), new(7, 6, 2, 3.1, 4.2, 5.3),
                new(6, 7, 8, 9, 10, 11, 12, 13, 1, 2, 3, 4, 5), new(1.1, 1200, 2.2, 3.3, 4.4)),
            new(new(20, false, "Resampling", 3.5), new(1.1, 2.2, 3.3, 4.4),
                new(1, 2, 3, 4, 5, 6.1, 7, 8.2, 9.3, 10, 11, 12)), new(1, 1024, 2.2, 3.3),
            new(new(new(1, 2, 3, 4), new(5, 6, 7, 8))));
        const string golden = """
            {"kind":"sample","utc":"1970-01-01T00:00:00+00:00","elapsedMs":1200,"intervalMs":200,"final":true,"path":"hevc","tcpRttMs":1.25,
             "display":{"backing":{"width":3840,"height":2160},"input":{"width":1920,"height":1080},"hevcCanvas":{"width":1280,"height":720}},
             "media":{"state":"Failed","endReason":"RecoveryTimeout"},
             "video":{"decoder":{"backend":"software","fallbackReason":"NVDEC"},
                      "interval":{"mbps":3.1,"decodedStrips":7,"presentedStrips":6,"presentedFrames":2,"decodeP95Ms":4.2,"presentP95Ms":5.3},
                      "totals":{"rtpBytes":1,"receivedPackets":2,"expectedPackets":3,"missingPackets":4,"reorderedPackets":5,"rtcpReceived":6,"rtcpSent":7,"pictureAcksSent":8,"authFailures":9,"queueOverflows":10,"recoveryAttempts":11,"completedRecoveries":12,"refreshRequestsSent":13},
                      "link":{"maxJitterMs":1.1,"reportedRateKbps":1200,"reportedQueueMs":2.2,"lastPacketAgeMs":3.3,"rateSampleAgeMs":4.4}},
             "audio":{"device":{"streamLatencyMs":20,"lowLatency":false,"lowLatencyUnavailableReason":"Resampling","endpointMs":3.5},
                      "interval":{"reorderWaitP95Ms":1.1,"packetToQueueP95Ms":2.2,"bufferedP50Ms":3.3,"bufferedP95Ms":4.4},
                      "totals":{"gapPackets":1,"latePackets":2,"queueDrops":3,"decodeFailures":4,"underruns":5,"concealedMs":6.1,"catchUpCuts":7,"cutMs":8.2,"overflowMs":9.3,"receiveErrors":10,"socketReopens":11,"lastSocketError":12}},
             "rfb":{"paintedUpdates":1,"bytes":1024,"mbps":2.2,"requestToFirstByteP95Ms":3.3},
             "input":{"wheel":{"mouse":{"events":1,"horizontalEvents":2,"horizontalDelta":3,"steps":4},"touchpad":{"events":5,"horizontalEvents":6,"horizontalDelta":7,"steps":8}}}}
            """;
        var row = JsonSerializer.SerializeToElement(sample, MetricsJson.Default.MetricsSample);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(golden), JsonNode.Parse(row.GetRawText())));
        AssertFields(row, MetricsJson.Default.MetricsSample, "kind utc elapsedMs intervalMs path final tcpRttMs display media video audio rfb input");
        var meta = new MetricsMeta(2, Guid.NewGuid(), DateTimeOffset.UnixEpoch, "v2", Guid.NewGuid(), "OS", "GPU");
        AssertFields(JsonSerializer.SerializeToElement(meta, MetricsJson.Default.MetricsMeta), MetricsJson.Default.MetricsMeta,
            "kind schema sessionId utc appVersion buildId os gpuAdapter");
        Assert.Equal(sample, JsonSerializer.Deserialize(golden, MetricsJson.Default.MetricsSample));
    }

    private static void AssertFields(JsonElement record, JsonTypeInfo schema, string allowed)
    {
        var expected = allowed.Split(' ').Order().ToArray();
        Assert.Equal(expected, schema.Properties.Select(p => p.Name).Order());
        Assert.Equal(expected, record.EnumerateObject().Select(p => p.Name).Order());
        foreach (string field in new[] { "host", "hostname", "user", "username", "password", "clipboard" })
            Assert.DoesNotContain($"\"{field}\":", record.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }
}
