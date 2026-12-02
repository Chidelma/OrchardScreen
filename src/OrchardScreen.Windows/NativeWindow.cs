using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace OrchardScreen.Windows;

internal static partial class NativeWindow
{
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetModuleHandleW(nint moduleName);

    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint instance, nint resource);

    public static void SetAppIcon(Window window)
    {
        // The C# compiler stores ApplicationIcon as group icon 32512. LoadIcon returns a shared HICON.
        nint icon = LoadIconW(GetModuleHandleW(0), 32512);
        window.AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(icon));
    }

    public static nint Handle(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);

    /// <summary>Physical pixels per DIP on the window's monitor. AppWindow sizes are physical pixels.</summary>
    public static double Scale(Window window) => GetDpiForWindow(Handle(window)) / 96.0;
}
