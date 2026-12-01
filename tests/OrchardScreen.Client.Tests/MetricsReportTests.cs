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
