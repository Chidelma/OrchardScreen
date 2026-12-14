using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using OrchardScreen.Desktop.Display;

namespace OrchardScreen.Windows;

// Before connecting, choose the viewer's initial client area on the launcher's monitor.
// The handshake and the new window use the same physical viewport.
internal readonly record struct ViewerPlacement(int X, int Y, int Width, int Height, double Dpi)
{
    internal int ViewHeight => Math.Max(1, Height - (int)Math.Ceiling(32 * Dpi));
    internal DesktopSize? Desktop => DesktopSize.Match(Width / Dpi, ViewHeight / Dpi, Dpi, Dpi);

    internal static ViewerPlacement ForWindow(Window owner)
    {
        var area = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double dpi = NativeWindow.Scale(owner);
        int width = (int)(area.Width * 0.9), height = (int)(area.Height * 0.9);
        return new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2,
            width, height, dpi);
    }
}
