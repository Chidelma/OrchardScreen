using System.Diagnostics;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Diagnostics;
using OrchardScreen.Viewer.Input;

namespace OrchardScreen.Viewer.Tests;

public class PerfTests
{
    private static long Tick(int ms) => Stopwatch.Frequency * ms / 1000;
    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void UpdatesUseNearestRankAndKeepCopyOnlyAndMetadataUpdates()
    {
        var perf = new PerfCounters();
        for (int i = 20; i >= 1; i--)
            perf.Update(new(Ms(i), Ms(2 * i), Ms(1), Ms(3), 10, i == 1 ? 32 : 0, i == 2 ? 64 : 0, 1));
        var row = perf.Take();
        Assert.Equal((20, 2, 200L, 32L, 64L), (row.Updates, row.Painted, row.Bytes, row.Pixels, row.Copied));
        Assert.Equal(10, row.Latency.Percentile(50));
        Assert.Equal(19, row.Latency.Percentile(95));
        Assert.Equal(20, row.Latency.Percentile(100));
        Assert.Equal(21, row.Busy.Mean);
        Assert.Equal(40, row.Busy.Max);
        Assert.Equal(1, row.Decode.Mean);
        Assert.Equal(3, row.Deliver.Max);
        Assert.Null(perf.Take().Latency.Percentile(95));
    }

    [Fact]
    public void FirstPresentWithStrictlyLaterPixelArrivalCanEchoSeveralKeysAcrossIntervals()
    {
        var perf = new PerfCounters();
        void Key(uint symbol, bool down, int ms) => perf.Written(InputMessage.Key(symbol, down), Tick(ms));
        Key(0xffe1, true, 1); // Shift
        Key('a', true, 2);
        Key('a', false, 3);
        Key(0x01004e2d, true, 5);
        Key(0xff51, true, 6); // Left arrow
        perf.Presented([new(Tick(7), Tick(2)), new(Tick(8), 0)], Tick(10), Tick(11));
        Assert.Equal(0, perf.Take().Echo.Count);

        Key('b', true, 15);
        perf.Presented([new(Tick(13), Tick(9)), new(Tick(16), Tick(15))], Tick(20), Tick(23));
        var row = perf.Take();
        Assert.Equal(2, row.Echo.Count);
        Assert.Equal(15, row.Echo.Percentile(50));
        Assert.Equal(18, row.Echo.Percentile(95));
        Assert.Equal(2, row.Batches.Mean);
        Assert.Equal(4, row.QueueDelay.Percentile(50));
        Assert.Equal(7, row.QueueDelay.Percentile(100));
        Assert.Equal(3, row.Present.Max);

        perf.Presented([], Tick(25), Tick(26));
        perf.Presented([new(Tick(27), Tick(22))], Tick(30), Tick(31));
        row = perf.Take();
        Assert.Equal(1, row.Echo.Count);
        Assert.Equal(15, row.Echo.Percentile(100));
        Assert.Equal(2, row.Present.Count);
        Assert.Equal(0.5, row.Batches.Mean);
    }

    [Fact]
    public async Task WheelGesturesKeepDeviceAndFirstEventThroughQueueBacklog()
    {
        var perf = new PerfCounters();
        var queue = new InputQueue();
        var first = perf.Wheel(touchpad: true, horizontal: false, -30, Tick(10));
        var mouse = perf.Wheel(touchpad: false, horizontal: false, 240, Tick(15));
        var same = perf.Wheel(touchpad: true, horizontal: true, -90, Tick(210)); // exactly 200 ms
        Assert.Same(first, same);
        queue.Add(InputMessage.Wheel(1, 1, 0, new(0, 6, ScrollUnit.Lines), mouse));
        queue.Add(InputMessage.Wheel(1, 1, 0, new(-22, 0, ScrollUnit.Pixels), same));
        perf.Wheel(touchpad: false, horizontal: true, 120, Tick(300));
        var next = perf.Wheel(touchpad: true, horizontal: true, 60, Tick(411));
        Assert.NotSame(same, next);
        var row = perf.Take();
        Assert.Equal((3, -60L, 0), (row.Wheels[1].Events, row.Wheels[1].Delta, row.Wheels[1].WrittenEvents));
        string[] Fields(bool header) => row.Format(0, default, header).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cells = Fields(header: true).Zip(Fields(header: false)).ToDictionary();
        Assert.Equal(("2", "360", "1", "120"), (cells["mEvt"], cells["mDelta"], cells["mHEvt"], cells["mHDelta"]));
        Assert.Equal(("3", "-60", "2", "-30"), (cells["tpEvt"], cells["tpDelta"], cells["tpHEvt"], cells["tpHDelta"]));

        for (int i = 0; i < 2; i++) perf.Written(await queue.Next(), Tick(420 + i));
        row = perf.Take();
        Assert.Equal(1, row.Wheels[0].WrittenEvents);
        Assert.Equal(1, row.Wheels[1].WrittenEvents);
        Assert.Equal(1, row.Wheels[0].FirstStep.Count);
        Assert.Equal(405, row.Wheels[0].FirstStep.Percentile(50));
        Assert.Equal(411, row.Wheels[1].FirstStep.Percentile(100));
        Assert.Equal(2, row.Send.Count);
    }

    [Fact]
    public async Task OnlySurvivingMoveIsTimedAndPendingHighWaterCarriesAcrossTick()
    {
        var perf = new PerfCounters();
        var queue = new InputQueue(measure: true);
        queue.Add(InputMessage.Pointer(1, 2, 0, true));
        queue.Add(InputMessage.Pointer(3, 4, 0, true));
        var move = await queue.Next();
        Assert.True(move.Enqueued > 0);
        perf.Written(move, move.Enqueued + Tick(12));
        perf.Pending(3, 123);
        perf.Uploaded(400);
        perf.Ready(Tick(3));
        var row = perf.Take();
        Assert.Equal((1, 1), (row.Moves, row.Send.Count));
        Assert.Equal(12, row.Send.Mean);
        Assert.Equal(400, row.UploadBytes);
        Assert.Equal(3, row.Ready.Mean);
        perf.Pending(0, 0);
        row = perf.Take();
        Assert.Equal((3, 123L), (row.PendingMax, row.PendingBytesMax));
        Assert.Equal(0, perf.Take().PendingBytesMax);
    }

    [Fact]
    public async Task IdleTimerWritesRowsAndNewConnectionReplacesPreviousLog()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "perf.log");
            var errors = new List<string>();
            using var previous = new PerfLog(path, 800, 600, 60, errors.Add);
            previous.Counters.Pending(9, 999);
            using var current = new PerfLog(path, 1024, 768, 120, errors.Add);
            current.Adapter = "GPU 測試";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string[] lines;
            do
            {
                await Task.Delay(50, deadline.Token);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                lines = (await reader.ReadToEndAsync(deadline.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            } while (lines.Length < 3);
            Assert.Empty(errors);
            Assert.Contains("framebuffer=1024x768 refresh=120Hz adapter=\"GPU 測試\"", lines[0]);
            string[] Fields(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var names = Fields(lines[1]);
            var values = Fields(lines[2]);
            Assert.Equal(names.Length, values.Length);
            var cells = names.Zip(values).ToDictionary();
            Assert.Equal("0", cells["upd"]);
            Assert.Equal("0", cells["pendMax"]);
            Assert.Equal("-", cells["echo50"]);
        }
        finally { dir.Delete(recursive: true); }
    }
}
