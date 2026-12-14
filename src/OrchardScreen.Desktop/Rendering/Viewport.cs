using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Rendering;

public enum ScaleMode { Fit, Actual }

internal readonly record struct SurfaceSize(int Width, int Height, float DpiX, float DpiY)
{
    public static SurfaceSize FromDips(double width, double height, float dpiX, float dpiY) =>
        new((int)Math.Round(width * dpiX), (int)Math.Round(height * dpiY), dpiX, dpiY);

    internal (int Width, int Height) WindowForViewport(int outerWidth, int outerHeight, int targetWidth, int targetHeight) =>
        (outerWidth + targetWidth - Width, outerHeight + targetHeight - Height);
}

// The displayed texture and the RFB pointer coordinate space can have different dimensions.
internal readonly record struct Viewport(SurfaceSize Surface, PresentationRegion Region,
    int SourceWidth, int SourceHeight, double Left, double Top, double Scale)
{
    public double DrawWidth => SourceWidth * Scale;
    public double DrawHeight => SourceHeight * Scale;

    public static Viewport Create(SurfaceSize size, int inputWidth, int inputHeight, ScaleMode mode, double panX, double panY,
        (int Width, int Height)? sourceSize = null)
    {
        var source = sourceSize ?? (inputWidth, inputHeight);
        return Create(size, new(new(0, 0, source.Width, source.Height), inputWidth, inputHeight), mode, panX, panY, source);
    }

    public static Viewport Create(SurfaceSize size, PresentationRegion region, ScaleMode mode, double panX, double panY,
        (int Width, int Height) source)
    {
        var (sourceWidth, sourceHeight) = source;
        if (region.LogicalWidth <= 0 || region.LogicalHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0 || size.Width <= 0 || size.Height <= 0)
            return new(size, region, sourceWidth, sourceHeight, 0, 0, 0);
        double scale = mode == ScaleMode.Actual ? 1 :
            Math.Min((double)size.Width / sourceWidth, (double)size.Height / sourceHeight);
        static double Origin(double space, double pan) =>
            space >= 0 ? Math.Floor(space / 2) : -Math.Round(Math.Clamp(pan, 0, -space));
        return new(size, region, sourceWidth, sourceHeight,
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
        x = (int)Math.Clamp((px - Left) * Region.LogicalWidth / DrawWidth, 0, Region.LogicalWidth - 1);
        y = (int)Math.Clamp((py - Top) * Region.LogicalHeight / DrawHeight, 0, Region.LogicalHeight - 1);
        return true;
    }
}
