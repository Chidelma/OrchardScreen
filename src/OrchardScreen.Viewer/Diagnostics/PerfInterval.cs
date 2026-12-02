using System.Globalization;

namespace OrchardScreen.Viewer.Diagnostics;

internal struct Moments
{
    public int Count { get; private set; }
    private double total, max;
    public readonly double? Mean => Count == 0 ? null : total / Count;
    public readonly double? Max => Count == 0 ? null : max;

    public void Add(double value)
    {
        max = Count == 0 ? value : Math.Max(max, value);
        total += value;
        Count++;
    }
}

// Nearest rank. Only the timer reads percentiles, after detaching the interval from the producers.
internal sealed class Samples(List<double> values)
{
    public Samples() : this([]) { }
    private bool sorted;
    public int Count => values.Count;

    public void Add(double value)
    {
        values.Add(value);
        sorted = false;
    }

    public double? Percentile(int percent)
    {
        if (Count == 0) return null;
        if (!sorted) values.Sort();
        sorted = true;
        return values[(int)(((long)Count * percent + 99) / 100) - 1];
    }
}

internal readonly record struct PerfGc(int Gen0, int Gen1, int Gen2, long Allocated, TimeSpan Paused)
{
    public static PerfGc Read() => new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
        GC.GetTotalAllocatedBytes(precise: true), GC.GetTotalPauseDuration());

    public static PerfGc operator -(PerfGc end, PerfGc start) => new(end.Gen0 - start.Gen0,
        end.Gen1 - start.Gen1, end.Gen2 - start.Gen2, end.Allocated - start.Allocated, end.Paused - start.Paused);
}

internal sealed class WheelInterval
{
    public int Events, WrittenEvents, HorizontalEvents;
    public long Delta, HorizontalDelta;
    public readonly Samples FirstStep = new();
}

internal sealed class PerfInterval
{
    public int Updates, Painted, PendingMax, Moves;
    public long Bytes, Pixels, Copied, UploadBytes, PendingBytesMax;
    public Moments Busy, Decode, Deliver, Batches, Present, Ready, Send;
    public readonly Samples Latency = new(), QueueDelay = new(), Echo = new();
    public readonly WheelInterval[] Wheels = [new(), new()];

    public string Format(double elapsedSeconds, PerfGc gc, bool header = false)
    {
        var fields = new List<string>();
        void Field(string name, double? value, int decimals = 0)
        {
            string cell = header ? name : value?.ToString($"F{decimals}", CultureInfo.InvariantCulture) ?? "-";
            fields.Add(cell.PadLeft(Math.Max(name.Length, decimals == 0 ? 5 : 7)));
        }

        Field("t_s", elapsedSeconds, 2);
        Field("upd", Updates); Field("paint", Painted);
        Field("MB", Bytes / 1e6, 3); Field("Mpx", Pixels / 1e6, 3); Field("copyMpx", Copied / 1e6, 3);
        Field("lat50", Latency.Percentile(50), 2); Field("lat95", Latency.Percentile(95), 2);
        Field("latMax", Latency.Percentile(100), 2);
        Field("busyAvg", Busy.Mean, 2); Field("busyMax", Busy.Max, 2); Field("decAvg", Decode.Mean, 2);
        Field("delAvg", Deliver.Mean, 2); Field("delMax", Deliver.Max, 2);
        Field("pres", Present.Count); Field("batAvg", Batches.Mean, 2); Field("batMax", Batches.Max);
        Field("uploadB", UploadBytes); Field("q50", QueueDelay.Percentile(50), 2);
        Field("q95", QueueDelay.Percentile(95), 2); Field("qMax", QueueDelay.Percentile(100), 2);
        Field("rdyAvg", Ready.Mean, 2); Field("rdyMax", Ready.Max, 2); Field("presMax", Present.Max, 2);
        Field("pendMax", PendingMax); Field("pendBMax", PendingBytesMax);
        Field("echoN", Echo.Count); Field("echo50", Echo.Percentile(50), 2);
        Field("echo95", Echo.Percentile(95), 2); Field("echoMax", Echo.Percentile(100), 2);
        for (int i = 0; i < Wheels.Length; i++)
        {
            string prefix = i == 0 ? "m" : "tp";
            var wheel = Wheels[i];
            Field(prefix + "Evt", wheel.Events); Field(prefix + "Delta", wheel.Delta);
            Field(prefix + "Step", wheel.WrittenEvents); Field(prefix + "1st50", wheel.FirstStep.Percentile(50), 2);
            Field(prefix + "1stMax", wheel.FirstStep.Percentile(100), 2);
        }
        Field("move", Moves); Field("sendAvg", Send.Mean, 2); Field("sendMax", Send.Max, 2);
        Field("gen0", gc.Gen0); Field("gen1", gc.Gen1); Field("gen2", gc.Gen2);
        Field("allocB", gc.Allocated); Field("gcMs", gc.Paused.TotalMilliseconds, 2);
        Field("mHEvt", Wheels[0].HorizontalEvents); Field("mHDelta", Wheels[0].HorizontalDelta);
        Field("tpHEvt", Wheels[1].HorizontalEvents); Field("tpHDelta", Wheels[1].HorizontalDelta);
        return string.Join(' ', fields);
    }
}
