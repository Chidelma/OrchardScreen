using System.Runtime.InteropServices;

namespace OrchardScreen.Windows.Rendering;

internal static unsafe partial class MonitorRefresh
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public fixed int Bounds[8]; // rcMonitor, rcWork
        public uint Flags;
        public fixed char Device[32];
    }

    public static int ForWindow(nint window)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (GetMonitorInfoW(MonitorFromWindow(window, 2 /* nearest */), &info) == 0) return 0;
        var dc = CreateDCW(info.Device, info.Device, 0, 0);
        if (dc == 0) return 0;
        try { return GetDeviceCaps(dc, 116 /* VREFRESH */); }
        finally { DeleteDC(dc); }
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("user32.dll")]
    private static partial int GetMonitorInfoW(nint monitor, MonitorInfo* info);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDCW(char* driver, char* device, nint port, nint mode);
    [LibraryImport("gdi32.dll")]
    private static partial int GetDeviceCaps(nint dc, int index);
    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint dc);
}
