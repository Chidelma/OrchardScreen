using Avalonia;
using Avalonia.Controls;
using OrchardScreen.Viewer.Rendering;

namespace OrchardScreen.Linux;

/// <summary>Before connecting, the viewer's first client area on the launcher's screen, so the handshake asks the
/// Mac for a display that already matches the new window. Avalonia sizes windows by their client area; the window
/// manager adds its own title bar, which this leaves room for.</summary>
internal readonly record struct ViewerPlacement(PixelPoint Position, Size Client, double Scaling)
{
    private const double TitleBar = 40;

    internal DesktopSize? Desktop => DesktopSize.Match(Client.Width, Client.Height, Scaling, Scaling);

    internal static ViewerPlacement? ForWindow(Window owner)
    {
        if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is not { } screen) return null;
        var area = screen.WorkingArea;
        int width = (int)(area.Width * 0.9), height = (int)(area.Height * 0.9);
        return new(new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2),
            new(width / screen.Scaling, height / screen.Scaling - TitleBar), screen.Scaling);
    }
}
