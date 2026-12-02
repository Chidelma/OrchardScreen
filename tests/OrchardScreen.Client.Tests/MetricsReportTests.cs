using OrchardScreen.Cli;

namespace OrchardScreen.Client.Tests;

public class MetricsReportTests
{
    [Fact]
    public void CombinesSegmentsUsingTheLatestGapCountAndReportsPartialRows()
    {
        var dir = Directory.CreateTempSubdirectory("orchardscreen-metrics-");
        try
        {
            const string id = "00112233-4455-6677-8899-aabbccddeeff";
            File.WriteAllLines(Path.Combine(dir.FullName, "session-part2.jsonl"),
                [$$"""{"schema":1,"sessionId":"{{id}}","utc":"2026-01-01T00:00:02Z","elapsedMs":2000,"intervalMs":1000,"path":"rfb","expectedPackets":11,"missingPackets":0,"reorderedPackets":1,"recoveryAttempts":2,"completedRecoveries":1,"refreshRequestsSent":3,"tcpRttMs":6,"rfbPaintedUpdates":2,"rfbRequestToFirstByteP95Ms":32}""", "{"]);
            File.WriteAllLines(Path.Combine(dir.FullName, "session-part1.jsonl"),
                [$$"""{"schema":1,"sessionId":"{{id}}","utc":"2026-01-01T00:00:01Z","elapsedMs":1000,"intervalMs":1000,"path":"hevc","expectedPackets":11,"missingPackets":1,"tcpRttMs":4,"videoMbps":12,"packetToPresentP95Ms":8}"""]);

            using var output = new StringWriter();
            MetricsReport.Write(dir.FullName, output);
            string report = output.ToString();
            Assert.Contains("HEVC 1.0s, RFB 1.0s", report);
            Assert.Contains("median 4.00 ms, p95 6.00 ms", report);
            Assert.Contains("peak 12.00 Mbit/s, latest gaps 0/11", report);
            Assert.Contains("HEVC recovery: 1/2 completed, 3 keyframe requests sent", report);
            Assert.DoesNotContain("frames/s", report); // Older sessions only recorded strip counts.
            Assert.DoesNotContain("HEVC canvas", report);
            Assert.DoesNotContain("  Audio ", report);
            Assert.Contains("first byte: 32.00 ms", report);
            Assert.Contains("Skipped 1", report);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ReportsFramebufferAndLastPresentedHevcCanvasAfterFallback()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"schema":1,"sessionId":"00112233-4455-6677-8899-aabbccddeeff","path":"rfb","backingWidth":1920,"backingHeight":1080,"inputWidth":3840,"inputHeight":2160,"lastHevcCanvasWidth":3840,"lastHevcCanvasHeight":2160}
                """);
            using var output = new StringWriter();
            MetricsReport.Write(path, output);
            string report = output.ToString();
            Assert.Contains("Remote framebuffer 1920x1080", report);
            Assert.Contains("Pointer coordinate space 3840x2160", report);
            Assert.Contains("Last presented HEVC canvas 3840x2160", report);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(30, "24.00")]
    [InlineData(0, "0.00")]
    public void PeakHevcFrameRateUsesTheDurationOfFullSamples(int frames, string fps)
    {
        string path = Path.GetTempFileName();
        try
        {
            const string id = "00112233-4455-6677-8899-aabbccddeeff";
            File.WriteAllLines(path,
                [$$"""{"schema":1,"sessionId":"{{id}}","path":"hevc","intervalMs":1250,"hevcPresentedFrames":{{frames}},"presentedStrips":90}""",
                 $$"""{"schema":1,"sessionId":"{{id}}","path":"hevc","intervalMs":10,"final":true,"hevcPresentedFrames":2}"""]);
            using var output = new StringWriter();
            MetricsReport.Write(path, output);
            Assert.Contains($"Peak HEVC presentation rate {fps} frames/s", output.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AudioReportUsesFinalCountersAndMediansOfObservedIntervals()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, [
                """{"schema":1,"sessionId":"00112233-4455-6677-8899-aabbccddeeff","elapsedMs":3000,"audioGapPackets":8,"audioLatePackets":3,"audioQueueDrops":2,"audioDecodeFailures":1,"audioUnderruns":7,"audioConcealedMs":23.6,"audioCatchUpCuts":4,"audioCutMs":55.2,"audioOverflowMs":20,"final":true}""",
                """{"schema":1,"sessionId":"00112233-4455-6677-8899-aabbccddeeff","elapsedMs":1000,"audioGapPackets":2,"audioUnderruns":1,"audioReorderWaitP95Ms":0,"audioPacketToQueueP95Ms":10,"audioBufferedMedianMs":20,"audioBufferedP95Ms":40,"audioEndpointMs":4,"audioDeviceLatencyMs":10,"audioLowLatency":true}""",
                """{"schema":1,"sessionId":"00112233-4455-6677-8899-aabbccddeeff","elapsedMs":2000,"audioReorderWaitP95Ms":6,"audioPacketToQueueP95Ms":20,"audioEndpointMs":8}""",
            ]);
            using var output = new StringWriter();
            MetricsReport.Write(path, output);
            string[] lines = output.ToString().Split(Environment.NewLine);
            Assert.Contains("  Audio losses: 8 gap packets, 3 late, 2 queue drops, 1 decode failures, 20 ms PCM overflow", lines);
            Assert.Contains("  Audio playback: 7 underruns (24 ms concealed), 4 catch-up cuts (55 ms skipped)", lines);
            Assert.Contains("  Audio latency, median of interval values: reorder wait p95 3.0 ms, packet to queue p95 15.0 ms, buffered median 20.0 ms, buffered p95 40.0 ms, endpoint 6.0 ms (stream latency 10 ms, low-latency)", lines);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AudioReportOmitsIndividualStagesWithoutObservations()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"schema":1,"sessionId":"00112233-4455-6677-8899-aabbccddeeff","audioDecodeFailures":2,"audioReorderWaitP95Ms":0}
                """);
            using var output = new StringWriter();
            MetricsReport.Write(path, output);
            string[] lines = output.ToString().Split(Environment.NewLine);
            Assert.Contains("  Audio losses: 2 decode failures", lines);
            Assert.DoesNotContain(lines, line => line.StartsWith("  Audio playback"));
            Assert.Contains("  Audio latency, median of interval values: reorder wait p95 0.0 ms", lines);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReportsQueueOverflowsAndDecoderBackend()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, [
                """{"schema":1,"sessionId":"00112233-4455-6677-8899-aabbccddeeff","utc":"2026-01-01T00:00:01Z","path":"hevc","decoderBackend":"nvdec"}""",
                """{"schema":1,"sessionId":"11112233-4455-6677-8899-aabbccddeeff","utc":"2026-01-01T00:00:02Z","path":"hevc","recoveryAttempts":2,"completedRecoveries":2,"refreshRequestsSent":2,"videoOverflows":3,"decoderBackend":"software","decoderFallbackReason":"CUDA device unavailable (-19)"}""",
            ]);
            using var output = new StringWriter();
            MetricsReport.Write(path, output);
            string report = output.ToString();
            Assert.Contains("HEVC decoder: nvdec" + Environment.NewLine, report);
            Assert.Contains("HEVC decoder: software (CUDA device unavailable (-19))", report);
            Assert.Contains("HEVC recovery: 2/2 completed, 2 keyframe requests sent, 3 queue overflows", report);
        }
        finally { File.Delete(path); }
    }
}
