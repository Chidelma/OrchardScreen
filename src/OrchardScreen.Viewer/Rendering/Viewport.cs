namespace OrchardScreen.Viewer.Rendering;

public enum ScaleMode { Fit, Actual }

internal readonly record struct SurfaceSize(int Width, int Height, float DpiX, float DpiY)
{
    public static SurfaceSize FromDips(double width, double height, float dpiX, float dpiY) =>
        new((int)Math.Round(width * dpiX), (int)Math.Round(height * dpiY), dpiX, dpiY);

    internal (int Width, int Height) WindowForViewport(int outerWidth, int outerHeight, int targetWidth, int targetHeight) =>
        (outerWidth + targetWidth - Width, outerHeight + targetHeight - Height);
}

// The displayed texture and the RFB pointer coordinate space can have different dimensions.
internal readonly record struct Viewport(SurfaceSize Surface, int InputWidth, int InputHeight,
    int SourceWidth, int SourceHeight, double Left, double Top, double Scale)
{
    public double DrawWidth => SourceWidth * Scale;
    public double DrawHeight => SourceHeight * Scale;

    public static Viewport Create(SurfaceSize size, int inputWidth, int inputHeight, ScaleMode mode, double panX, double panY,
        (int Width, int Height)? sourceSize = null)
    {
        var (sourceWidth, sourceHeight) = sourceSize ?? (inputWidth, inputHeight);
        if (inputWidth <= 0 || inputHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0 || size.Width <= 0 || size.Height <= 0)
            return new(size, inputWidth, inputHeight, sourceWidth, sourceHeight, 0, 0, 0);
        double scale = mode == ScaleMode.Actual ? 1 :
            Math.Min((double)size.Width / sourceWidth, (double)size.Height / sourceHeight);
        static double Origin(double space, double pan) =>
            space >= 0 ? Math.Floor(space / 2) : -Math.Round(Math.Clamp(pan, 0, -space));
        return new(size, inputWidth, inputHeight, sourceWidth, sourceHeight,
            Origin(size.Width - sourceWidth * scale, panX), Origin(size.Height - sourceHeight * scale, panY), scale);
    }

    public bool Map(double dipX, double dipY, bool clamp, out int x, out int y)
    {
        x = y = 0;
        if (Scale <= 0) return false;
        double px = dipX * Surface.DpiX, py = dipY * Surface.DpiY;
        if (!clamp && (px < 0 || py < 0 || px >= Surface.Width || py >= Surface.Height ||
            px < Left || py < Top || px >= Left + DrawWidth || py >= Top + DrawHeight))
            return false;
        x = (int)Math.Clamp((px - Left) * InputWidth / DrawWidth, 0, InputWidth - 1);
        y = (int)Math.Clamp((py - Top) * InputHeight / DrawHeight, 0, InputHeight - 1);
        return true;
    }
}
