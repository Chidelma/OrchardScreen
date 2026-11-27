namespace RfbDesk.App.Remote;

public enum ScaleMode { Fit, Actual }
public enum ModifierLayout { Positional, Labels }
public enum LocalCommand { ToggleFullScreen, ShowMenu, ReleaseInput }

internal readonly record struct SurfaceSize(int Width, int Height, float DpiX, float DpiY)
{
    public static SurfaceSize FromDips(double width, double height, float dpiX, float dpiY) =>
        new((int)Math.Round(width * dpiX), (int)Math.Round(height * dpiY), dpiX, dpiY);
}

internal readonly record struct Viewport(SurfaceSize Surface, int FrameWidth, int FrameHeight,
    double Left, double Top, double Scale)
{
    public static Viewport Create(SurfaceSize size, int width, int height, ScaleMode mode, double panX, double panY)
    {
        if (width <= 0 || height <= 0 || size.Width <= 0 || size.Height <= 0)
            return new(size, width, height, 0, 0, 0);
        double scale = mode == ScaleMode.Actual ? 1 :
            Math.Min((double)size.Width / width, (double)size.Height / height);
        static double Origin(double space, double pan) =>
            space >= 0 ? Math.Floor(space / 2) : -Math.Round(Math.Clamp(pan, 0, -space));
        return new(size, width, height, Origin(size.Width - width * scale, panX),
            Origin(size.Height - height * scale, panY), scale);
    }

    public bool Map(double dipX, double dipY, bool clamp, out int x, out int y)
    {
        x = y = 0;
        if (Scale <= 0) return false;
        double px = dipX * Surface.DpiX, py = dipY * Surface.DpiY;
        if (!clamp && (px < 0 || py < 0 || px >= Surface.Width || py >= Surface.Height ||
            px < Left || py < Top || px >= Left + FrameWidth * Scale || py >= Top + FrameHeight * Scale))
            return false;
        x = Math.Clamp((int)Math.Floor((px - Left) / Scale), 0, FrameWidth - 1);
        y = Math.Clamp((int)Math.Floor((py - Top) / Scale), 0, FrameHeight - 1);
        return true;
    }
}
