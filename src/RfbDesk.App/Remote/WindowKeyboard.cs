using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RfbDesk.App.Remote;

// The hook is installed on the UI message-pump thread only while the view
// has focus. WM_ACTIVATE also catches Alt+Tab when XAML retains logical focus.
internal sealed class WindowKeyboard : IDisposable
{
    private readonly nint window;
    private readonly Action<int, bool> enqueue;
    private readonly Action<bool> activation;
    private readonly HookProc hookProc;
    private readonly SubclassProc subclassProc;
    private nint hook, imeWindow, previousIme;
    private static uint nextId;
    private readonly nuint subclassId = ++nextId;
    public bool CaptureSystemKeys { get; set; }
    private bool altTabPassed;
    private readonly HashSet<int> nativeAlt = [];

    public WindowKeyboard(nint window, Action<int, bool> enqueue, Action<bool> activation)
    {
        this.window = window;
        this.enqueue = enqueue;
        this.activation = activation;
        hookProc = KeyboardProc;
        subclassProc = WindowProc;
        if (!SetWindowSubclass(window, subclassProc, subclassId, 0))
            throw new Win32Exception();
    }

    public void Focus(bool focused)
    {
        if (focused && hook == 0 && GetForegroundWindow() == window)
        {
            hook = SetWindowsHookExW(13, hookProc, GetModuleHandleW(null), 0);
            if (hook == 0) throw new Win32Exception();
            imeWindow = GetFocus();
            if (imeWindow == 0 || GetAncestor(imeWindow, 2) != window) imeWindow = window;
            previousIme = ImmAssociateContext(imeWindow, 0);
            if (GetAsyncKeyState(0xa4) < 0) nativeAlt.Add(PhysicalKeys.LAlt);
            if (GetAsyncKeyState(0xa5) < 0) nativeAlt.Add(PhysicalKeys.RAlt);
        }
        else if (!focused && hook != 0)
        {
            UnhookWindowsHookEx(hook);
            hook = 0;
            if (imeWindow != 0) ImmAssociateContext(imeWindow, previousIme);
            imeWindow = previousIme = 0;
            altTabPassed = false;
            nativeAlt.Clear();
        }
    }

    private unsafe nint KeyboardProc(int action, nuint message, nint data)
    {
        if (action < 0 || GetForegroundWindow() != window) return CallNextHookEx(0, action, message, data);
        var k = *(KeyData*)data;
        bool down = (k.Flags & 0x80) == 0;
        // Windows reports Pause and NumLock using the same make code.
        int code = k.VirtualKey switch
        {
            0x13 => 0x145, 0x90 => 0x45,
            _ => (int)k.Scan | ((k.Flags & 1) != 0 ? 0x100 : 0)
        };
        if (code == 0x0f)
        {
            if (down) altTabPassed = !CaptureSystemKeys && (k.Flags & 0x20) != 0;
            if (altTabPassed)
            {
                if (!down) altTabPassed = false;
                return CallNextHookEx(0, action, message, data);
            }
        }
        if (PhysicalKeys.Lookup(code, ModifierLayout.Positional) == 0) return CallNextHookEx(0, action, message, data);
        enqueue(code, down);
        // The shell needs native Alt state to perform ordinary Alt+Tab. Its
        // Space/F4/letter partners are still consumed by this hook.
        if (code is PhysicalKeys.LAlt or PhysicalKeys.RAlt)
        {
            if (down && !CaptureSystemKeys) nativeAlt.Add(code);
            if (down ? nativeAlt.Contains(code) : nativeAlt.Remove(code))
                return CallNextHookEx(0, action, message, data);
        }
        return 1;
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data)
    {
        if (msg == 6) activation((wp & 0xffff) != 0); // WM_ACTIVATE
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    public void Dispose()
    {
        Focus(false);
        RemoveWindowSubclass(window, subclassProc, subclassId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyData { public uint VirtualKey, Scan, Flags, Time; public nuint Extra; }
    private delegate nint HookProc(int action, nuint message, nint data);
    private delegate nint SubclassProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wp, nint lp);
    [DllImport("user32", SetLastError = true)] private static extern nint SetWindowsHookExW(int type, HookProc proc, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint hook, int action, nuint msg, nint data);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetFocus();
    [DllImport("user32")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("imm32")] private static extern nint ImmAssociateContext(nint hwnd, nint context);
}
