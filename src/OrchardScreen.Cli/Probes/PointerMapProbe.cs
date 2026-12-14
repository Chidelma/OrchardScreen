using System.Diagnostics;
using System.Runtime.InteropServices;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

/// <summary>Moves the Mac's pointer to raw wire pixels and reads where it lands, first with every display
/// combined and then after SetDisplayMessage selects each display. Moves only; restores the pointer.</summary>
internal static class PointerMapProbe
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(double X, double Y);

    [DllImport(CoreGraphics)] private static extern nint CGEventCreate(nint source);
    [DllImport(CoreGraphics)] private static extern Point CGEventGetLocation(nint e);
    [DllImport(CoreGraphics)] private static extern int CGWarpMouseCursorPosition(Point point);
    [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGEventSourceButtonState(int state, uint button);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint value);

    private static Point Location()
    {
        nint e = CGEventCreate(0);
        if (e == 0) throw new IOException("Could not read the local pointer.");
        try { return CGEventGetLocation(e); }
        finally { CFRelease(e); }
    }

    internal static async Task Run(RfbSession session, IReadOnlyList<(int X, int Y)> points, CancellationToken ct)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using (var startup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            // A combined framebuffer of mixed-scale displays has areas the Mac never paints, so wait for the layout only.
            while (session.DesktopLayout.Displays.Count == 0) await session.ReadMessageAsync(startup.Token);
        }
        async Task ReadLoop()
        {
            while (true) await session.ReadMessageAsync(reading.Token).ConfigureAwait(false);
        }
        var reader = ReadLoop();
        try
        {
            await Probe(session, async move =>
            {
                var layout = session.DesktopLayout;
                if (layout.HasMultipleDisplays)
                {
                    if (await ConfirmSelection(session, null, ct) is not { } combined) return;
                    layout = combined;
                }
                await Map(move, layout, points, "combined", ct);
                foreach (var display in layout.Displays)
                {
                    if (await ConfirmSelection(session, display.Id, ct) is not { } selected) return;
                    await Map(move, selected, points, $"display {display.Id}", ct);
                }
                await ConfirmSelection(session, null, ct);
            }, ct);
        }
        finally
        {
            await reading.CancelAsync();
            try { await reader; }
            catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
    }

    internal static async Task<DisplayLayout?> ConfirmSelection(RfbSession session, uint? id, CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var reply = new TaskCompletionSource<DisplayLayout>(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.SelectDisplayAsync(!id.HasValue, id ?? 0, ct, reply);
        try
        {
            var layout = await reply.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(3), ct);
            if (layout.SelectedDisplayId == id) return layout;
        }
        catch (TimeoutException) { }
        Console.WriteLine($"Measurement invalid: no matching layout reply for {id?.ToString() ?? "combined"}.");
        return null;
    }

    /// <summary>Maps the points once on a session whose messages someone else reads, such as a media probe.</summary>
    internal static Task RunCombined(RfbSession session, IReadOnlyList<(int X, int Y)> points, CancellationToken ct) =>
        Probe(session, move => Map(move, session.DesktopLayout, points, "combined", ct), ct);

    /// <summary>Moves the pointer two wire pixels right per step at the given rate along row y, printing each send's
    /// Unix time in milliseconds so a local poller can match arrivals.</summary>
    internal static Task RunRate(RfbSession session, int hz, int count, (int X, int Y) start, CancellationToken ct) =>
        Probe(session, async move =>
        {
            var clock = Stopwatch.StartNew();
            var lines = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                var due = TimeSpan.FromSeconds((double)i / hz);
                while (clock.Elapsed < due) { if (due - clock.Elapsed > TimeSpan.FromMilliseconds(2)) await Task.Delay(1, ct); }
                await move(start.X + 2 * i, start.Y);
                lines.Add($"sent {(DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds:F3} {start.X + 2 * i} {start.Y}");
            }
            await Task.Delay(1000, ct);
            foreach (var line in lines) Console.WriteLine(line);
        }, ct);

    private static Task Probe(RfbSession session, Func<Func<int, int, ValueTask>, Task> measure, CancellationToken ct)
    {
        async Task Check()
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5), ct);
            Console.WriteLine($"Desktop idle for {await LiveSafety.RequireMacIdleAsync(ct):F1}s before probing");
            if (Enumerable.Range(0, 7).Any(b => CGEventSourceButtonState(0, (uint)b)))
                throw new IOException("Pointer map probe requires released mouse buttons.");
        }
        var wire = new PresentationRegion(new(0, 0, 65535, 65535), 65535, 65535);
        return WithPointerRestore(Check, Location, original => CGWarpMouseCursorPosition(original), moved =>
            measure(async (x, y) =>
            {
                await session.SendPointerAsync(x, y, PointerButtons.None, ct, wire);
                moved();
            }));
    }

    internal static async Task WithPointerRestore(Func<Task> check, Func<Point> location, Action<Point> restore,
        Func<Action, Task> measure)
    {
        await check();
        var original = location();
        bool moved = false;
        try { await measure(() => moved = true); }
        finally
        {
            if (moved)
            {
                if (location() != original) restore(original);
                Console.WriteLine($"Pointer restored={location()}");
            }
        }
    }

    private static async Task Map(Func<int, int, ValueTask> move, DisplayLayout layout, IReadOnlyList<(int X, int Y)> points,
        string mode, CancellationToken token)
    {
        Console.WriteLine($"{mode}: framebuffer {layout.Width}x{layout.Height} logical {layout.LogicalWidth}x{layout.LogicalHeight}");
        foreach (var (x, y) in points)
        {
            await move(x, y);
            var sent = Stopwatch.StartNew();
            while (sent.ElapsedMilliseconds < 400) await Task.Delay(20, token);
            Console.WriteLine($"  wire ({x},{y}) -> global {Location()}");
        }
    }
}
