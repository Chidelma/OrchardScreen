using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace OrchardScreen.Windows;

internal static partial class NativeWindow
{
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    public static nint Handle(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);

    /// <summary>Physical pixels per DIP on the window's monitor. AppWindow sizes are physical pixels.</summary>
    public static double Scale(Window window) => GetDpiForWindow(Handle(window)) / 96.0;
}
