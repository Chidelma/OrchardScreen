using System.ComponentModel;
using System.Runtime.InteropServices;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Windows.Input;

// The hook is installed on the UI message-pump thread only while the view
// has focus. WM_ACTIVATE also catches Alt+Tab when XAML retains logical focus.
internal sealed class WindowKeyboard : IDisposable
{
    private readonly nint window;
    private readonly Action<int, bool> enqueue;
    private readonly Action<bool> activation;
    private readonly Action switching;
    private readonly HookProc hookProc;
    private readonly SubclassProc subclassProc;
    private nint hook, imeWindow, previousIme;
    private static uint nextId;
    private readonly nuint subclassId = ++nextId;
    internal Action? MouseInput { get; set; }
    public bool CaptureSystemKeys { get; set; }
    private readonly WindowsKeyRouting routing = new();

    /// <param name="switching">Ordinary Alt+Tab began: the shell owns the keyboard until Alt is released.</param>
    public WindowKeyboard(nint window, Action<int, bool> enqueue, Action<bool> activation, Action switching)
    {
        this.window = window;
        this.enqueue = enqueue;
        this.activation = activation;
        this.switching = switching;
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
            routing.Reset(GetAsyncKeyState(0xa4) < 0, GetAsyncKeyState(0xa5) < 0);
        }
        else if (!focused && hook != 0)
        {
            UnhookWindowsHookEx(hook);
            hook = 0;
            if (imeWindow != 0) ImmAssociateContext(imeWindow, previousIme);
            imeWindow = previousIme = 0;
            routing.Reset();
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
        var route = routing.Route(code, down, (k.Flags & 0x20) != 0, CaptureSystemKeys);
        if (route == KeyDestination.StartWindowsSwitcher) switching();
        if (route is KeyDestination.Remote or KeyDestination.Both) enqueue(code, down);
        return route == KeyDestination.Remote ? 1 : CallNextHookEx(0, action, message, data);
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data)
    {
        if (msg == 0xff) MouseInput?.Invoke(); // WM_INPUT; DefSubclassProc performs the required cleanup.
        if (msg == 6) activation((wp & 0xffff) != 0); // WM_ACTIVATE
        // A lone native Alt (its partner went to the Mac) would enter the window menu.
        if (msg == 0x112 && (wp & 0xfff0) == 0xf100 && hook != 0) return 0; // WM_SYSCOMMAND, SC_KEYMENU
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    public bool IsForeground => GetForegroundWindow() == window;

    public static bool CapsLockOn => (GetKeyState(0x14) & 1) != 0;

    public static int WheelScrollLines => ReadWheelSetting(0x0068); // SPI_GETWHEELSCROLLLINES
    public static int WheelScrollChars => ReadWheelSetting(0x006c); // SPI_GETWHEELSCROLLCHARS

    private static int ReadWheelSetting(uint action)
    {
        bool success = SystemParametersInfoW(action, 0, out uint value, 0);
        return NormalizeWheelSetting(success, value);
    }

    internal static int NormalizeWheelSetting(bool success, uint value)
    {
        if (!success) return 3;
        if (value == uint.MaxValue) return 10; // WHEEL_PAGESCROLL
        return (int)Math.Min(value, 100); // Zero disables scrolling on this axis.
    }

    /// <summary>The character the active Windows layout types for this key, as a keysym.
    /// Only Shift and Caps Lock are applied; other modifiers travel as their own keysyms.</summary>
    public static unsafe uint Character(int code, bool shift, bool capsLock)
    {
        nint layout = GetKeyboardLayout(0);
        uint vk = MapVirtualKeyExW((uint)code, 3, layout); // MAPVK_VSC_TO_VK_EX
        byte* state = stackalloc byte[256];
        new Span<byte>(state, 256).Clear();
        if (shift) state[0x10] = 0x80;
        if (capsLock) state[0x14] = 1;
        char* text = stackalloc char[4];
        // Flag 4 leaves the kernel's dead-key state untouched.
        int n = vk == 0 ? 0 : ToUnicodeEx(vk, (uint)code, state, text, 4, 4, layout);
        if (n == 1 && !char.IsControl(text[0])) return PhysicalKeys.Keysym(text[0]);
        if (n == 2 && char.IsSurrogatePair(text[0], text[1])) return PhysicalKeys.Keysym(char.ConvertToUtf32(text[0], text[1]));
        return PhysicalKeys.UsCharacter(code, shift, capsLock); // dead keys and unmapped keys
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
    [DllImport("user32")] private static extern short GetKeyState(int vk);
    [DllImport("user32")] private static extern bool SystemParametersInfoW(uint action, uint param, out uint value, uint winIni);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32")] private static extern uint MapVirtualKeyExW(uint code, uint type, nint layout);
    [DllImport("user32")] private static extern unsafe int ToUnicodeEx(uint vk, uint scan, byte* state, char* text, int size, uint flags, nint layout);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("imm32")] private static extern nint ImmAssociateContext(nint hwnd, nint context);
}
