using OrchardScreen.Linux;

namespace OrchardScreen.Linux.Tests;

public class PulsePlaybackTests
{
    [Fact(Timeout = 10000)]
    public async Task PlaysAToneThroughTheSoundServer()
    {
        PulsePlayback output;
        try { output = new PulsePlayback(48000, 2, recordQueueDepth: false); }
        catch (Exception error) when (error is DllNotFoundException or InvalidOperationException)
        {
            Assert.Skip($"Requires a PulseAudio or PipeWire server: {error.Message}");
            return;
        }
        using (output)
        {
            Assert.Null(output.EndpointMs);
            var period = new short[480 * 2];
            for (int i = 0; i < 480; i++) period[2 * i] = period[2 * i + 1] = (short)(8000 * Math.Sin(i * 2 * Math.PI / 48));
            for (int packet = 0; packet < 20; packet++)
            {
                output.Write(period);
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.InRange(Assert.IsType<double>(output.EndpointMs), 0, 1000);
        }
    }
}
