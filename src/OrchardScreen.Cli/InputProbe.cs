using System.Diagnostics;
using System.Runtime.InteropServices;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class InputProbe
{
    private const uint ShiftLeft = 0xffe1;
    private const ulong ShiftMask = 1UL << 17;
    private const int CombinedSession = 0;
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(double X, double Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(Point Origin, double Width, double Height);

    [DllImport(CoreGraphics)] private static extern nint CGEventCreate(nint source);
    [DllImport(CoreGraphics)] private static extern Point CGEventGetLocation(nint e);
    [DllImport(CoreGraphics)] private static extern int CGWarpMouseCursorPosition(Point point);
    [DllImport(CoreGraphics)] private static extern nint CGEventCreateKeyboardEvent(nint source, ushort key,
        [MarshalAs(UnmanagedType.I1)] bool down);
    [DllImport(CoreGraphics)] private static extern void CGEventPost(uint tap, nint e);
    [DllImport(CoreGraphics)] private static extern double CGEventSourceSecondsSinceLastEventType(int state, uint type);
    [DllImport(CoreGraphics)] private static extern ulong CGEventSourceFlagsState(int state);
    [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGEventSourceButtonState(int state, uint button);
    [DllImport(CoreGraphics)] private static extern uint CGMainDisplayID();
    [DllImport(CoreGraphics)] private static extern Rect CGDisplayBounds(uint id);
    [DllImport(CoreGraphics)] private static extern int CGGetActiveDisplayList(uint max, nint ids, out uint count);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint value);

    private static Point Location()
    {
        nint e = CGEventCreate(0);
        if (e == 0) throw new IOException("Could not read the local pointer.");
        try { return CGEventGetLocation(e); }
        finally { CFRelease(e); }
    }

    private static void RequireReleasedInput()
    {
        // Shift, Control, Option and Command are bits 17..20 of the Quartz flags.
        if ((CGEventSourceFlagsState(CombinedSession) & (0xfUL << 17)) != 0 ||
            Enumerable.Range(0, 7).Any(b => CGEventSourceButtonState(CombinedSession, (uint)b)))
            throw new IOException("Input probe requires released mouse buttons and modifiers.");
    }

    private static bool ShiftDown() => (CGEventSourceFlagsState(CombinedSession) & ShiftMask) != 0;

    private static async Task<bool> Observe(Func<bool> matches, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        while (!matches())
        {
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(1)) return false;
            await Task.Delay(15, ct);
        }
        return true;
    }

    internal static async Task Run(RfbSession session, CancellationToken ct)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using (var startup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            while (!session.Framebuffer.IsComplete) await session.ReadMessageAsync(startup.Token);
        }

        async Task ReadLoop()
        {
            while (true) await session.ReadMessageAsync(reading.Token).ConfigureAwait(false);
        }

        var reader = ReadLoop();
        try
        {
            // Live Mac: input sent within about 1.8 s of the first frame is dropped.
            await Task.Delay(TimeSpan.FromSeconds(2.5), ct);
            var bounds = CGDisplayBounds(CGMainDisplayID());
            var input = session.InputSize;
            if (CGGetActiveDisplayList(0, 0, out uint count) != 0 || count != 1 ||
                bounds.Origin != default || bounds.Width != input.Width || bounds.Height != input.Height)
                throw new IOException("Input probe requires one display with matching local and remote logical bounds.");
            double idle = CGEventSourceSecondsSinceLastEventType(CombinedSession, uint.MaxValue);
            if (idle < 2) throw new IOException("Input probe stopped because the desktop is receiving other input.");
            Console.WriteLine($"Desktop idle for {idle:F1}s before probing");
            RequireReleasedInput();

            bool pointer = await ProbePointer(session, input, ct);
            ct.ThrowIfCancellationRequested();
            bool keyboard = await ProbeShift(session, ct);
            if (!pointer || !keyboard) throw new IOException("Input probe did not observe both input events.");
        }
        finally
        {
            await reading.CancelAsync();
            try { await reader; }
            catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        }
    }

    private static async Task<bool> ProbePointer(RfbSession session, (int Width, int Height) input, CancellationToken ct)
    {
        var original = Location();
        int x = (int)original.X, y = (int)original.Y;
        if (original.X < 0 || original.Y < 0 || x >= input.Width || y >= input.Height)
            throw new IOException("Original pointer is outside the logical desktop.");
        var target = new Point(x < input.Width / 2 ? x + 12 : x - 12, y);
        Console.WriteLine($"Pointer original={original} target={target}");
        try
        {
            await session.SendPointerAsync((int)target.X, y, PointerButtons.None, ct);
            bool arrived = await Observe(() => Location() == target, ct);
            Console.WriteLine($"Pointer observed={Location()} matched={arrived}");
            return arrived;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await session.SendPointerAsync(x, y, PointerButtons.None, cleanup.Token);
                await Observe(() => Location() == new Point(x, y), cleanup.Token);
            }
            finally
            {
                // RFB coordinates are integral. Restore sub-pixel positions locally as well.
                if (Location() != original && CGWarpMouseCursorPosition(original) != 0)
                    throw new IOException("Could not restore the original pointer.");
                if (!await Observe(() => Location() == original, CancellationToken.None))
                    throw new IOException("Original pointer position was not restored.");
                Console.WriteLine($"Pointer restored={original}");
            }
        }
    }

    private static async Task<bool> ProbeShift(RfbSession session, CancellationToken ct)
    {
        RequireReleasedInput();
        bool down;
        try
        {
            await session.SendKeyAsync(ShiftLeft, true, ct);
            down = await Observe(ShiftDown, ct);
            Console.WriteLine($"Shift initially up, observed down={down}");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await session.SendKeyAsync(ShiftLeft, false, cleanup.Token);
                if (!await Observe(() => !ShiftDown(), cleanup.Token)) throw new IOException("Remote Shift release failed.");
                Console.WriteLine("Shift observed released via RFB");
            }
            finally
            {
                // Also release locally if the connection failed while holding the modifier.
                if (ShiftDown())
                {
                    nint up = CGEventCreateKeyboardEvent(0, 56, false); // macOS left Shift
                    if (up == 0) throw new IOException("Could not create a Shift release event.");
                    try { CGEventPost(0, up); }
                    finally { CFRelease(up); }
                    if (!await Observe(() => !ShiftDown(), CancellationToken.None)) throw new IOException("Shift is still down.");
                    Console.WriteLine("Shift restored locally");
                }
            }
        }
        return down;
    }
}
