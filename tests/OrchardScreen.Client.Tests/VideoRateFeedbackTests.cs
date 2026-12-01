using System.Diagnostics;

namespace OrchardScreen.Client.Tests;

public class VideoRateFeedbackTests
{
    private static long Milliseconds(double value) => (long)Math.Round(value * Stopwatch.Frequency / 1000);

    [Fact]
    public void ReportEchoesFirstPacketOfFrameAcrossStripsAndTimestampWrap()
    {
        var feedback = new VideoRateFeedback(0x12345678);
        Assert.Null(feedback.Build(0));
        feedback.Packet(10, 0xffff_f000, 123, Milliseconds(1000), 500, true);
        feedback.Packet(11, 0xffff_f000, 50000, Milliseconds(1010), 500, true);
        feedback.Packet(10, 0x200, 124, Milliseconds(1192), 500, true); // 4608 ticks at 24 kHz
        feedback.Packet(11, 0xffff_f000, 49999, Milliseconds(1210), 500, true);
        feedback.Packet(11, 0x200, 50001, Milliseconds(1220), 500, true);
        var report = Assert.IsType<byte[]>(feedback.Build(Milliseconds(1250)));
        Assert.Equal(32, report.Length);
        Assert.Equal(0x80cc0007u, Wire.U32(report));
        Assert.Equal(0x12345678u, Wire.U32(report, 4));
        Assert.Equal("RCTL"u8.ToArray(), report[8..12]);
        Assert.Equal(0x85000004u, Wire.U32(report, 12));
        Assert.Equal(2, Wire.U16(report, 16)); // low-precision echoed RTP timestamp
        Assert.Equal(58, Wire.U16(report, 22)); // elapsed since the first packet carrying that timestamp
        Assert.Equal(1280, Wire.U16(report, 24)); // feedback send time in 1/1024 s
        Assert.Equal(0, Wire.U16(report, 26)); // no queue growth
        Assert.Equal(2, Wire.U16(report, 28)); // two packets before the echoed frame
        Assert.Equal(0, Wire.U16(report, 30)); // single-packet pictures provide no capacity sample
    }

    [Theory]
    [InlineData(0.1, 60000)] // 96 Mbps capped by the video profile
    [InlineData(1, 9600)]
    public void CapacityComesFromWireBytesBetweenPacketsAndSurvivesIdle(double spacingMs, int expectedKbps)
    {
        var feedback = new VideoRateFeedback(1);
        for (int i = 0; i < 6; i++)
            feedback.Packet(50, 400, (ulong)i, Milliseconds(200 + i * spacingMs), 1200, i == 5);
        Assert.InRange(Wire.U16(feedback.Build(Milliseconds(210))!, 30), expectedKbps - 8, expectedKbps + 1);
        feedback.Packet(50, 800, 6, Milliseconds(217), 160, true);
        Assert.InRange(Wire.U16(feedback.Build(Milliseconds(5000))!, 30), expectedKbps - 8, expectedKbps + 1);
        Assert.Equal(Milliseconds(200 + 5 * spacingMs), feedback.LastSampleTimestamp);
    }

    [Fact]
    public void DelayedFramesReportQueueGrowthEvenWhenPacketsArriveInFastBursts()
    {
        var feedback = new VideoRateFeedback(1);
        for (int frame = 0; frame < 2; frame++)
            for (int packet = 0; packet < 6; packet++)
                feedback.Packet(1, (uint)(24000 + frame * 480), (ulong)(frame * 6 + packet),
                    Milliseconds(1000 + frame * 80 + packet * 0.1), 1200, packet == 5);
        var report = feedback.Build(Milliseconds(1081))!;
        Assert.InRange(Wire.U16(report, 26), 490, 493); // 60 ms × 8192
        Assert.True(Wire.U16(report, 30) < 60000);

        // Four queued frames arrive in 8 ms, each as interleaved strips.
        for (int frame = 2; frame < 6; frame++)
            for (int i = 0; i < 8; i++)
                feedback.Packet((uint)(i % 2 + 1), (uint)(24000 + frame * 480),
                    (ulong)(12 + 1000 * (i % 2) + (frame - 2) * 4 + i / 2),
                    Milliseconds(1082 + (frame - 2) * 2 + i * 0.1), 1200, i >= 6);
        var drained = feedback.Build(Milliseconds(1110))!;
        Assert.Equal(0, Wire.U16(drained, 26));
        Assert.InRange(Wire.U16(drained, 30), 60000, 60001);
    }

    [Fact]
    public void InterleavedStripsShareTheLinksBandwidth()
    {
        var feedback = new VideoRateFeedback(1);
        for (int i = 0; i < 8; i++)
            feedback.Packet((uint)(i % 2), 400, (ulong)(1000 * (i % 2) + i / 2),
                Milliseconds(200 + i), 1200, i >= 6);
        Assert.InRange(Wire.U16(feedback.Build(Milliseconds(215))!, 30), 9592, 9601);
    }

    [Fact]
    public void FirstFrameAfterSilenceReanchorsTimingIfTheSenderPausedItsClock()
    {
        var feedback = new VideoRateFeedback(2);
        for (int sample = 0; sample < 2; sample++)
            for (int i = 0; i < 6; i++)
                feedback.Packet(10, (uint)(400 + sample * 400), (ulong)(6 * sample + i),
                    Milliseconds(100 + sample * 3000 + i * 0.1), 1200, i == 5);
        var resumed = feedback.Build(Milliseconds(3120))!;
        Assert.Equal(0, Wire.U16(resumed, 26));
        Assert.InRange(Wire.U16(resumed, 30), 60000, 60001);
    }

    [Fact]
    public void SustainedFasterPacketDeliveryCanReachTheProfilesCeiling()
    {
        var feedback = new VideoRateFeedback(3);
        for (int frame = 0; frame < 100; frame++)
            for (int i = 0; i < 6; i++)
                feedback.Packet(10, (uint)(frame * 480), (ulong)(frame * 6 + i),
                    Milliseconds(100 + frame * 20 + i * (frame == 0 ? 1.0 : 0.1)), 1200, i == 5);
        Assert.Equal(60001, Wire.U16(feedback.Build(Milliseconds(2100))!, 30));
    }
}
