using System.Diagnostics;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

// Prints one line per second of framebuffer updates, then a summary, so a scroll or a window drag
// on the Mac shows where each update's time goes: waiting for the server, receiving, or decoding.
internal static class UpdateWatch
{
    internal static async Task Run(RfbSession session, TimeSpan duration, CancellationToken ct)
    {
        var second = new List<UpdateStats>();
        var all = new List<UpdateStats>();
        session.UpdateMeasured += second.Add;
        Console.WriteLine("  t  upd/s  painted  MB/s  Mpx/s  copy Mpx/s  latency avg/max ms  busy avg/max ms  decode avg ms");
        var clock = Stopwatch.StartNew();
        int printed = 0;
        while (clock.Elapsed < duration)
        {
            await session.ReadMessageAsync(ct);
            if (clock.Elapsed.TotalSeconds < printed + 1) continue;
            printed++;
            Print($"{printed,3}", second, 1);
            all.AddRange(second);
            second.Clear();
        }
        all.AddRange(second);
        Print("all", all, clock.Elapsed.TotalSeconds);
    }

    private static void Print(string label, List<UpdateStats> updates, double seconds)
    {
        if (updates.Count == 0)
        {
            Console.WriteLine($"{label}      0");
            return;
        }
        static double Ms(TimeSpan t) => t.TotalMilliseconds;
        int painted = updates.Count(u => u.Pixels + u.Copied > 0);
        Console.WriteLine($"{label}  {updates.Count / seconds,5:F1}  {painted / seconds,7:F1}  " +
            $"{updates.Sum(u => u.Bytes) / seconds / 1e6,4:F1}  {updates.Sum(u => u.Pixels) / seconds / 1e6,5:F1}  " +
            $"{updates.Sum(u => u.Copied) / seconds / 1e6,10:F1}  " +
            $"{updates.Average(u => Ms(u.Latency)),9:F1}/{updates.Max(u => Ms(u.Latency)),-8:F1}  " +
            $"{updates.Average(u => Ms(u.Busy)),7:F1}/{updates.Max(u => Ms(u.Busy)),-7:F1}  " +
            $"{updates.Average(u => Ms(u.Decode)),12:F1}");
    }
}
