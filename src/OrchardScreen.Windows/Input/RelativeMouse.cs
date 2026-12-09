using System.ComponentModel;
using System.Runtime.InteropServices;
using OrchardScreen.Client;

namespace OrchardScreen.Windows.Input;

// WM_INPUT supplies the wakeup. Sampling the desktop cursor preserves the user's Windows
// acceleration and pointer speed, which are absent from RAWMOUSE's device counts.
internal sealed class RelativeMouse : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private record struct Device(ushort Page, ushort Usage, uint Flags, nint Target);

    private readonly Action<int, int> move;
    private Rect clip;
    internal Point Anchor { get; private set; }
    private bool registered;

    internal RelativeMouse(nint window, Rectangle bounds, Action<int, int> move)
    {
        this.move = move;
        var mouse = new Device(1, 2, 0, window); // Generic desktop mouse, foreground input with legacy button/wheel events.
        if (!RegisterRawInputDevices(ref mouse, 1, (uint)Marshal.SizeOf<Device>())) throw new Win32Exception();
        registered = true;
        try
        {
            SetBounds(bounds);
        }
        catch { Dispose(); throw; }
    }

    internal static Point Position => GetCursorPos(out var point) ? point : throw new Win32Exception();

    internal static Point ClientOrigin(nint hwnd)
    {
        Point point = default;
        if (!ClientToScreen(hwnd, ref point)) throw new Win32Exception();
        return point;
    }

    internal void SetBounds(Rectangle bounds)
    {
        var next = new Rect(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height);
        if (clip == next) return;
        if (!ClipCursor(ref next)) throw new Win32Exception();
        clip = next;
        Anchor = new(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        if (!SetCursorPos(Anchor.X, Anchor.Y)) throw new Win32Exception();
    }

    internal void Sample()
    {
        var point = Position;
        if (point == Anchor) return;
        // Live: something in WinUI clears the clip while the mode is on. Restore it.
        if (GetClipCursor(out var current) && current != clip) ClipCursor(ref clip);
        if (!SetCursorPos(Anchor.X, Anchor.Y)) throw new Win32Exception();
        move(point.X - Anchor.X, point.Y - Anchor.Y);
    }

    public void Dispose()
    {
        if (!registered) return;
        registered = false;
        var mouse = new Device(1, 2, 1, 0); // RIDEV_REMOVE requires a null target.
        RegisterRawInputDevices(ref mouse, 1, (uint)Marshal.SizeOf<Device>());
        ClipCursor(0);
    }

    [DllImport("user32", SetLastError = true)] private static extern bool RegisterRawInputDevices(ref Device device, uint count, uint size);
    [DllImport("user32", SetLastError = true)] private static extern bool ClipCursor(ref Rect rect);
    [DllImport("user32")] private static extern bool ClipCursor(nint none);
    [DllImport("user32", SetLastError = true)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32", SetLastError = true)] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32")] private static extern bool GetClipCursor(out Rect rect);
}
