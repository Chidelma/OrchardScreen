using OrchardScreen.Windows.Audio;

namespace OrchardScreen.Windows.Tests;

public class PlaybackHistoryTests
{
    [Fact]
    public void FormatChangesKeepTotalsAtTheirOriginalRateAndDrainEachQueueSampleOnce()
    {
        var history = new PlaybackHistory();
        Assert.Null(history.TakeSnapshot(null));
        var stereo = new PcmPlaybackBuffer(48000, 2);
        stereo.Write(new short[6 * 480 * 2]);
        stereo.Read(new byte[480 * 4]); // Cut 40 ms, then play 10 ms.
        Assert.Equal([60d], history.TakeSnapshot(stereo)!.QueueSamples);
        stereo.Read(new byte[720 * 4]); // Conceal the last 5 ms.
        history.Retire(stereo);

        var mono = new PcmPlaybackBuffer(24000, 1);
        mono.Write(new short[240]);
        mono.Read(new byte[720 * 2]); // Conceal 20 ms at the new rate.
        var active = history.TakeSnapshot(mono, 3.5, 10, true)!;
        Assert.Equal((2L, 25d, 1L, 40d), (active.Underruns, active.ConcealedMs, active.CatchUpCuts, active.CutMs));
        Assert.Equal([10d, 10d], active.QueueSamples);
        Assert.Equal((3.5, 10, true), (active.EndpointMs, active.DeviceLatencyMs, active.LowLatency));

        mono.Read(new byte[240 * 2]);
        history.Retire(mono);
        var final = history.TakeSnapshot(null)!;
        Assert.Equal((2L, 35d, 1L, 40d), (final.Underruns, final.ConcealedMs, final.CatchUpCuts, final.CutMs));
        Assert.Equal([0d], final.QueueSamples);
        Assert.Empty(history.TakeSnapshot(null)!.QueueSamples);
        Assert.Null(final.EndpointMs);
        Assert.Null(final.DeviceLatencyMs);
        Assert.Null(final.LowLatency);
    }

    [Fact]
    public void RetiredOverflowCarriesForwardAndMergedQueueSamplesStayCapped()
    {
        var history = new PlaybackHistory();
        var first = new PcmPlaybackBuffer(48000, 2);
        first.Write(new short[2 * 5280]); // 110 ms into a 100 ms ring
        for (int i = 0; i < 600; i++) first.Read(new byte[4]);
        history.Retire(first);
        var second = new PcmPlaybackBuffer(48000, 2);
        for (int i = 0; i < 600; i++) second.Read(new byte[4]);
        var snapshot = history.TakeSnapshot(second)!;
        Assert.Equal(10, snapshot.OverflowMs);
        Assert.Equal(PcmPlaybackBuffer.MaxQueueSamples, snapshot.QueueSamples.Count);
    }
}
