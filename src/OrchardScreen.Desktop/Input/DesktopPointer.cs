using OrchardScreen.Client;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Input;

// The warp is recorded in picture-local physical pixels, before any later move or DPI change.
internal readonly record struct PointerWarp(double X, double Y, double DpiX, double DpiY)
{
    internal bool Matches(double dipX, double dipY) =>
        Math.Abs(dipX * DpiX - X) < 0.5 && Math.Abs(dipY * DpiY - Y) < 0.5;
}

// Windows motion is measured in physical pixels. Keep fractions of a Mac point between samples.
internal sealed class DesktopPointer
{
    public bool Active { get; private set; }
    public GlobalPoint Position { get; private set; }
    public PointerButtons Buttons { get; private set; }
    public bool DragMoved { get; private set; }

    public InputMessage Start(Rectangle display, Viewport view, double x, double y)
    {
        bool inside = x >= 0 && x < view.Surface.Width && y >= 0 && y < view.Surface.Height &&
            x >= view.Left && x < view.Left + view.DrawWidth && y >= view.Top && y < view.Top + view.DrawHeight;
        Position = inside ? new(display.X + (x - view.Left) * display.Width / view.DrawWidth,
            display.Y + (y - view.Top) * display.Height / view.DrawHeight)
            : new(display.X + display.Width / 2.0, display.Y + display.Height / 2.0);
        Active = true;
        return Message(InputKind.Move);
    }

    public InputMessage Move(DisplayLayout layout, double dx, double dy, double pointsPerPixel)
    {
        Position = layout.ClampGlobal(new(Position.X + dx * pointsPerPixel, Position.Y + dy * pointsPerPixel));
        if (Buttons == PointerButtons.Left) DragMoved = true;
        // Only a left drag uses the encrypted pointer path, as outside this mode.
        return Message(Buttons == PointerButtons.Left ? InputKind.DragMove : InputKind.Move);
    }

    public InputMessage SetButtons(PointerButtons buttons)
    {
        Buttons = buttons;
        DragMoved = false;
        return Message(InputKind.Pointer);
    }

    public InputMessage? Stop()
    {
        Active = false;
        return Buttons == 0 ? null : SetButtons(0);
    }

    private InputMessage Message(InputKind kind) => new(kind, 0, 0, Buttons, 0, false) { Global = Position };
}
