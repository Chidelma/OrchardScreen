namespace OrchardScreen.Viewer.Diagnostics;

internal sealed class MetricsSummary(MetricsMeta meta)
{
    internal MetricsMeta Meta { get; set; } = meta;
    internal List<MetricsSample> Samples { get; } = [];
    internal MetricsSample Last => Samples[^1];
    internal DateTimeOffset Started => Meta.Utc;
    internal bool Complete => Samples.Count > 0 && Last.Final == true;
    internal bool MissingStart => Samples.Count > 0 && Samples[0].ElapsedMs - Samples[0].IntervalMs > 1;

    internal double Duration(PresentationPath path) => Samples.Where(s => s.Path == path).Sum(s => s.IntervalMs) / 1000;
    internal static double? Fps(MetricsSample row) => row.IntervalMs > 0
        ? row.Video?.Interval?.PresentedFrames * 1000 / row.IntervalMs : null;

    internal double? Percentile(Func<MetricsSample, double?> select, int percent) =>
        new Samples(Samples.Select(select).OfType<double>().ToList()).Percentile(percent);

    internal MetricsSample? Slowest(Func<MetricsSample, double?> select) =>
        Samples.Where(s => select(s).HasValue).MaxBy(select);

    internal WheelCounts Wheel(bool touchpad)
    {
        WheelCounts total = default;
        foreach (var row in Samples)
        {
            var counts = touchpad ? row.Input?.Wheel.Touchpad : row.Input?.Wheel.Mouse;
            if (counts is { } c) total = new(total.Events + c.Events, total.HorizontalEvents + c.HorizontalEvents,
                total.HorizontalDelta + c.HorizontalDelta, total.Steps + c.Steps);
        }
        return total;
    }
}
